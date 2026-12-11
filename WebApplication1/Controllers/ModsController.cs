using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using WebApplication1.Data;
using WebApplication1.Models.Mods;
using WebApplication1.Services;

namespace WebApplication1.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class ModsController : ControllerBase
    {
        private const long MaxUserModBytes = 50L * 1024 * 1024;
        private const long MaxCoverBytes = 10L * 1024 * 1024;
        private const int MaxUrlChars = 2048;

        private static readonly ConcurrentDictionary<string, DateTime> ReportCooldowns = new();

        private readonly AppDbContext _context;
        private readonly AccessControlService _access;
        private readonly FileSecurityService _scanner;
        private readonly TelegramNotifyService _telegram;
        private readonly StoragePathsService _storage;
        private readonly FeatureFlagService _features;
        private readonly AuditLogService _audit;

        public ModsController(
            AppDbContext context,
            AccessControlService access,
            FileSecurityService scanner,
            TelegramNotifyService telegram,
            StoragePathsService storage,
            FeatureFlagService features,
            AuditLogService audit)
        {
            _context = context;
            _access = access;
            _scanner = scanner;
            _telegram = telegram;
            _storage = storage;
            _features = features;
            _audit = audit;
        }

        public class AddModReviewRequest
        {
            public int Rating { get; set; } = 5;
            public string Comment { get; set; } = string.Empty;
        }

        public class ReportModRequest
        {
            public string Reason { get; set; } = string.Empty;
        }

        private static async Task<string> ComputeSha256Async(IFormFile file, CancellationToken ct)
        {
            using var sha = SHA256.Create();
            await using var stream = file.OpenReadStream();
            var hash = await sha.ComputeHashAsync(stream, ct);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        [HttpGet]
        public async Task<IActionResult> GetMods(
            [FromQuery] string? search = null,
            [FromQuery] string? game = null,
            [FromQuery] string? category = null,
            [FromQuery] string? priceFilter = null,
            [FromQuery] int userId = 0,
            [FromQuery] bool includePending = false,
            CancellationToken ct = default)
        {
            var (caller, callerDecision) = await _access.ResolveCallerAsync(_context, Request);
            bool callerAdmin = callerDecision?.CanAccessAdmin == true;
            int authUserId = (caller != null && callerDecision != null && !callerDecision.IsBanned) ? caller.Id : 0;

            var query = _context.GameMods.AsNoTracking().AsQueryable();
            if (!includePending || !callerAdmin)
                query = query.Where(m => m.IsApproved);

            var list = await query
                .OrderByDescending(m => m.IsOfficial)
                .ThenByDescending(m => m.CreatedAt)
                .ToListAsync(ct);

            if (!string.IsNullOrWhiteSpace(search))
            {
                string q = search.Trim().ToLowerInvariant();
                list = list.Where(m =>
                    m.Title.ToLowerInvariant().Contains(q) ||
                    m.GameName.ToLowerInvariant().Contains(q) ||
                    m.Description.ToLowerInvariant().Contains(q) ||
                    m.AuthorName.ToLowerInvariant().Contains(q)).ToList();
            }

            if (!string.IsNullOrWhiteSpace(game) && !game.Equals("all", StringComparison.OrdinalIgnoreCase))
                list = list.Where(m => m.GameName.Equals(game, StringComparison.OrdinalIgnoreCase)).ToList();

            if (!string.IsNullOrWhiteSpace(category) && !category.Equals("all", StringComparison.OrdinalIgnoreCase))
                list = list.Where(m => m.Category.Equals(category, StringComparison.OrdinalIgnoreCase)).ToList();

            if (priceFilter == "free") list = list.Where(m => m.Price <= 0).ToList();
            else if (priceFilter == "paid") list = list.Where(m => m.Price > 0).ToList();

            Response.Headers["X-Total-Count"] = list.Count.ToString();

            var modIds = list.Select(m => m.Id).ToList();

            var purchasedIds = authUserId > 0 && modIds.Count > 0
                ? (await _context.ModPurchases.AsNoTracking()
                    .Where(p => p.UserId == authUserId && modIds.Contains(p.ModId))
                    .Select(p => p.ModId)
                    .ToListAsync(ct))
                    .ToHashSet()
                : new HashSet<int>();

            var reviewsByMod = modIds.Count > 0
                ? (await _context.ModReviews.AsNoTracking()
                    .Where(r => modIds.Contains(r.ModId))
                    .GroupBy(r => r.ModId)
                    .Select(g => new { ModId = g.Key, Count = g.Count(), Avg = g.Average(x => (double)x.Rating) })
                    .ToListAsync(ct))
                    .ToDictionary(x => x.ModId, x => new { x.Count, Avg = Math.Round(x.Avg, 1) })
                : new Dictionary<int, dynamic>().ToDictionary(k => k.Key, v => new { Count = 0, Avg = 0.0 });

            return Ok(list.Select(m =>
            {
                reviewsByMod.TryGetValue(m.Id, out var rstat);
                return new
                {
                    m.Id,
                    m.AuthorUserId,
                    m.AuthorName,
                    m.IsOfficial,
                    m.Title,
                    m.GameName,
                    m.Category,
                    m.ModVersion,
                    m.GameVersion,
                    m.Description,
                    m.InstallGuide,
                    m.SourceUrl,
                    m.LicenseInfo,
                    m.Price,
                    m.CoverUrl,
                    m.FileName,
                    m.FileSizeBytes,
                    m.FileSha256,
                    m.ScanStatus,
                    m.ScanDetails,
                    m.ScannedAt,
                    m.DownloadsCount,
                    m.IsApproved,
                    m.CreatedAt,
                    reviewsCount = rstat?.Count ?? 0,
                    avgRating = rstat?.Avg ?? 0.0,
                    hasFile = !string.IsNullOrWhiteSpace(m.FilePath),
                    isOwned = m.Price <= 0 || (authUserId > 0 && (m.AuthorUserId == authUserId || purchasedIds.Contains(m.Id))) || callerAdmin
                };
            }));
        }

        [HttpGet("{id}/reviews")]
        public async Task<IActionResult> GetReviews(int id, CancellationToken ct)
        {
            if (id <= 0) return Ok(Array.Empty<object>());
            var list = await _context.ModReviews.AsNoTracking()
                .Where(r => r.ModId == id)
                .OrderByDescending(r => r.CreatedAt)
                .ToListAsync(ct);
            return Ok(list);
        }

        [HttpPost("{id}/reviews")]
        public async Task<IActionResult> AddReview(int id, [FromBody] AddModReviewRequest? req, CancellationToken ct)
        {
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || decision.IsBanned)
                return StatusCode(403, new { message = "Потрібна авторизація" });

            var mod = await _context.GameMods.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, ct);
            if (mod == null || (!mod.IsApproved && !decision.CanAccessAdmin))
                return NotFound(new { message = "Мод не знайдено" });

            if (req == null || string.IsNullOrWhiteSpace(req.Comment))
                return BadRequest(new { message = "Напишіть текст коментаря" });

            string cleanComment = ClampText(req.Comment, 1000);
            int cleanRating = Math.Clamp(req.Rating, 1, 5);

            // One review per user per mod (updates existing review instead of allowing rating spam)
            var existing = await _context.ModReviews
                .FirstOrDefaultAsync(r => r.ModId == id && r.UserId == caller.Id, ct);

            if (existing != null)
            {
                existing.AuthorName = caller.Username;
                existing.Rating = cleanRating;
                existing.Comment = cleanComment;
                existing.CreatedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync(ct);
                return Ok(new { message = "Ваш відгук оновлено", review = existing });
            }

            var review = new ModReview
            {
                ModId = id,
                UserId = caller.Id,
                AuthorName = caller.Username,
                Rating = cleanRating,
                Comment = cleanComment,
                CreatedAt = DateTime.UtcNow
            };
            _context.ModReviews.Add(review);
            await _context.SaveChangesAsync(ct);
            return Ok(new { message = "Відгук додано", review });
        }

        [HttpPost("upload")]
        [RequestSizeLimit(210L * 1024 * 1024)]
        public async Task<IActionResult> UploadMod(
            [FromForm] string title,
            [FromForm] string gameName,
            [FromForm] string? category,
            [FromForm] string? modVersion,
            [FromForm] string? gameVersion,
            [FromForm] decimal price,
            [FromForm] string? description,
            [FromForm] string? installGuide,
            [FromForm] string? sourceUrl,
            [FromForm] string? licenseInfo,
            IFormFile? modFile,
            IFormFile? coverFile,
            CancellationToken ct = default)
        {
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || decision.IsBanned)
                return StatusCode(403, new { message = "Увійдіть у свій акаунт" });

            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(gameName))
                return BadRequest(new { message = "Вкажіть назву мода та гру" });

            if (price < 0 || price > 50000)
                return BadRequest(new { message = "Ціна має бути від 0 до 50 000 грн" });

            if (modFile == null || modFile.Length == 0)
                return BadRequest(new { message = "Додайте файл мода" });

            string cleanSourceUrl = (sourceUrl ?? string.Empty).Trim();
            if (!IsSafeOptionalHttpUrl(cleanSourceUrl))
                return BadRequest(new { message = "Посилання на джерело має починатися з http:// або https://" });

            bool isAdmin = decision.CanAccessAdmin;
            if (!isAdmin && !await _features.IsEnabledAsync(_context, "ModsUpload"))
                return StatusCode(403, new { message = "Завантаження модів користувачами тимчасово вимкнено адміністратором." });

            if (!isAdmin && modFile.Length > MaxUserModBytes)
                return BadRequest(new { message = "Максимальний розмір файлу для користувачів — 50 МБ" });

            string fileSha256;
            string scanStatus;
            string scanDetails;

            if (isAdmin && modFile.Length > MaxUserModBytes)
            {
                fileSha256 = await ComputeSha256Async(modFile, ct);
                scanStatus = "Admin";
                scanDetails = "Опубліковано адміністратором (великий архів > 50 МБ, без авто-сканування)";
            }
            else
            {
                var scan = await _scanner.ScanUploadedFileAsync(_context, modFile, isImage: false);
                if (!scan.IsClean)
                {
                    return BadRequest(new
                    {
                        message = $"Перевірка безпеки відхилила файл: {scan.Details}",
                        scanStatus = scan.Status,
                        sha256 = scan.Sha256
                    });
                }
                fileSha256 = scan.Sha256;
                scanStatus = scan.Status;
                scanDetails = $"{scan.Details} ({scan.ScannerEngine})";
            }

            string coverUrl = string.Empty;
            string? savedCoverPath = null;
            string? savedModPath = null;

            try
            {
                if (coverFile != null && coverFile.Length > 0)
                {
                    if (coverFile.Length > MaxCoverBytes)
                        return BadRequest(new { message = "Обкладинка завелика (макс. 10 МБ)" });

                    string extImg = Path.GetExtension(coverFile.FileName ?? string.Empty).ToLowerInvariant();
                    if (!new[] { ".jpg", ".jpeg", ".png", ".webp", ".gif" }.Contains(extImg))
                        return BadRequest(new { message = "Обкладинка має бути у форматі JPG, PNG, WEBP або GIF" });

                    if (!isAdmin)
                    {
                        var imgScan = await _scanner.ScanUploadedFileAsync(_context, coverFile, isImage: true);
                        if (!imgScan.IsClean)
                            return BadRequest(new { message = $"Обкладинку відхилено перевіркою безпеки: {imgScan.Details}" });
                    }
                    else
                    {
                        byte[] hdr = new byte[12];
                        int read;
                        await using (var ps = coverFile.OpenReadStream())
                            read = await ps.ReadAsync(hdr.AsMemory(0, hdr.Length), ct);
                        if (!MatchesImageMagicBytes(extImg, hdr, read))
                            return BadRequest(new { message = "Файл обкладинки пошкоджений або не відповідає формату зображення" });
                    }

                    string imgDir = _storage.GetUploadsSubDir();
                    string imgName = $"modcov_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..8]}{extImg}";
                    savedCoverPath = Path.Combine(imgDir, imgName);
                    await using (var fs = new FileStream(savedCoverPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                        await coverFile.CopyToAsync(fs, ct);
                    coverUrl = $"/uploads/{imgName}";
                }

                string modsDir = _storage.GetUploadsSubDir("mods");
                string safeExt = Path.GetExtension(modFile.FileName ?? string.Empty).ToLowerInvariant();
                if (string.IsNullOrEmpty(safeExt)) safeExt = ".zip";
                string storedName = $"mod_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..8]}{safeExt}";
                savedModPath = Path.Combine(modsDir, storedName);

                await using (var fs = new FileStream(savedModPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    await modFile.CopyToAsync(fs, ct);

                var mod = new GameMod
                {
                    AuthorUserId = caller.Id,
                    AuthorName = caller.Username,
                    IsOfficial = isAdmin,
                    Title = ClampText(title, 120),
                    GameName = ClampText(gameName, 80),
                    Category = ClampText(category, 60, "Геймплей"),
                    ModVersion = ClampText(modVersion, 32, "1.0"),
                    GameVersion = ClampText(gameVersion, 40, "Актуальна"),
                    Description = ClampText(description, 4000),
                    InstallGuide = ClampText(installGuide, 3000),
                    SourceUrl = cleanSourceUrl,
                    LicenseInfo = ClampText(licenseInfo, 140, "Авторська робота / Вільне поширення"),
                    Price = isAdmin ? Math.Round(price, 2) : 0m,
                    CoverUrl = coverUrl,
                    FilePath = $"/uploads/mods/{storedName}",
                    FileName = ClampText(Path.GetFileName(modFile.FileName), 160, storedName),
                    FileSizeBytes = modFile.Length,
                    FileSha256 = fileSha256,
                    ScanStatus = scanStatus,
                    ScanDetails = ClampText(scanDetails, 300),
                    ScannedAt = DateTime.UtcNow,
                    IsApproved = isAdmin,
                    CreatedAt = DateTime.UtcNow
                };

                _context.GameMods.Add(mod);
                await _context.SaveChangesAsync(ct);

                _telegram.SendInBackground(
                    $"<b>{(isAdmin ? "Новий мод на сайті" : "Мод очікує модерації")}</b>\nНазва: {WebUtility.HtmlEncode(mod.Title)}\nГра: {WebUtility.HtmlEncode(mod.GameName)}\nАвтор: {WebUtility.HtmlEncode(mod.AuthorName)} ({(isAdmin ? "Адмін" : scanStatus)})");

                string pubMsg = isAdmin
                    ? "Мод опубліковано адміністратором"
                    : (scanStatus == "VerifiedVT"
                        ? "Файл пройшов локальну перевірку та VirusTotal і надіслано на модерацію перед публікацією"
                        : "Файл пройшов локальну перевірку (сигнатури + SHA-256) і надіслано на модерацію перед публікацією");

                return Ok(new
                {
                    message = pubMsg,
                    modId = mod.Id,
                    isApproved = mod.IsApproved,
                    scanDetails = mod.ScanDetails,
                    sha256 = mod.FileSha256
                });
            }
            catch
            {
                TryDeleteFileQuietly(savedModPath);
                TryDeleteFileQuietly(savedCoverPath);
                throw;
            }
        }

        [HttpPost("{id}/buy")]
        public async Task<IActionResult> BuyMod(int id, CancellationToken ct)
        {
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || decision.IsBanned)
                return StatusCode(403, new { message = "Потрібна авторизація" });

            var mod = await _context.GameMods.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, ct);
            if (mod == null || (!mod.IsApproved && !decision.CanAccessAdmin))
                return NotFound(new { message = "Мод не знайдено" });

            if (mod.Price <= 0 || mod.AuthorUserId == caller.Id)
                return Ok(new { message = "Доступ уже відкритий" });

            bool already = await _context.ModPurchases.AnyAsync(p => p.UserId == caller.Id && p.ModId == id, ct);
            if (!already)
            {
                _context.ModPurchases.Add(new ModPurchase
                {
                    UserId = caller.Id,
                    ModId = id,
                    PaidAmount = mod.Price,
                    PurchasedAt = DateTime.UtcNow
                });
                await _context.SaveChangesAsync(ct);
            }

            return Ok(new { message = $"Доступ до «{mod.Title}» відкрито" });
        }

        [HttpGet("{id}/download")]
        public async Task<IActionResult> DownloadMod(int id, CancellationToken ct)
        {
            var mod = await _context.GameMods.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, ct);
            if (mod == null) return NotFound(new { message = "Мод не знайдено" });

            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller != null && decision != null && decision.IsBanned)
                return StatusCode(403, new { message = "Доступ обмежено" });

            if (!mod.IsApproved && decision?.CanAccessAdmin != true)
                return StatusCode(403, new { message = "Файл ще проходить перевірку" });

            if (mod.Price > 0)
            {
                int authId = caller?.Id ?? 0;
                bool allowed = decision?.CanAccessAdmin == true ||
                               (authId > 0 && (mod.AuthorUserId == authId ||
                               await _context.ModPurchases.AnyAsync(p => p.UserId == authId && p.ModId == id, ct)));
                if (!allowed)
                    return StatusCode(403, new { message = "Цей мод платний — увійдіть в акаунт або придбайте доступ" });
            }

            string? fullPath = _storage.ResolvePublicUploadPath(mod.FilePath);
            if (string.IsNullOrEmpty(fullPath) || !System.IO.File.Exists(fullPath))
                return NotFound(new { message = "Файл не знайдено на сервері" });

            // Atomic SQL increment (no lost updates on concurrent downloads)
            await _context.GameMods
                .Where(m => m.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.DownloadsCount, m => m.DownloadsCount + 1), ct);

            Response.Headers["X-Content-Type-Options"] = "nosniff";
            string safeDownloadName = Path.GetFileName(string.IsNullOrWhiteSpace(mod.FileName) ? Path.GetFileName(fullPath) : mod.FileName);
            return PhysicalFile(Path.GetFullPath(fullPath), "application/octet-stream", safeDownloadName, enableRangeProcessing: true);
        }

        [HttpPost("{id}/report")]
        public async Task<IActionResult> ReportMod(int id, [FromBody] ReportModRequest? req, CancellationToken ct)
        {
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller != null && decision != null && decision.IsBanned)
                return StatusCode(403, new { message = "Доступ обмежено адміністратором" });

            var mod = await _context.GameMods.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, ct);
            if (mod == null) return NotFound(new { message = "Мод не знайдено" });

            string reason = (req?.Reason ?? string.Empty).Trim();
            if (reason.Length < 5)
                return BadRequest(new { message = "Опишіть проблему детальніше (від 5 символів)" });
            if (reason.Length > 500) reason = reason[..500];

            string ip = GetClientIp();
            string cooldownKey = $"{ip}:{id}";
            var now = DateTime.UtcNow;

            if (ReportCooldowns.Count > 2000)
            {
                foreach (var kv in ReportCooldowns)
                {
                    if ((now - kv.Value).TotalMinutes > 10)
                        ReportCooldowns.TryRemove(kv.Key, out _);
                }
            }

            if (ReportCooldowns.TryGetValue(cooldownKey, out var lastSent) && (now - lastSent).TotalMinutes < 10)
                return StatusCode(429, new { message = "Ви вже надсилали скаргу на цей мод. Зачекайте кілька хвилин." });

            ReportCooldowns[cooldownKey] = now;

            string reporter = caller != null ? $"{caller.Username} (ID {caller.Id})" : $"Гість ({ip})";

            _telegram.SendInBackground(
                $"🚩 <b>Скарга на мод</b>\n" +
                $"Мод: <b>{WebUtility.HtmlEncode(mod.Title)}</b> (ID {mod.Id}, {WebUtility.HtmlEncode(mod.GameName)})\n" +
                $"Від: {WebUtility.HtmlEncode(reporter)}\n" +
                $"Причина: {WebUtility.HtmlEncode(reason)}");

            return Ok(new { message = "Скаргу надіслано адміністратору. Дякуємо за перевірку!" });
        }

        [HttpPost("{id}/approve")]
        public async Task<IActionResult> ApproveMod(int id, CancellationToken ct)
        {
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || decision.IsBanned || !decision.CanAccessAdmin)
                return StatusCode(403, new { message = "Доступ лише для адміністраторів" });

            var mod = await _context.GameMods.FindAsync(new object[] { id }, ct);
            if (mod == null) return NotFound(new { message = "Мод не знайдено" });

            mod.IsApproved = true;
            await _context.SaveChangesAsync(ct);
            await _audit.RecordAsync(_context, Request, caller, "ApproveMod", $"{mod.Title} (#{mod.Id})");

            return Ok(new { message = $"Мод «{mod.Title}» схвалено та опубліковано у каталозі" });
        }

        [HttpDelete("{id}")]
        public async Task<IActionResult> DeleteMod(int id, CancellationToken ct)
        {
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || decision.IsBanned) return StatusCode(403);

            var mod = await _context.GameMods.FindAsync(new object[] { id }, ct);
            if (mod == null) return NotFound();

            if (!decision.CanAccessAdmin && mod.AuthorUserId != caller.Id)
                return StatusCode(403, new { message = "Немає прав на видалення" });

            string? modFilePath = _storage.ResolvePublicUploadPath(mod.FilePath);
            string? coverFilePath = _storage.ResolvePublicUploadPath(mod.CoverUrl);

            var revs = await _context.ModReviews.Where(r => r.ModId == id).ToListAsync(ct);
            if (revs.Count > 0) _context.ModReviews.RemoveRange(revs);

            var purchases = await _context.ModPurchases.Where(p => p.ModId == id).ToListAsync(ct);
            if (purchases.Count > 0) _context.ModPurchases.RemoveRange(purchases);

            _context.GameMods.Remove(mod);
            await _context.SaveChangesAsync(ct);

            TryDeleteFileQuietly(modFilePath);
            TryDeleteFileQuietly(coverFilePath);

            return Ok(new { message = "Мод видалено" });
        }

        private static string ClampText(string? raw, int maxLen, string fallback = "")
        {
            string clean = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(clean)) return fallback;
            return clean.Length > maxLen ? clean[..maxLen] : clean;
        }

        private static bool IsSafeOptionalHttpUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return true;
            if (url.Length > MaxUrlChars) return false;
            return Uri.TryCreate(url, UriKind.Absolute, out var u) &&
                   (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);
        }

        private static bool MatchesImageMagicBytes(string ext, byte[] h, int len)
        {
            if (len < 4) return false;
            return ext switch
            {
                ".jpg" or ".jpeg" => h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF,
                ".png" => len >= 8 && h[0] == 0x89 && h[1] == 0x50 && h[2] == 0x4E && h[3] == 0x47,
                ".gif" => h[0] == 'G' && h[1] == 'I' && h[2] == 'F' && h[3] == '8',
                ".webp" => len >= 12 && h[0] == 'R' && h[1] == 'I' && h[2] == 'F' && h[3] == 'F' &&
                           h[8] == 'W' && h[9] == 'E' && h[10] == 'B' && h[11] == 'P',
                _ => false
            };
        }

        private static void TryDeleteFileQuietly(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                if (System.IO.File.Exists(path))
                    System.IO.File.Delete(path);
            }
            catch { }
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
    }
}
