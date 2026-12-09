using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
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
        private readonly AppDbContext _context;
        private readonly AccessControlService _access;
        private readonly FileSecurityService _scanner;
        private readonly TelegramNotifyService _telegram;
        private readonly StoragePathsService _storage;
        private readonly FeatureFlagService _features;

        public ModsController(
            AppDbContext context,
            AccessControlService access,
            FileSecurityService scanner,
            TelegramNotifyService telegram,
            StoragePathsService storage,
            FeatureFlagService features)
        {
            _context = context;
            _access = access;
            _scanner = scanner;
            _telegram = telegram;
            _storage = storage;
            _features = features;
        }

        public class AddModReviewRequest
        {
            public int Rating { get; set; } = 5;
            public string Comment { get; set; } = string.Empty;
        }

        private static async Task<string> ComputeSha256Async(IFormFile file)
        {
            using var sha = SHA256.Create();
            using var stream = file.OpenReadStream();
            var hash = await sha.ComputeHashAsync(stream);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        [HttpGet]
        public async Task<IActionResult> GetMods(
            [FromQuery] string? search = null,
            [FromQuery] string? game = null,
            [FromQuery] string? category = null,
            [FromQuery] string? priceFilter = null,
            [FromQuery] int userId = 0,
            [FromQuery] bool includePending = false)
        {
            var (caller, callerDecision) = await _access.ResolveCallerAsync(_context, Request);
            bool callerAdmin = callerDecision?.CanAccessAdmin == true;
            int authUserId = (caller != null && callerDecision != null && !callerDecision.IsBanned) ? caller.Id : 0;
            var query = _context.GameMods.AsNoTracking().AsQueryable();

            if (!includePending || !callerAdmin)
                query = query.Where(m => m.IsApproved);

            var list = await query.OrderByDescending(m => m.IsOfficial).ThenByDescending(m => m.CreatedAt).ToListAsync();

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

            var purchasedIds = authUserId > 0
                ? (await _context.ModPurchases.AsNoTracking().Where(p => p.UserId == authUserId).Select(p => p.ModId).ToListAsync()).ToHashSet()
                : new HashSet<int>();

            var reviewsByMod = await _context.ModReviews.AsNoTracking()
                .GroupBy(r => r.ModId)
                .Select(g => new { ModId = g.Key, Count = g.Count(), Avg = Math.Round(g.Average(x => (double)x.Rating), 1) })
                .ToDictionaryAsync(x => x.ModId, x => new { x.Count, x.Avg });

            return Ok(list.Select(m =>
            {
                reviewsByMod.TryGetValue(m.Id, out var rstat);
                return new
                {
                    m.Id, m.AuthorUserId, m.AuthorName, m.IsOfficial,
                    m.Title, m.GameName, m.Category, m.ModVersion, m.GameVersion,
                    m.Description, m.InstallGuide, m.SourceUrl, m.LicenseInfo, m.Price, m.CoverUrl,
                    m.FileName, m.FileSizeBytes, m.FileSha256, m.ScanStatus, m.ScanDetails, m.ScannedAt,
                    m.DownloadsCount, m.IsApproved, m.CreatedAt,
                    reviewsCount = rstat?.Count ?? 0,
                    avgRating = rstat?.Avg ?? 0.0,
                    hasFile = !string.IsNullOrWhiteSpace(m.FilePath),
                    isOwned = m.Price <= 0 || (authUserId > 0 && (m.AuthorUserId == authUserId || purchasedIds.Contains(m.Id))) || callerAdmin
                };
            }));
        }

        [HttpGet("{id}/reviews")]
        public async Task<IActionResult> GetReviews(int id)
        {
            var list = await _context.ModReviews.AsNoTracking()
                .Where(r => r.ModId == id)
                .OrderByDescending(r => r.CreatedAt)
                .ToListAsync();
            return Ok(list);
        }

        [HttpPost("{id}/reviews")]
        public async Task<IActionResult> AddReview(int id, [FromBody] AddModReviewRequest req)
        {
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || decision.IsBanned)
                return StatusCode(403, new { message = "Потрібна авторизація" });

            if (!await _context.GameMods.AnyAsync(m => m.Id == id))
                return NotFound(new { message = "Мод не знайдено" });

            if (req == null || string.IsNullOrWhiteSpace(req.Comment))
                return BadRequest(new { message = "Напишіть текст коментаря" });

            var review = new ModReview
            {
                ModId = id,
                UserId = caller.Id,
                AuthorName = caller.Username,
                Rating = Math.Clamp(req.Rating, 1, 5),
                Comment = req.Comment.Trim(),
                CreatedAt = DateTime.Now
            };
            _context.ModReviews.Add(review);
            await _context.SaveChangesAsync();
            return Ok(new { message = "Відгук додано", review });
        }

        [HttpPost("upload")]
        [RequestSizeLimit(210 * 1024 * 1024)]
        public async Task<IActionResult> UploadMod(
            [FromForm] string title,
            [FromForm] string gameName,
            [FromForm] string category,
            [FromForm] string modVersion,
            [FromForm] string gameVersion,
            [FromForm] decimal price,
            [FromForm] string description,
            [FromForm] string installGuide,
            [FromForm] string? sourceUrl,
            [FromForm] string? licenseInfo,
            IFormFile? modFile,
            IFormFile? coverFile)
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

            bool isAdmin = decision.CanAccessAdmin;
            if (!isAdmin && !await _features.IsEnabledAsync(_context, "ModsUpload"))
                return StatusCode(403, new { message = "Завантаження модів користувачами тимчасово вимкнено адміністратором." });

            string fileSha256;
            string scanStatus;
            string scanDetails;

            if (!isAdmin && modFile.Length > 50L * 1024 * 1024)
                return BadRequest(new { message = "Максимальний розмір файлу для користувачів — 50 МБ" });

            if (isAdmin && modFile.Length > 50L * 1024 * 1024)
            {
                fileSha256 = await ComputeSha256Async(modFile);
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
            if (coverFile != null && coverFile.Length > 0)
            {
                if (!isAdmin)
                {
                    var imgScan = await _scanner.ScanUploadedFileAsync(_context, coverFile, isImage: true);
                    if (!imgScan.IsClean)
                        return BadRequest(new { message = $"Обкладинку відхилено перевіркою безпеки: {imgScan.Details}" });
                }

                string extImg = Path.GetExtension(coverFile.FileName).ToLowerInvariant();
                if (!new[] { ".jpg", ".jpeg", ".png", ".webp", ".gif" }.Contains(extImg))
                    return BadRequest(new { message = "Обкладинка має бути у форматі JPG, PNG або WEBP" });

                string imgDir = _storage.GetUploadsSubDir();
                string imgName = $"modcov_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..6]}{extImg}";
                using (var fs = new FileStream(Path.Combine(imgDir, imgName), FileMode.Create))
                    await coverFile.CopyToAsync(fs);
                coverUrl = $"/uploads/{imgName}";
            }

            string modsDir = _storage.GetUploadsSubDir("mods");
            string safeExt = Path.GetExtension(modFile.FileName).ToLowerInvariant();
            if (string.IsNullOrEmpty(safeExt)) safeExt = ".zip";
            string storedName = $"mod_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..8]}{safeExt}";
            using (var fs = new FileStream(Path.Combine(modsDir, storedName), FileMode.Create))
                await modFile.CopyToAsync(fs);

            var mod = new GameMod
            {
                AuthorUserId = caller.Id,
                AuthorName = caller.Username,
                IsOfficial = isAdmin,
                Title = title.Trim(),
                GameName = gameName.Trim(),
                Category = string.IsNullOrWhiteSpace(category) ? "Геймплей" : category.Trim(),
                ModVersion = string.IsNullOrWhiteSpace(modVersion) ? "1.0" : modVersion.Trim(),
                GameVersion = string.IsNullOrWhiteSpace(gameVersion) ? "Актуальна" : gameVersion.Trim(),
                Description = (description ?? string.Empty).Trim(),
                InstallGuide = (installGuide ?? string.Empty).Trim(),
                SourceUrl = (sourceUrl ?? string.Empty).Trim(),
                LicenseInfo = string.IsNullOrWhiteSpace(licenseInfo) ? "Авторська робота / Вільне поширення" : licenseInfo.Trim(),
                Price = Math.Round(price, 2),
                CoverUrl = coverUrl,
                FilePath = $"/uploads/mods/{storedName}",
                FileName = Path.GetFileName(modFile.FileName),
                FileSizeBytes = modFile.Length,
                FileSha256 = fileSha256,
                ScanStatus = scanStatus,
                ScanDetails = scanDetails,
                ScannedAt = DateTime.Now,
                IsApproved = true,
                CreatedAt = DateTime.Now
            };

            _context.GameMods.Add(mod);
            await _context.SaveChangesAsync();

            _telegram.SendInBackground(
                $"<b>Новий мод на сайті</b>\nНазва: {WebUtility.HtmlEncode(mod.Title)}\nГра: {WebUtility.HtmlEncode(mod.GameName)}\nАвтор: {WebUtility.HtmlEncode(mod.AuthorName)} ({(isAdmin ? "Адмін" : "Перевірено AV")})");

            return Ok(new
            {
                message = scanStatus == "VerifiedVT" ? "Файл пройшов локальну перевірку та VirusTotal і опублікований" : (scanStatus == "Admin" ? "Мод опубліковано адміністратором" : "Файл пройшов локальну перевірку безпеки (сигнатури + SHA-256) і опублікований"),
                modId = mod.Id,
                scanDetails = mod.ScanDetails,
                sha256 = mod.FileSha256
            });
        }

        [HttpPost("{id}/buy")]
        public async Task<IActionResult> BuyMod(int id)
        {
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || decision.IsBanned)
                return StatusCode(403, new { message = "Потрібна авторизація" });

            var mod = await _context.GameMods.FindAsync(id);
            if (mod == null) return NotFound(new { message = "Мод не знайдено" });

            if (mod.Price <= 0 || mod.AuthorUserId == caller.Id)
                return Ok(new { message = "Доступ уже відкритий" });

            bool already = await _context.ModPurchases.AnyAsync(p => p.UserId == caller.Id && p.ModId == id);
            if (!already)
            {
                _context.ModPurchases.Add(new ModPurchase { UserId = caller.Id, ModId = id, PaidAmount = mod.Price, PurchasedAt = DateTime.Now });
                await _context.SaveChangesAsync();
            }

            return Ok(new { message = $"Доступ до «{mod.Title}» відкрито" });
        }

        [HttpGet("{id}/download")]
        public async Task<IActionResult> DownloadMod(int id)
        {
            var mod = await _context.GameMods.FindAsync(id);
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
                               await _context.ModPurchases.AnyAsync(p => p.UserId == authId && p.ModId == id)));
                if (!allowed)
                    return StatusCode(403, new { message = "Цей мод платний — увійдіть в акаунт або придбайте доступ" });
            }

            string? fullPath = _storage.ResolvePublicUploadPath(mod.FilePath);
            if (string.IsNullOrEmpty(fullPath) || !System.IO.File.Exists(fullPath))
                return NotFound(new { message = "Файл не знайдено на сервері" });

            mod.DownloadsCount++;
            await _context.SaveChangesAsync();

            Response.Headers["X-Content-Type-Options"] = "nosniff";
            string safeDownloadName = Path.GetFileName(string.IsNullOrWhiteSpace(mod.FileName) ? Path.GetFileName(fullPath) : mod.FileName);
            return PhysicalFile(Path.GetFullPath(fullPath), "application/octet-stream", safeDownloadName, enableRangeProcessing: true);
        }

        
        public class ReportModRequest
        {
            public string Reason { get; set; } = string.Empty;
        }

        [HttpPost("{id}/report")]
        public async Task<IActionResult> ReportMod(int id, [FromBody] ReportModRequest req)
        {
            var mod = await _context.GameMods.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id);
            if (mod == null) return NotFound(new { message = "Мод не знайдено" });

            string reason = (req?.Reason ?? string.Empty).Trim();
            if (reason.Length < 5)
                return BadRequest(new { message = "Опишіть проблему детальніше (від 5 символів)" });
            if (reason.Length > 500) reason = reason[..500];

            var (caller, _) = await _access.ResolveCallerAsync(_context, Request);
            string reporter = caller != null ? $"{caller.Username} (ID {caller.Id})" : "Гість";

            _telegram.SendInBackground(
                $"🚩 <b>Скарга на мод</b>\n" +
                $"Мод: <b>{WebUtility.HtmlEncode(mod.Title)}</b> (ID {mod.Id}, {WebUtility.HtmlEncode(mod.GameName)})\n" +
                $"Від: {WebUtility.HtmlEncode(reporter)}\n" +
                $"Причина: {WebUtility.HtmlEncode(reason)}");

            return Ok(new { message = "Скаргу надіслано адміністратору. Дякуємо за перевірку!" });
        }

        [HttpDelete("{id}")]
        public async Task<IActionResult> DeleteMod(int id)
        {
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || decision.IsBanned) return StatusCode(403);

            var mod = await _context.GameMods.FindAsync(id);
            if (mod == null) return NotFound();

            if (!decision.CanAccessAdmin && mod.AuthorUserId != caller.Id)
                return StatusCode(403, new { message = "Немає прав на видалення" });

            string? fullPath = _storage.ResolvePublicUploadPath(mod.FilePath);
            if (!string.IsNullOrEmpty(fullPath) && System.IO.File.Exists(fullPath))
                System.IO.File.Delete(fullPath);

            var revs = await _context.ModReviews.Where(r => r.ModId == id).ToListAsync();
            if (revs.Any()) _context.ModReviews.RemoveRange(revs);

            _context.GameMods.Remove(mod);
            await _context.SaveChangesAsync();
            return Ok(new { message = "Мод видалено" });
        }
    }
}
