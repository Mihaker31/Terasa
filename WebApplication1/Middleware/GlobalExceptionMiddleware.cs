using Microsoft.Extensions.Caching.Memory;
using System.Net;
using System.Text.Json;
using WebApplication1.Services;

namespace WebApplication1.Middleware
{
    public class GlobalExceptionMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly TelegramNotifyService _telegram;
        private readonly IMemoryCache _cache;
        private readonly ILogger<GlobalExceptionMiddleware> _logger;

        public GlobalExceptionMiddleware(
            RequestDelegate next,
            TelegramNotifyService telegram,
            IMemoryCache cache,
            ILogger<GlobalExceptionMiddleware> logger)
        {
            _next = next;
            _telegram = telegram;
            _cache = cache;
            _logger = logger;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            try
            {
                await _next(context);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // Client disconnected mid-request — normal
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled exception on {Method} {Path}", context.Request.Method, context.Request.Path);

                string dedupKey = $"err500:{context.Request.Path}:{ex.GetType().Name}";
                if (!_cache.TryGetValue(dedupKey, out _))
                {
                    _cache.Set(dedupKey, true, TimeSpan.FromMinutes(5));
                    _telegram.SendInBackground(
                        $"<b>⚠️ Помилка сервера (500)</b>\n" +
                        $"Запит: <code>{WebUtility.HtmlEncode(context.Request.Method)} {WebUtility.HtmlEncode(context.Request.Path.Value ?? "")}</code>\n" +
                        $"Тип: <code>{WebUtility.HtmlEncode(ex.GetType().Name)}</code>\n" +
                        $"Опис: {WebUtility.HtmlEncode(ex.Message.Length > 260 ? ex.Message[..260] : ex.Message)}");
                }

                if (!context.Response.HasStarted)
                {
                    context.Response.Clear();
                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    context.Response.ContentType = "application/json; charset=utf-8";
                    await context.Response.WriteAsync(JsonSerializer.Serialize(new
                    {
                        message = "Внутрішня помилка сервера. Адміністратор уже отримав сповіщення."
                    }));
                }
            }
        }
    }
}
