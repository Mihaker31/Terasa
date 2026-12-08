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
        public async Task<IActionResult> Register([FromBody] RegisterRequest request)
        {
            bool isFirstUser = !await _context.Users.AnyAsync();
            if (!isFirstUser && !await _features.IsEnabledAsync(_context, "Registration"))
                return StatusCode(403, new { message = "Реєстрацію нових акаунтів тимчасово призупинено адміністратором." });

            if (request == null ||
                string.IsNullOrWhiteSpace(request.Username) ||
                string.IsNullOrWhiteSpace(request.Password) ||
                string.IsNullOrWhiteSpace(request.Email))
                return BadRequest(new { message = "Заповніть ім'я, пошту та пароль" });

            string cleanName = request.Username.Trim();
            string cleanEmail = AccessControlService.NormalizeEmail(request.Email);
            string cleanPhone = string.Empty;

            if (cleanName.Length < 2 || cleanName.Length > 40)
                return BadRequest(new { message = "Ім'я має бути від 2 до 40 символів" });

            if (request.Password.Length < 6)
                return BadRequest(new { message = "Пароль — щонайменше 6 символів" });

            var (compromised, breachCount) = await _pwned.CheckAsync(request.Password);
            if (compromised)
                return BadRequest(new { message = $"Цей пароль зустрічався у витоках даних ({breachCount:N0} разів). Придумайте надійніший пароль." });

            if (!Regex.IsMatch(cleanEmail, @"^[^@\s]+@[^@\s]+\.[^@\s]{2,}$"))
                return BadRequest(new { message = "Перевірте формат електронної пошти" });

            if (!string.IsNullOrWhiteSpace(request.Phone))
            {
                if (!PhoneValidationService.TryValidateUkrainianPhone(request.Phone, out cleanPhone, out _, out string phoneErr))
                    return BadRequest(new { message = phoneErr });
            }

            var (blockSite, allowAdmin, allowBuilder3D) = await _access.EvaluatePreAuthAsync(_context, cleanEmail, cleanPhone);
            if (blockSite)
                return StatusCode(403, new { message = "Реєстрацію для цього Email або телефону обмежено адміністратором." });

            if (await _context.Users.AnyAsync(u => u.Email.ToLower() == cleanEmail))
                return BadRequest(new { message = "Ця пошта вже зареєстрована" });

            if (!string.IsNullOrEmpty(cleanPhone) && await _context.Users.AnyAsync(u => u.Phone == cleanPhone))
                return BadRequest(new { message = "Цей телефон уже прив'язаний до іншого акаунта" });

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
                CreatedAt = DateTime.Now
            };

            _context.Users.Add(newUser);
            await _context.SaveChangesAsync();

            var decision = await _access.EvaluateUserAsync(_context, newUser);
            _tokens.AppendSessionCookie(Response, Request, newUser.Id);

            return Ok(new
            {
                message = "Акаунт створено",
                userId = newUser.Id,
                username = newUser.Username,
                email = newUser.Email,
                phone = string.IsNullOrEmpty(newUser.Phone) ? "" : "+" + newUser.Phone,
                role = decision.EffectiveRole,
                isOwner = decision.IsOwner,
                canAccessAdmin = decision.CanAccessAdmin,
                canAccessBuilder3D = decision.CanAccessBuilder3D
            });
        }

        [HttpPost("login")]
        public async Task<IActionResult> Login([FromBody] LoginRequest request)
        {
            string rawId = !string.IsNullOrWhiteSpace(request?.Identifier)
                ? request.Identifier : (request?.Email ?? string.Empty);

            if (request == null || string.IsNullOrWhiteSpace(rawId) || string.IsNullOrWhiteSpace(request.Password))
                return BadRequest(new { message = "Введіть пошту або телефон та пароль" });

            var (normalized, type) = AccessControlService.NormalizeIdentifier(rawId);

            User? user = type == "Email"
                ? await _context.Users.FirstOrDefaultAsync(u => u.Email.ToLower() == normalized)
                : await _context.Users.FirstOrDefaultAsync(u => u.Phone == normalized);

            if (user == null || !_passwords.VerifyPassword(request.Password, user.PasswordHash, out bool needsUpgrade))
                return BadRequest(new { message = "Невірний логін або пароль" });

            var decision = await _access.EvaluateUserAsync(_context, user);
            if (decision.IsBanned)
                return StatusCode(403, new { message = "Доступ до сайту для цього акаунта обмежено адміністратором." });

            if (needsUpgrade)
            {
                user.PasswordHash = _passwords.HashPassword(request.Password);
                await _context.SaveChangesAsync();
            }

            _tokens.AppendSessionCookie(Response, Request, user.Id);

            return Ok(new
            {
                message = "Вхід виконано",
                userId = user.Id,
                username = user.Username,
                email = user.Email,
                phone = string.IsNullOrEmpty(user.Phone) ? "" : "+" + user.Phone,
                role = decision.EffectiveRole,
                isOwner = decision.IsOwner,
                canAccessAdmin = decision.CanAccessAdmin,
                canAccessBuilder3D = decision.CanAccessBuilder3D
            });
        }

        [HttpPost("logout")]
        public IActionResult Logout()
        {
            _tokens.ClearSessionCookie(Response, Request);
            return Ok(new { message = "Вихід виконано" });
        }

        [HttpGet("me")]
        public async Task<IActionResult> GetCurrentProfile()
        {
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null)
                return Unauthorized(new { message = "Сесія недійсна або застаріла — увійдіть знову." });

            if (decision.IsBanned)
            {
                _tokens.ClearSessionCookie(Response, Request);
                return StatusCode(403, new { isBanned = true, message = "Ваш доступ до сайту обмежено адміністратором." });
            }

            return await BuildProfileResponseAsync(caller, decision);
        }

        [HttpGet("profile/{userId}")]
        public async Task<IActionResult> GetProfile(int userId)
        {
            var (caller, callerDecision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || callerDecision == null)
                return Unauthorized(new { message = "Потрібна авторизація" });

            if (callerDecision.IsBanned)
                return StatusCode(403, new { isBanned = true, message = "Ваш доступ до сайту обмежено адміністратором." });

            if (caller.Id != userId && !callerDecision.CanAccessAdmin)
                return StatusCode(403, new { message = "Немає доступу до чужого профілю" });

            var user = caller.Id == userId
                ? caller
                : await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
            if (user == null) return NotFound(new { message = "Користувача не знайдено" });

            var decision = caller.Id == userId ? callerDecision : await _access.EvaluateUserAsync(_context, user);
            return await BuildProfileResponseAsync(user, decision);
        }

        private async Task<IActionResult> BuildProfileResponseAsync(User user, AccessDecision decision)
        {
            int userId = user.Id;
            int calcCount = await _context.CalculationHistories.CountAsync(h => h.UserId == userId);
            int cinemaCount = await _context.MediaItems.CountAsync();
            int modsCount = await _context.GameMods.CountAsync(m => m.IsApproved);
            int tasksTotal = await _context.ProjectTasks.CountAsync();
            int tasksDone = await _context.ProjectTasks.CountAsync(t => t.IsCompleted);

            var (badges, topBadge, activity) = await _badges.ComputeUserBadgesAsync(_context, user, decision);

            return Ok(new
            {
                user.Id,
                user.Username,
                user.Email,
                phone = string.IsNullOrEmpty(user.Phone) ? "" : "+" + user.Phone,
                role = decision.EffectiveRole,
                isOwner = decision.IsOwner,
                canAccessAdmin = decision.CanAccessAdmin,
                canAccessBuilder3D = decision.CanAccessBuilder3D,
                isBanned = decision.IsBanned,
                topBadge,
                badges,
                activity,
                stats = new { calcCount, cinemaCount, modsCount, tasksTotal, tasksDone }
            });
        }

        [HttpPost("change-password")]
        public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest req)
        {
            var (caller, decision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || decision == null || decision.IsBanned)
                return StatusCode(403, new { message = "Потрібна авторизація" });

            if (req == null || string.IsNullOrWhiteSpace(req.CurrentPassword) || string.IsNullOrWhiteSpace(req.NewPassword))
                return BadRequest(new { message = "Введіть поточний та новий пароль" });

            if (req.NewPassword.Length < 6)
                return BadRequest(new { message = "Новий пароль — щонайменше 6 символів" });

            var (compromised, breachCount) = await _pwned.CheckAsync(req.NewPassword);
            if (compromised)
                return BadRequest(new { message = $"Цей пароль зустрічався у витоках даних ({breachCount:N0} разів). Оберіть інший пароль." });

            var user = await _context.Users.FindAsync(caller.Id);
            if (user == null) return NotFound();

            if (!_passwords.VerifyPassword(req.CurrentPassword, user.PasswordHash, out _))
                return BadRequest(new { message = "Поточний пароль невірний" });

            user.PasswordHash = _passwords.HashPassword(req.NewPassword);
            await _context.SaveChangesAsync();
            return Ok(new { message = "Пароль успішно змінено" });
        }

        [HttpPut("profile/{userId}")]
        public async Task<IActionResult> UpdateProfile(int userId, [FromBody] UpdateProfileRequest request)
        {
            var (caller, callerDecision) = await _access.ResolveCallerAsync(_context, Request);
            if (caller == null || callerDecision == null || callerDecision.IsBanned)
                return StatusCode(403, new { message = "Потрібна авторизація" });

            if (caller.Id != userId && !callerDecision.CanAccessAdmin)
                return StatusCode(403, new { message = "Немає прав на зміну чужого профілю" });

            if (request == null || string.IsNullOrWhiteSpace(request.Username))
                return BadRequest(new { message = "Вкажіть ім'я" });

            var user = await _context.Users.FindAsync(userId);
            if (user == null) return NotFound(new { message = "Користувача не знайдено" });

            string normPhone = string.Empty;
            if (!string.IsNullOrWhiteSpace(request.Phone))
            {
                if (!PhoneValidationService.TryValidateUkrainianPhone(request.Phone, out normPhone, out _, out string phoneErr))
                    return BadRequest(new { message = phoneErr });

                if (await _context.Users.AnyAsync(u => u.Phone == normPhone && u.Id != userId))
                    return BadRequest(new { message = "Цей номер уже використовується іншим акаунтом" });
            }

            user.Username = request.Username.Trim();
            user.Phone = normPhone;
            await _context.SaveChangesAsync();

            var updated = await _access.EvaluateUserAsync(_context, user);
            return Ok(new
            {
                message = "Профіль збережено",
                username = user.Username,
                phone = string.IsNullOrEmpty(user.Phone) ? "" : "+" + user.Phone,
                canAccessAdmin = updated.CanAccessAdmin,
                canAccessBuilder3D = updated.CanAccessBuilder3D
            });
        }
    }
}
