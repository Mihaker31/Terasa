using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;
using WebApplication1.Data;
using WebApplication1.Models;
using WebApplication1.Services;

namespace WebApplication1.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class AuthController : ControllerBase
    {
        private const int MaxUsernameChars = 40;
        private const int MaxPasswordChars = 128;

        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
        private static readonly Regex EmailFormatRegex =
            new(@"^[^@\s]+@[^@\s]+\.[^@\s]{2,}$", RegexOptions.Compiled, RegexTimeout);

        private readonly AppDbContext _context;
        private readonly PasswordService _passwords;
        private readonly AccessControlService _access;
        private readonly SessionTokenService _tokens;
        private readonly PwnedPasswordService _pwned;
        private readonly FeatureFlagService _features;
        private readonly BadgeService _badges;

        public AuthController(
            AppDbContext context,
            PasswordService passwords,
            AccessControlService access,
            SessionTokenService tokens,
            PwnedPasswordService pwned,
            FeatureFlagService features,
            BadgeService badges)
        {
            _context = context;
            _passwords = passwords;
            _access = access;
            _tokens = tokens;
            _pwned = pwned;
            _features = features;
            _badges = badges;
        }

        public class RegisterRequest
        {
            public string Username { get; set; } = string.Empty;
            public string Email { get; set; } = string.Empty;
            public string Phone { get; set; } = string.Empty;
            public string Password { get; set; } = string.Empty;
        }

        public class LoginRequest
        {
            public string Identifier { get; set; } = string.Empty;
            public string Email { get; set; } = string.Empty;
            public string Password { get; set; } = string.Empty;
        }

        public class UpdateProfileRequest
        {
            public string Username { get; set; } = string.Empty;
            public string Phone { get; set; } = string.Empty;
        }

        public class ChangePasswordRequest
        {
            public string CurrentPassword { get; set; } = string.Empty;
            public string NewPassword { get; set; } = string.Empty;
        }

        [HttpPost("register")]
        public async Task<IActionResult> Register([FromBody] RegisterRequest? request, CancellationToken ct)
        {
            Response.Headers["Cache-Control"] = "no-store";

            if (request == null ||
                string.IsNullOrWhiteSpace(request.Username) ||
                string.IsNullOrWhiteSpace(request.Password) ||
                string.IsNullOrWhiteSpace(request.Email))
                return BadRequest(new { message = "Заповніть ім'я, пошту та пароль" });

            if (request.Password.Length > MaxPasswordChars)
                return BadRequest(new { message = "Пароль занадто довгий (макс. 128 символів)" });

            string cleanName = request.Username.Trim();
            if (cleanName.Length < 2 || cleanName.Length > MaxUsernameChars)
                return BadRequest(new { message = "Ім'я має бути від 2 до 40 символів" });

            if (request.Password.Length < 8)
                return BadRequest(new { message = "Пароль — щонайменше 8 символів" });

            string cleanEmail = AccessControlService.NormalizeEmail(request.Email);
            if (!EmailFormatRegex.IsMatch(cleanEmail))
                return BadRequest(new { message = "Перевірте формат електронної пошти" });

            string cleanPhone = string.Empty;
            if (!string.IsNullOrWhiteSpace(request.Phone))
            {
                if (!PhoneValidationService.TryValidateUkrainianPhone(request.Phone, out cleanPhone, out _, out string phoneErr))
                    return BadRequest(new { message = phoneErr });
            }

            // Check registration flag & pre-auth rules before expensive breach check
            bool isFirstUser = !await _context.Users.AnyAsync(ct);
            if (!isFirstUser && !await _features.IsEnabledAsync(_context, "Registration"))
                return StatusCode(403, new { message = "Реєстрацію нових акаунтів тимчасово призупинено адміністратором." });

            var (blockSite, allowAdmin, allowBuilder3D) = await _access.EvaluatePreAuthAsync(_context, cleanEmail, cleanPhone);
            if (blockSite)
                return StatusCode(403, new { message = "Реєстрацію для цього Email або телефону обмежено адміністратором." });

            if (await _context.Users.AnyAsync(u => u.Email.ToLower() == cleanEmail, ct))
                return BadRequest(new { message = "Ця пошта вже зареєстрована" });

            if (!string.IsNullOrEmpty(cleanPhone) && await _context.Users.AnyAsync(u => u.Phone == cleanPhone, ct))
                return BadRequest(new { message = "Цей телефон уже прив'язаний до іншого акаунта" });

            var (compromised, breachCount) = await _pwned.CheckAsync(request.Password);
            if (compromised)
                return BadRequest(new { message = $"Цей пароль зустрічався у витоках даних ({breachCount:N0} разів). Придумайте надійніший пароль." });

            var newUser = new User
            {
                Username = cleanName,
                Email = cleanEmail,
                Phone = cleanPhone,
                PasswordHash = _passwords.HashPassword(request.Password),
                Role = isFirstUser ? "Owner" : (allowAdmin ? "Admin" : "User"),
                CanAccessAdmin = isFirstUser || allowAdmin,
                CanAccessBuilder3D = isFirstUser || allowBuilder3D,
                IsBanned = false,
                CreatedAt = DateTime.UtcNow
            };

            _context.Users.Add(newUser);
            await _context.SaveChangesAsync(ct);

            var decision = await _access.EvaluateUserAsync(_context, newUser);
            _tokens.AppendSessionCookie(Response, Request, newUser.Id);

            return Ok(new
            {
                message = "Акаунт створено",
                userId = newUser.Id,
                username = newUser.Username,
                email = newUser.Email,
                phone = FormatPhoneForClient(newUser.Phone),
                role = decision.EffectiveRole,
                isOwner = decision.IsOwner,
                canAccessAdmin = decision.CanAccessAdmin,
                canAccessBuilder3D = decision.CanAccessBuilder3D
            });
        }

        [HttpPost("login")]
        public async Task<IActionResult> Login([FromBody] LoginRequest? request, CancellationToken ct)
        {
            Response.Headers["Cache-Control"] = "no-store";

            string rawId = !string.IsNullOrWhiteSpace(request?.Identifier)
                ? request.Identifier
                : (request?.Email ?? string.Empty);

            if (request == null || string.IsNullOrWhiteSpace(rawId) || string.IsNullOrWhiteSpace(request.Password))
                return BadRequest(new { message = "Введіть пошту або телефон та пароль" });

            var (normalized, type) = AccessControlService.NormalizeIdentifier(rawId);

            User? user = type == "Email"
                ? await _context.Users.FirstOrDefaultAsync(u => u.Email.ToLower() == normalized, ct)
                : await _context.Users.FirstOrDefaultAsync(u => u.Phone == normalized, ct);

            bool needsUpgrade = false;
            bool validPassword = user != null && _passwords.VerifyPassword(request.Password, user.PasswordHash, out needsUpgrade);
            if (!validPassword || user == null)
                return BadRequest(new { message = "Невірний логін або пароль" });

            var decision = await _access.EvaluateUserAsync(_context, user);
            if (decision.IsBanned)
            {
                _tokens.ClearSessionCookie(Response, Request);
                return StatusCode(403, new { message = "Доступ до сайту для цього акаунта обмежено адміністратором." });
            }

            if (needsUpgrade)
            {
                user.PasswordHash = _passwords.HashPassword(request.Password);
                await _context.SaveChangesAsync(ct);
            }

            _tokens.AppendSessionCookie(Response, Request, user.Id);

            return Ok(new
            {
                message = "Вхід виконано",
                userId = user.Id,
                username = user.Username,
                email = user.Email,
                phone = FormatPhoneForClient(user.Phone),
                role = decision.EffectiveRole,
                isOwner = decision.IsOwner,
                canAccessAdmin = decision.CanAccessAdmin,
                canAccessBuilder3D = decision.CanAccessBuilder3D
            });
        }

        [HttpPost("logout")]
        public IActionResult Logout()
        {
            Response.Headers["Cache-Control"] = "no-store";
            _tokens.ClearSessionCookie(Response, Request);
            return Ok(new { message = "Вихід виконано" });
        }

        [HttpGet("me")]
        public async Task<IActionResult> GetCurrentProfile(CancellationToken ct)
        {
            Response.Headers["Cache-Control"] = "no-store";

            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null)
            {
                _tokens.ClearSessionCookie(Response, Request);
                return Unauthorized(new { message = "Сесія недійсна або застаріла — увійдіть знову." });
            }

            if (decision.IsBanned)
            {
                _tokens.ClearSessionCookie(Response, Request);
                return StatusCode(403, new { isBanned = true, message = "Ваш доступ до сайту обмежено адміністратором." });
            }

            return await BuildProfileResponseAsync(caller, decision, ct);
        }

        [HttpGet("profile/{userId}")]
        public async Task<IActionResult> GetProfile(int userId, CancellationToken ct)
        {
            Response.Headers["Cache-Control"] = "no-store";
            if (userId <= 0) return BadRequest(new { message = "Некоректний ID користувача" });

            var (caller, callerDecision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || callerDecision == null)
                return Unauthorized(new { message = "Потрібна авторизація" });

            if (callerDecision.IsBanned)
                return StatusCode(403, new { isBanned = true, message = "Ваш доступ до сайту обмежено адміністратором." });

            if (caller.Id != userId && !callerDecision.CanAccessAdmin)
                return StatusCode(403, new { message = "Немає доступу до чужого профілю" });

            var user = caller.Id == userId
                ? caller
                : await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
            if (user == null) return NotFound(new { message = "Користувача не знайдено" });

            var decision = caller.Id == userId ? callerDecision : await _access.EvaluateUserAsync(_context, user);
            return await BuildProfileResponseAsync(user, decision, ct);
        }

        private async Task<IActionResult> BuildProfileResponseAsync(User user, AccessDecision decision, CancellationToken ct)
        {
            int cinemaCount = await _context.MediaItems.AsNoTracking().CountAsync(ct);
            int modsCount = await _context.GameMods.AsNoTracking().CountAsync(m => m.IsApproved, ct);
            int tasksTotal = await _context.ProjectTasks.AsNoTracking().CountAsync(ct);
            int tasksDone = await _context.ProjectTasks.AsNoTracking().CountAsync(t => t.IsCompleted, ct);

            var (badges, topBadge, activity) = await _badges.ComputeUserBadgesAsync(_context, user, decision);

            return Ok(new
            {
                user.Id,
                user.Username,
                user.Email,
                phone = FormatPhoneForClient(user.Phone),
                role = decision.EffectiveRole,
                isOwner = decision.IsOwner,
                canAccessAdmin = decision.CanAccessAdmin,
                canAccessBuilder3D = decision.CanAccessBuilder3D,
                isBanned = decision.IsBanned,
                topBadge,
                badges,
                activity,
                stats = new { cinemaCount, modsCount, tasksTotal, tasksDone }
            });
        }

        [HttpPost("change-password")]
        public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest? req, CancellationToken ct)
        {
            Response.Headers["Cache-Control"] = "no-store";

            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || decision.IsBanned)
                return StatusCode(403, new { message = "Потрібна авторизація" });

            if (req == null || string.IsNullOrWhiteSpace(req.CurrentPassword) || string.IsNullOrWhiteSpace(req.NewPassword))
                return BadRequest(new { message = "Введіть поточний та новий пароль" });

            if (req.NewPassword.Length < 8)
                return BadRequest(new { message = "Новий пароль — щонайменше 8 символів" });

            if (req.NewPassword.Length > MaxPasswordChars)
                return BadRequest(new { message = "Новий пароль занадто довгий (макс. 128 символів)" });

            if (string.Equals(req.CurrentPassword, req.NewPassword, StringComparison.Ordinal))
                return BadRequest(new { message = "Новий пароль має відрізнятися від поточного" });

            var user = await _context.Users.FindAsync(new object[] { caller.Id }, ct);
            if (user == null) return NotFound();

            if (!_passwords.VerifyPassword(req.CurrentPassword, user.PasswordHash, out _))
                return BadRequest(new { message = "Поточний пароль невірний" });

            var (compromised, breachCount) = await _pwned.CheckAsync(req.NewPassword);
            if (compromised)
                return BadRequest(new { message = $"Цей пароль зустрічався у витоках даних ({breachCount:N0} разів). Оберіть інший пароль." });

            user.PasswordHash = _passwords.HashPassword(req.NewPassword);
            await _context.SaveChangesAsync(ct);
            _tokens.AppendSessionCookie(Response, Request, user.Id);

            return Ok(new { message = "Пароль успішно змінено" });
        }

        [HttpPut("profile/{userId}")]
        public async Task<IActionResult> UpdateProfile(int userId, [FromBody] UpdateProfileRequest? request, CancellationToken ct)
        {
            Response.Headers["Cache-Control"] = "no-store";
            if (userId <= 0) return BadRequest(new { message = "Некоректний ID користувача" });

            var (caller, callerDecision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || callerDecision == null || callerDecision.IsBanned)
                return StatusCode(403, new { message = "Потрібна авторизація" });

            if (caller.Id != userId && !callerDecision.CanAccessAdmin)
                return StatusCode(403, new { message = "Немає прав на зміну чужого профілю" });

            if (request == null || string.IsNullOrWhiteSpace(request.Username))
                return BadRequest(new { message = "Вкажіть ім'я" });

            string cleanName = request.Username.Trim();
            if (cleanName.Length < 2 || cleanName.Length > MaxUsernameChars)
                return BadRequest(new { message = "Ім'я має бути від 2 до 40 символів" });

            var user = await _context.Users.FindAsync(new object[] { userId }, ct);
            if (user == null) return NotFound(new { message = "Користувача не знайдено" });

            string normPhone = string.Empty;
            if (!string.IsNullOrWhiteSpace(request.Phone))
            {
                if (!PhoneValidationService.TryValidateUkrainianPhone(request.Phone, out normPhone, out _, out string phoneErr))
                    return BadRequest(new { message = phoneErr });

                if (await _context.Users.AnyAsync(u => u.Phone == normPhone && u.Id != userId, ct))
                    return BadRequest(new { message = "Цей номер уже використовується іншим акаунтом" });
            }

            user.Username = cleanName;
            user.Phone = normPhone;
            await _context.SaveChangesAsync(ct);

            var updated = await _access.EvaluateUserAsync(_context, user);
            return Ok(new
            {
                message = "Профіль збережено",
                username = user.Username,
                phone = FormatPhoneForClient(user.Phone),
                canAccessAdmin = updated.CanAccessAdmin,
                canAccessBuilder3D = updated.CanAccessBuilder3D
            });
        }

        private static string FormatPhoneForClient(string? phone) =>
            string.IsNullOrEmpty(phone) ? string.Empty : "+" + phone;
    }
}
