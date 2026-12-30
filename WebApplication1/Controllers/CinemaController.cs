using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WebApplication1.Data;
using WebApplication1.Models.Cinema;
using WebApplication1.Services;

namespace WebApplication1.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class CinemaController : ControllerBase
    {
        private const int MaxSubtitleBytes = 5 * 1024 * 1024;
        private const int MaxUrlChars = 2048;
        private const int MaxBulkImportItems = 500;

        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(400);
        private static readonly Regex SrtTimestampRegex =
            new(@"(\d{2}:\d{2}:\d{2}),(\d{3})", RegexOptions.Compiled, RegexTimeout);
        private static readonly Regex UnsafeSubtitleTagRegex =
            new(@"<\s*/?\s*(?:script|iframe|object|embed|style|link)[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

        private const long MaxR2UploadBytes = 10L * 1024 * 1024 * 1024; // 10 GB direct to Cloudflare R2

        private readonly AppDbContext _context;
        private readonly AccessControlService _access;
        private readonly StoragePathsService _storage;
        private readonly IHttpClientFactory _httpFactory;
        private readonly R2StorageService _r2;
        private readonly AuditLogService _audit;
        private readonly IConfiguration _config;

        public CinemaController(
            AppDbContext context,
            AccessControlService access,
            StoragePathsService storage,
            IHttpClientFactory httpFactory,
            R2StorageService r2,
            AuditLogService audit,
            IConfiguration config)
        {
            _context = context;
            _access = access;
            _storage = storage;
            _httpFactory = httpFactory;
            _r2 = r2;
            _audit = audit;
            _config = config;
        }

        public class SaveProgressRequest
        {
            public int UserId { get; set; }
            public int MediaItemId { get; set; }
            public int EpisodeNumber { get; set; } = 1;
            public double PositionSeconds { get; set; }
            public double DurationSeconds { get; set; }
        }

        public class AddAudioTrackRequest
        {
            public string LanguageCode { get; set; } = "uk";
            public string Label { get; set; } = "Українська";
            public string TrackKind { get; set; } = "VideoDub"; // VideoDub | ExternalAudio
            public string StreamUrl { get; set; } = string.Empty;
            public bool IsDefault { get; set; } = false;
        }

        [HttpGet("items")]
        public async Task<IActionResult> GetItems(
            [FromQuery] int userId = 0,
            [FromQuery] int? page = null,
            [FromQuery] int? pageSize = null,
            CancellationToken ct = default)
        {
            // Never trust query-string userId (prevents IDOR spying on another user's watchlist & progress)
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            int authenticatedUid = (caller != null && decision != null && !decision.IsBanned) ? caller.Id : 0;

            var baseQuery = _context.MediaItems.AsNoTracking()
                .OrderByDescending(m => m.IsFeatured)
                .ThenByDescending(m => m.Id);

            int totalCount = await baseQuery.CountAsync(ct);
            Response.Headers["X-Total-Count"] = totalCount.ToString();

            IQueryable<MediaItem> pageQuery = baseQuery;
            if (page.HasValue && pageSize.HasValue && page.Value > 0 && pageSize.Value > 0)
            {
                int size = Math.Clamp(pageSize.Value, 1, 100);
                pageQuery = pageQuery.Skip((page.Value - 1) * size).Take(size);
            }

            // Project directly without loading MediaSubtitles.VttContent blobs into RAM
            var items = await pageQuery
                .Select(m => new
                {
                    m.Id,
                    m.Title,
                    m.OriginalTitle,
                    m.MediaType,
                    m.Genre,
                    m.ReleaseYear,
                    m.Rating,
                    m.Duration,
                    m.Description,
                    m.PosterUrl,
                    m.StreamUrl,
                    m.EpisodesCount,
                    m.IsFeatured,
                    m.SourceLicense,
                    AudioTracks = m.AudioTracks
                        .OrderByDescending(a => a.IsDefault)
                        .ThenBy(a => a.Id)
                        .Select(a => new
                        {
                            a.Id,
                            a.LanguageCode,
                            a.Label,
                            a.TrackKind,
                            a.StreamUrl,
                            a.IsDefault
                        }).ToList(),
                    Subtitles = m.Subtitles
                        .OrderByDescending(s => s.IsDefault)
                        .ThenBy(s => s.Id)
                        .Select(s => new
                        {
                            s.Id,
                            s.LanguageCode,
                            s.Label,
                            s.IsDefault
                        }).ToList()
                })
                .ToListAsync(ct);

            var mediaIds = items.Select(m => m.Id).ToList();

            var roomRatingsMap = mediaIds.Count > 0
                ? (await _context.MediaRoomRatings.AsNoTracking()
                    .Where(r => mediaIds.Contains(r.MediaItemId))
                    .GroupBy(r => r.MediaItemId)
                    .Select(g => new { MediaItemId = g.Key, Avg = g.Average(x => (double)x.Score), Count = g.Count() })
                    .ToListAsync(ct))
                    .ToDictionary(x => x.MediaItemId, x => new { Avg = Math.Round(x.Avg, 1), x.Count })
                : new Dictionary<int, dynamic>().ToDictionary(k => k.Key, v => new { Avg = 0.0, Count = 0 });

            var watchlistIds = authenticatedUid > 0 && mediaIds.Count > 0
                ? (await _context.UserWatchlists.AsNoTracking()
                    .Where(w => w.UserId == authenticatedUid && mediaIds.Contains(w.MediaItemId))
                    .Select(w => w.MediaItemId)
                    .ToListAsync(ct))
                    .ToHashSet()
                : new HashSet<int>();

            var progressMap = authenticatedUid > 0 && mediaIds.Count > 0
                ? (await _context.WatchProgresses.AsNoTracking()
                    .Where(p => p.UserId == authenticatedUid && mediaIds.Contains(p.MediaItemId))
                    .ToListAsync(ct))
                    .GroupBy(p => p.MediaItemId)
                    .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.UpdatedAt).First())
                : new Dictionary<int, WatchProgress>();

            return Ok(items.Select(m =>
            {
                progressMap.TryGetValue(m.Id, out var prog);
                roomRatingsMap.TryGetValue(m.Id, out var rRate);
                return new
                {
                    m.Id,
                    m.Title,
                    m.OriginalTitle,
                    m.MediaType,
                    m.Genre,
                    roomRatingAvg = rRate?.Avg ?? 0.0,
                    roomRatingCount = rRate?.Count ?? 0,
                    m.ReleaseYear,
                    m.Rating,
                    m.Duration,
                    m.Description,
                    m.PosterUrl,
                    m.StreamUrl,
                    m.EpisodesCount,
                    m.IsFeatured,
                    m.SourceLicense,
                    inWatchlist = watchlistIds.Contains(m.Id),
                    progress = prog == null ? null : new
                    {
                        prog.EpisodeNumber,
                        prog.PositionSeconds,
                        prog.DurationSeconds,
                        prog.UpdatedAt
                    },
                    audioTracks = m.AudioTracks,
                    subtitles = m.Subtitles.Select(s => new
                    {
                        s.Id,
                        s.LanguageCode,
                        s.Label,
                        s.IsDefault,
                        url = $"/api/cinema/subtitles/{s.Id}.vtt"
                    })
                };
            }));
        }

        // Serves WebVTT subtitle tracks with proper MIME type (same-origin, zero CORS issues)
        [HttpGet("subtitles/{id}.vtt")]
        public async Task<IActionResult> GetSubtitleVtt(int id, CancellationToken ct)
        {
            if (id <= 0) return NotFound();
            var vtt = await _context.MediaSubtitles.AsNoTracking()
                .Where(s => s.Id == id)
                .Select(s => s.VttContent)
                .FirstOrDefaultAsync(ct);

            if (vtt == null) return NotFound();

            Response.Headers["X-Content-Type-Options"] = "nosniff";
            Response.Headers["Cache-Control"] = "public, max-age=3600";
            return Content(vtt, "text/vtt; charset=utf-8", Encoding.UTF8);
        }

        [HttpPost("items")]
        public async Task<IActionResult> AddItem([FromBody] MediaItem? item, CancellationToken ct)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request))
                return StatusCode(403, new { message = "Доступ лише для адміністраторів" });
            if (item == null || string.IsNullOrWhiteSpace(item.Title))
                return BadRequest(new { message = "Вкажіть назву" });

            string posterUrl = (item.PosterUrl ?? string.Empty).Trim();
            string streamUrl = (item.StreamUrl ?? string.Empty).Trim();

            if (!IsSafeMediaOrPosterUrl(posterUrl, allowCleanHls: false))
                return BadRequest(new { message = "Некоректний URL постера (дозволено http/https або /uploads/...)" });
            if (!IsSafeMediaOrPosterUrl(streamUrl, allowCleanHls: true))
                return BadRequest(new { message = "Некоректний URL відеопотоку (дозволено http/https або /uploads/...)" });

            var entity = new MediaItem
            {
                Title = ClampText(item.Title, 180),
                OriginalTitle = ClampText(item.OriginalTitle, 180),
                SourceLicense = ClampText(item.SourceLicense, 140),
                MediaType = ClampText(item.MediaType, 40, "Фільм"),
                Genre = ClampText(item.Genre, 120, "Драма"),
                ReleaseYear = item.ReleaseYear is >= 1900 and <= 2100 ? item.ReleaseYear : DateTime.UtcNow.Year,
                Rating = double.IsFinite(item.Rating) ? Math.Round(Math.Clamp(item.Rating, 0, 10), 1) : 7.5,
                Duration = ClampText(item.Duration, 60, "1 год 45 хв"),
                Description = ClampText(item.Description, 2000),
                PosterUrl = posterUrl,
                StreamUrl = streamUrl,
                EpisodesCount = Math.Clamp(item.EpisodesCount, 1, 5000),
                IsFeatured = item.IsFeatured,
                CreatedAt = DateTime.UtcNow
            };

            if (!string.IsNullOrWhiteSpace(entity.StreamUrl))
            {
                entity.AudioTracks.Add(new MediaAudioTrack
                {
                    LanguageCode = "uk",
                    Label = "Основна доріжка",
                    TrackKind = "VideoDub",
                    StreamUrl = entity.StreamUrl,
                    IsDefault = true
                });
            }

            _context.MediaItems.Add(entity);
            await _context.SaveChangesAsync(ct);

            return Ok(new { message = $"«{entity.Title}» додано до Кінозалу", itemId = entity.Id });
        }

        // Upload local MP4/WebM video or MP3/M4A/OGG external audio dub
        [HttpPost("upload-media")]
        [RequestSizeLimit(520L * 1024 * 1024)]
        public async Task<IActionResult> UploadMediaFile(IFormFile? file, [FromForm] string kind = "video", CancellationToken ct = default)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request))
                return StatusCode(403, new { message = "Доступ лише для адміністраторів" });

            if (file == null || file.Length == 0)
                return BadRequest(new { message = "Файл не обрано" });

            string ext = Path.GetExtension(file.FileName ?? string.Empty).ToLowerInvariant();
            bool isAudio = string.Equals(kind, "audio", StringComparison.OrdinalIgnoreCase);
            string[] allowed = isAudio
                ? new[] { ".mp3", ".m4a", ".ogg", ".wav", ".aac" }
                : new[] { ".mp4", ".webm", ".m4v", ".mkv" };

            if (!allowed.Contains(ext))
                return BadRequest(new { message = $"Недопустимий формат ({ext}). Дозволено: {string.Join(", ", allowed)}" });

            // Verify container magic bytes before writing to disk
            byte[] header = new byte[16];
            int headerRead;
            await using (var probeStream = file.OpenReadStream())
            {
                headerRead = await probeStream.ReadAsync(header.AsMemory(0, header.Length), ct);
            }
            if (!MatchesMediaMagicBytes(ext, header, headerRead))
                return BadRequest(new { message = $"Вміст файлу не відповідає формату {ext} (перевірка сигнатури не пройдена)." });

            string subDir = isAudio ? "audio" : "videos";
            string targetDir = _storage.GetUploadsSubDir(subDir);

            string safeName = $"{subDir}_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..8]}{ext}";
            string fullPath = Path.Combine(targetDir, safeName);

            await using (var fs = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await file.CopyToAsync(fs, ct);
            }

            return Ok(new { url = $"/uploads/{subDir}/{safeName}", fileName = Path.GetFileName(file.FileName) });
        }

        [HttpPost("items/{mediaId}/audio")]
        public async Task<IActionResult> AddAudioTrack(int mediaId, [FromBody] AddAudioTrackRequest? req, CancellationToken ct)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request))
                return StatusCode(403, new { message = "Доступ лише для адміністраторів" });
            if (!await _context.MediaItems.AnyAsync(m => m.Id == mediaId, ct))
                return NotFound(new { message = "Фільм не знайдено" });
            if (req == null || string.IsNullOrWhiteSpace(req.Label) || string.IsNullOrWhiteSpace(req.StreamUrl))
                return BadRequest(new { message = "Вкажіть назву озвучки та посилання на потік/аудіо" });

            string streamUrl = req.StreamUrl.Trim();
            if (!IsSafeMediaOrPosterUrl(streamUrl, allowCleanHls: true))
                return BadRequest(new { message = "Некоректне посилання на аудіо/відео потік" });

            if (req.IsDefault)
            {
                var prevDefaults = await _context.MediaAudioTracks
                    .Where(a => a.MediaItemId == mediaId && a.IsDefault)
                    .ToListAsync(ct);
                foreach (var d in prevDefaults) d.IsDefault = false;
            }

            var track = new MediaAudioTrack
            {
                MediaItemId = mediaId,
                LanguageCode = ClampText(req.LanguageCode, 12, "uk").ToLowerInvariant(),
                Label = ClampText(req.Label, 80, "Українська"),
                TrackKind = req.TrackKind == "ExternalAudio" ? "ExternalAudio" : "VideoDub",
                StreamUrl = streamUrl,
                IsDefault = req.IsDefault
            };

            _context.MediaAudioTracks.Add(track);
            await _context.SaveChangesAsync(ct);

            return Ok(new
            {
                message = $"Звукову доріжку «{track.Label}» додано",
                track = new { track.Id, track.MediaItemId, track.LanguageCode, track.Label, track.TrackKind, track.StreamUrl, track.IsDefault }
            });
        }

        [HttpDelete("audio/{id}")]
        public async Task<IActionResult> DeleteAudioTrack(int id, CancellationToken ct)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var t = await _context.MediaAudioTracks.FindAsync(new object[] { id }, ct);
            if (t == null) return NotFound();

            string? uploadedUrl = t.StreamUrl;
            _context.MediaAudioTracks.Remove(t);
            await _context.SaveChangesAsync(ct);

            await TryDeleteUnusedUploadedFileAsync(uploadedUrl, ct);
            return Ok(new { message = "Доріжку видалено" });
        }

        // Upload .VTT or .SRT subtitle (automatically converts SRT -> WebVTT)
        [HttpPost("items/{mediaId}/subtitles")]
        public async Task<IActionResult> UploadSubtitle(
            int mediaId,
            [FromForm] string? languageCode,
            [FromForm] string? label,
            [FromForm] bool isDefault,
            IFormFile? subtitleFile,
            [FromForm] string? rawText,
            CancellationToken ct = default)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request))
                return StatusCode(403, new { message = "Доступ лише для адміністраторів" });
            if (!await _context.MediaItems.AnyAsync(m => m.Id == mediaId, ct))
                return NotFound(new { message = "Фільм не знайдено" });

            string content;
            if (subtitleFile != null && subtitleFile.Length > 0)
            {
                if (subtitleFile.Length > MaxSubtitleBytes)
                    return BadRequest(new { message = "Файл субтитрів завеликий (макс. 5 МБ)" });

                string ext = Path.GetExtension(subtitleFile.FileName ?? string.Empty).ToLowerInvariant();
                if (ext != ".vtt" && ext != ".srt" && ext != ".txt")
                    return BadRequest(new { message = "Підтримуються лише .vtt або .srt субтитри" });

                using var reader = new StreamReader(subtitleFile.OpenReadStream(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                content = await reader.ReadToEndAsync(ct);
            }
            else if (!string.IsNullOrWhiteSpace(rawText))
            {
                if (Encoding.UTF8.GetByteCount(rawText) > MaxSubtitleBytes)
                    return BadRequest(new { message = "Текст субтитрів завеликий (макс. 5 МБ)" });
                content = rawText;
            }
            else
            {
                return BadRequest(new { message = "Прикріпіть файл .srt/.vtt або вставте текст субтитрів" });
            }

            if (string.IsNullOrWhiteSpace(content))
                return BadRequest(new { message = "Файл субтитрів порожній" });

            string vtt = ConvertToWebVtt(content);

            if (isDefault)
            {
                var prevDefaults = await _context.MediaSubtitles
                    .Where(s => s.MediaItemId == mediaId && s.IsDefault)
                    .ToListAsync(ct);
                foreach (var d in prevDefaults) d.IsDefault = false;
            }

            var sub = new MediaSubtitle
            {
                MediaItemId = mediaId,
                LanguageCode = ClampText(languageCode, 12, "uk").ToLowerInvariant(),
                Label = ClampText(label, 80, "Українська"),
                VttContent = vtt,
                IsDefault = isDefault
            };

            _context.MediaSubtitles.Add(sub);
            await _context.SaveChangesAsync(ct);
            return Ok(new { message = $"Субтитри «{sub.Label}» додано", id = sub.Id });
        }

        [HttpDelete("subtitles/{id}")]
        public async Task<IActionResult> DeleteSubtitle(int id, CancellationToken ct)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var s = await _context.MediaSubtitles.FindAsync(new object[] { id }, ct);
            if (s == null) return NotFound();
            _context.MediaSubtitles.Remove(s);
            await _context.SaveChangesAsync(ct);
            return Ok(new { message = "Субтитри видалено" });
        }

        [HttpPost("progress")]
        public async Task<IActionResult> SaveProgress([FromBody] SaveProgressRequest? req, CancellationToken ct)
        {
            if (req == null || req.MediaItemId <= 0) return BadRequest();
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || decision.IsBanned) return StatusCode(403);

            if (!await _context.MediaItems.AnyAsync(m => m.Id == req.MediaItemId, ct))
                return NotFound(new { message = "Фільм не знайдено" });

            double safePos = double.IsFinite(req.PositionSeconds) ? Math.Max(0, req.PositionSeconds) : 0;
            double safeDur = double.IsFinite(req.DurationSeconds) ? Math.Max(0, req.DurationSeconds) : 0;
            int safeEp = Math.Clamp(req.EpisodeNumber, 1, 5000);
            int uid = caller.Id;

            var existing = await _context.WatchProgresses
                .FirstOrDefaultAsync(p => p.UserId == uid && p.MediaItemId == req.MediaItemId, ct);

            if (existing == null)
            {
                _context.WatchProgresses.Add(new WatchProgress
                {
                    UserId = uid,
                    MediaItemId = req.MediaItemId,
                    EpisodeNumber = safeEp,
                    PositionSeconds = safePos,
                    DurationSeconds = safeDur,
                    UpdatedAt = DateTime.UtcNow
                });
            }
            else
            {
                existing.EpisodeNumber = safeEp;
                existing.PositionSeconds = safePos;
                if (safeDur > 0) existing.DurationSeconds = safeDur;
                existing.UpdatedAt = DateTime.UtcNow;
            }

            await _context.SaveChangesAsync(ct);
            return Ok(new { ok = true });
        }

        [HttpDelete("items/{id}")]
        public async Task<IActionResult> DeleteItem(int id, CancellationToken ct)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var item = await _context.MediaItems
                .Include(m => m.AudioTracks)
                .FirstOrDefaultAsync(m => m.Id == id, ct);

            if (item == null) return NotFound();

            var localUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(item.StreamUrl)) localUrls.Add(item.StreamUrl);
            foreach (var tr in item.AudioTracks)
            {
                if (!string.IsNullOrWhiteSpace(tr.StreamUrl)) localUrls.Add(tr.StreamUrl);
            }

            _context.MediaItems.Remove(item);
            await _context.SaveChangesAsync(ct);

            foreach (var url in localUrls)
                await TryDeleteUnusedUploadedFileAsync(url, ct);

            return Ok(new { message = "Видалено" });
        }

        [HttpPost("watchlist/toggle")]
        public async Task<IActionResult> ToggleWatchlist(int userId, int mediaItemId, CancellationToken ct)
        {
            if (mediaItemId <= 0) return BadRequest();
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || decision.IsBanned) return StatusCode(403);

            if (!await _context.MediaItems.AnyAsync(m => m.Id == mediaItemId, ct))
                return NotFound(new { message = "Фільм не знайдено" });

            int uid = caller.Id;
            var existing = await _context.UserWatchlists
                .FirstOrDefaultAsync(w => w.UserId == uid && w.MediaItemId == mediaItemId, ct);

            bool added;
            if (existing != null)
            {
                _context.UserWatchlists.Remove(existing);
                added = false;
            }
            else
            {
                _context.UserWatchlists.Add(new UserWatchlist { UserId = uid, MediaItemId = mediaItemId });
                added = true;
            }

            await _context.SaveChangesAsync(ct);
            return Ok(new { inWatchlist = added, message = added ? "Додано у «Мій список»" : "Прибрано зі списку" });
        }

        public class BulkImportMovieDto
        {
            public string Title { get; set; } = string.Empty;
            public string OriginalTitle { get; set; } = string.Empty;
            public string MediaType { get; set; } = "Фільм";
            public string Genre { get; set; } = "Драма";
            public int ReleaseYear { get; set; } = 2024;
            public double Rating { get; set; } = 7.5;
            public string Duration { get; set; } = "1 год 45 хв";
            public string Description { get; set; } = string.Empty;
            public string PosterUrl { get; set; } = string.Empty;
            public string StreamUrl { get; set; } = string.Empty;
            public string SourceLicense { get; set; } = string.Empty;
            public int EpisodesCount { get; set; } = 1;
        }

        [HttpPost("import")]
        public async Task<IActionResult> BulkImport([FromBody] List<BulkImportMovieDto>? items, CancellationToken ct)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            if (items == null || items.Count == 0)
                return BadRequest(new { message = "Передайте JSON-масив фільмів" });

            int added = 0;
            int skipped = 0;

            foreach (var dto in items.Take(MaxBulkImportItems))
            {
                if (dto == null || string.IsNullOrWhiteSpace(dto.Title))
                {
                    skipped++;
                    continue;
                }

                string posterUrl = (dto.PosterUrl ?? string.Empty).Trim();
                string streamUrl = (dto.StreamUrl ?? string.Empty).Trim();
                if (!IsSafeMediaOrPosterUrl(posterUrl, allowCleanHls: false)) posterUrl = string.Empty;
                if (!IsSafeMediaOrPosterUrl(streamUrl, allowCleanHls: true)) streamUrl = string.Empty;

                var m = new MediaItem
                {
                    Title = ClampText(dto.Title, 180),
                    OriginalTitle = ClampText(dto.OriginalTitle, 180),
                    MediaType = ClampText(dto.MediaType, 40, "Фільм"),
                    Genre = ClampText(dto.Genre, 120, "Драма"),
                    ReleaseYear = dto.ReleaseYear is >= 1900 and <= 2100 ? dto.ReleaseYear : DateTime.UtcNow.Year,
                    Rating = double.IsFinite(dto.Rating) ? Math.Round(Math.Clamp(dto.Rating, 0, 10), 1) : 7.5,
                    Duration = ClampText(dto.Duration, 60, "1 год 45 хв"),
                    Description = ClampText(dto.Description, 2000),
                    PosterUrl = posterUrl,
                    StreamUrl = streamUrl,
                    SourceLicense = ClampText(dto.SourceLicense, 140),
                    EpisodesCount = Math.Clamp(dto.EpisodesCount, 1, 5000),
                    CreatedAt = DateTime.UtcNow
                };

                if (!string.IsNullOrWhiteSpace(m.StreamUrl))
                {
                    m.AudioTracks.Add(new MediaAudioTrack
                    {
                        LanguageCode = "uk",
                        Label = "Основна доріжка",
                        TrackKind = "VideoDub",
                        StreamUrl = m.StreamUrl,
                        IsDefault = true
                    });
                }

                _context.MediaItems.Add(m);
                added++;
            }

            if (added > 0)
                await _context.SaveChangesAsync(ct);

            string msg = skipped > 0
                ? $"Імпортовано {added} записів (пропущено порожніх: {skipped})"
                : $"Імпортовано {added} фільмів/серіалів у базу";
            return Ok(new { message = msg, count = added, skipped });
        }

        public class TmdbKeyDto { public string ApiKey { get; set; } = string.Empty; }

        public class R2ConfigDto
        {
            public string AccountId { get; set; } = string.Empty;
            public string AccessKeyId { get; set; } = string.Empty;
            public string SecretAccessKey { get; set; } = string.Empty;
            public string BucketName { get; set; } = string.Empty;
            public string PublicBaseUrl { get; set; } = string.Empty;
            public bool ClearConfig { get; set; } = false;
        }

        public class R2PresignRequest
        {
            public string FileName { get; set; } = string.Empty;
            public string Kind { get; set; } = "video"; // video | audio
            public long FileSizeBytes { get; set; } = 0;
        }

        // === CLOUDFLARE R2 STORAGE ===

        [HttpGet("r2/status")]
        public async Task<IActionResult> GetR2Status(CancellationToken ct)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var cfg = await _r2.ResolveConfigAsync(_context, ct);
            return Ok(new
            {
                configured = cfg.IsConfigured,
                fromEnvironment = cfg.FromEnvironment,
                accountId = cfg.AccountId,
                bucketName = cfg.BucketName,
                publicBaseUrl = cfg.PublicBaseUrl,
                hasAccessKey = !string.IsNullOrWhiteSpace(cfg.AccessKeyId),
                hasSecretKey = !string.IsNullOrWhiteSpace(cfg.SecretAccessKey)
            });
        }

        [HttpPost("r2/config")]
        public async Task<IActionResult> SaveR2Config([FromBody] R2ConfigDto? dto, CancellationToken ct)
        {
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || !decision.CanAccessAdmin) return StatusCode(403);
            if (dto == null) return BadRequest(new { message = "Некоректні дані конфігурації R2" });

            if (dto.ClearConfig)
            {
                await UpsertSettingAsync(R2StorageService.SettingAccountId, "", ct);
                await UpsertSettingAsync(R2StorageService.SettingAccessKeyId, "", ct);
                await UpsertSettingAsync(R2StorageService.SettingSecretAccessKey, "", ct);
                await UpsertSettingAsync(R2StorageService.SettingBucketName, "", ct);
                await UpsertSettingAsync(R2StorageService.SettingPublicBaseUrl, "", ct);
                await _context.SaveChangesAsync(ct);

                await _audit.RecordAsync(_context, Request, caller, "r2.config.clear", "Cloudflare R2", "Очищено налаштування R2");
                return Ok(new { message = "Налаштування Cloudflare R2 очищено" });
            }

            string accountId = (dto.AccountId ?? string.Empty).Trim();
            string bucketName = (dto.BucketName ?? string.Empty).Trim().ToLowerInvariant();
            string publicBaseUrl = R2StorageService.NormalizePublicBaseUrl(dto.PublicBaseUrl);

            string? validationErr = R2StorageService.ValidateConfigInputs(accountId, bucketName, publicBaseUrl);
            if (validationErr != null)
                return BadRequest(new { message = validationErr });

            var current = await _r2.ResolveConfigAsync(_context, ct);
            string newAccessKey = (dto.AccessKeyId ?? string.Empty).Trim();
            string newSecretKey = (dto.SecretAccessKey ?? string.Empty).Trim();

            if (newAccessKey.Length > 256 || newSecretKey.Length > 256)
                return BadRequest(new { message = "Занадто довгий ключ доступу R2" });

            string effectiveAccessKey = !string.IsNullOrEmpty(newAccessKey) ? newAccessKey : current.AccessKeyId;
            string effectiveSecretKey = !string.IsNullOrEmpty(newSecretKey) ? newSecretKey : current.SecretAccessKey;

            if (string.IsNullOrWhiteSpace(effectiveAccessKey) || string.IsNullOrWhiteSpace(effectiveSecretKey))
                return BadRequest(new { message = "Вкажіть Access Key ID та Secret Access Key для Cloudflare R2" });

            await UpsertSettingAsync(R2StorageService.SettingAccountId, accountId, ct);
            await UpsertSettingAsync(R2StorageService.SettingBucketName, bucketName, ct);
            await UpsertSettingAsync(R2StorageService.SettingPublicBaseUrl, publicBaseUrl, ct);
            if (!string.IsNullOrEmpty(newAccessKey))
                await UpsertSettingAsync(R2StorageService.SettingAccessKeyId, newAccessKey, ct);
            if (!string.IsNullOrEmpty(newSecretKey))
                await UpsertSettingAsync(R2StorageService.SettingSecretAccessKey, newSecretKey, ct);

            await _context.SaveChangesAsync(ct);

            await _audit.RecordAsync(_context, Request, caller, "r2.config.save", $"Bucket: {bucketName}", $"PublicUrl: {publicBaseUrl}");
            return Ok(new { message = $"Налаштування Cloudflare R2 для бакета «{bucketName}» збережено" });
        }

        [HttpPost("r2/test")]
        public async Task<IActionResult> TestR2Connection(CancellationToken ct)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var cfg = await _r2.ResolveConfigAsync(_context, ct);
            var result = await _r2.TestConnectionAsync(cfg, ct);

            if (!result.Ok)
                return BadRequest(new { ok = false, message = result.Message, statusCode = result.StatusCode });

            return Ok(new { ok = true, message = result.Message, statusCode = result.StatusCode });
        }

        [HttpPost("r2/presign-upload")]
        public async Task<IActionResult> CreateR2PresignedUpload([FromBody] R2PresignRequest? req, CancellationToken ct)
        {
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || !decision.CanAccessAdmin)
                return StatusCode(403, new { message = "Доступ лише для адміністраторів" });

            if (req == null || string.IsNullOrWhiteSpace(req.FileName))
                return BadRequest(new { message = "Не вказано назву файлу" });

            if (req.FileSizeBytes > MaxR2UploadBytes)
                return BadRequest(new { message = "Файл перевищує ліміт прямого завантаження (10 ГБ)" });

            var cfg = await _r2.ResolveConfigAsync(_context, ct);
            if (!cfg.IsConfigured)
                return BadRequest(new { message = "Cloudflare R2 не налаштовано. Додайте ключі R2 у налаштуваннях Кінозалу." });

            string ext = Path.GetExtension(req.FileName.Trim()).ToLowerInvariant();
            bool isAudio = string.Equals(req.Kind, "audio", StringComparison.OrdinalIgnoreCase);
            string[] allowed = isAudio
                ? new[] { ".mp3", ".m4a", ".ogg", ".wav", ".aac" }
                : new[] { ".mp4", ".webm", ".m4v", ".mkv" };

            if (!allowed.Contains(ext))
                return BadRequest(new { message = $"Недопустимий формат ({ext}). Дозволено: {string.Join(", ", allowed)}" });

            try
            {
                string subDir = isAudio ? "audio" : "videos";
                var presigned = _r2.CreatePresignedPutUrl(cfg, subDir, ext, expiresSeconds: 3600);
                string contentType = ResolveMediaContentType(ext);

                await _audit.RecordAsync(
                    _context,
                    Request,
                    caller,
                    "r2.presign",
                    presigned.ObjectKey,
                    $"Kind: {subDir}, Size: {req.FileSizeBytes} B");

                return Ok(new
                {
                    uploadUrl = presigned.UploadUrl,
                    publicUrl = presigned.PublicUrl,
                    objectKey = presigned.ObjectKey,
                    expiresInSeconds = presigned.ExpiresInSeconds,
                    contentType
                });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }

        // === TMDB AUTOFILL ===

        [HttpGet("tmdb-key")]
        public async Task<IActionResult> GetTmdbKey(CancellationToken ct)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var (key, fromEnv) = await ResolveTmdbKeyAsync(ct);
            return Ok(new { apiKey = "", configured = !string.IsNullOrWhiteSpace(key), fromEnvironment = fromEnv });
        }

        [HttpPost("tmdb-key")]
        public async Task<IActionResult> SaveTmdbKey([FromBody] TmdbKeyDto? dto, CancellationToken ct)
        {
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || !decision.CanAccessAdmin) return StatusCode(403);

            var val = (dto?.ApiKey ?? string.Empty).Trim();
            if (val.Length > 512) return BadRequest(new { message = "Некоректний TMDB API Key / Token" });

            await UpsertSettingAsync("TmdbApiKey", val, ct);
            await _context.SaveChangesAsync(ct);

            await _audit.RecordAsync(_context, Request, caller, "tmdb.key.update", "TmdbApiKey", string.IsNullOrEmpty(val) ? "Очищено" : "Оновлено");
            return Ok(new { message = string.IsNullOrEmpty(val) ? "TMDB ключ очищено" : "TMDB ключ збережено" });
        }

        [HttpGet("tmdb/search")]
        public async Task<IActionResult> SearchTmdb([FromQuery] string? q, CancellationToken ct)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            if (string.IsNullOrWhiteSpace(q)) return BadRequest(new { message = "Введіть назву" });

            var (key, _) = await ResolveTmdbKeyAsync(ct);
            if (string.IsNullOrWhiteSpace(key))
                return BadRequest(new { message = "Спочатку вкажіть безкоштовний TMDB API Key або Read Access Token" });

            try
            {
                var client = _httpFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(8);
                using var req = CreateTmdbRequest($"search/multi?language=uk-UA&query={Uri.EscapeDataString(q.Trim())}&include_adult=false", key);
                using var resp = await client.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                    return BadRequest(new { message = "Помилка TMDB API (перевірте ключ або токен)" });

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                var results = new List<object>();
                if (doc.RootElement.TryGetProperty("results", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        if (results.Count >= 8) break;
                        string mt = el.TryGetProperty("media_type", out var mtp) && mtp.ValueKind == JsonValueKind.String ? mtp.GetString() ?? "" : "";
                        if (mt != "movie" && mt != "tv") continue;
                        if (!el.TryGetProperty("id", out var idp) || idp.ValueKind != JsonValueKind.Number) continue;

                        int id = idp.GetInt32();
                        string title = ReadJsonString(el, mt == "movie" ? "title" : "name");
                        string orig = ReadJsonString(el, mt == "movie" ? "original_title" : "original_name");
                        string date = ReadJsonString(el, mt == "movie" ? "release_date" : "first_air_date");
                        int year = date.Length >= 4 && int.TryParse(date[..4], out var y) ? y : DateTime.UtcNow.Year;
                        double rating = el.TryGetProperty("vote_average", out var vp) && vp.ValueKind == JsonValueKind.Number
                            ? Math.Round(vp.GetDouble(), 1) : 7.5;
                        string overview = ReadJsonString(el, "overview");
                        string posterPath = ReadJsonString(el, "poster_path");
                        string poster = !string.IsNullOrEmpty(posterPath) ? "https://image.tmdb.org/t/p/w500" + posterPath : "";

                        results.Add(new
                        {
                            id,
                            mediaType = mt,
                            labelType = mt == "tv" ? "Серіал" : "Фільм",
                            title,
                            originalTitle = orig,
                            releaseYear = year,
                            rating,
                            description = overview,
                            posterUrl = poster
                        });
                    }
                }
                return Ok(results);
            }
            catch
            {
                return BadRequest(new { message = "Не вдалося підключитися до TMDB" });
            }
        }

        [HttpGet("tmdb/details")]
        public async Task<IActionResult> GetTmdbDetails([FromQuery] string? type, [FromQuery] int id, CancellationToken ct)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            if (id <= 0) return BadRequest(new { message = "Некоректний ID фільму" });

            var (key, _) = await ResolveTmdbKeyAsync(ct);
            if (string.IsNullOrWhiteSpace(key))
                return BadRequest(new { message = "Немає TMDB API Key" });

            string endpoint = string.Equals(type, "tv", StringComparison.OrdinalIgnoreCase) ? "tv" : "movie";
            try
            {
                var client = _httpFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(8);
                using var req = CreateTmdbRequest($"{endpoint}/{id}?language=uk-UA", key);
                using var resp = await client.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) return BadRequest(new { message = "Помилка TMDB" });

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                var r = doc.RootElement;
                string title = ReadJsonString(r, endpoint == "movie" ? "title" : "name");
                string orig = ReadJsonString(r, endpoint == "movie" ? "original_title" : "original_name");
                string date = ReadJsonString(r, endpoint == "movie" ? "release_date" : "first_air_date");
                int year = date.Length >= 4 && int.TryParse(date[..4], out var y) ? y : DateTime.UtcNow.Year;
                double rating = r.TryGetProperty("vote_average", out var vp) && vp.ValueKind == JsonValueKind.Number
                    ? Math.Round(vp.GetDouble(), 1) : 7.5;
                string overview = ReadJsonString(r, "overview");
                string posterPath = ReadJsonString(r, "poster_path");
                string poster = !string.IsNullOrEmpty(posterPath) ? "https://image.tmdb.org/t/p/w500" + posterPath : "";

                var genres = new List<string>();
                if (r.TryGetProperty("genres", out var gArr) && gArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var g in gArr.EnumerateArray().Take(3))
                    {
                        string gs = ReadJsonString(g, "name");
                        if (!string.IsNullOrEmpty(gs)) genres.Add(gs);
                    }
                }

                int eps = endpoint == "tv" && r.TryGetProperty("number_of_episodes", out var ep) && ep.ValueKind == JsonValueKind.Number
                    ? Math.Clamp(ep.GetInt32(), 1, 5000) : 1;

                string duration = "1 год 45 хв";
                if (endpoint == "movie" && r.TryGetProperty("runtime", out var rt) && rt.ValueKind == JsonValueKind.Number)
                {
                    int mins = rt.GetInt32();
                    if (mins > 0) duration = mins >= 60 ? $"{mins / 60} год {mins % 60} хв" : $"{mins} хв";
                }
                else if (endpoint == "tv")
                {
                    duration = $"{eps} сер.";
                }

                string mType = genres.Any(g =>
                        g.Contains("Мульт", StringComparison.OrdinalIgnoreCase) ||
                        g.Contains("Анімац", StringComparison.OrdinalIgnoreCase))
                    ? "Мультфільм"
                    : (endpoint == "tv" ? "Серіал" : "Фільм");

                return Ok(new
                {
                    title,
                    originalTitle = orig,
                    mediaType = mType,
                    genre = string.Join(" • ", genres),
                    releaseYear = year,
                    rating,
                    duration,
                    episodesCount = eps,
                    description = overview,
                    posterUrl = poster
                });
            }
            catch
            {
                return BadRequest(new { message = "Помилка отримання деталей TMDB" });
            }
        }

        private async Task<(string Key, bool FromEnvironment)> ResolveTmdbKeyAsync(CancellationToken ct)
        {
            var dbKey = (await _context.AppSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == "TmdbApiKey", ct))?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(dbKey))
                return (dbKey, false);

            var envKey = (Environment.GetEnvironmentVariable("TMDB_API_TOKEN")
                          ?? Environment.GetEnvironmentVariable("TMDB_API_KEY")
                          ?? _config["TMDB_API_TOKEN"]
                          ?? _config["Tmdb:ApiToken"]
                          ?? string.Empty).Trim();

            return (envKey, !string.IsNullOrWhiteSpace(envKey));
        }

        private static HttpRequestMessage CreateTmdbRequest(string relativePathAndQuery, string keyOrToken)
        {
            bool isBearerToken = keyOrToken.Length > 64 && keyOrToken.Contains('.');
            string url = isBearerToken
                ? $"https://api.themoviedb.org/3/{relativePathAndQuery}"
                : $"https://api.themoviedb.org/3/{relativePathAndQuery}&api_key={Uri.EscapeDataString(keyOrToken)}";

            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (isBearerToken)
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", keyOrToken);

            return req;
        }

        private async Task UpsertSettingAsync(string key, string value, CancellationToken ct)
        {
            var existing = await _context.AppSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
            if (existing == null)
                _context.AppSettings.Add(new Models.AppSetting { Key = key, Value = value });
            else
                existing.Value = value;
        }

        private static string ResolveMediaContentType(string ext) => ext switch
        {
            ".mp4" or ".m4v" => "video/mp4",
            ".webm" => "video/webm",
            ".mkv" => "video/x-matroska",
            ".mp3" => "audio/mpeg",
            ".m4a" => "audio/mp4",
            ".ogg" => "audio/ogg",
            ".wav" => "audio/wav",
            ".aac" => "audio/aac",
            _ => "application/octet-stream"
        };

        private static string ClampText(string? raw, int maxLen, string fallback = "")
        {
            string clean = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(clean)) return fallback;
            return clean.Length > maxLen ? clean[..maxLen] : clean;
        }

        private static string ReadJsonString(JsonElement el, string propName)
        {
            return el.TryGetProperty(propName, out var p) && p.ValueKind == JsonValueKind.String
                ? p.GetString() ?? string.Empty
                : string.Empty;
        }

        private static bool IsSafeMediaOrPosterUrl(string url, bool allowCleanHls)
        {
            if (string.IsNullOrEmpty(url)) return true;
            if (url.Length > MaxUrlChars) return false;
            if (url.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase) && !url.Contains(".."))
                return true;
            if (allowCleanHls && url.StartsWith("/api/watchparty/clean-hls?url=", StringComparison.OrdinalIgnoreCase))
                return true;
            return Uri.TryCreate(url, UriKind.Absolute, out var u) &&
                   (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);
        }

        private static bool MatchesMediaMagicBytes(string ext, byte[] h, int len)
        {
            if (len < 4) return false;
            return ext switch
            {
                ".mp4" or ".m4v" or ".m4a" =>
                    len >= 8 && h[4] == 'f' && h[5] == 't' && h[6] == 'y' && h[7] == 'p',
                ".webm" or ".mkv" =>
                    h[0] == 0x1A && h[1] == 0x45 && h[2] == 0xDF && h[3] == 0xA3,
                ".ogg" =>
                    h[0] == 'O' && h[1] == 'g' && h[2] == 'g' && h[3] == 'S',
                ".wav" =>
                    len >= 12 && h[0] == 'R' && h[1] == 'I' && h[2] == 'F' && h[3] == 'F' &&
                    h[8] == 'W' && h[9] == 'A' && h[10] == 'V' && h[11] == 'E',
                ".mp3" =>
                    (h[0] == 'I' && h[1] == 'D' && h[2] == '3') ||
                    (h[0] == 0xFF && (h[1] & 0xE0) == 0xE0),
                ".aac" =>
                    (h[0] == 0xFF && (h[1] & 0xF0) == 0xF0) ||
                    (h[0] == 'A' && h[1] == 'D' && h[2] == 'I' && h[3] == 'F'),
                _ => false
            };
        }

        private async Task TryDeleteUnusedUploadedFileAsync(string? mediaUrl, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(mediaUrl)) return;
            string clean = mediaUrl.Trim();

            string? localSubDir = null;
            if (clean.StartsWith("/uploads/videos/", StringComparison.OrdinalIgnoreCase)) localSubDir = "videos";
            else if (clean.StartsWith("/uploads/audio/", StringComparison.OrdinalIgnoreCase)) localSubDir = "audio";

            R2Config? r2Cfg = null;
            string? r2Key = null;
            if (localSubDir == null)
            {
                r2Cfg = await _r2.ResolveConfigAsync(_context, ct);
                r2Key = _r2.TryExtractObjectKey(clean, r2Cfg);
                if (r2Key == null) return;
            }

            // Keep file if another movie or audio track still references it
            bool stillUsed = await _context.MediaItems.AsNoTracking().AnyAsync(m => m.StreamUrl == clean, ct)
                          || await _context.MediaAudioTracks.AsNoTracking().AnyAsync(a => a.StreamUrl == clean, ct);
            if (stillUsed) return;

            if (localSubDir != null)
            {
                string fileName = Path.GetFileName(clean);
                if (string.IsNullOrWhiteSpace(fileName) || fileName.Contains("..")) return;

                try
                {
                    string fullPath = Path.Combine(_storage.GetUploadsSubDir(localSubDir), fileName);
                    if (System.IO.File.Exists(fullPath))
                        System.IO.File.Delete(fullPath);
                }
                catch { }
                return;
            }

            if (r2Cfg != null && r2Key != null)
            {
                await _r2.DeleteObjectAsync(r2Cfg, r2Key, ct);
            }
        }

        private static string ConvertToWebVtt(string raw)
        {
            string normalized = raw.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace("\r", "\n").Trim();
            normalized = UnsafeSubtitleTagRegex.Replace(normalized, string.Empty);

            if (normalized.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
                return normalized + "\n";

            // Convert SRT comma timestamps (00:00:01,500 --> 00:00:04,000) to WebVTT dots
            string converted = SrtTimestampRegex.Replace(normalized, "$1.$2");
            return "WEBVTT\n\n" + converted + "\n";
        }
    }
}
