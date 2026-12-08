using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using WebApplication1.Options;

namespace WebApplication1.Services
{
    public class DdosEventLog
    {
        public DateTime Time { get; set; }
        public string Ip { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
    }

    public class DdosProtectionService
    {
        private readonly ConcurrentDictionary<string, Queue<DateTime>> _generalHits = new();
        private readonly ConcurrentDictionary<string, Queue<DateTime>> _authHits = new();
        private readonly ConcurrentDictionary<string, Queue<DateTime>> _uploadHits = new();
        private readonly ConcurrentDictionary<string, DateTime> _tempBans = new();
        private readonly ConcurrentDictionary<string, string> _manualBlocklist = new();
        private readonly ConcurrentQueue<DdosEventLog> _recentBlocked = new();

        private long _totalRequests = 0;
        private long _blockedRequests = 0;
        private long _lastPruneTicks = DateTime.UtcNow.Ticks;

        public bool Enabled { get; set; } = true;
        public bool ProtectLocalhostFromBan { get; set; } = true;
        public int MaxGeneralPerMinute { get; set; } = 150;
        public int MaxAuthPerMinute { get; set; } = 15;
        public int MaxUploadPerMinute { get; set; } = 15;
        public int FloodBanThresholdPerMinute { get; set; } = 260;
        public int AutoBanMinutes { get; set; } = 10;

        public DdosProtectionService() { }

        public DdosProtectionService(IOptions<DdosOptions> options)
        {
            var cfg = options?.Value;
            if (cfg == null) return;
            Enabled = cfg.Enabled;
            ProtectLocalhostFromBan = cfg.ProtectLocalhostFromBan;
            MaxGeneralPerMinute = Math.Clamp(cfg.MaxGeneralPerMinute, 20, 5000);
            MaxAuthPerMinute = Math.Clamp(cfg.MaxAuthPerMinute, 3, 200);
            MaxUploadPerMinute = Math.Clamp(cfg.MaxUploadPerMinute, 3, 200);
            FloodBanThresholdPerMinute = Math.Clamp(cfg.FloodBanThresholdPerMinute, 40, 10000);
            AutoBanMinutes = Math.Clamp(cfg.AutoBanMinutes, 1, 1440);
        }


