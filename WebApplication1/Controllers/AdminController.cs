using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Net;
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
        private readonly WatchPartyStore _watchStore;
        private readonly PasswordService _passwords;

        public AdminController(
            AppDbContext context,
            AccessControlService access,
            TelegramNotifyService telegram,
            DdosProtectionService ddos,
            StoragePathsService storage,
            AuditLogService audit,
            FeatureFlagService features,
            WatchPartyStore watchStore,
            PasswordService passwords)
        {
            _context = context;
            _access = access;
            _telegram = telegram;
            _ddos = ddos;
            _storage = storage;
            _audit = audit;
            _features = features;
            _watchStore = watchStore;
            _passwords = passwords;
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

        public class SiteSettingsDto
        {
            public string SiteTitle { get; set; } = "Terasa";
            public string TurnServerUrl { get; set; } = string.Empty;
            public string TurnUsername { get; set; } = string.Empty;
            public string TurnCredential { get; set; } = string.Empty;
            public bool ClearTurnCredentials { get; set; } = false;
        }

        private async Task<(User? Actor, AccessDecision? Decision)> ResolveAdminAsync()
        {
            var (actor, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (actor == null || decision == null || decision.IsBanned || !decision.CanAccessAdmin)
                return (null, null);
            return (actor, decision);
        }

        [HttpGet("users")]
        public async Task<IActionResult> GetUsers(CancellationToken ct)
        {
            Response.Headers["Cache-Control"] = "no-store";
            var (actor, _) = await ResolveAdminAsync();
            if (actor == null)
                return StatusCode(403, new { message = "Доступ лише для адміністраторів" });

            var users = await _context.Users.AsNoTracking().OrderBy(u => u.Id).ToListAsync(ct);
            var result = new List<object>(users.Count);

            foreach (var u in users)
            {
                var d = await _access.EvaluateUserAsync(_context, u);
                result.Add(new
                {
                    u.Id,
                    u.Username,
                    u.Email,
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
        public async Task<IActionResult> UpdateUserAccess(int id, [FromBody] UpdateUserAccessRequest? req, CancellationToken ct)
        {
            var (actor, callerDecision) = await ResolveAdminAsync();
            if (actor == null || callerDecision == null)
                return StatusCode(403, new { message = "Доступ заборонено" });
            if (req == null)
                return BadRequest(new { message = "Некоректні дані" });

            var target = await _context.Users.FindAsync(new object[] { id }, ct);
            if (target == null) return NotFound();

            if (string.Equals(target.Role, "Owner", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { message = "Права власника не можна змінити" });

            if (target.Id == actor.Id && (req.IsBanned || !req.CanAccessAdmin))
                return BadRequest(new { message = "Неможливо заблокувати або зняти права адміна із самого себе" });

            target.IsBanned = req.IsBanned;
            target.CanAccessAdmin = !req.IsBanned && req.CanAccessAdmin;
            target.Role = target.CanAccessAdmin ? "Admin" : "User";

            if (req.CanAccessBuilder3D.HasValue)
            {
                if (!callerDecision.IsOwner)
                    return StatusCode(403, new { message = "Доступ до 3D-конструктора може видавати лише власник сайту" });
                target.CanAccessBuilder3D = !req.IsBanned && req.CanAccessBuilder3D.Value;
            }

            await _context.SaveChangesAsync(ct);
            await _audit.RecordAsync(_context, Request, actor, "UpdateUserAccess", $"{target.Username} (ID {target.Id})",
                $"Admin={target.CanAccessAdmin}, Banned={target.IsBanned}");

            return Ok(new { message = $"Права для «{target.Username}» оновлено" });
        }

        [HttpDelete("users/{id}")]
        public async Task<IActionResult> DeleteUser(int id, CancellationToken ct)
        {
            var (actor, decision) = await ResolveAdminAsync();
            if (actor == null || decision == null || !decision.IsOwner)
                return StatusCode(403, new { message = "Видаляти акаунти може лише власник сайту (Owner)" });

            var target = await _context.Users.FindAsync(new object[] { id }, ct);
            if (target == null) return NotFound(new { message = "Користувача не знайдено" });

            if (target.Id == actor.Id || string.Equals(target.Role, "Owner", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { message = "Неможливо видалити акаунт власника" });

            string deletedInfo = $"{target.Username} ({target.Email})";

            // Clean up dependent user records so email and phone are completely freed
            var wl = await _context.UserWatchlists.Where(w => w.UserId == id).ToListAsync(ct);
            if (wl.Count > 0) _context.UserWatchlists.RemoveRange(wl);

            var wp = await _context.WatchProgresses.Where(p => p.UserId == id).ToListAsync(ct);
            if (wp.Count > 0) _context.WatchProgresses.RemoveRange(wp);

            var mp = await _context.ModPurchases.Where(p => p.UserId == id).ToListAsync(ct);
            if (mp.Count > 0) _context.ModPurchases.RemoveRange(mp);

            var mr = await _context.ModReviews.Where(r => r.UserId == id).ToListAsync(ct);
            if (mr.Count > 0) _context.ModReviews.RemoveRange(mr);

            _context.Users.Remove(target);
            await _context.SaveChangesAsync(ct);
            await _audit.RecordAsync(_context, Request, actor, "DeleteUser", deletedInfo);

            return Ok(new { message = $"Акаунт «{target.Username}» ({target.Email}) видалено. Номер телефону та пошта вільні." });
        }

        // Strict Owner-only endpoint to grant or revoke 3D Constructor access
        [HttpPut("users/{id}/builder-access")]
        public async Task<IActionResult> SetBuilder3DAccess(int id, [FromBody] BuilderAccessToggleRequest? req, CancellationToken ct)
        {
            var (actor, decision) = await ResolveAdminAsync();
            if (actor == null || decision == null || !decision.IsOwner)
                return StatusCode(403, new { message = "Доступ до 3D-конструктора може видавати лише власник (Owner)" });
            if (req == null) return BadRequest();

            var target = await _context.Users.FindAsync(new object[] { id }, ct);
            if (target == null) return NotFound(new { message = "Користувача не знайдено" });
            if (string.Equals(target.Role, "Owner", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { message = "Власник завжди має доступ" });

            target.CanAccessBuilder3D = req.CanAccessBuilder3D;
            await _context.SaveChangesAsync(ct);
            await _audit.RecordAsync(_context, Request, actor, "SetBuilder3DAccess", target.Username, $"Allow={target.CanAccessBuilder3D}");

            return Ok(new
            {
                message = target.CanAccessBuilder3D
                    ? $"Користувачу «{target.Username}» відкрито 3D-конструктор"
                    : $"У «{target.Username}» відкликано доступ до 3D-конструктора"
            });
        }

        [HttpGet("rules")]
        public async Task<IActionResult> GetRules(CancellationToken ct)
        {
            Response.Headers["Cache-Control"] = "no-store";
            var (actor, _) = await ResolveAdminAsync();
            if (actor == null) return StatusCode(403);
            return Ok(await _context.AccessRules.AsNoTracking().OrderByDescending(r => r.CreatedAt).ToListAsync(ct));
        }

        [HttpPost("rules")]
        public async Task<IActionResult> UpsertRule([FromBody] CreateRuleRequest? req, CancellationToken ct)
        {
            var (actor, callerDecision) = await ResolveAdminAsync();
            if (actor == null || callerDecision == null) return StatusCode(403);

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

            var owner = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Role == "Owner", ct);
            if (owner != null && req.BlockSite &&
                ((type == "Email" && AccessControlService.NormalizeEmail(owner.Email) == normalized) ||
                 (type == "Phone" && !string.IsNullOrEmpty(owner.Phone) && AccessControlService.NormalizePhone(owner.Phone) == normalized)))
                return BadRequest(new { message = "Неможливо заблокувати контакти власника" });

            string cleanNote = ClampText(req.Note, 200);
            var existing = await _context.AccessRules.FirstOrDefaultAsync(r => r.Identifier == normalized && r.IdentifierType == type, ct);
            if (existing != null)
            {
                existing.AllowAdmin = !req.BlockSite && req.AllowAdmin;
                if (callerDecision.IsOwner) existing.AllowBuilder3D = !req.BlockSite && req.AllowBuilder3D;
                existing.BlockSite = req.BlockSite;
                existing.Note = cleanNote;
            }
            else
            {
                _context.AccessRules.Add(new AccessRule
                {
                    Identifier = normalized,
                    IdentifierType = type,
                    AllowAdmin = !req.BlockSite && req.AllowAdmin,
                    AllowBuilder3D = callerDecision.IsOwner && !req.BlockSite && req.AllowBuilder3D,
                    BlockSite = req.BlockSite,
                    Note = cleanNote,
                    CreatedAt = DateTime.UtcNow
                });
            }

            var matched = await _context.Users.Where(u => u.Role != "Owner" &&
                ((type == "Email" && u.Email.ToLower() == normalized) || (type == "Phone" && u.Phone == normalized))).ToListAsync(ct);
            foreach (var u in matched)
            {
                u.IsBanned = req.BlockSite;
                u.CanAccessAdmin = !req.BlockSite && req.AllowAdmin;
                if (callerDecision.IsOwner) u.CanAccessBuilder3D = !req.BlockSite && req.AllowBuilder3D;
                u.Role = u.CanAccessAdmin ? "Admin" : "User";
            }

            await _context.SaveChangesAsync(ct);
            await _audit.RecordAsync(_context, Request, actor, "UpsertAccessRule", $"{type}: {normalized}",
                $"Admin={!req.BlockSite && req.AllowAdmin}, Ban={req.BlockSite}");

            return Ok(new { message = $"Правило для {normalized} збережено" });
        }

        [HttpDelete("rules/{id}")]
        public async Task<IActionResult> DeleteRule(int id, CancellationToken ct)
        {
            var (actor, _) = await ResolveAdminAsync();
            if (actor == null) return StatusCode(403);

            var r = await _context.AccessRules.FindAsync(new object[] { id }, ct);
            if (r == null) return NotFound();

            string ruleInfo = $"{r.IdentifierType}: {r.Identifier}";
            _context.AccessRules.Remove(r);
            await _context.SaveChangesAsync(ct);
            await _audit.RecordAsync(_context, Request, actor, "DeleteAccessRule", ruleInfo);
            return Ok(new { message = "Правило видалено" });
        }

        [HttpGet("telegram")]
        public async Task<IActionResult> GetTelegramSettings(CancellationToken ct)
        {
            Response.Headers["Cache-Control"] = "no-store";
            var (actor, _) = await ResolveAdminAsync();
            if (actor == null) return StatusCode(403);

            var dict = await _context.AppSettings.AsNoTracking()
                .Where(s => s.Key == "TelegramBotToken" || s.Key == "TelegramChatId")
                .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
            dict.TryGetValue("TelegramBotToken", out string? t);
            dict.TryGetValue("TelegramChatId", out string? c);
            return Ok(new { botToken = "", hasBotToken = !string.IsNullOrWhiteSpace(t), chatId = c ?? "" });
        }

        [HttpPost("telegram")]
        public async Task<IActionResult> SaveTelegramSettings([FromBody] TelegramSettingsRequest? req, CancellationToken ct)
        {
            var (actor, _) = await ResolveAdminAsync();
            if (actor == null) return StatusCode(403);

            string newTok = (req?.BotToken ?? string.Empty).Trim();
            string chatId = ClampText(req?.ChatId, 64);

            if (!string.IsNullOrWhiteSpace(newTok))
                await UpsertSettingAsync("TelegramBotToken", newTok, ct);
            await UpsertSettingAsync("TelegramChatId", chatId, ct);
            await _context.SaveChangesAsync(ct);

            await _audit.RecordAsync(_context, Request, actor, "UpdateTelegramSettings", "Telegram",
                $"TokenUpdated={!string.IsNullOrWhiteSpace(newTok)}, ChatId={(string.IsNullOrEmpty(chatId) ? "empty" : "set")}");
            return Ok(new { message = "Налаштування Telegram збережено" });
        }

        [HttpPost("telegram/test")]
        public async Task<IActionResult> TestTelegram()
        {
            var (actor, _) = await ResolveAdminAsync();
            if (actor == null) return StatusCode(403);

            var (sent, info) = await _telegram.SendMessageAsync(_context, "<b>Terasa</b>\nТестове сповіщення працює коректно.");
            return sent ? Ok(new { message = info }) : BadRequest(new { message = info });
        }

        [HttpGet("security")]
        public async Task<IActionResult> GetSecurity(CancellationToken ct)
        {
            Response.Headers["Cache-Control"] = "no-store";
            var (actor, _) = await ResolveAdminAsync();
            if (actor == null) return StatusCode(403);

            string vtKey = (await _context.AppSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == "VirusTotalApiKey", ct))?.Value ?? "";
            return Ok(new
            {
                ddos = _ddos.GetSnapshot(),
                virusTotalConfigured = !string.IsNullOrWhiteSpace(vtKey),
                virusTotalApiKey = ""
            });
        }

        [HttpPost("security/config")]
        public async Task<IActionResult> SaveSecurityConfig([FromBody] SecurityConfigRequest? req, CancellationToken ct)
        {
            var (actor, _) = await ResolveAdminAsync();
            if (actor == null) return StatusCode(403);
            if (req == null) return BadRequest();

            _ddos.Enabled = req.Enabled;
            _ddos.MaxGeneralPerMinute = Math.Clamp(req.MaxGeneralPerMinute, 20, 5000);
            _ddos.MaxAuthPerMinute = Math.Clamp(req.MaxAuthPerMinute, 3, 200);
            _ddos.FloodBanThresholdPerMinute = Math.Clamp(req.FloodBanThreshold, 40, 10000);
            _ddos.AutoBanMinutes = Math.Clamp(req.AutoBanMinutes, 1, 1440);

            string newVt = (req.VirusTotalApiKey ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(newVt))
                await UpsertSettingAsync("VirusTotalApiKey", newVt, ct);
            await _context.SaveChangesAsync(ct);

            await _audit.RecordAsync(_context, Request, actor, "UpdateSecurityConfig", "DDoS/AV",
                $"Enabled={_ddos.Enabled}, MaxGen={_ddos.MaxGeneralPerMinute}");
            return Ok(new { message = "Налаштування безпеки збережено" });
        }

        [HttpPost("security/block-ip")]
        public async Task<IActionResult> BlockIp([FromBody] IpBlockRequest? req)
        {
            var (actor, _) = await ResolveAdminAsync();
            if (actor == null) return StatusCode(403);
            if (req == null || string.IsNullOrWhiteSpace(req.Ip))
                return BadRequest(new { message = "Вкажіть IP-адресу" });

            string cleanIp = req.Ip.Trim();
            if (!IPAddress.TryParse(cleanIp, out var parsedIp))
                return BadRequest(new { message = "Некоректний формат IP-адреси" });
            if (IPAddress.IsLoopback(parsedIp))
                return BadRequest(new { message = "Неможливо заблокувати локальну адресу (localhost)" });

            string reason = ClampText(req.Reason, 160);
            _ddos.BlockIp(cleanIp, reason);
            await _audit.RecordAsync(_context, Request, actor, "BlockIP", cleanIp, reason);
            return Ok(new { message = $"IP {cleanIp} додано в чорний список" });
        }

        [HttpPost("security/unblock-ip")]
        public async Task<IActionResult> UnblockIp([FromBody] IpBlockRequest? req)
        {
            var (actor, _) = await ResolveAdminAsync();
            if (actor == null) return StatusCode(403);
            if (req == null || string.IsNullOrWhiteSpace(req.Ip)) return BadRequest();

            string cleanIp = req.Ip.Trim();
            _ddos.UnblockIp(cleanIp);
            await _audit.RecordAsync(_context, Request, actor, "UnblockIP", cleanIp);
            return Ok(new { message = $"IP {cleanIp} розблоковано" });
        }

        [HttpGet("storage-status")]
        public async Task<IActionResult> GetStorageStatus()
        {
            Response.Headers["Cache-Control"] = "no-store";
            var (actor, _) = await ResolveAdminAsync();
            if (actor == null) return StatusCode(403);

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
        public async Task<IActionResult> DownloadDatabaseBackup(CancellationToken ct)
        {
            Response.Headers["Cache-Control"] = "no-store";
            Response.Headers["X-Content-Type-Options"] = "nosniff";

            var (owner, dec) = await ResolveAdminAsync();
            if (owner == null || dec == null || !dec.IsOwner)
                return StatusCode(403, new { message = "Резервна копія бази доступна лише власнику (Owner)" });

            string confirmPass = Request.Headers["X-Confirm-Password"].FirstOrDefault() ?? string.Empty;
            if (string.IsNullOrEmpty(confirmPass) || !_passwords.VerifyPassword(confirmPass, owner.PasswordHash, out _))
                return StatusCode(403, new { message = "Невірний пароль підтвердження для завантаження бази" });

            if (!System.IO.File.Exists(_storage.DbPath))
                return NotFound(new { message = "Файл бази даних не знайдено" });

            // Flush WAL cleanly before reading bytes
            try
            {
                var conn = _context.Database.GetDbConnection();
                if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                await cmd.ExecuteNonQueryAsync(ct);
            }
            catch { }

            byte[] bytes;
            await using (var fs = new FileStream(_storage.DbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true))
            using (var ms = new MemoryStream())
            {
                await fs.CopyToAsync(ms, ct);
                bytes = ms.ToArray();
            }

            await _audit.RecordAsync(_context, Request, owner, "DownloadDbBackup", "users.db", $"Size={bytes.Length}");
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmm");
            return File(bytes, "application/octet-stream", $"terasa_hub_backup_{stamp}.db");
        }

        [HttpGet("hub-stats")]
        public async Task<IActionResult> GetHubStats(CancellationToken ct)
        {
            Response.Headers["Cache-Control"] = "no-store";
            var (actor, _) = await ResolveAdminAsync();
            if (actor == null) return StatusCode(403);

            int usersCount = await _context.Users.CountAsync(ct);
            int bannedCount = await _context.Users.CountAsync(u => u.IsBanned, ct);
            int mediaCount = await _context.MediaItems.CountAsync(ct);
            int modsCount = await _context.GameMods.CountAsync(ct);
            int pendingMods = await _context.GameMods.CountAsync(m => !m.IsApproved, ct);
            int activeRooms = _watchStore.GetActiveRoomsCount();

            return Ok(new { usersCount, bannedCount, mediaCount, modsCount, pendingMods, activeRooms });
        }

        [HttpGet("site-settings")]
        public async Task<IActionResult> GetSiteSettings(CancellationToken ct)
        {
            Response.Headers["Cache-Control"] = "no-store";
            var (actor, _) = await ResolveAdminAsync();
            if (actor == null) return StatusCode(403);

            var map = await _context.AppSettings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value, ct);
            string Get(string k, string def = "") => map.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v : def;

            string turnUser = Get("TurnUsername", "");
            string turnCred = Get("TurnCredential", "");
            return Ok(new
            {
                siteTitle = Get("SiteTitle", "Terasa"),
                turnServerUrl = Get("TurnServerUrl", ""),
                turnUsername = "",
                turnCredential = "",
                hasTurnUsername = !string.IsNullOrWhiteSpace(turnUser),
                hasTurnCredential = !string.IsNullOrWhiteSpace(turnCred)
            });
        }

        [HttpPost("site-settings")]
        public async Task<IActionResult> SaveSiteSettings([FromBody] SiteSettingsDto? dto, CancellationToken ct)
        {
            var (actor, _) = await ResolveAdminAsync();
            if (actor == null) return StatusCode(403);
            if (dto == null) return BadRequest();

            string cleanTitle = ClampText(dto.SiteTitle, 80, "Terasa");
            string cleanUrl = (dto.TurnServerUrl ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(cleanUrl))
            {
                if (cleanUrl.Length > 256 ||
                    !(cleanUrl.StartsWith("turn:", StringComparison.OrdinalIgnoreCase) ||
                      cleanUrl.StartsWith("turns:", StringComparison.OrdinalIgnoreCase) ||
                      cleanUrl.StartsWith("stun:", StringComparison.OrdinalIgnoreCase) ||
                      cleanUrl.StartsWith("stuns:", StringComparison.OrdinalIgnoreCase)))
                {
                    return BadRequest(new { message = "TURN URL має починатися з turn:, turns:, stun: або stuns:" });
                }
            }

            await UpsertSettingAsync("SiteTitle", cleanTitle, ct);
            await UpsertSettingAsync("TurnServerUrl", cleanUrl, ct);

            if (dto.ClearTurnCredentials || string.IsNullOrWhiteSpace(cleanUrl))
            {
                await UpsertSettingAsync("TurnUsername", "", ct);
                await UpsertSettingAsync("TurnCredential", "", ct);
            }
            else
            {
                string newUser = (dto.TurnUsername ?? string.Empty).Trim();
                string newCred = (dto.TurnCredential ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(newUser))
                    await UpsertSettingAsync("TurnUsername", newUser, ct);
                if (!string.IsNullOrWhiteSpace(newCred))
                    await UpsertSettingAsync("TurnCredential", newCred, ct);
            }

            await _context.SaveChangesAsync(ct);
            await _audit.RecordAsync(_context, Request, actor, "UpdateSiteSettings", "SiteSettings", "Updated Hub & TURN settings");
            return Ok(new { message = "Налаштування платформи збережено" });
        }

        [HttpGet("audit-logs")]
        public async Task<IActionResult> GetAuditLogs([FromQuery] int limit = 80, CancellationToken ct = default)
        {
            Response.Headers["Cache-Control"] = "no-store";
            var (actor, _) = await ResolveAdminAsync();
            if (actor == null) return StatusCode(403);

            int take = Math.Clamp(limit, 1, 200);
            var logs = await _context.AuditLogs.AsNoTracking()
                .OrderByDescending(a => a.Id)
                .Take(take)
                .ToListAsync(ct);
            return Ok(logs);
        }

        [HttpGet("features")]
        public async Task<IActionResult> GetFeaturesAdmin()
        {
            Response.Headers["Cache-Control"] = "no-store";
            var (actor, _) = await ResolveAdminAsync();
            if (actor == null) return StatusCode(403);

            var current = await _features.GetAllAsync(_context);
            return Ok(FeatureFlagService.Definitions.Select(kv => new
            {
                key = kv.Key,
                label = kv.Value.Label,
                enabled = current.TryGetValue(kv.Key, out bool v) ? v : kv.Value.DefaultValue
            }));
        }

        [HttpPost("features")]
        public async Task<IActionResult> SaveFeaturesAdmin([FromBody] Dictionary<string, bool>? updates)
        {
            var (actor, _) = await ResolveAdminAsync();
            if (actor == null) return StatusCode(403);
            if (updates == null) return BadRequest();

            var next = await _features.UpdateManyAsync(_context, updates);
            string summary = string.Join(", ", next.Select(kv => $"{kv.Key}={(kv.Value ? "ON" : "OFF")}"));
            await _audit.RecordAsync(_context, Request, actor, "UpdateFeatureFlags", "Features", summary);
            return Ok(new { message = "Прапори функцій оновлено", features = next });
        }

        [HttpPost("backup-telegram")]
        public async Task<IActionResult> TriggerBackupToTelegram()
        {
            var (actor, dec) = await ResolveAdminAsync();
            if (actor == null || dec == null || !dec.IsOwner)
                return StatusCode(403, new { message = "Доступно лише власнику (Owner)" });

            var (ok, msg) = await DailyDatabaseBackupWorker.RunBackupToTelegramAsync(_context, _storage, _telegram);
            await _audit.RecordAsync(_context, Request, actor, "BackupToTelegram", ok ? "Success" : "Failed", msg);
            return ok ? Ok(new { message = msg }) : BadRequest(new { message = msg });
        }

        private async Task UpsertSettingAsync(string key, string val, CancellationToken ct)
        {
            var s = await _context.AppSettings.FirstOrDefaultAsync(x => x.Key == key, ct);
            if (s == null) _context.AppSettings.Add(new AppSetting { Key = key, Value = val });
            else s.Value = val;
        }

        private static string ClampText(string? raw, int maxLen, string fallback = "")
        {
            string clean = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(clean)) return fallback;
            return clean.Length > maxLen ? clean[..maxLen] : clean;
        }
    }
}
