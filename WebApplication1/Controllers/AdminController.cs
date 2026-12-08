using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WebApplication1.Data;
using WebApplication1.Models;
using WebApplication1.Services;

namespace WebApplication1.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class AdminController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly AccessControlService _access;
        private readonly TelegramNotifyService _telegram;
        private readonly DdosProtectionService _ddos;
        private readonly StoragePathsService _storage;
        private readonly AuditLogService _audit;
        private readonly FeatureFlagService _features;

        public AdminController(
            AppDbContext context,
            AccessControlService access,
            TelegramNotifyService telegram,
            DdosProtectionService ddos,
            StoragePathsService storage,
            AuditLogService audit,
            FeatureFlagService features)
        {
            _context = context;
            _access = access;
            _telegram = telegram;
            _ddos = ddos;
            _storage = storage;
            _audit = audit;
            _features = features;
        }

        public class UpdateUserAccessRequest
        {
            public bool CanAccessAdmin { get; set; }
            public bool? CanAccessBuilder3D { get; set; }
            public bool IsBanned { get; set; }
        }

        public class BuilderAccessToggleRequest
        {
            public bool CanAccessBuilder3D { get; set; }
        }

        public class DecideRequestBody
        {
            public bool Approve { get; set; }
        }

        public class CreateRuleRequest
        {
            public string Identifier { get; set; } = string.Empty;
            public bool AllowAdmin { get; set; }
            public bool AllowBuilder3D { get; set; }
            public bool BlockSite { get; set; }
            public string Note { get; set; } = string.Empty;
        }

        public class TelegramSettingsRequest
        {
            public string BotToken { get; set; } = string.Empty;
            public string ChatId { get; set; } = string.Empty;
        }

        public class SecurityConfigRequest
        {
            public bool Enabled { get; set; } = true;
            public int MaxGeneralPerMinute { get; set; } = 150;
            public int MaxAuthPerMinute { get; set; } = 15;
            public int FloodBanThreshold { get; set; } = 260;
            public int AutoBanMinutes { get; set; } = 10;
            public string VirusTotalApiKey { get; set; } = string.Empty;
        }

        public class IpBlockRequest
        {
            public string Ip { get; set; } = string.Empty;
            public string Reason { get; set; } = string.Empty;
        }

        [HttpGet("users")]
        public async Task<IActionResult> GetUsers()
        {
            if (!await _access.IsCallerAdminAsync(_context, Request))
                return StatusCode(403, new { message = "Доступ лише для адміністраторів" });

            var users = await _context.Users.AsNoTracking().OrderBy(u => u.Id).ToListAsync();
            var result = new List<object>();

            foreach (var u in users)
            {
                var d = await _access.EvaluateUserAsync(_context, u);
                result.Add(new
                {
                    u.Id, u.Username, u.Email,
                    phone = string.IsNullOrEmpty(u.Phone) ? "" : "+" + u.Phone,
                    effectiveRole = d.EffectiveRole,
                    isOwner = d.IsOwner,
                    canAccessAdmin = d.CanAccessAdmin,
                    canAccessBuilder3D = d.CanAccessBuilder3D,
                    isBanned = d.IsBanned,
                    u.CreatedAt
                });
            }
            return Ok(result);
        }

        [HttpPut("users/{id}/access")]
        public async Task<IActionResult> UpdateUserAccess(int id, [FromBody] UpdateUserAccessRequest req)
        {
            var (_, callerDecision) = await _access.ResolveCallerAsync(_context, Request);
            if (callerDecision == null || callerDecision.IsBanned || !callerDecision.CanAccessAdmin)
                return StatusCode(403, new { message = "Доступ заборонено" });

            var target = await _context.Users.FindAsync(id);
            if (target == null) return NotFound();
            if (string.Equals(target.Role, "Owner", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { message = "Права власника не можна змінити" });

            target.IsBanned = req.IsBanned;
            target.CanAccessAdmin = !req.IsBanned && req.CanAccessAdmin;
            target.Role = target.CanAccessAdmin ? "Admin" : "User";

            if (req.CanAccessBuilder3D.HasValue)
            {
                if (!callerDecision.IsOwner)
                    return StatusCode(403, new { message = "Доступ до 3D-конструктора може видавати лише власник сайту" });
                target.CanAccessBuilder3D = !req.IsBanned && req.CanAccessBuilder3D.Value;
            }

            await _context.SaveChangesAsync();
            return Ok(new { message = $"Права для «{target.Username}» оновлено" });
        }


        [HttpDelete("users/{id}")]
        public async Task<IActionResult> DeleteUser(int id)
        {
            if (!await _access.IsCallerOwnerAsync(_context, Request))
                return StatusCode(403, new { message = "Видаляти акаунти може лише власник сайту (Owner)" });

            var target = await _context.Users.FindAsync(id);
            if (target == null) return NotFound(new { message = "Користувача не знайдено" });

            if (string.Equals(target.Role, "Owner", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { message = "Неможливо видалити акаунт власника" });

            // Clean up dependent user records so email and phone are completely freed
            var calcs = await _context.CalculationHistories.Where(h => h.UserId == id).ToListAsync();
            if (calcs.Any()) _context.CalculationHistories.RemoveRange(calcs);

            var wl = await _context.UserWatchlists.Where(w => w.UserId == id).ToListAsync();
            if (wl.Any()) _context.UserWatchlists.RemoveRange(wl);

            var wp = await _context.WatchProgresses.Where(p => p.UserId == id).ToListAsync();
            if (wp.Any()) _context.WatchProgresses.RemoveRange(wp);

            _context.Users.Remove(target);
            await _context.SaveChangesAsync();

            return Ok(new { message = $"Акаунт «{target.Username}» ({target.Email}) видалено. Номер телефону та пошта вільні." });
        }

        // Strict Owner-only endpoint to grant or revoke 3D Cake Constructor access
        [HttpPut("users/{id}/builder-access")]
        public async Task<IActionResult> SetBuilder3DAccess(int id, [FromBody] BuilderAccessToggleRequest req)
        {
            if (!await _access.IsCallerOwnerAsync(_context, Request))
                return StatusCode(403, new { message = "Доступ до 3D-конструктора може видавати лише власник (Owner)" });

            var target = await _context.Users.FindAsync(id);
            if (target == null) return NotFound(new { message = "Користувача не знайдено" });
            if (string.Equals(target.Role, "Owner", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { message = "Власник завжди має доступ" });

            target.CanAccessBuilder3D = req.CanAccessBuilder3D;
            await _context.SaveChangesAsync();
            return Ok(new
            {
                message = target.CanAccessBuilder3D
                    ? $"Користувачу «{target.Username}» відкрито 3D-конструктор тортів"
                    : $"У «{target.Username}» відкликано доступ до 3D-конструктора"
            });
        }

        [HttpGet("rules")]
        public async Task<IActionResult> GetRules()
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            return Ok(await _context.AccessRules.AsNoTracking().OrderByDescending(r => r.CreatedAt).ToListAsync());
        }

        [HttpPost("rules")]
        public async Task<IActionResult> UpsertRule([FromBody] CreateRuleRequest req)
        {
            var (_, callerDecision) = await _access.ResolveCallerAsync(_context, Request);
            if (callerDecision == null || callerDecision.IsBanned || !callerDecision.CanAccessAdmin)
                return StatusCode(403);

            if (req == null || string.IsNullOrWhiteSpace(req.Identifier))
                return BadRequest(new { message = "Вкажіть Email або телефон" });

            if (req.AllowBuilder3D && !callerDecision.IsOwner)
                return StatusCode(403, new { message = "Дозволяти 3D-конструктор у правилах може лише власник сайту" });

            string normalized, type;
            if (req.Identifier.Contains('@'))
            {
                normalized = AccessControlService.NormalizeEmail(req.Identifier);
                type = "Email";
                if (!normalized.Contains('.')) return BadRequest(new { message = "Некоректний Email" });
            }
            else
            {
                if (!PhoneValidationService.TryValidateUkrainianPhone(req.Identifier, out normalized, out _, out string phoneErr))
                    return BadRequest(new { message = phoneErr });
                type = "Phone";
            }

            var owner = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Role == "Owner");
            if (owner != null && req.BlockSite &&
                ((type == "Email" && AccessControlService.NormalizeEmail(owner.Email) == normalized) ||
                 (type == "Phone" && !string.IsNullOrEmpty(owner.Phone) && AccessControlService.NormalizePhone(owner.Phone) == normalized)))
                return BadRequest(new { message = "Неможливо заблокувати контакти власника" });

            var existing = await _context.AccessRules.FirstOrDefaultAsync(r => r.Identifier == normalized && r.IdentifierType == type);
            if (existing != null)
            {
                existing.AllowAdmin = !req.BlockSite && req.AllowAdmin;
                if (callerDecision.IsOwner) existing.AllowBuilder3D = !req.BlockSite && req.AllowBuilder3D;
                existing.BlockSite = req.BlockSite;
                existing.Note = (req.Note ?? string.Empty).Trim();
            }
            else
            {
                _context.AccessRules.Add(new AccessRule
                {
                    Identifier = normalized, IdentifierType = type,
                    AllowAdmin = !req.BlockSite && req.AllowAdmin,
                    AllowBuilder3D = callerDecision.IsOwner && !req.BlockSite && req.AllowBuilder3D,
                    BlockSite = req.BlockSite, Note = (req.Note ?? string.Empty).Trim(),
                    CreatedAt = DateTime.Now
                });
            }

            var matched = await _context.Users.Where(u => u.Role != "Owner" &&
                ((type == "Email" && u.Email.ToLower() == normalized) || (type == "Phone" && u.Phone == normalized))).ToListAsync();
            foreach (var u in matched)
            {
                u.IsBanned = req.BlockSite;
                u.CanAccessAdmin = !req.BlockSite && req.AllowAdmin;
                if (callerDecision.IsOwner) u.CanAccessBuilder3D = !req.BlockSite && req.AllowBuilder3D;
                u.Role = u.CanAccessAdmin ? "Admin" : "User";
            }

            await _context.SaveChangesAsync();
            return Ok(new { message = $"Правило для {normalized} збережено" });
        }

        [HttpDelete("rules/{id}")]
        public async Task<IActionResult> DeleteRule(int id)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var r = await _context.AccessRules.FindAsync(id);
            if (r == null) return NotFound();
            string ruleInfo = $"{r.IdentifierType}: {r.Identifier}";
            _context.AccessRules.Remove(r);
            await _context.SaveChangesAsync();
            var (actor, _) = await _access.ResolveCallerAsync(_context, Request);
            await _audit.RecordAsync(_context, Request, actor, "DeleteAccessRule", ruleInfo);
            return Ok(new { message = "Правило видалено" });
        }

        [HttpGet("telegram")]
        public async Task<IActionResult> GetTelegramSettings()
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var dict = await _context.AppSettings.AsNoTracking()
                .Where(s => s.Key == "TelegramBotToken" || s.Key == "TelegramChatId")
                .ToDictionaryAsync(s => s.Key, s => s.Value);
            dict.TryGetValue("TelegramBotToken", out string? t);
            dict.TryGetValue("TelegramChatId", out string? c);
            return Ok(new { botToken = t ?? "", chatId = c ?? "" });
        }

        [HttpPost("telegram")]
        public async Task<IActionResult> SaveTelegramSettings([FromBody] TelegramSettingsRequest req)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            await UpsertSetting("TelegramBotToken", (req?.BotToken ?? "").Trim());
            await UpsertSetting("TelegramChatId", (req?.ChatId ?? "").Trim());
            await _context.SaveChangesAsync();
            return Ok(new { message = "Налаштування Telegram збережено" });
        }

        [HttpPost("telegram/test")]
        public async Task<IActionResult> TestTelegram()
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var (sent, info) = await _telegram.SendMessageAsync(_context, "<b>Terasa</b>\nТестове сповіщення працює коректно.");
            return sent ? Ok(new { message = info }) : BadRequest(new { message = info });
        }

        [HttpGet("security")]
        public async Task<IActionResult> GetSecurity()
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            string vtKey = (await _context.AppSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == "VirusTotalApiKey"))?.Value ?? "";
            return Ok(new
            {
                ddos = _ddos.GetSnapshot(),
                virusTotalConfigured = !string.IsNullOrWhiteSpace(vtKey),
                virusTotalApiKey = vtKey
            });
        }

        [HttpPost("security/config")]
        public async Task<IActionResult> SaveSecurityConfig([FromBody] SecurityConfigRequest req)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            if (req == null) return BadRequest();

            _ddos.Enabled = req.Enabled;
            _ddos.MaxGeneralPerMinute = Math.Clamp(req.MaxGeneralPerMinute, 20, 5000);
            _ddos.MaxAuthPerMinute = Math.Clamp(req.MaxAuthPerMinute, 3, 200);
            _ddos.FloodBanThresholdPerMinute = Math.Clamp(req.FloodBanThreshold, 40, 10000);
            _ddos.AutoBanMinutes = Math.Clamp(req.AutoBanMinutes, 1, 1440);

            await UpsertSetting("VirusTotalApiKey", (req.VirusTotalApiKey ?? "").Trim());
            await _context.SaveChangesAsync();
            var (actor, _) = await _access.ResolveCallerAsync(_context, Request);
            await _audit.RecordAsync(_context, Request, actor, "UpdateSecurityConfig", "DDoS/AV", $"Enabled={_ddos.Enabled}, MaxGen={_ddos.MaxGeneralPerMinute}");
            return Ok(new { message = "Налаштування безпеки збережено" });
        }

        [HttpPost("security/block-ip")]
        public async Task<IActionResult> BlockIp([FromBody] IpBlockRequest req)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            if (req == null || string.IsNullOrWhiteSpace(req.Ip)) return BadRequest(new { message = "Вкажіть IP" });
            _ddos.BlockIp(req.Ip, req.Reason);
            var (actor, _) = await _access.ResolveCallerAsync(_context, Request);
            await _audit.RecordAsync(_context, Request, actor, "BlockIP", req.Ip.Trim(), req.Reason ?? "");
            return Ok(new { message = $"IP {req.Ip.Trim()} додано в чорний список" });
        }

        [HttpPost("security/unblock-ip")]
        public async Task<IActionResult> UnblockIp([FromBody] IpBlockRequest req)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            if (req == null || string.IsNullOrWhiteSpace(req.Ip)) return BadRequest();
            _ddos.UnblockIp(req.Ip);
            var (actor, _) = await _access.ResolveCallerAsync(_context, Request);
            await _audit.RecordAsync(_context, Request, actor, "UnblockIP", req.Ip.Trim());
            return Ok(new { message = $"IP {req.Ip.Trim()} розблоковано" });
        }


        [HttpGet("storage-status")]
        public async Task<IActionResult> GetStorageStatus()
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            long dbBytes = System.IO.File.Exists(_storage.DbPath) ? new FileInfo(_storage.DbPath).Length : 0;
            int uploadFilesCount = Directory.Exists(_storage.UploadsRoot)
                ? Directory.EnumerateFiles(_storage.UploadsRoot, "*", SearchOption.AllDirectories).Count()
                : 0;

            return Ok(new
            {
                isPersistentCloudVolume = _storage.IsPersistentCloudVolume,
                persistentDataDir = _storage.PersistentDataDir ?? "Локальний режим (Visual Studio)",
                dbPath = _storage.DbPath,
                uploadsRoot = _storage.UploadsRoot,
                dbSizeBytes = dbBytes,
                uploadFilesCount
            });
        }

        [HttpGet("backup-db")]
        public async Task<IActionResult> DownloadDatabaseBackup()
        {
            if (!await _access.IsCallerOwnerAsync(_context, Request))
                return StatusCode(403, new { message = "Резервна копія бази доступна лише власнику (Owner)" });

            if (!System.IO.File.Exists(_storage.DbPath))
                return NotFound(new { message = "Файл бази даних не знайдено" });

            // Flush WAL cleanly before reading bytes
            try
            {
                var conn = _context.Database.GetDbConnection();
                if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                await cmd.ExecuteNonQueryAsync();
            }
            catch { }

            byte[] bytes;
            using (var fs = new FileStream(_storage.DbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var ms = new MemoryStream())
            {
                await fs.CopyToAsync(ms);
                bytes = ms.ToArray();
            }

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
            return File(bytes, "application/octet-stream", $"terasa_hub_backup_{stamp}.db");
        }


        public class SiteSettingsDto
        {
            public string SiteTitle { get; set; } = "Terasa";
            public string ConfectionerName { get; set; } = "Майстерня Terasa";
            public string ConfectionerPhone { get; set; } = string.Empty;
            public string ConfectionerTelegram { get; set; } = string.Empty;
            public string ConfectionerInstagram { get; set; } = string.Empty;
            public string ConfectionerHours { get; set; } = "Пн–Нд, 10:00–20:00";
            public int MinPrepDays { get; set; } = 6;
            public string PortfolioNote { get; set; } = "Усі торти виготовляються індивідуально під вашу дату.";
            public string TurnServerUrl { get; set; } = string.Empty;
            public string TurnUsername { get; set; } = string.Empty;
            public string TurnCredential { get; set; } = string.Empty;
        }

        
        [HttpGet("hub-stats")]
        public async Task<IActionResult> GetHubStats()
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            int usersCount = await _context.Users.CountAsync();
            int bannedCount = await _context.Users.CountAsync(u => u.IsBanned);
            int mediaCount = await _context.MediaItems.CountAsync();
            int modsCount = await _context.GameMods.CountAsync();
            int pendingMods = await _context.GameMods.CountAsync(m => !m.IsApproved);
            return Ok(new { usersCount, bannedCount, mediaCount, modsCount, pendingMods });
        }

        [HttpGet("site-settings")]
        public async Task<IActionResult> GetSiteSettings()
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var map = await _context.AppSettings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value);
            string Get(string k, string def = "") => map.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v : def;
            int minDays = int.TryParse(Get("MinPrepDays", "6"), out var d) ? Math.Clamp(d, 1, 30) : 6;

            return Ok(new SiteSettingsDto
            {
                SiteTitle = Get("SiteTitle", "Terasa"),
                ConfectionerName = Get("ConfectionerName", "Майстерня Terasa"),
                ConfectionerPhone = Get("ConfectionerPhone", ""),
                ConfectionerTelegram = Get("ConfectionerTelegram", ""),
                ConfectionerInstagram = Get("ConfectionerInstagram", ""),
                ConfectionerHours = Get("ConfectionerHours", "Пн–Нд, 10:00–20:00"),
                MinPrepDays = minDays,
                PortfolioNote = Get("PortfolioNote", "Усі торти виготовляються індивідуально під вашу дату."),
                TurnServerUrl = Get("TurnServerUrl", ""),
                TurnUsername = Get("TurnUsername", ""),
                TurnCredential = Get("TurnCredential", "")
            });
        }

        [HttpPost("site-settings")]
        public async Task<IActionResult> SaveSiteSettings([FromBody] SiteSettingsDto dto)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            if (dto == null) return BadRequest();

            await UpsertSetting("SiteTitle", string.IsNullOrWhiteSpace(dto.SiteTitle) ? "Terasa" : dto.SiteTitle.Trim());
            await UpsertSetting("ConfectionerName", (dto.ConfectionerName ?? "").Trim());
            await UpsertSetting("ConfectionerPhone", (dto.ConfectionerPhone ?? "").Trim());
            await UpsertSetting("ConfectionerTelegram", (dto.ConfectionerTelegram ?? "").Trim().TrimStart('@'));
            await UpsertSetting("ConfectionerInstagram", (dto.ConfectionerInstagram ?? "").Trim().TrimStart('@'));
            await UpsertSetting("ConfectionerHours", (dto.ConfectionerHours ?? "").Trim());
            await UpsertSetting("MinPrepDays", Math.Clamp(dto.MinPrepDays, 1, 30).ToString());
            await UpsertSetting("PortfolioNote", (dto.PortfolioNote ?? "").Trim());
            await UpsertSetting("TurnServerUrl", (dto.TurnServerUrl ?? "").Trim());
            await UpsertSetting("TurnUsername", (dto.TurnUsername ?? "").Trim());
            await UpsertSetting("TurnCredential", (dto.TurnCredential ?? "").Trim());

            await _context.SaveChangesAsync();
            var (actor, _) = await _access.ResolveCallerAsync(_context, Request);
            await _audit.RecordAsync(_context, Request, actor, "UpdateSiteSettings", "SiteSettings", $"MinPrepDays={dto.MinPrepDays}");
            return Ok(new { message = "Налаштування сайту збережено" });
        }


        [HttpGet("audit-logs")]
        public async Task<IActionResult> GetAuditLogs([FromQuery] int limit = 80)
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            int take = Math.Clamp(limit, 1, 200);
            var logs = await _context.AuditLogs.AsNoTracking()
                .OrderByDescending(a => a.Id)
                .Take(take)
                .ToListAsync();
            return Ok(logs);
        }

        [HttpGet("features")]
        public async Task<IActionResult> GetFeaturesAdmin()
        {
            if (!await _access.IsCallerAdminAsync(_context, Request)) return StatusCode(403);
            var current = await _features.GetAllAsync(_context);
            return Ok(FeatureFlagService.Definitions.Select(kv => new
            {
                key = kv.Key,
                label = kv.Value.Label,
                enabled = current.TryGetValue(kv.Key, out bool v) ? v : kv.Value.DefaultValue
            }));
        }

        [HttpPost("features")]
        public async Task<IActionResult> SaveFeaturesAdmin([FromBody] Dictionary<string, bool> updates)
        {
            var (actor, dec) = await _access.ResolveCallerAsync(_context, Request);
            if (actor == null || dec == null || dec.IsBanned || !dec.CanAccessAdmin) return StatusCode(403);
            if (updates == null) return BadRequest();

            var next = await _features.UpdateManyAsync(_context, updates);
            string summary = string.Join(", ", next.Select(kv => $"{kv.Key}={(kv.Value ? "ON" : "OFF")}"));
            await _audit.RecordAsync(_context, Request, actor, "UpdateFeatureFlags", "Features", summary);
            return Ok(new { message = "Прапори функцій оновлено", features = next });
        }

        [HttpPost("backup-telegram")]
        public async Task<IActionResult> TriggerBackupToTelegram()
        {
            var (actor, dec) = await _access.ResolveCallerAsync(_context, Request);
            if (actor == null || dec == null || dec.IsBanned || !dec.IsOwner)
                return StatusCode(403, new { message = "Доступно лише власнику (Owner)" });

            var (ok, msg) = await DailyDatabaseBackupWorker.RunBackupToTelegramAsync(_context, _storage, _telegram);
            await _audit.RecordAsync(_context, Request, actor, "BackupToTelegram", ok ? "Success" : "Failed", msg);
            return ok ? Ok(new { message = msg }) : BadRequest(new { message = msg });
        }


        private async Task UpsertSetting(string key, string val)
        {
            var s = await _context.AppSettings.FirstOrDefaultAsync(x => x.Key == key);
            if (s == null) _context.AppSettings.Add(new AppSetting { Key = key, Value = val });
            else s.Value = val;
        }
    }
}
