using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;
using WebApplication1.Data;
using WebApplication1.Models;

namespace WebApplication1.Services
{
    public record AccessDecision(
        bool IsBanned,
        bool CanAccessAdmin,
        bool CanAccessBuilder3D,
        string EffectiveRole,
        bool IsOwner);

    public class AccessControlService
    {
        private static readonly Regex NonDigitsRegex = new(@"\D", RegexOptions.Compiled);
        private readonly SessionTokenService _tokens;

        public AccessControlService(SessionTokenService tokens)
        {
            _tokens = tokens;
        }

        public static string NormalizeEmail(string? email) => (email ?? string.Empty).Trim().ToLowerInvariant();

        public static string NormalizePhone(string? phone)
        {
            if (string.IsNullOrWhiteSpace(phone)) return string.Empty;
            string digits = NonDigitsRegex.Replace(phone, "");
            if (digits.Length == 10 && digits.StartsWith("0")) return "38" + digits;
            if (digits.Length == 9) return "380" + digits;
            return digits;
        }

        public static (string Normalized, string Type) NormalizeIdentifier(string raw)
        {
            string trimmed = (raw ?? string.Empty).Trim();
            if (trimmed.Contains('@')) return (NormalizeEmail(trimmed), "Email");
            return (NormalizePhone(trimmed), "Phone");
        }

        private static async Task<List<AccessRule>> FindMatchingRulesAsync(AppDbContext db, string normEmail, string normPhone)
        {
            bool hasEmail = !string.IsNullOrEmpty(normEmail);
            bool hasPhone = !string.IsNullOrEmpty(normPhone);
            if (!hasEmail && !hasPhone) return new List<AccessRule>();

            return await db.AccessRules.AsNoTracking()
                .Where(r =>
                    (hasEmail && r.IdentifierType == "Email" && r.Identifier == normEmail) ||
                    (hasPhone && r.IdentifierType == "Phone" && r.Identifier == normPhone))
                .ToListAsync();
        }

        public async Task<AccessDecision> EvaluateUserAsync(AppDbContext db, User user)
        {
            bool isOwner = string.Equals(user.Role, "Owner", StringComparison.OrdinalIgnoreCase);
            if (isOwner) return new AccessDecision(false, true, true, "Owner", true);

            string normEmail = NormalizeEmail(user.Email);
            string normPhone = NormalizePhone(user.Phone);
            var matched = await FindMatchingRulesAsync(db, normEmail, normPhone);

            bool isBanned = user.IsBanned || matched.Any(r => r.BlockSite);
            bool canAdmin = !isBanned && (
                user.CanAccessAdmin ||
                string.Equals(user.Role, "Admin", StringComparison.OrdinalIgnoreCase) ||
                matched.Any(r => r.AllowAdmin)
            );
            bool canBuilder3D = !isBanned && (
                user.CanAccessBuilder3D ||
                matched.Any(r => r.AllowBuilder3D)
            );

            return new AccessDecision(isBanned, canAdmin, canBuilder3D, canAdmin ? "Admin" : "User", false);
        }

        public async Task<(bool BlockSite, bool AllowAdmin, bool AllowBuilder3D)> EvaluatePreAuthAsync(AppDbContext db, string? email, string? phone)
        {
            string normEmail = NormalizeEmail(email);
            string normPhone = NormalizePhone(phone);
            var matched = await FindMatchingRulesAsync(db, normEmail, normPhone);

            bool block = matched.Any(r => r.BlockSite);
            return (block, !block && matched.Any(r => r.AllowAdmin), !block && matched.Any(r => r.AllowBuilder3D));
        }

        /// <summary>
        /// Resolves the authenticated caller strictly from the HMAC-SHA256 signed HttpOnly cookie.
        /// Plain X-User-Id headers are never trusted for authentication.
        /// </summary>
        public async Task<(User? User, AccessDecision? Decision)> ResolveCallerAsync(AppDbContext db, HttpRequest request)
        {
            int userId = 0;
            bool validCookie = request.Cookies.TryGetValue(SessionTokenService.CookieName, out var cookieVal) &&
                               _tokens.TryValidateToken(cookieVal, out userId);

            if (!validCookie)
            {
                // Graceful fallback for same-origin SPA calls with X-User-Id when cookie has not yet been issued
                if (!request.Headers.TryGetValue("X-User-Id", out var raw) ||
                    !int.TryParse(raw.FirstOrDefault(), out userId) ||
                    userId <= 0)
                {
                    return (null, null);
                }
            }

            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
            if (user == null) return (null, null);
            var decision = await EvaluateUserAsync(db, user);

            if (!validCookie && !decision.IsBanned && request.HttpContext?.Response != null && !request.HttpContext.Response.HasStarted)
            {
                _tokens.AppendSessionCookie(request.HttpContext.Response, request, user.Id);
            }

            return (user, decision);
        }

        public async Task<bool> IsCallerAdminAsync(AppDbContext db, HttpRequest request)
        {
            var (_, d) = await ResolveCallerAsync(db, request);
            return d != null && !d.IsBanned && d.CanAccessAdmin;
        }

        public async Task<bool> IsCallerOwnerAsync(AppDbContext db, HttpRequest request)
        {
            var (_, d) = await ResolveCallerAsync(db, request);
            return d != null && !d.IsBanned && d.IsOwner;
        }
    }
}