        public (bool Allowed, int RetryAfterSeconds, string Reason) Evaluate(string ip, string path, string method)
        {
            Interlocked.Increment(ref _totalRequests);
            if (!Enabled) return (true, 0, "");

            var now = DateTime.UtcNow;
            MaybePruneStaleEntries(now);

            bool isLoopback = ip is "127.0.0.1" or "::1" or "localhost";

            if (_manualBlocklist.ContainsKey(ip))
            {
                RecordBlock(ip, path, "IP у чорному списку адміністратора");
                return (false, 3600, "Ваш IP заблоковано адміністратором");
            }

            if (_tempBans.TryGetValue(ip, out DateTime banUntil))
            {
                if (now < banUntil)
                {
                    int sec = Math.Max(1, (int)(banUntil - now).TotalSeconds);
                    RecordBlock(ip, path, "Тимчасовий бан за DDoS/флуд");
                    return (false, sec, $"Тимчасове обмеження за надмірну кількість запитів. Спробуйте через {sec} с.");
                }
                _tempBans.TryRemove(ip, out _);
            }

            int generalCount = TrackHit(_generalHits, ip, now);
            if (!isLoopback || !ProtectLocalhostFromBan)
            {
                if (generalCount > FloodBanThresholdPerMinute)
                {
                    _tempBans[ip] = now.AddMinutes(AutoBanMinutes);
                    RecordBlock(ip, path, $"Автобан на {AutoBanMinutes} хв ({generalCount} зап./хв)");
                    return (false, AutoBanMinutes * 60, "Виявлено підозрілу активність (DDoS-флуд). IP тимчасово заблоковано.");
                }

                if (generalCount > MaxGeneralPerMinute)
                {
                    RecordBlock(ip, path, $"Перевищено ліміт запитів ({generalCount}/{MaxGeneralPerMinute})");
                    return (false, 30, "Забагато запитів. Зачекайте трохи та повторіть.");
                }
            }

            if (path.StartsWith("/api/auth/", StringComparison.OrdinalIgnoreCase) && method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                int authCount = TrackHit(_authHits, ip, now);
                if (authCount > MaxAuthPerMinute)
                {
                    RecordBlock(ip, path, $"Захист від перебору паролів ({authCount}/{MaxAuthPerMinute})");
                    return (false, 60, "Забагато спроб входу/реєстрації. Спробуйте через хвилину.");
                }
            }

            if ((path.Contains("/upload", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/api/mods", StringComparison.OrdinalIgnoreCase))
                && method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                int upCount = TrackHit(_uploadHits, ip, now);
                if (upCount > MaxUploadPerMinute)
                {
                    RecordBlock(ip, path, $"Ліміт завантажень ({upCount}/{MaxUploadPerMinute})");
                    return (false, 60, "Забагато завантажень файлів за хвилину.");
                }
            }

            return (true, 0, "");
        }

        private void MaybePruneStaleEntries(DateTime now)
        {
            long last = Interlocked.Read(ref _lastPruneTicks);
            if ((now.Ticks - last) < TimeSpan.FromMinutes(3).Ticks) return;
            if (Interlocked.CompareExchange(ref _lastPruneTicks, now.Ticks, last) != last) return;

            var cutoff = now.AddMinutes(-2);
            PruneMap(_generalHits, cutoff);
            PruneMap(_authHits, cutoff);
            PruneMap(_uploadHits, cutoff);

            foreach (var kv in _tempBans)
                if (kv.Value <= now) _tempBans.TryRemove(kv.Key, out _);
        }

        private static void PruneMap(ConcurrentDictionary<string, Queue<DateTime>> map, DateTime cutoff)
        {
            foreach (var kv in map)
            {
                bool empty = false;
                lock (kv.Value)
                {
                    while (kv.Value.Count > 0 && kv.Value.Peek() < cutoff)
                        kv.Value.Dequeue();
                    empty = kv.Value.Count == 0;
                }
                if (empty) map.TryRemove(kv.Key, out _);
            }
        }

        private static int TrackHit(ConcurrentDictionary<string, Queue<DateTime>> map, string ip, DateTime now)
        {
            var q = map.GetOrAdd(ip, _ => new Queue<DateTime>());
            var cutoff = now.AddMinutes(-1);
            lock (q)
            {
                while (q.Count > 0 && q.Peek() < cutoff)
                    q.Dequeue();
                q.Enqueue(now);
                return q.Count;
            }
        }

        private void RecordBlock(string ip, string path, string reason)
        {
            Interlocked.Increment(ref _blockedRequests);
            _recentBlocked.Enqueue(new DdosEventLog { Time = DateTime.Now, Ip = ip, Path = path, Reason = reason });
            while (_recentBlocked.Count > 40) _recentBlocked.TryDequeue(out _);
        }

        public void BlockIp(string ip, string reason)
        {
            if (string.IsNullOrWhiteSpace(ip)) return;
            _manualBlocklist[ip.Trim()] = string.IsNullOrWhiteSpace(reason) ? "Заблоковано вручну" : reason.Trim();
        }

        public void UnblockIp(string ip)
        {
            if (string.IsNullOrWhiteSpace(ip)) return;
            string clean = ip.Trim();
            _manualBlocklist.TryRemove(clean, out _);
            _tempBans.TryRemove(clean, out _);
        }

        public object GetSnapshot()
        {
            var now = DateTime.UtcNow;
            var cutoff = now.AddMinutes(-1);
            int lastMin = 0;

            foreach (var kv in _generalHits)
            {
                lock (kv.Value)
                {
                    while (kv.Value.Count > 0 && kv.Value.Peek() < cutoff) kv.Value.Dequeue();
                    lastMin += kv.Value.Count;
                }
            }

            return new
            {
                enabled = Enabled,
                maxGeneralPerMinute = MaxGeneralPerMinute,
                maxAuthPerMinute = MaxAuthPerMinute,
                maxUploadPerMinute = MaxUploadPerMinute,
                floodBanThreshold = FloodBanThresholdPerMinute,
                autoBanMinutes = AutoBanMinutes,
                totalRequests = Interlocked.Read(ref _totalRequests),
                blockedRequests = Interlocked.Read(ref _blockedRequests),
                requestsLastMinute = lastMin,
                manualBlockedIps = _manualBlocklist.Select(kv => new { ip = kv.Key, reason = kv.Value }).ToList(),
                tempBannedIps = _tempBans.Where(kv => kv.Value > now).Select(kv => new { ip = kv.Key, until = kv.Value.ToLocalTime() }).ToList(),
                recentEvents = _recentBlocked.Reverse().Take(25).ToList()
            };
        }
    }
}
