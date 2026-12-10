using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using WebApplication1.Services;

namespace WebApplication1.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class DiagnosticsController : ControllerBase
    {
        private const int MaxReportsPerMinutePerIp = 5;
        private const int MaxGlobalReportsPer10Minutes = 20;
        private const int MaxPageChars = 80;
        private const int MaxMessageChars = 240;
        private const int MaxSourceChars = 140;

        private static readonly ConcurrentDictionary<string, (long MinuteBucket, int Count)> IpRateBuckets = new();
        private static readonly object GlobalBudgetLock = new();
        private static long _globalWindowBucket;
        private static int _globalWindowCount;

        private readonly TelegramNotifyService _telegram;
        private readonly IMemoryCache _cache;

        public DiagnosticsController(TelegramNotifyService telegram, IMemoryCache cache)
        {
            _telegram = telegram;
            _cache = cache;
        }

        public class ClientErrorDto
        {
            public string Page { get; set; } = string.Empty;
            public string Message { get; set; } = string.Empty;
            public string Source { get; set; } = string.Empty;
            public int Line { get; set; }
        }

        [HttpPost("client-error")]
        [RequestSizeLimit(8192)]
        public IActionResult ReportClientError([FromBody] ClientErrorDto? dto)
        {
            Response.Headers["Cache-Control"] = "no-store";

            if (dto == null || string.IsNullOrWhiteSpace(dto.Message))
                return Ok(new { ok = true });

            string msg = SanitizeSingleLine(dto.Message, MaxMessageChars);
            string source = SanitizeSingleLine(dto.Source, MaxSourceChars);
            string page = SanitizeSingleLine(dto.Page, MaxPageChars);

            if (string.IsNullOrEmpty(msg) || IsBenignNoise(msg, source))
                return Ok(new { ok = true });

            if (!AllowIpReport(GetClientIp()))
                return Ok(new { ok = true });

            string dedupHash = ComputeShortHash($"{page.ToLowerInvariant()}|{msg.ToLowerInvariant()}");
            string dedupKey = $"clierr:{dedupHash}";

            if (!_cache.TryGetValue(dedupKey, out _))
            {
                if (!ConsumeGlobalBudget())
                    return Ok(new { ok = true });

                _cache.Set(dedupKey, true, TimeSpan.FromMinutes(10));

                int safeLine = Math.Clamp(dto.Line, 0, 1_000_000);
                string lineSuffix = safeLine > 0
                    ? $"\nРядок: {safeLine}" + (string.IsNullOrEmpty(source) ? "" : $" ({WebUtility.HtmlEncode(source)})")
                    : (string.IsNullOrEmpty(source) ? "" : $"\nДжерело: <code>{WebUtility.HtmlEncode(source)}</code>");

                _telegram.SendInBackground(
                    $"<b>🛠 JS-помилка у браузері</b>\n" +
                    $"Сторінка: <code>{WebUtility.HtmlEncode(string.IsNullOrEmpty(page) ? "unknown" : page)}</code>\n" +
                    $"Помилка: <code>{WebUtility.HtmlEncode(msg)}</code>" +
                    lineSuffix);
            }

            return Ok(new { ok = true });
        }

        private static bool IsBenignNoise(string msg, string source)
        {
            if (msg.Contains("ResizeObserver loop", StringComparison.OrdinalIgnoreCase) ||
                msg.Equals("Script error.", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("ViewTransition", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("Transition was aborted", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("AbortError", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Ignore injected browser extension scripts
            if (source.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
                source.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase) ||
                source.StartsWith("safari-extension://", StringComparison.OrdinalIgnoreCase) ||
                source.StartsWith("safari-web-extension://", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static string SanitizeSingleLine(string? raw, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string clean = raw.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
            return clean.Length > maxLen ? clean[..maxLen] : clean;
        }

        private static string ComputeShortHash(string input)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
            return Convert.ToHexString(hash.AsSpan(0, 8));
        }

        private string GetClientIp()
        {
            string? forwarded = Request.Headers["X-Forwarded-For"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(forwarded))
            {
                string first = forwarded.Split(',')[0].Trim();
                if (!string.IsNullOrEmpty(first)) return first;
            }
            return HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        }

        private static bool AllowIpReport(string ip)
        {
            long bucket = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;

            if (IpRateBuckets.Count > 2000)
            {
                foreach (var kv in IpRateBuckets)
                {
                    if (kv.Value.MinuteBucket < bucket)
                        IpRateBuckets.TryRemove(kv.Key, out _);
                }
            }

            var updated = IpRateBuckets.AddOrUpdate(
                ip,
                _ => (bucket, 1),
                (_, prev) => prev.MinuteBucket == bucket ? (bucket, prev.Count + 1) : (bucket, 1));

            return updated.Count <= MaxReportsPerMinutePerIp;
        }

        private static bool ConsumeGlobalBudget()
        {
            long bucket10m = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 600;
            lock (GlobalBudgetLock)
            {
                if (_globalWindowBucket != bucket10m)
                {
                    _globalWindowBucket = bucket10m;
                    _globalWindowCount = 0;
                }
                if (_globalWindowCount >= MaxGlobalReportsPer10Minutes)
                    return false;
                _globalWindowCount++;
                return true;
            }
        }
    }
}
