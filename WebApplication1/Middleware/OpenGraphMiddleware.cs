using System.Net;
using System.Text;
using WebApplication1.Services;

namespace WebApplication1.Middleware
{
    public class OpenGraphMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly IWebHostEnvironment _env;
        private readonly object _templateLock = new();
        private DateTime _cachedMtimeUtc = DateTime.MinValue;
        private string? _cachedWatchHtml;

        public OpenGraphMiddleware(RequestDelegate next, IWebHostEnvironment env)
        {
            _next = next;
            _env = env;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            if (!HttpMethods.IsGet(context.Request.Method))
            {
                await _next(context);
                return;
            }

            string path = (context.Request.Path.Value ?? string.Empty).ToLowerInvariant();
            bool isWatch = path == "/watch.html" && context.Request.Query.ContainsKey("room");
            if (!isWatch)
            {
                await _next(context);
                return;
            }

            string physicalPath = Path.Combine(_env.WebRootPath ?? Path.Combine(_env.ContentRootPath, "wwwroot"), "watch.html");
            string? html = await ReadWatchTemplateCachedAsync(physicalPath, context.RequestAborted);
            if (html == null)
            {
                await _next(context);
                return;
            }

            string baseUrl = BuildBaseUrl(context.Request);
            string code = (context.Request.Query["room"].FirstOrDefault() ?? string.Empty).Trim().ToUpperInvariant();
            if (code.Length > 12) code = code[..12];

            string pageUrl = $"{baseUrl}/watch.html?room={Uri.EscapeDataString(code)}";
            string ogTitle = $"Кімната {code} — Watch Together | Terasa Hub";
            string ogDesc = "Безкоштовний спільний перегляд відео з друзями та голосовим чатом у реальному часі.";
            string ogImage = $"{baseUrl}/icon.svg";

            try
            {
                var store = context.RequestServices.GetRequiredService<WatchPartyStore>();
                var room = store.GetRoom(code);
                if (room != null)
                {
                    lock (room.SyncLock)
                    {
                        bool maskPrivate = !room.IsPublic && !string.IsNullOrEmpty(room.Password);
                        ogTitle = $"🎬 {room.Name} — Watch Together | Terasa Hub";
                        int viewers = room.Participants.Count;
                        int voice = room.Participants.Count(p => p.InVoice);
                        string shownTitle = maskPrivate ? "Приватна кімната (потрібен пароль)" : room.VideoTitle;
                        ogDesc = $"Зараз у кімнаті: «{shownTitle}» • Глядачів: {viewers}" +
                                 (voice > 0 ? $" • У голосі: {voice}" : "") +
                                 " • Приєднуйтесь безкоштовно!";
                    }
                }
            }
            catch { }

            if (ogDesc.Length > 200) ogDesc = ogDesc[..197] + "...";

            string ogTags =
                $"\n    <meta property=\"og:site_name\" content=\"Terasa Hub\">\n" +
                $"    <meta property=\"og:type\" content=\"website\">\n" +
                $"    <meta property=\"og:url\" content=\"{WebUtility.HtmlEncode(pageUrl)}\">\n" +
                $"    <meta property=\"og:title\" content=\"{WebUtility.HtmlEncode(ogTitle)}\">\n" +
                $"    <meta property=\"og:description\" content=\"{WebUtility.HtmlEncode(ogDesc)}\">\n" +
                $"    <meta property=\"og:image\" content=\"{WebUtility.HtmlEncode(ogImage)}\">\n" +
                $"    <meta name=\"twitter:card\" content=\"summary_large_image\">\n" +
                $"    <meta name=\"twitter:title\" content=\"{WebUtility.HtmlEncode(ogTitle)}\">\n" +
                $"    <meta name=\"twitter:description\" content=\"{WebUtility.HtmlEncode(ogDesc)}\">\n" +
                $"    <meta name=\"twitter:image\" content=\"{WebUtility.HtmlEncode(ogImage)}\">\n";

            int headClose = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
            string output = headClose >= 0 ? html.Insert(headClose, ogTags) : html;

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync(output, Encoding.UTF8, context.RequestAborted);
        }

        private async Task<string?> ReadWatchTemplateCachedAsync(string physicalPath, CancellationToken ct)
        {
            if (!File.Exists(physicalPath)) return null;
            DateTime mtime = File.GetLastWriteTimeUtc(physicalPath);

            lock (_templateLock)
            {
                if (_cachedWatchHtml != null && _cachedMtimeUtc == mtime)
                    return _cachedWatchHtml;
            }

            string fresh = await File.ReadAllTextAsync(physicalPath, Encoding.UTF8, ct);
            lock (_templateLock)
            {
                _cachedWatchHtml = fresh;
                _cachedMtimeUtc = mtime;
            }
            return fresh;
        }

        private static string BuildBaseUrl(HttpRequest req)
        {
            string? fwd = req.Headers["X-Forwarded-Proto"].FirstOrDefault()?.Split(',').FirstOrDefault()?.Trim();
            string scheme = string.Equals(fwd, "https", StringComparison.OrdinalIgnoreCase) ? "https"
                          : string.Equals(fwd, "http", StringComparison.OrdinalIgnoreCase) ? "http"
                          : req.Scheme;
            return $"{scheme}://{req.Host}";
        }
    }
}
