using Microsoft.EntityFrameworkCore;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using WebApplication1.Data;

namespace WebApplication1.Services
{
    public class TelegramNotifyService
    {
        private readonly IHttpClientFactory _httpFactory;
        private readonly Channel<string> _queue = Channel.CreateBounded<string>(new BoundedChannelOptions(200)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        public TelegramNotifyService(IHttpClientFactory httpFactory)
        {
            _httpFactory = httpFactory;
        }

        internal ChannelReader<string> Reader => _queue.Reader;

        /// <summary>
        /// Enqueues a Telegram message into the non-blocking background channel (processed with retry by TelegramBackgroundWorker).
        /// </summary>
        public void SendInBackground(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            _queue.Writer.TryWrite(text);
        }

        public async Task<(bool Sent, string Info)> SendMessageAsync(AppDbContext db, string text, CancellationToken ct = default)
        {
            var settings = await db.AppSettings.AsNoTracking()
                .Where(s => s.Key == "TelegramBotToken" || s.Key == "TelegramChatId")
                .ToDictionaryAsync(s => s.Key, s => s.Value, ct);

            settings.TryGetValue("TelegramBotToken", out string? token);
            settings.TryGetValue("TelegramChatId", out string? chatId);

            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(chatId))
                return (false, "Telegram бот не налаштований");

            try
            {
                var client = _httpFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(8);
                var payload = JsonSerializer.Serialize(new { chat_id = chatId.Trim(), text, parse_mode = "HTML" });
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var resp = await client.PostAsync($"https://api.telegram.org/bot{token.Trim()}/sendMessage", content, ct);
                if (resp.IsSuccessStatusCode) return (true, "Надіслано в Telegram");
                return (false, $"Помилка Telegram ({(int)resp.StatusCode})");
            }
            catch (TaskCanceledException)
            {
                return (false, "Таймаут підключення до Telegram API");
            }
            catch
            {
                // Never return raw ex.Message as it may contain the Bot Token in the request URI
                return (false, "Не вдалося підключитися до Telegram API");
            }
        }

        public async Task<(bool Sent, string Info)> SendDocumentAsync(
            AppDbContext db,
            byte[] fileBytes,
            string fileName,
            string caption,
            CancellationToken ct = default)
        {
            var settings = await db.AppSettings.AsNoTracking()
                .Where(s => s.Key == "TelegramBotToken" || s.Key == "TelegramChatId")
                .ToDictionaryAsync(s => s.Key, s => s.Value, ct);

            settings.TryGetValue("TelegramBotToken", out string? token);
            settings.TryGetValue("TelegramChatId", out string? chatId);

            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(chatId))
                return (false, "Telegram бот не налаштований");

            try
            {
                var client = _httpFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(25);
                using var form = new MultipartFormDataContent();
                form.Add(new StringContent(chatId.Trim()), "chat_id");
                if (!string.IsNullOrWhiteSpace(caption))
                {
                    form.Add(new StringContent(caption), "caption");
                    form.Add(new StringContent("HTML"), "parse_mode");
                }

                var fileContent = new ByteArrayContent(fileBytes);
                fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/gzip");
                form.Add(fileContent, "document", fileName);

                using var resp = await client.PostAsync($"https://api.telegram.org/bot{token.Trim()}/sendDocument", form, ct);
                if (resp.IsSuccessStatusCode) return (true, $"Бекап {fileName} надіслано в Telegram");
                return (false, $"Помилка Telegram ({(int)resp.StatusCode})");
            }
            catch (TaskCanceledException)
            {
                return (false, "Таймаут відправки файлу в Telegram API");
            }
            catch
            {
                return (false, "Не вдалося надіслати файл у Telegram API");
            }
        }
    }

    public class TelegramBackgroundWorker : BackgroundService
    {
        private readonly TelegramNotifyService _telegram;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<TelegramBackgroundWorker> _logger;

        public TelegramBackgroundWorker(
            TelegramNotifyService telegram,
            IServiceScopeFactory scopeFactory,
            ILogger<TelegramBackgroundWorker> logger)
        {
            _telegram = telegram;
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await foreach (var message in _telegram.Reader.ReadAllAsync(stoppingToken))
            {
                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    try
                    {
                        using var scope = _scopeFactory.CreateScope();
                        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                        var (sent, info) = await _telegram.SendMessageAsync(db, message, stoppingToken);
                        if (sent || info.Contains("не налаштований", StringComparison.OrdinalIgnoreCase))
                            break;

                        _logger.LogWarning("Telegram send attempt {Attempt} failed: {Info}", attempt, info);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Telegram background worker error on attempt {Attempt}", attempt);
                    }

                    if (attempt < 3)
                    {
                        try { await Task.Delay(TimeSpan.FromSeconds(attempt * 2), stoppingToken); }
                        catch (OperationCanceledException) { return; }
                    }
                }
            }
        }
    }

    public class WatchPartyCleanupWorker : BackgroundService
    {
        private readonly WatchPartyStore _store;

        public WatchPartyCleanupWorker(WatchPartyStore store) => _store = store;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    _store.CleanupStaleRooms();
                }
            }
            catch (OperationCanceledException) { }
        }
    }
}
