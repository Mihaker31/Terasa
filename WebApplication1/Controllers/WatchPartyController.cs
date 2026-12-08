using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text;
using WebApplication1.Data;
using WebApplication1.Services;

namespace WebApplication1.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class WatchPartyController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly WatchPartyStore _store;
        private readonly AccessControlService _access;
        private readonly FeatureFlagService _features;
        private readonly VideoResolverService _resolver;
        private readonly IHttpClientFactory _httpFactory;

        public WatchPartyController(
            AppDbContext context,
            WatchPartyStore store,
            AccessControlService access,
            FeatureFlagService features,
            VideoResolverService resolver,
            IHttpClientFactory httpFactory)
        {
            _context = context;
            _store = store;
            _access = access;
            _features = features;
            _resolver = resolver;
            _httpFactory = httpFactory;
        }

        public class CreateRoomRequest
        {
            public string Name { get; set; } = string.Empty;
            public string Password { get; set; } = string.Empty;
            public bool IsPublic { get; set; } = true;
            public bool AllowEveryoneControl { get; set; } = false;
            public string SourceType { get; set; } = "direct"; // direct | youtube | catalog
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
        public async Task<IActionResult> ResolveVideoUrl([FromBody] ResolveUrlRequest req, CancellationToken ct)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Url))
                return BadRequest(new { message = "Вставте посилання" });

            var result = await _resolver.ResolveAsync(req.Url, req.Title, ct);
            if (!result.Ok)
                return BadRequest(new { message = result.Note, resolved = result });

            return Ok(result);
        }

        [HttpGet("clean-hls")]
        public async Task<IActionResult> GetCleanHlsManifest([FromQuery] string url, CancellationToken ct)
        {
            if (!VideoResolverService.IsSafePublicHttpUri(url, out var manifestUri) || manifestUri == null)
                return BadRequest("Invalid HLS URL");

            try
            {
                var client = _httpFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(10);
                using var req = new HttpRequestMessage(HttpMethod.Get, manifestUri);
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36");
                req.Headers.Referrer = new Uri($"{manifestUri.Scheme}://{manifestUri.Host}/");

                using var resp = await client.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                    return StatusCode((int)resp.StatusCode);

                string rawManifest = await resp.Content.ReadAsStringAsync(ct);
                if (!rawManifest.TrimStart().StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                    return Content(rawManifest, resp.Content.Headers.ContentType?.ToString() ?? "application/vnd.apple.mpegurl", Encoding.UTF8);

                string cleaned = VideoResolverService.CleanM3u8Manifest(rawManifest, manifestUri);
                Response.Headers["Cache-Control"] = "no-store";
                return Content(cleaned, "application/vnd.apple.mpegurl", Encoding.UTF8);
            }
            catch (Exception ex)
            {
                return StatusCode(502, ex.Message);
            }
        }

        [HttpGet("ice-config")]
        public async Task<IActionResult> GetIceConfig()
        {
            var servers = new List<object>
            {
                new { urls = "stun:stun.l.google.com:19302" },
                new { urls = "stun:stun.cloudflare.com:3478" }
            };

            var map = await _context.AppSettings.AsNoTracking()
                .Where(s => s.Key == "TurnServerUrl" || s.Key == "TurnUsername" || s.Key == "TurnCredential")
                .ToDictionaryAsync(s => s.Key, s => s.Value);

            if (map.TryGetValue("TurnServerUrl", out var turnUrl) && !string.IsNullOrWhiteSpace(turnUrl))
            {
                servers.Add(new
                {
                    urls = turnUrl.Trim(),
                    username = map.TryGetValue("TurnUsername", out var u) ? u : "",
                    credential = map.TryGetValue("TurnCredential", out var c) ? c : ""
                });
            }

            return Ok(new { iceServers = servers });
        }

        [HttpGet("presence")]
        public IActionResult GetPresence() => Ok(_store.GetLivePresence());

        [HttpGet("rooms")]
        public IActionResult ListRooms()
        {
            return Ok(_store.ListPublicRooms());
        }

        [HttpGet("rooms/{code}")]
        public IActionResult GetRoomInfo(string code)
        {
            var room = _store.GetRoom(code);
            if (room == null) return NotFound(new { message = "Кімнату не знайдено" });

            lock (room.SyncLock)
            {
                return Ok(new
                {
                    code = room.Code,
                    name = room.Name,
                    hostName = room.HostName,
                    videoTitle = room.VideoTitle,
                    hasPassword = !string.IsNullOrEmpty(room.Password),
                    participantsCount = room.Participants.Count
                });
            }
        }

        [HttpPost("rooms")]
        public async Task<IActionResult> CreateRoom([FromBody] CreateRoomRequest req)
        {
            var (user, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (user != null && decision != null && decision.IsBanned)
                return StatusCode(403, new { message = "Доступ обмежено адміністратором" });

            bool isAdminCaller = decision?.CanAccessAdmin == true;
            if (!isAdminCaller && !await _features.IsEnabledAsync(_context, "WatchTogether"))
                return StatusCode(403, new { message = "Кімнати Watch Together тимчасово вимкнено адміністратором." });

            if (req == null) return BadRequest(new { message = "Некоректні дані" });

            string sourceType = req.SourceType;
            string videoTitle = req.VideoTitle;
            string videoUrl = req.VideoUrl;
            int? mediaId = req.MediaItemId;

            if (mediaId.HasValue && mediaId.Value > 0)
            {
                var media = await _context.MediaItems.AsNoTracking()
                    .Include(m => m.AudioTracks)
                    .FirstOrDefaultAsync(m => m.Id == mediaId.Value);

                if (media != null)
                {
                    sourceType = "catalog";
                    videoTitle = media.Title;
                    var defTrack = media.AudioTracks.FirstOrDefault(a => a.TrackKind == "VideoDub" && a.IsDefault)
                                   ?? media.AudioTracks.FirstOrDefault(a => a.TrackKind == "VideoDub");
                    videoUrl = defTrack?.StreamUrl ?? media.StreamUrl;
                }
            }
            else if (!string.IsNullOrWhiteSpace(videoUrl))
            {
                var resolved = await _resolver.ResolveAsync(videoUrl, videoTitle);
                if (!resolved.Ok)
                    return BadRequest(new { message = resolved.Note });
                sourceType = resolved.SourceType;
                videoUrl = resolved.ResolvedUrl;
                if (string.IsNullOrWhiteSpace(videoTitle))
                    videoTitle = resolved.Title;
            }

            int hostId = user?.Id ?? (req.GuestUserId < 0 ? req.GuestUserId : -Random.Shared.Next(100000, 999999));
            string hostName = user?.Username ?? (string.IsNullOrWhiteSpace(req.GuestName) ? $"Гість #{Math.Abs(hostId % 1000)}" : req.GuestName.Trim());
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
    }
}
