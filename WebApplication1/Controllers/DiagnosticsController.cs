using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using System.Net;
using WebApplication1.Services;

namespace WebApplication1.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class DiagnosticsController : ControllerBase
    {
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
        public IActionResult ReportClientError([FromBody] ClientErrorDto? dto)
        {
            if (dto == null || string.IsNullOrWhiteSpace(dto.Message))
                return Ok(new { ok = true });

            string msg = dto.Message.Trim();
            // Ignore benign browser noise
            if (msg.Contains("ResizeObserver loop", StringComparison.OrdinalIgnoreCase) ||
                msg.Equals("Script error.", StringComparison.OrdinalIgnoreCase))
                return Ok(new { ok = true });

            string page = (dto.Page ?? "").Trim();
            string dedupKey = $"clierr:{page}:{msg[..Math.Min(80, msg.Length)]}";
            if (!_cache.TryGetValue(dedupKey, out _))
            {
                _cache.Set(dedupKey, true, TimeSpan.FromMinutes(10));
                _telegram.SendInBackground(
                    $"<b>🛠 JS-помилка у браузері</b>\n" +
                    $"Сторінка: <code>{WebUtility.HtmlEncode(page)}</code>\n" +
                    $"Помилка: <code>{WebUtility.HtmlEncode(msg.Length > 240 ? msg[..240] : msg)}</code>" +
                    (dto.Line > 0 ? $"\nРядок: {dto.Line} ({WebUtility.HtmlEncode(dto.Source ?? "")})" : ""));
            }

            return Ok(new { ok = true });
        }
    }
}
