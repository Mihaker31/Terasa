using Microsoft.EntityFrameworkCore;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using WebApplication1.Data;
using WebApplication1.Models;

namespace WebApplication1.Services
{
    public class DailyDatabaseBackupWorker : BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly StoragePathsService _storage;
        private readonly TelegramNotifyService _telegram;
        private readonly FeatureFlagService _features;
        private readonly ILogger<DailyDatabaseBackupWorker> _logger;

        public DailyDatabaseBackupWorker(
            IServiceScopeFactory scopeFactory,
            StoragePathsService storage,
            TelegramNotifyService telegram,
            FeatureFlagService features,
            ILogger<DailyDatabaseBackupWorker> logger)
        {
            _scopeFactory = scopeFactory;
            _storage = storage;
            _telegram = telegram;
            _features = features;
            _logger = logger;
        }

        public static async Task<(bool Ok, string Message)> RunBackupToTelegramAsync(
            AppDbContext db,
            StoragePathsService storage,
            TelegramNotifyService telegram,
            CancellationToken ct = default)
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
            bool isSqlite = db.Database.IsSqlite();

            byte[] gzipBytes;
            string fileName;
            string caption;

            if (isSqlite && File.Exists(storage.DbPath))
            {
                try
                {
                    var conn = db.Database.GetDbConnection();
                    if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                catch { }

                using var fs = new FileStream(storage.DbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var ms = new MemoryStream();
                using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                {
                    await fs.CopyToAsync(gz, ct);
                }
                gzipBytes = ms.ToArray();
                fileName = $"terasa_sqlite_{stamp}.db.gz";
                caption = $"<b>Авто-бекап Terasa Hub (SQLite)</b>\nРозмір: {gzipBytes.Length / 1024.0:0.0} КБ\nЧас: {DateTime.Now:dd.MM.yyyy HH:mm}";
            }
            else
            {
                // Cloud PostgreSQL snapshot (JSON export of core tables compressed with Gzip)
                var snapshot = new
                {
                    exportedAtUtc = DateTime.UtcNow,
                    usersCount = await db.Users.CountAsync(ct),
                    mediaItems = await db.MediaItems.AsNoTracking().ToListAsync(ct),
                    gameMods = await db.GameMods.AsNoTracking().ToListAsync(ct),
                    tasks = await db.ProjectTasks.AsNoTracking().ToListAsync(ct)
                };
                byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(snapshot));
                using var ms = new MemoryStream();
                using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                {
                    await gz.WriteAsync(jsonBytes, ct);
                }
                gzipBytes = ms.ToArray();
                fileName = $"terasa_pg_snapshot_{stamp}.json.gz";
                caption = $"<b>Авто-бекап Terasa Hub (PostgreSQL JSON)</b>\nРозмір: {gzipBytes.Length / 1024.0:0.0} КБ\nЧас: {DateTime.Now:dd.MM.yyyy HH:mm}";
            }

            var (sent, info) = await telegram.SendDocumentAsync(db, gzipBytes, fileName, caption, ct);
            if (sent)
            {
                var setting = await db.AppSettings.FirstOrDefaultAsync(s => s.Key == "LastAutoBackupUtc", ct);
                string nowIso = DateTime.UtcNow.ToString("O");
                if (setting == null) db.AppSettings.Add(new AppSetting { Key = "LastAutoBackupUtc", Value = nowIso });
                else setting.Value = nowIso;
                await db.SaveChangesAsync(ct);
            }
            return (sent, info);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Wait 2 minutes after startup, then check hourly if 24h passed since last backup
            try { await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken); }
            catch (OperationCanceledException) { return; }

            using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
            do
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                    if (!await _features.IsEnabledAsync(db, "AutoBackupTelegram"))
                        continue;

                    var lastStr = (await db.AppSettings.AsNoTracking()
                        .FirstOrDefaultAsync(s => s.Key == "LastAutoBackupUtc", stoppingToken))?.Value;

                    bool due = true;
                    if (DateTime.TryParse(lastStr, null, System.Globalization.DateTimeStyles.RoundtripKind, out var lastUtc))
                    {
                        due = (DateTime.UtcNow - lastUtc) >= TimeSpan.FromHours(24);
                    }

                    if (due)
                    {
                        var (ok, msg) = await RunBackupToTelegramAsync(db, _storage, _telegram, stoppingToken);
                        if (!ok && !msg.Contains("не налаштований", StringComparison.OrdinalIgnoreCase))
                            _logger.LogWarning("Auto-backup to Telegram failed: {Msg}", msg);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "DailyDatabaseBackupWorker iteration error");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
    }
}
