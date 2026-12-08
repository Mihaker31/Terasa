using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using WebApplication1.Data;
using WebApplication1.Models;

namespace WebApplication1.Services
{
    public class FeatureFlagService
    {
        private const string CacheKey = "terasa_feature_flags_v1";
        private const string KeyPrefix = "FF_";

        public static readonly IReadOnlyDictionary<string, (bool DefaultValue, string Label)> Definitions =
            new Dictionary<string, (bool, string)>(StringComparer.OrdinalIgnoreCase)
            {
                ["Registration"] = (true, "Реєстрація нових акаунтів"),
                ["WatchTogether"] = (true, "Спільний перегляд (Watch Together)"),
                ["VoiceChat"] = (true, "Голосовий WebRTC-чат у «Разом»"),
                ["MovieTinder"] = (true, "Сліпа рулетка (Movie Tinder)"),
                ["ModsUpload"] = (true, "Завантаження модів користувачами"),
                ["AutoBackupTelegram"] = (true, "Авто-бекап БД у Telegram раз на добу")
            };

        private readonly IMemoryCache _cache;

        public FeatureFlagService(IMemoryCache cache)
        {
            _cache = cache;
        }

        public async Task<Dictionary<string, bool>> GetAllAsync(AppDbContext db)
        {
            if (_cache.TryGetValue(CacheKey, out Dictionary<string, bool>? cached) && cached != null)
                return new Dictionary<string, bool>(cached, StringComparer.OrdinalIgnoreCase);

            var dbRows = await db.AppSettings.AsNoTracking()
                .Where(s => s.Key.StartsWith(KeyPrefix))
                .ToDictionaryAsync(s => s.Key, s => s.Value);

            var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, def) in Definitions)
            {
                if (dbRows.TryGetValue(KeyPrefix + name, out var raw) && bool.TryParse(raw, out bool val))
                    result[name] = val;
                else
                    result[name] = def.DefaultValue;
            }

            _cache.Set(CacheKey, result, TimeSpan.FromMinutes(2));
            return new Dictionary<string, bool>(result, StringComparer.OrdinalIgnoreCase);
        }

        public async Task<bool> IsEnabledAsync(AppDbContext db, string featureName)
        {
            var all = await GetAllAsync(db);
            return all.TryGetValue(featureName, out bool enabled) ? enabled : true;
        }

        public async Task<Dictionary<string, bool>> UpdateManyAsync(AppDbContext db, Dictionary<string, bool> updates)
        {
            foreach (var (name, val) in updates)
            {
                string? canonical = Definitions.Keys.FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (canonical == null) continue;

                string dbKey = KeyPrefix + canonical;
                var existing = await db.AppSettings.FirstOrDefaultAsync(s => s.Key == dbKey);
                if (existing == null)
                    db.AppSettings.Add(new AppSetting { Key = dbKey, Value = val ? "true" : "false" });
                else
                    existing.Value = val ? "true" : "false";
            }

            await db.SaveChangesAsync();
            _cache.Remove(CacheKey);
            return await GetAllAsync(db);
        }
    }
}
