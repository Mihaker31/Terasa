using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using WebApplication1.Data;
using WebApplication1.Hubs;
using WebApplication1.Services;

namespace WebApplication1.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class WatchPartyController : ControllerBase
    {
        private const int MaxResolveRequestsPerMinutePerIp = 25;
        private const int MaxUrlLength = 2048;

        private static readonly ConcurrentDictionary<string, (long MinuteBucket, int Count)> ResolveRateBuckets = new();

        private readonly AppDbContext _context;
        private readonly WatchPartyStore _store;
        private readonly AccessControlService _access;
        private readonly FeatureFlagService _features;
        private readonly VideoResolverService _resolver;
        private readonly IHubContext<WatchPartyHub> _hub;

        public WatchPartyController(
            AppDbContext context,
            WatchPartyStore store,
            AccessControlService access,
            FeatureFlagService features,
            VideoResolverService resolver,
            IHubContext<WatchPartyHub> hub)
        {
            _context = context;
            _store = store;
            _access = access;
            _features = features;
            _resolver = resolver;
            _hub = hub;
        }

        public class CreateRoomRequest
        {
            public string Name { get; set; } = string.Empty;
            public string Password { get; set; } = string.Empty;
            public bool IsPublic { get; set; } = true;
            public bool AllowEveryoneControl { get; set; } = false;
            public string SourceType { get; set; } = "direct"; // direct | youtube | catalog | embed
            public int? MediaItemId { get; set; }
            public string VideoTitle { get; set; } = string.Empty;
            public string VideoUrl { get; set; } = string.Empty;
            public int GuestUserId { get; set; } = 0;
            public string GuestName { get; set; } = string.Empty;
        }

        public class ResolveUrlRequest
        {
            public string Url { get; set; } = string.Empty;
            public string Title { get; set; } = string.Empty;
        }

        [HttpPost("resolve-url")]
        public async Task<IActionResult> ResolveVideoUrl([FromBody] ResolveUrlRequest? req, CancellationToken ct)
        {
            var (user, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (user != null && decision != null && decision.IsBanned)
                return StatusCode(403, new { message = "Доступ обмежено адміністратором" });

            bool isAdminCaller = decision?.CanAccessAdmin == true;
            if (!isAdminCaller && !await _features.IsEnabledAsync(_context, "WatchTogether"))
                return StatusCode(403, new { message = "Кімнати Watch Together тимчасово вимкнено адміністратором." });

            if (!isAdminCaller && !AllowResolveForIp(GetClientIp()))
                return StatusCode(429, new { message = "Забагато запитів на розбір посилань. Зачекайте хвилину." });

            if (req == null || string.IsNullOrWhiteSpace(req.Url))
                return BadRequest(new { message = "Вставте посилання" });

            string rawUrl = req.Url.Trim();
            if (rawUrl.Length > MaxUrlLength)
                return BadRequest(new { message = "Посилання занадто довге" });

            // Avoid double-wrapping already-proxied clean-hls URLs
            if (TryNormalizeCleanHlsUrl(rawUrl, out var safeProxyUrl))
            {
                string safeTitle = string.IsNullOrWhiteSpace(req.Title) ? "Відеопотік" : req.Title.Trim();
                if (safeTitle.Length > 180) safeTitle = safeTitle[..180];
                return Ok(new ResolvedVideoResult(
                    true, safeProxyUrl, "direct", safeTitle, "", true,
                    "HLS-потік уже підключено через фільтр реклами."));
            }

            var result = await _resolver.ResolveAsync(rawUrl, req.Title, ct);
            if (!result.Ok)
                return BadRequest(new { message = result.Note, resolved = result });

            return Ok(result);
        }

        [HttpGet("clean-hls")]
        public async Task<IActionResult> GetCleanHlsManifest([FromQuery] string? url, CancellationToken ct)
        {
            Response.Headers["Cache-Control"] = "no-store";
            Response.Headers["X-Content-Type-Options"] = "nosniff";

            if (string.IsNullOrWhiteSpace(url))
                return BadRequest("Invalid HLS URL");

            var cleaned = await _resolver.FetchAndCleanHlsManifestAsync(url, ct);
            if (!cleaned.Ok)
                return StatusCode(cleaned.StatusCode, cleaned.Error ?? "Failed to fetch HLS manifest");

            return Content(cleaned.Content, cleaned.ContentType, Encoding.UTF8);
        }

        [HttpGet("ice-config")]
        public async Task<IActionResult> GetIceConfig(CancellationToken ct)
        {
            Response.Headers["Cache-Control"] = "no-store";

            var (user, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (user != null && decision != null && decision.IsBanned)
                return StatusCode(403, new { message = "Доступ обмежено адміністратором" });

            var servers = new List<object>
            {
                new { urls = "stun:stun.l.google.com:19302" },
                new { urls = "stun:stun.cloudflare.com:3478" }
            };

            bool isAdminCaller = decision?.CanAccessAdmin == true;
            bool allowTurn = isAdminCaller ||
                (await _features.IsEnabledAsync(_context, "WatchTogether") &&
                 await _features.IsEnabledAsync(_context, "VoiceChat"));

            if (allowTurn)
            {
                var map = await _context.AppSettings.AsNoTracking()
                    .Where(s => s.Key == "TurnServerUrl" || s.Key == "TurnUsername" || s.Key == "TurnCredential")
                    .ToDictionaryAsync(s => s.Key, s => s.Value, ct);

                if (map.TryGetValue("TurnServerUrl", out var turnUrl) && !string.IsNullOrWhiteSpace(turnUrl))
                {
                    string cleanTurnUrl = turnUrl.Trim();
                    if (cleanTurnUrl.StartsWith("turn:", StringComparison.OrdinalIgnoreCase) ||
                        cleanTurnUrl.StartsWith("turns:", StringComparison.OrdinalIgnoreCase) ||
                        cleanTurnUrl.StartsWith("stun:", StringComparison.OrdinalIgnoreCase) ||
                        cleanTurnUrl.StartsWith("stuns:", StringComparison.OrdinalIgnoreCase))
                    {
                        string u = map.TryGetValue("TurnUsername", out var uv) ? (uv ?? string.Empty).Trim() : string.Empty;
                        string c = map.TryGetValue("TurnCredential", out var cv) ? (cv ?? string.Empty).Trim() : string.Empty;

                        if (string.IsNullOrEmpty(u) && string.IsNullOrEmpty(c))
                            servers.Add(new { urls = cleanTurnUrl });
                        else
                            servers.Add(new { urls = cleanTurnUrl, username = u, credential = c });
                    }
                }
            }

            return Ok(new { iceServers = servers });
        }

        [HttpGet("presence")]
        public IActionResult GetPresence()
        {
            Response.Headers["Cache-Control"] = "no-store";
            return Ok(_store.GetLivePresence());
        }

        [HttpGet("rooms")]
        public IActionResult ListRooms()
        {
            Response.Headers["Cache-Control"] = "no-store";
            return Ok(_store.ListPublicRooms());
        }

        [HttpGet("rooms/{code}")]
        public IActionResult GetRoomInfo(string code)
        {
            Response.Headers["Cache-Control"] = "no-store";

            string cleanCode = (code ?? string.Empty).Trim();
            if (cleanCode.Length < 4 || cleanCode.Length > 12 || !cleanCode.All(char.IsLetterOrDigit))
                return NotFound(new { message = "Кімнату не знайдено" });

            var room = _store.GetRoom(cleanCode);
            if (room == null)
                return NotFound(new { message = "Кімнату не знайдено" });

            lock (room.SyncLock)
            {
                bool hasPassword = !string.IsNullOrEmpty(room.Password);
                bool maskTitle = hasPassword && !room.IsPublic;

                return Ok(new
                {
                    code = room.Code,
                    name = room.Name,
                    hostName = room.HostName,
                    videoTitle = maskTitle ? "Приватна кімната (потрібен пароль)" : room.VideoTitle,
                    hasPassword,
                    isPublic = room.IsPublic,
                    isPlaying = room.IsPlaying,
                    participantsCount = room.Participants.Count,
                    voiceCount = room.Participants.Count(p => p.InVoice)
                });
            }
        }

        [HttpPost("rooms")]
        public async Task<IActionResult> CreateRoom([FromBody] CreateRoomRequest? req, CancellationToken ct)
        {
            var (user, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (user != null && decision != null && decision.IsBanned)
                return StatusCode(403, new { message = "Доступ обмежено адміністратором" });

            bool isAdminCaller = decision?.CanAccessAdmin == true;
            if (!isAdminCaller && !await _features.IsEnabledAsync(_context, "WatchTogether"))
                return StatusCode(403, new { message = "Кімнати Watch Together тимчасово вимкнено адміністратором." });

            if (req == null)
                return BadRequest(new { message = "Некоректні дані" });

            string sourceType = (req.SourceType ?? "direct").Trim().ToLowerInvariant();
            string videoTitle = (req.VideoTitle ?? string.Empty).Trim();
            string videoUrl = (req.VideoUrl ?? string.Empty).Trim();
            int? mediaId = req.MediaItemId;

            if (videoUrl.Length > MaxUrlLength)
                return BadRequest(new { message = "Посилання на відео занадто довге" });

            if (mediaId.HasValue && mediaId.Value > 0)
            {
                var media = await _context.MediaItems.AsNoTracking()
                    .Include(m => m.AudioTracks)
                    .FirstOrDefaultAsync(m => m.Id == mediaId.Value, ct);

                if (media == null)
                    return NotFound(new { message = "Обраний фільм не знайдено в каталозі" });

                sourceType = "catalog";
                videoTitle = media.Title;
                var defTrack = media.AudioTracks.FirstOrDefault(a => a.TrackKind == "VideoDub" && a.IsDefault)
                               ?? media.AudioTracks.FirstOrDefault(a => a.TrackKind == "VideoDub");
                videoUrl = (defTrack?.StreamUrl ?? media.StreamUrl ?? string.Empty).Trim();

                if (string.IsNullOrWhiteSpace(videoUrl))
                    return BadRequest(new { message = "У цього фільму ще немає відеопотоку" });
            }
            else if (!string.IsNullOrWhiteSpace(videoUrl))
            {
                if (TryNormalizeCleanHlsUrl(videoUrl, out var safeProxyUrl))
                {
                    // Already resolved & validated by /resolve-url — do not fail or double-wrap
                    sourceType = "direct";
                    videoUrl = safeProxyUrl;
                }
                else if (videoUrl.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase) && !videoUrl.Contains(".."))
                {
                    sourceType = "direct";
                }
                else if (sourceType == "embed" && VideoResolverService.IsSafePublicHttpUri(videoUrl, out _))
                {
                    // Embed player already extracted by /resolve-url — skip redundant second scrape
                    sourceType = "embed";
                }
                else
                {
                    if (!isAdminCaller && !AllowResolveForIp(GetClientIp()))
                        return StatusCode(429, new { message = "Забагато запитів. Зачекайте хвилину та спробуйте знову." });

                    var resolved = await _resolver.ResolveAsync(videoUrl, videoTitle, ct);
                    if (!resolved.Ok)
                        return BadRequest(new { message = resolved.Note });

                    sourceType = resolved.SourceType;
                    videoUrl = resolved.ResolvedUrl;
                    if (string.IsNullOrWhiteSpace(videoTitle))
                        videoTitle = resolved.Title;
                }
            }
            else if (sourceType == "screen")
            {
                videoUrl = string.Empty;
                if (string.IsNullOrWhiteSpace(videoTitle))
                    videoTitle = "Трансляція вкладки";
            }
            else
            {
                return BadRequest(new { message = "Оберіть фільм із каталогу, вставте посилання на відео або оберіть «Стрім вкладки»" });
            }

            int hostId = user?.Id
                ?? (req.GuestUserId <= -100000 && req.GuestUserId >= -9999999
                    ? req.GuestUserId
                    : -RandomNumberGenerator.GetInt32(100000, 999999));

            string hostName = user?.Username
                ?? (string.IsNullOrWhiteSpace(req.GuestName)
                    ? $"Гість #{Math.Abs(hostId % 1000)}"
                    : req.GuestName.Trim());

            if (hostName.Length > 28) hostName = hostName[..28];

            var room = _store.CreateRoom(
                hostId,
                hostName,
                req.Name,
                req.Password,
                req.IsPublic,
                req.AllowEveryoneControl,
                sourceType,
                mediaId,
                videoTitle,
                videoUrl);

            return Ok(new
            {
                code = room.Code,
                name = room.Name,
                message = $"Кімнату «{room.Name}» створено!"
            });
        }


        public class StartBingoRequest
        {
            public string Theme { get; set; } = "Жахи";
            public List<string>? Cells { get; set; }
            public string ActorName { get; set; } = string.Empty;
        }

        public class ToggleBingoRequest
        {
            public int Index { get; set; }
            public string ActorName { get; set; } = string.Empty;
        }

        public class HeatEventRequest
        {
            public double TimeSeconds { get; set; }
            public string Emoji { get; set; } = "🔥";
        }

        private static readonly Dictionary<string, string[]> BingoPresets = new(StringComparer.OrdinalIgnoreCase)
        {
            ["horror"] = new[]
            {
                "Хтось пішов у темряву сам", "Машина не заводиться", "Телефон без зв’язку",
                "Скример на коті / другові", "«Тут хтось є?»", "Двері самі зачинилися",
                "Впав на рівному місці", "Страшне дзеркало у ванній", "Розділились замість бути разом"
            },
            ["action"] = new[]
            {
                "Вибух за спиною без оглядки", "Нескінченні набої в обоймі", "Погоня на авто з перевертанням",
                "Знешкодили бомбу на 00:01", "Головний герой вижив після падіння", "Лиходій пояснює свій план",
                "Удар у слоу-мо", "Стрибок крізь скло", "Пафосна фінальна фраза"
            },
            ["romcom"] = new[]
            {
                "Незручна перша зустріч", "Біг в аеропорт в останню мить", "Поцілунок під дощем",
                "Сварка через непорозуміння", "Мудрий найкращий друг", "Монтаж примірки одягу",
                "Фальшиві стосунки стали справжніми", "Романтична вечеря зі свічками", "Гепі-енд на фінальних титрах"
            },
            ["anime"] = new[]
            {
                "Сила дружби рятує ситуацію", "Флешбек посеред битви", "Окуляри блиснули білим",
                "Назва атаки на весь екран", "«Це ще не моя фінальна форма!»", "Їжа виглядає нереально смачно",
                "Епічний опенінг грає в бою", "Головний герой кричить 10 секунд", "Таємничий наставник усміхається"
            },
            ["scifi"] = new[]
            {
                "Голограма мерехтить", "«Квантова» або «нейронна» згадка", "ШІ виходить з-під контролю",
                "Червона тривога на кораблі", "Гіперстрибок у космосі", "Загадковий інопланетний сигнал",
                "Вчений ігнорує попередження", "Зворотний відлік до запуску", "Несподіваний поворот у фіналі"
            }
        };

        [HttpPost("rooms/{code}/bingo/start")]
        public async Task<IActionResult> StartRoomBingo(string code, [FromBody] StartBingoRequest? req, CancellationToken ct)
        {
            var room = _store.GetRoom(code);
            if (room == null) return NotFound(new { message = "Кімнату не знайдено" });

            var (user, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (user != null && decision != null && decision.IsBanned) return StatusCode(403);

            string rawTheme = (req?.Theme ?? "horror").Trim();
            List<string> cells;
            string themeLabel;

            if (req?.Cells != null && req.Cells.Count(c => !string.IsNullOrWhiteSpace(c)) >= 9)
            {
                cells = req.Cells.Where(c => !string.IsNullOrWhiteSpace(c))
                    .Take(9)
                    .Select(c => { var s = c.Trim(); return s.Length > 70 ? s[..70] : s; })
                    .ToList();
                themeLabel = string.IsNullOrWhiteSpace(rawTheme) ? "Своє Кіно-бінго" : (rawTheme.Length > 40 ? rawTheme[..40] : rawTheme);
            }
            else
            {
                string key = BingoPresets.ContainsKey(rawTheme) ? rawTheme : "horror";
                cells = BingoPresets[key].ToList();
                themeLabel = key switch
                {
                    "action" => "💥 Бойовик",
                    "romcom" => "💘 Ромком",
                    "anime" => "🌸 Аніме",
                    "scifi" => "🚀 Фантастика",
                    _ => "👻 Жахи"
                };
            }

            object dto;
            string actor = user?.Username ?? (string.IsNullOrWhiteSpace(req?.ActorName) ? "Глядач" : req!.ActorName.Trim());
            if (actor.Length > 28) actor = actor[..28];

            lock (room.SyncLock)
            {
                room.Bingo.Active = true;
                room.Bingo.Theme = themeLabel;
                room.Bingo.WinnerName = string.Empty;
                room.Bingo.WinningLine = null;
                room.Bingo.Cells.Clear();
                foreach (var txt in cells)
                    room.Bingo.Cells.Add(new WatchBingoCell { Text = txt });
                room.Bingo.UpdatedAtUtc = DateTime.UtcNow;
                room.LastActivityUtc = DateTime.UtcNow;
                dto = room.BingoDto();
            }

            await _hub.Clients.Group(room.Code).SendAsync("BingoUpdated", dto, ct);
            return Ok(dto);
        }

        [HttpPost("rooms/{code}/bingo/toggle")]
        public async Task<IActionResult> ToggleRoomBingoCell(string code, [FromBody] ToggleBingoRequest? req, CancellationToken ct)
        {
            var room = _store.GetRoom(code);
            if (room == null) return NotFound(new { message = "Кімнату не знайдено" });

            var (user, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (user != null && decision != null && decision.IsBanned) return StatusCode(403);

            int idx = req?.Index ?? -1;
            string actor = user?.Username ?? (string.IsNullOrWhiteSpace(req?.ActorName) ? "Глядач" : req!.ActorName.Trim());
            if (actor.Length > 28) actor = actor[..28];

            object dto;
            lock (room.SyncLock)
            {
                if (!room.Bingo.Active || idx < 0 || idx >= room.Bingo.Cells.Count)
                    return BadRequest(new { message = "Кіно-бінго не активне" });

                var cell = room.Bingo.Cells[idx];
                if (cell.MarkedBy.Count > 0)
                    cell.MarkedBy.Clear();
                else
                    cell.MarkedBy.Add(actor);

                var completed = room.Bingo.FindCompletedLine();
                if (completed != null)
                {
                    if (string.IsNullOrEmpty(room.Bingo.WinnerName))
                        room.Bingo.WinnerName = actor;
                    room.Bingo.WinningLine = completed;
                }
                else
                {
                    room.Bingo.WinnerName = string.Empty;
                    room.Bingo.WinningLine = null;
                }

                room.Bingo.UpdatedAtUtc = DateTime.UtcNow;
                room.LastActivityUtc = DateTime.UtcNow;
                dto = room.BingoDto();
            }

            await _hub.Clients.Group(room.Code).SendAsync("BingoUpdated", dto, ct);
            return Ok(dto);
        }

        [HttpPost("rooms/{code}/bingo/close")]
        public async Task<IActionResult> CloseRoomBingo(string code, CancellationToken ct)
        {
            var room = _store.GetRoom(code);
            if (room == null) return NotFound();

            object dto;
            lock (room.SyncLock)
            {
                room.Bingo.Active = false;
                room.Bingo.Cells.Clear();
                room.Bingo.WinnerName = string.Empty;
                room.Bingo.WinningLine = null;
                room.LastActivityUtc = DateTime.UtcNow;
                dto = room.BingoDto();
            }

            await _hub.Clients.Group(room.Code).SendAsync("BingoUpdated", dto, ct);
            return Ok(dto);
        }

        [HttpPost("rooms/{code}/heat")]
        public async Task<IActionResult> RecordHeatEvent(string code, [FromBody] HeatEventRequest? req, CancellationToken ct)
        {
            var room = _store.GetRoom(code);
            if (room == null) return NotFound();

            double sec = req != null && double.IsFinite(req.TimeSeconds) ? Math.Max(0, req.TimeSeconds) : 0;
            string emoji = string.IsNullOrWhiteSpace(req?.Emoji) ? "🔥" : req!.Emoji.Trim();
            if (emoji.Length > 8) emoji = emoji[..8];

            object dto;
            lock (room.SyncLock)
            {
                room.HeatPoints.Add(new WatchHeatPoint
                {
                    TimeSeconds = sec,
                    Emoji = emoji,
                    CreatedAtUtc = DateTime.UtcNow
                });
                if (room.HeatPoints.Count > 400)
                    room.HeatPoints.RemoveRange(0, room.HeatPoints.Count - 400);
                room.LastActivityUtc = DateTime.UtcNow;
                dto = room.HeatDto();
            }

            await _hub.Clients.Group(room.Code).SendAsync("HeatUpdated", dto, ct);
            return Ok(dto);
        }

        private static bool TryNormalizeCleanHlsUrl(string rawUrl, out string normalizedProxyUrl)
        {
            normalizedProxyUrl = string.Empty;
            const string prefix = "/api/watchparty/clean-hls?";
            if (!rawUrl.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;

            string queryPart = rawUrl[(prefix.Length - 1)..];
            var parsed = QueryHelpers.ParseQuery(queryPart);
            if (!parsed.TryGetValue("url", out var innerVals))
                return false;

            string inner = innerVals.FirstOrDefault()?.Trim() ?? string.Empty;
            if (!VideoResolverService.IsSafePublicHttpUri(inner, out _))
                return false;

            normalizedProxyUrl = $"/api/watchparty/clean-hls?url={Uri.EscapeDataString(inner)}";
            return true;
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

        private static bool AllowResolveForIp(string ip)
        {
            long bucket = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;

            if (ResolveRateBuckets.Count > 2000)
            {
                foreach (var kv in ResolveRateBuckets)
                {
                    if (kv.Value.MinuteBucket < bucket)
                        ResolveRateBuckets.TryRemove(kv.Key, out _);
                }
            }

            var updated = ResolveRateBuckets.AddOrUpdate(
                ip,
                _ => (bucket, 1),
                (_, prev) => prev.MinuteBucket == bucket ? (bucket, prev.Count + 1) : (bucket, 1));

            return updated.Count <= MaxResolveRequestsPerMinutePerIp;
        }
    }
}
