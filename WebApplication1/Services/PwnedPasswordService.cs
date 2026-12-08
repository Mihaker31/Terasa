using System.Security.Cryptography;
using System.Text;

namespace WebApplication1.Services
{
    public class PwnedPasswordService
    {
        private readonly IHttpClientFactory _httpFactory;
        private readonly IHostEnvironment _env;

        public PwnedPasswordService(IHttpClientFactory httpFactory, IHostEnvironment env)
        {
            _httpFactory = httpFactory;
            _env = env;
        }

        public static (string Prefix, string Suffix) ComputeSha1PrefixSuffix(string password)
        {
            byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(password));
            string hex = Convert.ToHexString(hash);
            return (hex[..5], hex[5..]);
        }

        public static int ParseRangeResponse(string responseBody, string expectedSuffix)
        {
            if (string.IsNullOrWhiteSpace(responseBody) || string.IsNullOrWhiteSpace(expectedSuffix))
                return 0;

            using var reader = new StringReader(responseBody);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                var suffixSpan = line.AsSpan(0, colon).Trim();
                if (suffixSpan.Equals(expectedSuffix.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(line.AsSpan(colon + 1).Trim(), out int count))
                        return count;
                }
            }
            return 0;
        }

        public async Task<(bool IsCompromised, int BreachCount)> CheckAsync(string password, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(password) || _env.IsEnvironment("Testing"))
                return (false, 0);

            try
            {
                var (prefix, suffix) = ComputeSha1PrefixSuffix(password);
                var client = _httpFactory.CreateClient();
                client.Timeout = TimeSpan.FromMilliseconds(2500);
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.pwnedpasswords.com/range/{prefix}");
                req.Headers.TryAddWithoutValidation("Add-Padding", "true");
                req.Headers.TryAddWithoutValidation("User-Agent", "TerasaWebApp/1.8");

                using var resp = await client.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) return (false, 0);

                string body = await resp.Content.ReadAsStringAsync(ct);
                int count = ParseRangeResponse(body, suffix);
                return (count > 0, count);
            }
            catch
            {
                // Fail-open so offline/slow HIBP never blocks user registration
                return (false, 0);
            }
        }
    }
}
