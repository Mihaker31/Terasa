using System.Security.Cryptography;
using System.Text;
using WebApplication1.Data;
using WebApplication1.Models;

namespace WebApplication1.Services
{
    public class SessionTokenService
    {
        public const string CookieName = "terasa_auth";
        private static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(30);

        private byte[] _signingKey;
        private readonly object _keyLock = new();

        public SessionTokenService()
        {
            string? envSecret = Environment.GetEnvironmentVariable("TERASA_SESSION_SECRET");
            if (!string.IsNullOrWhiteSpace(envSecret) && envSecret.Trim().Length >= 16)
            {
                _signingKey = SHA256.HashData(Encoding.UTF8.GetBytes(envSecret.Trim()));
            }
            else
            {
                _signingKey = RandomNumberGenerator.GetBytes(32);
            }
        }

        /// <summary>
        /// Loads or persists the HMAC signing key in AppSettings so sessions survive restarts
        /// on both SQLite+Volume and PostgreSQL deployments even if TERASA_SESSION_SECRET is not set.
        /// </summary>
        public void InitializePersistentKey(AppDbContext db)
        {
            string? envSecret = Environment.GetEnvironmentVariable("TERASA_SESSION_SECRET");
            if (!string.IsNullOrWhiteSpace(envSecret) && envSecret.Trim().Length >= 16)
            {
                lock (_keyLock)
                {
                    _signingKey = SHA256.HashData(Encoding.UTF8.GetBytes(envSecret.Trim()));
                }
                return;
            }

            try
            {
                var setting = db.AppSettings.FirstOrDefault(s => s.Key == "SessionSigningKey");
                if (setting != null && !string.IsNullOrWhiteSpace(setting.Value))
                {
                    byte[] decoded = Convert.FromBase64String(setting.Value.Trim());
                    if (decoded.Length >= 32)
                    {
                        lock (_keyLock) { _signingKey = decoded; }
                        return;
                    }
                }

                byte[] fresh = RandomNumberGenerator.GetBytes(32);
                string encoded = Convert.ToBase64String(fresh);
                if (setting == null)
                    db.AppSettings.Add(new AppSetting { Key = "SessionSigningKey", Value = encoded });
                else
                    setting.Value = encoded;

                db.SaveChanges();
                lock (_keyLock) { _signingKey = fresh; }
            }
            catch
            {
                // Fallback to in-memory random key initialized in constructor
            }
        }

        public string CreateToken(int userId, TimeSpan? lifetime = null)
        {
            if (userId <= 0) throw new ArgumentOutOfRangeException(nameof(userId));
            long exp = DateTimeOffset.UtcNow.Add(lifetime ?? DefaultLifetime).ToUnixTimeSeconds();
            string payload = $"v1.{userId}.{exp}";
            string sig = ComputeSignature(payload);
            return $"{payload}.{sig}";
        }

        public bool TryValidateToken(string? token, out int userId)
        {
            userId = 0;
            if (string.IsNullOrWhiteSpace(token)) return false;

            var parts = token.Trim().Split('.');
            if (parts.Length != 4 || parts[0] != "v1") return false;
            if (!int.TryParse(parts[1], out int parsedId) || parsedId <= 0) return false;
            if (!long.TryParse(parts[2], out long expUnix)) return false;

            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expUnix)
                return false;

            string payload = $"{parts[0]}.{parts[1]}.{parts[2]}";
            string expectedSig = ComputeSignature(payload);

            byte[] actualBytes = Encoding.UTF8.GetBytes(parts[3]);
            byte[] expectedBytes = Encoding.UTF8.GetBytes(expectedSig);
            if (actualBytes.Length != expectedBytes.Length ||
                !CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
            {
                return false;
            }

            userId = parsedId;
            return true;
        }

        public void AppendSessionCookie(HttpResponse response, HttpRequest request, int userId)
        {
            string token = CreateToken(userId);
            bool isHttps = request.IsHttps ||
                           string.Equals(request.Headers["X-Forwarded-Proto"].FirstOrDefault(), "https", StringComparison.OrdinalIgnoreCase);

            response.Cookies.Append(CookieName, token, new CookieOptions
            {
                HttpOnly = true,
                Secure = isHttps,
                SameSite = SameSiteMode.Lax,
                Path = "/",
                IsEssential = true,
                Expires = DateTimeOffset.UtcNow.Add(DefaultLifetime)
            });
        }

        public void ClearSessionCookie(HttpResponse response, HttpRequest request)
        {
            bool isHttps = request.IsHttps ||
                           string.Equals(request.Headers["X-Forwarded-Proto"].FirstOrDefault(), "https", StringComparison.OrdinalIgnoreCase);

            response.Cookies.Delete(CookieName, new CookieOptions
            {
                HttpOnly = true,
                Secure = isHttps,
                SameSite = SameSiteMode.Lax,
                Path = "/"
            });
        }

        private string ComputeSignature(string payload)
        {
            byte[] keyCopy;
            lock (_keyLock) { keyCopy = _signingKey; }
            using var hmac = new HMACSHA256(keyCopy);
            byte[] hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
            return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
    }
}
