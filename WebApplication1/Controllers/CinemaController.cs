using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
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
        private readonly AppDbContext _context;
        private readonly AccessControlService _access;
        private readonly StoragePathsService _storage;
        private readonly IHttpClientFactory _httpFactory;

        public CinemaController(AppDbContext context, AccessControlService access, StoragePathsService storage, IHttpClientFactory httpFactory)
        {
            _context = context;
            _access = access;
            _storage = storage;
            _httpFactory = httpFactory;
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
        public async Task<IActionResult> GetItems([FromQuery] int userId = 0, [FromQuery] int? page = null, [FromQuery] int? pageSize = null)
        {
            var items = await _context.MediaItems.AsNoTracking()
                .Include(m => m.AudioTracks)
                .Include(m => m.Subtitles)
                .OrderByDescending(m => m.IsFeatured)
                .ThenByDescending(m => m.Id)
                .ToListAsync();

            var watchlistIds = userId > 0
                ? (await _context.UserWatchlists.AsNoTracking().Where(w => w.UserId == userId).Select(w => w.MediaItemId).ToListAsync()).ToHashSet()
                : new HashSet<int>();

            var roomRatingsMap = (await _context.MediaRoomRatings.AsNoTracking().ToListAsync())
                .GroupBy(r => r.MediaItemId)
                .ToDictionary(g => g.Key, g => new { Avg = Math.Round(g.Average(x => x.Score), 1), Count = g.Count() });

            var progressMap = userId > 0
                ? (await _context.WatchProgresses.AsNoTracking().Where(p => p.UserId == userId).ToListAsync())
                    .GroupBy(p => p.MediaItemId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.UpdatedAt).First())
                : new Dictionary<int, WatchProgress>();

            Response.Headers["X-Total-Count"] = items.Count.ToString();
            if (page.HasValue && pageSize.HasValue && page.Value > 0 && pageSize.Value > 0)
            {
                int size = Math.Clamp(pageSize.Value, 1, 100);
                items = items.Skip((page.Value - 1) * size).Take(size).ToList();
            }

            return Ok(items.Select(m =>
            {
                progressMap.TryGetValue(m.Id, out var prog);
                roomRatingsMap.TryGetValue(m.Id, out var rRate);
                return new
                {
                    m.Id, m.Title, m.OriginalTitle, m.MediaType, m.Genre,
                    roomRatingAvg = rRate?.Avg ?? 0.0,
                    roomRatingCount = rRate?.Count ?? 0,
                    m.ReleaseYear, m.Rating, m.Duration, m.Description,
                    m.PosterUrl, m.StreamUrl, m.EpisodesCount, m.IsFeatured, m.SourceLicense,
                    inWatchlist = watchlistIds.Contains(m.Id),
                    progress = prog == null ? null : new { prog.EpisodeNumber, prog.PositionSeconds, prog.DurationSeconds, prog.UpdatedAt },
                    audioTracks = m.AudioTracks.OrderByDescending(a => a.IsDefault).ThenBy(a => a.Id).Select(a => new
                    {
                        a.Id, a.LanguageCode, a.Label, a.TrackKind, a.StreamUrl, a.IsDefault
                    }),
                    subtitles = m.Subtitles.OrderByDescending(s => s.IsDefault).ThenBy(s => s.Id).Select(s => new
                    {
                        s.Id, s.LanguageCode, s.Label, s.IsDefault,
                        url = $"/api/cinema/subtitles/{s.Id}.vtt"
                    })
                };
            }));
        }

        // Serves WebVTT subtitle tracks with proper MIME type (same-origin, zero CORS issues)
        [HttpGet("subtitles/{id}.vtt")]
        public async Task<IActionResult> GetSubtitleVtt(int id)
        {
            var sub = await _context.MediaSubtitles.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id);
            if (sub == null) return NotFound();
            return Content(sub.VttContent, "text/vtt; charset=utf-8", Encoding.UTF8);
        }

        [HttpPost("items")]
        public async Task<IActionResult> AddItem([FromBody] MediaItem item)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403, new { message = "Доступ лише для адміністраторів" });
            if (item == null || string.IsNullOrWhiteSpace(item.Title)) return BadRequest(new { message = "Вкажіть назву" });

            item.Id = 0;
            item.Title = item.Title.Trim();
            item.OriginalTitle = (item.OriginalTitle ?? "").Trim();
            item.SourceLicense = (item.SourceLicense ?? "").Trim();
            item.MediaType = string.IsNullOrWhiteSpace(item.MediaType) ? "Фільм" : item.MediaType.Trim();
            item.Genre = string.IsNullOrWhiteSpace(item.Genre) ? "Драма" : item.Genre.Trim();
            item.Duration = string.IsNullOrWhiteSpace(item.Duration) ? "1 год 45 хв" : item.Duration.Trim();
            item.Description = (item.Description ?? "").Trim();
            item.PosterUrl = (item.PosterUrl ?? "").Trim();
            item.StreamUrl = (item.StreamUrl ?? "").Trim();
            item.EpisodesCount = Math.Max(1, item.EpisodesCount);
            item.CreatedAt = DateTime.Now;
            item.AudioTracks = new();
            item.Subtitles = new();

            _context.MediaItems.Add(item);
            await _context.SaveChangesAsync();

            if (!string.IsNullOrWhiteSpace(item.StreamUrl))
            {
                _context.MediaAudioTracks.Add(new MediaAudioTrack
                {
                    MediaItemId = item.Id,
                    LanguageCode = "uk",
                    Label = "Основна доріжка",
                    TrackKind = "VideoDub",
                    StreamUrl = item.StreamUrl,
                    IsDefault = true
                });
                await _context.SaveChangesAsync();
            }

            return Ok(new { message = $"«{item.Title}» додано до Кінозалу", itemId = item.Id });
        }

        // Upload local MP4/WebM video or MP3/M4A/OGG external audio dub
        [HttpPost("upload-media")]
        [RequestSizeLimit(520L * 1024 * 1024)]
        public async Task<IActionResult> UploadMediaFile(IFormFile file, [FromForm] string kind = "video")
        {
            if (!await _access.IsCallerAdminAsync(_context, Request))
                return StatusCode(403, new { message = "Доступ лише для адміністраторів" });

            if (file == null || file.Length == 0) return BadRequest(new { message = "Файл не обрано" });

            string ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            bool isAudio = kind.Equals("audio", StringComparison.OrdinalIgnoreCase);
            string[] allowed = isAudio
                ? new[] { ".mp3", ".m4a", ".ogg", ".wav", ".aac" }
                : new[] { ".mp4", ".webm", ".m4v", ".mkv" };

            if (!allowed.Contains(ext))
                return BadRequest(new { message = $"Недопустимий формат ({ext}). Дозволено: {string.Join(", ", allowed)}" });

            string subDir = isAudio ? "audio" : "videos";
            string targetDir = _storage.GetUploadsSubDir(subDir);

            string safeName = $"{subDir}_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..6]}{ext}";
            using (var fs = new FileStream(Path.Combine(targetDir, safeName), FileMode.Create))
                await file.CopyToAsync(fs);

            return Ok(new { url = $"/uploads/{subDir}/{safeName}", fileName = file.FileName });
        }

        [HttpPost("items/{mediaId}/audio")]
        public async Task<IActionResult> AddAudioTrack(int mediaId, [FromBody] AddAudioTrackRequest req)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            if (!await _context.MediaItems.AnyAsync(m => m.Id == mediaId)) return NotFound(new { message = "Фільм не знайдено" });
            if (req == null || string.IsNullOrWhiteSpace(req.Label) || string.IsNullOrWhiteSpace(req.StreamUrl))
                return BadRequest(new { message = "Вкажіть назву озвучки та посилання на потік/аудіо" });

            var track = new MediaAudioTrack
            {
                MediaItemId = mediaId,
                LanguageCode = string.IsNullOrWhiteSpace(req.LanguageCode) ? "uk" : req.LanguageCode.Trim().ToLowerInvariant(),
                Label = req.Label.Trim(),
                TrackKind = req.TrackKind == "ExternalAudio" ? "ExternalAudio" : "VideoDub",
                StreamUrl = req.StreamUrl.Trim(),
                IsDefault = req.IsDefault
            };

            _context.MediaAudioTracks.Add(track);
            await _context.SaveChangesAsync();
            return Ok(new { message = $"Звукову доріжку «{track.Label}» додано", track });
        }

        [HttpDelete("audio/{id}")]
        public async Task<IActionResult> DeleteAudioTrack(int id)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var t = await _context.MediaAudioTracks.FindAsync(id);
            if (t == null) return NotFound();
            _context.MediaAudioTracks.Remove(t);
            await _context.SaveChangesAsync();
            return Ok(new { message = "Доріжку видалено" });
        }

        // Upload .VTT or .SRT subtitle (automatically converts SRT -> WebVTT!)
        [HttpPost("items/{mediaId}/subtitles")]
        public async Task<IActionResult> UploadSubtitle(
            int mediaId,
            [FromForm] string languageCode,
            [FromForm] string label,
            [FromForm] bool isDefault,
            IFormFile? subtitleFile,
            [FromForm] string? rawText)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            if (!await _context.MediaItems.AnyAsync(m => m.Id == mediaId)) return NotFound(new { message = "Фільм не знайдено" });

            string content = string.Empty;
            if (subtitleFile != null && subtitleFile.Length > 0)
            {
                if (subtitleFile.Length > 5 * 1024 * 1024)
                    return BadRequest(new { message = "Файл субтитрів завеликий (макс. 5 МБ)" });

                string ext = Path.GetExtension(subtitleFile.FileName).ToLowerInvariant();
                if (ext != ".vtt" && ext != ".srt" && ext != ".txt")
                    return BadRequest(new { message = "Підтримуються лише .vtt або .srt субтитри" });

                using var reader = new StreamReader(subtitleFile.OpenReadStream(), Encoding.UTF8, true);
                content = await reader.ReadToEndAsync();
            }
            else if (!string.IsNullOrWhiteSpace(rawText))
            {
                content = rawText;
            }
            else
            {
                return BadRequest(new { message = "Прикріпіть файл .srt/.vtt або вставте текст субтитрів" });
            }

            string vtt = ConvertToWebVtt(content);

            var sub = new MediaSubtitle
            {
                MediaItemId = mediaId,
                LanguageCode = string.IsNullOrWhiteSpace(languageCode) ? "uk" : languageCode.Trim().ToLowerInvariant(),
                Label = string.IsNullOrWhiteSpace(label) ? "Українська" : label.Trim(),
                VttContent = vtt,
                IsDefault = isDefault
            };

            _context.MediaSubtitles.Add(sub);
            await _context.SaveChangesAsync();
            return Ok(new { message = $"Субтитри «{sub.Label}» додано", id = sub.Id });
        }

        [HttpDelete("subtitles/{id}")]
        public async Task<IActionResult> DeleteSubtitle(int id)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var s = await _context.MediaSubtitles.FindAsync(id);
            if (s == null) return NotFound();
            _context.MediaSubtitles.Remove(s);
            await _context.SaveChangesAsync();
            return Ok(new { message = "Субтитри видалено" });
        }

        [HttpPost("progress")]
        public async Task<IActionResult> SaveProgress([FromBody] SaveProgressRequest req)
        {
            if (req == null || req.MediaItemId <= 0) return BadRequest();
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || decision.IsBanned) return StatusCode(403);
            int uid = caller.Id;
            var existing = await _context.WatchProgresses.FirstOrDefaultAsync(p => p.UserId == uid && p.MediaItemId == req.MediaItemId);
            if (existing == null)
                _context.WatchProgresses.Add(new WatchProgress { UserId = uid, MediaItemId = req.MediaItemId, EpisodeNumber = Math.Max(1, req.EpisodeNumber), PositionSeconds = Math.Max(0, req.PositionSeconds), DurationSeconds = Math.Max(0, req.DurationSeconds), UpdatedAt = DateTime.Now });
            else
            {
                existing.EpisodeNumber = Math.Max(1, req.EpisodeNumber);
                existing.PositionSeconds = Math.Max(0, req.PositionSeconds);
                if (req.DurationSeconds > 0) existing.DurationSeconds = req.DurationSeconds;
                existing.UpdatedAt = DateTime.Now;
            }
            await _context.SaveChangesAsync();
            return Ok(new { ok = true });
        }

        [HttpDelete("items/{id}")]
        public async Task<IActionResult> DeleteItem(int id)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var item = await _context.MediaItems.FindAsync(id);
            if (item == null) return NotFound();
            _context.MediaItems.Remove(item);
            await _context.SaveChangesAsync();
            return Ok(new { message = "Видалено" });
        }

        [HttpPost("watchlist/toggle")]
        public async Task<IActionResult> ToggleWatchlist(int userId, int mediaItemId)
        {
            if (mediaItemId <= 0) return BadRequest();
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || decision.IsBanned) return StatusCode(403);
            int uid = caller.Id;
            var existing = await _context.UserWatchlists.FirstOrDefaultAsync(w => w.UserId == uid && w.MediaItemId == mediaItemId);
            bool added;
            if (existing != null) { _context.UserWatchlists.Remove(existing); added = false; }
            else { _context.UserWatchlists.Add(new UserWatchlist { UserId = uid, MediaItemId = mediaItemId }); added = true; }
            await _context.SaveChangesAsync();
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
            public int EpisodesCount { get; set; } = 1;
        }

        [HttpPost("import")]
        public async Task<IActionResult> BulkImport([FromBody] List<BulkImportMovieDto> items)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            if (items == null || items.Count == 0)
                return BadRequest(new { message = "Передайте JSON-масив фільмів" });

            int added = 0;
            foreach (var dto in items.Take(500))
            {
                if (string.IsNullOrWhiteSpace(dto.Title)) continue;
                var m = new MediaItem
                {
                    Title = dto.Title.Trim(),
                    OriginalTitle = (dto.OriginalTitle ?? "").Trim(),
                    MediaType = string.IsNullOrWhiteSpace(dto.MediaType) ? "Фільм" : dto.MediaType.Trim(),
                    Genre = string.IsNullOrWhiteSpace(dto.Genre) ? "Драма" : dto.Genre.Trim(),
                    ReleaseYear = dto.ReleaseYear > 1900 ? dto.ReleaseYear : 2024,
                    Rating = Math.Clamp(dto.Rating, 0, 10),
                    Duration = string.IsNullOrWhiteSpace(dto.Duration) ? "1 год 45 хв" : dto.Duration.Trim(),
                    Description = (dto.Description ?? "").Trim(),
                    PosterUrl = (dto.PosterUrl ?? "").Trim(),
                    StreamUrl = (dto.StreamUrl ?? "").Trim(),
                    EpisodesCount = Math.Max(1, dto.EpisodesCount),
                    CreatedAt = DateTime.Now
                };
                _context.MediaItems.Add(m);
                await _context.SaveChangesAsync();

                if (!string.IsNullOrWhiteSpace(m.StreamUrl))
                {
                    _context.MediaAudioTracks.Add(new MediaAudioTrack
                    {
                        MediaItemId = m.Id,
                        LanguageCode = "uk",
                        Label = "Основна доріжка",
                        TrackKind = "VideoDub",
                        StreamUrl = m.StreamUrl,
                        IsDefault = true
                    });
                }
                added++;
            }
            await _context.SaveChangesAsync();
            return Ok(new { message = $"Імпортовано {added} фільмів/серіалів у базу", count = added });
        }


        public class TmdbKeyDto { public string ApiKey { get; set; } = string.Empty; }

        [HttpGet("tmdb-key")]
        public async Task<IActionResult> GetTmdbKey()
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var key = (await _context.AppSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == "TmdbApiKey"))?.Value ?? "";
            return Ok(new { apiKey = "", configured = !string.IsNullOrWhiteSpace(key) });
        }

        [HttpPost("tmdb-key")]
        public async Task<IActionResult> SaveTmdbKey([FromBody] TmdbKeyDto dto)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var val = (dto?.ApiKey ?? "").Trim();
            var existing = await _context.AppSettings.FirstOrDefaultAsync(s => s.Key == "TmdbApiKey");
            if (existing == null) _context.AppSettings.Add(new Models.AppSetting { Key = "TmdbApiKey", Value = val });
            else existing.Value = val;
            await _context.SaveChangesAsync();
            return Ok(new { message = "TMDB ключ збережено" });
        }

        [HttpGet("tmdb/search")]
        public async Task<IActionResult> SearchTmdb([FromQuery] string q)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            if (string.IsNullOrWhiteSpace(q)) return BadRequest(new { message = "Введіть назву" });

            var key = (await _context.AppSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == "TmdbApiKey"))?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(key))
                return BadRequest(new { message = "Спочатку вкажіть безкоштовний TMDB API Key" });

            try
            {
                var client = _httpFactory.CreateClient();
                string url = $"https://api.themoviedb.org/3/search/multi?api_key={Uri.EscapeDataString(key)}&language=uk-UA&query={Uri.EscapeDataString(q.Trim())}&include_adult=false";
                var resp = await client.GetAsync(url);
                if (!resp.IsSuccessStatusCode)
                    return BadRequest(new { message = "Помилка TMDB API (перевірте ключ)" });

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                var results = new List<object>();
                if (doc.RootElement.TryGetProperty("results", out var arr))
                {
                    foreach (var el in arr.EnumerateArray().Take(8))
                    {
                        string mt = el.TryGetProperty("media_type", out var mtp) ? mtp.GetString() ?? "" : "";
                        if (mt != "movie" && mt != "tv") continue;
                        int id = el.GetProperty("id").GetInt32();
                        string title = el.TryGetProperty(mt == "movie" ? "title" : "name", out var tp) ? tp.GetString() ?? "" : "";
                        string orig = el.TryGetProperty(mt == "movie" ? "original_title" : "original_name", out var op) ? op.GetString() ?? "" : "";
                        string date = el.TryGetProperty(mt == "movie" ? "release_date" : "first_air_date", out var dp) ? dp.GetString() ?? "" : "";
                        int year = date.Length >= 4 && int.TryParse(date[..4], out var y) ? y : 2024;
                        double rating = el.TryGetProperty("vote_average", out var vp) ? Math.Round(vp.GetDouble(), 1) : 7.5;
                        string overview = el.TryGetProperty("overview", out var ov) ? ov.GetString() ?? "" : "";
                        string poster = el.TryGetProperty("poster_path", out var pp) && pp.ValueKind == JsonValueKind.String
                            ? "https://image.tmdb.org/t/p/w500" + pp.GetString() : "";

                        results.Add(new { id, mediaType = mt, labelType = mt == "tv" ? "Серіал" : "Фільм", title, originalTitle = orig, releaseYear = year, rating, description = overview, posterUrl = poster });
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
        public async Task<IActionResult> GetTmdbDetails([FromQuery] string type, [FromQuery] int id)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var key = (await _context.AppSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == "TmdbApiKey"))?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(key)) return BadRequest(new { message = "Немає TMDB API Key" });

            string endpoint = type == "tv" ? "tv" : "movie";
            try
            {
                var client = _httpFactory.CreateClient();
                string url = $"https://api.themoviedb.org/3/{endpoint}/{id}?api_key={Uri.EscapeDataString(key)}&language=uk-UA";
                var resp = await client.GetAsync(url);
                if (!resp.IsSuccessStatusCode) return BadRequest(new { message = "Помилка TMDB" });

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                var r = doc.RootElement;
                string title = r.TryGetProperty(endpoint == "movie" ? "title" : "name", out var tp) ? tp.GetString() ?? "" : "";
                string orig = r.TryGetProperty(endpoint == "movie" ? "original_title" : "original_name", out var op) ? op.GetString() ?? "" : "";
                string date = r.TryGetProperty(endpoint == "movie" ? "release_date" : "first_air_date", out var dp) ? dp.GetString() ?? "" : "";
                int year = date.Length >= 4 && int.TryParse(date[..4], out var y) ? y : 2024;
                double rating = r.TryGetProperty("vote_average", out var vp) ? Math.Round(vp.GetDouble(), 1) : 7.5;
                string overview = r.TryGetProperty("overview", out var ov) ? ov.GetString() ?? "" : "";
                string poster = r.TryGetProperty("poster_path", out var pp) && pp.ValueKind == JsonValueKind.String
                    ? "https://image.tmdb.org/t/p/w500" + pp.GetString() : "";

                var genres = new List<string>();
                if (r.TryGetProperty("genres", out var gArr))
                    foreach (var g in gArr.EnumerateArray().Take(3))
                        if (g.TryGetProperty("name", out var gn) && gn.GetString() is string gs) genres.Add(gs);

                int eps = endpoint == "tv" && r.TryGetProperty("number_of_episodes", out var ep) && ep.ValueKind == JsonValueKind.Number ? Math.Max(1, ep.GetInt32()) : 1;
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

                string mType = genres.Any(g => g.Contains("Мульт", StringComparison.OrdinalIgnoreCase)) ? "Мультфільм" : (endpoint == "tv" ? "Серіал" : "Фільм");

                return Ok(new
                {
                    title, originalTitle = orig, mediaType = mType,
                    genre = string.Join(" • ", genres),
                    releaseYear = year, rating, duration, episodesCount = eps,
                    description = overview, posterUrl = poster
                });
            }
            catch
            {
                return BadRequest(new { message = "Помилка отримання деталей TMDB" });
            }
        }

        private static string ConvertToWebVtt(string raw)
        {
            string normalized = raw.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace("\r", "\n").Trim();
            if (normalized.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
                return normalized + "\n";

            // Convert SRT comma timestamps (00:00:01,500 --> 00:00:04,000) to WebVTT dots (00:00:01.500 --> 00:00:04.000)
            string converted = Regex.Replace(
                normalized,
                @"(\d{2}:\d{2}:\d{2}),(\d{3})",
                "$1.$2");

            return "WEBVTT\n\n" + converted + "\n";
        }
    }
}
