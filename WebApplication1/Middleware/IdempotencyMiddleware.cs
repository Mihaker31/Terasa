using Microsoft.Extensions.Caching.Memory;

namespace WebApplication1.Middleware
{
    public class IdempotencyMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly IMemoryCache _cache;

        private sealed record CachedResponse(int StatusCode, string ContentType, byte[] Body);

        public IdempotencyMiddleware(RequestDelegate next, IMemoryCache cache)
        {
            _next = next;
            _cache = cache;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            if (!HttpMethods.IsPost(context.Request.Method) ||
                !context.Request.Path.StartsWithSegments("/api") ||
                !context.Request.Headers.TryGetValue("Idempotency-Key", out var keyValues))
            {
                await _next(context);
                return;
            }

            string rawKey = (keyValues.FirstOrDefault() ?? string.Empty).Trim();
            if (rawKey.Length < 8 || rawKey.Length > 128)
            {
                await _next(context);
                return;
            }

            string scopeIdentity = context.Request.Cookies["terasa_auth"]
                                   ?? context.Connection.RemoteIpAddress?.ToString()
                                   ?? "anon";
            string cacheKey = $"idem:{scopeIdentity.GetHashCode():X8}:{context.Request.Path}:{rawKey}";

            if (_cache.TryGetValue(cacheKey, out CachedResponse? hit) && hit != null)
            {
                context.Response.StatusCode = hit.StatusCode;
                context.Response.ContentType = hit.ContentType;
                context.Response.Headers["X-Idempotency-Replayed"] = "true";
                await context.Response.Body.WriteAsync(hit.Body);
                return;
            }

            var originalBody = context.Response.Body;
            using var memStream = new MemoryStream();
            context.Response.Body = memStream;

            try
            {
                await _next(context);

                memStream.Position = 0;
                byte[] responseBytes = memStream.ToArray();

                // Cache deterministic 2xx/4xx responses (skip 5xx so transient server errors can be retried)
                if (context.Response.StatusCode >= 200 && context.Response.StatusCode < 500 && responseBytes.Length <= 256 * 1024)
                {
                    _cache.Set(
                        cacheKey,
                        new CachedResponse(
                            context.Response.StatusCode,
                            context.Response.ContentType ?? "application/json; charset=utf-8",
                            responseBytes),
                        TimeSpan.FromMinutes(3));
                }

                await originalBody.WriteAsync(responseBytes);
            }
            finally
            {
                context.Response.Body = originalBody;
            }
        }
    }
}
