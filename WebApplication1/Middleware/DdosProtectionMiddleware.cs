using System.Text.Json;
using WebApplication1.Services;

namespace WebApplication1.Middleware
{
    public class DdosProtectionMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly DdosProtectionService _ddos;

        public DdosProtectionMiddleware(RequestDelegate next, DdosProtectionService ddos)
        {
            _next = next;
            _ddos = ddos;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            // Security headers on every response
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
            context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
            context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(self), geolocation=()";
            context.Response.Headers["Content-Security-Policy"] =
                "default-src 'self'; " +
                "script-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net https://www.youtube.com https://www.youtube-nocookie.com https://s.ytimg.com; " +
                "style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; " +
                "font-src 'self' https://fonts.gstatic.com data:; " +
                "img-src 'self' data: blob: https:; " +
                "media-src 'self' blob: https:; " +
                "frame-src 'self' https:; " +
                "connect-src 'self' wss: ws: https:; " +
                "worker-src 'self' blob:; " +
                "object-src 'none'; " +
                "base-uri 'self'; " +
                "frame-ancestors 'self'";

            string path = context.Request.Path.Value ?? "/";

            // Skip static assets & SignalR hubs from tight API rate counters
            bool isStaticAsset = path.EndsWith(".css", StringComparison.OrdinalIgnoreCase) ||
                                 path.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
                                 path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                                 path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                 path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                                 path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) ||
                                 path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ||
                                 path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) ||
                                 path.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase) ||
                                 path.Equals("/manifest.json", StringComparison.OrdinalIgnoreCase) ||
                                 path.StartsWith("/hubs/", StringComparison.OrdinalIgnoreCase);

            if (!isStaticAsset)
            {
                // Use RemoteIpAddress already resolved by UseForwardedHeaders (prevents X-Forwarded-For spoofing bypass)
                string ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

                var (allowed, retryAfter, reason) = _ddos.Evaluate(ip, path, context.Request.Method);
                if (!allowed)
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    context.Response.Headers["Retry-After"] = retryAfter.ToString();
                    context.Response.ContentType = "application/json; charset=utf-8";
                    await context.Response.WriteAsync(JsonSerializer.Serialize(new
                    {
                        message = reason,
                        retryAfterSeconds = retryAfter
                    }));
                    return;
                }
            }

            await _next(context);
        }
    }
}
