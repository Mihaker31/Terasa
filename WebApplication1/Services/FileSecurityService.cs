using Microsoft.EntityFrameworkCore;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WebApplication1.Data;

namespace WebApplication1.Services
{
    public record FileScanResult(
        bool IsClean,
        string Status,
        string Details,
        string Sha256,
        string ScannerEngine);

    public class FileSecurityService
    {
        private readonly IHttpClientFactory _httpFactory;

        private static readonly HashSet<string> AllowedModExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".zip", ".7z", ".rar", ".pak", ".mod", ".vpk", ".scs", ".mcpack", ".mcaddon", ".json", ".txt"
        };

        private static readonly HashSet<string> AllowedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".webp", ".gif"
        };

        private static readonly HashSet<string> DangerousInnerExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".bat", ".cmd", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh",
            ".ps1", ".psm1", ".scr", ".pif", ".msi", ".msp", ".com", ".hta", ".cpl",
            ".reg", ".lnk", ".inf", ".sys", ".drv", ".sh", ".jar"
        };

        // Standard EICAR antivirus test string + suspicious dropper indicators
        private const string EicarSignature = @"X5O!P%@AP[4\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*";

        private static readonly string[] SuspiciousPatterns =
        {
            "powershell -enc",
            "powershell.exe -w hidden",
            "invoke-expression",
            "certutil -urlcache",
            "mshta http",
            "wscript.shell",
            "cmd.exe /c curl",
            "cmd.exe /c powershell"
        };

        public FileSecurityService(IHttpClientFactory httpFactory)
        {
            _httpFactory = httpFactory;
        }

        public async Task<FileScanResult> ScanUploadedFileAsync(AppDbContext db, IFormFile file, bool isImage)
        {
            if (file == null || file.Length == 0)
                return new(false, "Blocked", "Файл порожній", "", "LocalGuard");

            long maxBytes = isImage ? 5L * 1024 * 1024 : 50L * 1024 * 1024;
            if (file.Length > maxBytes)
                return new(false, "Blocked", $"Файл перевищує ліміт ({maxBytes / (1024 * 1024)} МБ)", "", "LocalGuard");

            string ext = Path.GetExtension(file.FileName ?? string.Empty).ToLowerInvariant();
            var allowSet = isImage ? AllowedImageExtensions : AllowedModExtensions;
            if (!allowSet.Contains(ext))
                return new(false, "Blocked", $"Заборонене розширення файлу: {ext}", "", "LocalGuard");

            using var ms = new MemoryStream((int)Math.Min(file.Length, maxBytes));
            await file.CopyToAsync(ms);
            byte[] bytes = ms.ToArray();

            string sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

            // 1. Check executable magic headers (MZ / ELF / Mach-O)
            if (HasExecutableSignature(bytes))
                return new(false, "Blocked", "Виявлено виконуваний бінарний файл (PE/ELF), замаскований під інший формат!", sha256, "LocalGuard");

            // 2. Verify magic bytes match extension
            if (isImage && !MatchesImageMagic(ext, bytes))
                return new(false, "Blocked", "Вміст файлу не відповідає формату зображення", sha256, "LocalGuard");

            if (!isImage && ext is ".zip" or ".mcpack" or ".mcaddon" && !StartsWith(bytes, 0x50, 0x4B))
                return new(false, "Blocked", "Файл має розширення ZIP, але не є коректним ZIP-архівом", sha256, "LocalGuard");

            if (!isImage && ext == ".7z" && !StartsWith(bytes, 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C))
                return new(false, "Blocked", "Файл не відповідає сигнатурі 7z", sha256, "LocalGuard");

            if (!isImage && ext == ".rar" && !StartsWith(bytes, 0x52, 0x61, 0x72, 0x21))
                return new(false, "Blocked", "Файл не відповідає сигнатурі RAR", sha256, "LocalGuard");

            // 3. Scan raw payload for EICAR & dropper strings
            string sampleText = ExtractAsciiPreview(bytes, 2 * 1024 * 1024);
            if (sampleText.Contains(EicarSignature, StringComparison.Ordinal))
                return new(false, "Blocked", "Виявлено вірусну сигнатуру (EICAR Test Virus)!", sha256, "LocalGuard");

            if (!isImage)
            {
                string lowerSample = sampleText.ToLowerInvariant();
                foreach (var pat in SuspiciousPatterns)
                {
                    if (lowerSample.Contains(pat))
                        return new(false, "Blocked", $"Виявлено підозрілий скрипт ({pat})", sha256, "LocalGuard");
                }
            }

            // 4. Deep ZIP Archive Inspection (Zip Slip, Zip Bomb, dangerous inner files, inner MZ headers)
            int innerCount = 0;
            if (!isImage && (ext is ".zip" or ".mcpack" or ".mcaddon"))
            {
                var zipCheck = InspectZipArchive(bytes, sha256, out innerCount);
                if (!zipCheck.IsClean) return zipCheck;
            }

            // 5. Optional VirusTotal API v3 reputation check by SHA-256
            string? vtKey = (await db.AppSettings.AsNoTracking()
                .FirstOrDefaultAsync(s => s.Key == "VirusTotalApiKey"))?.Value;

            if (!string.IsNullOrWhiteSpace(vtKey))
            {
                var vt = await CheckVirusTotalHashAsync(vtKey.Trim(), sha256);
                if (vt != null)
                {
                    if (!vt.IsClean) return vt;
                    return new(true, "VerifiedVT",
                        innerCount > 0 ? $"Локальний аналіз ({innerCount} файлів) + {vt.Details}" : $"Локальний аналіз + {vt.Details}",
                        sha256, "Локальна перевірка + VirusTotal");
                }
            }

            string okMsg = innerCount > 0
                ? $"Локальна перевірка: формат, сигнатури та ZIP-захист ОК ({innerCount} файлів в архіві; зовнішній антивірус не підключено)"
                : "Локальна перевірка: формат, сигнатури та відсутність виконуваного коду ОК (зовнішній антивірус не підключено)";

            return new(true, "VerifiedLocal", okMsg, sha256, "Локальна перевірка + SHA-256");
        }

        private static FileScanResult InspectZipArchive(byte[] zipBytes, string sha256, out int entryCount)
        {
            entryCount = 0;
            try
            {
                using var ms = new MemoryStream(zipBytes);
                using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);

                if (archive.Entries.Count > 2000)
                    return new(false, "Blocked", "Занадто багато файлів в архіві (можлива Zip-бомба)", sha256, "LocalGuard");

                long totalDeclaredUncompressed = 0;
                long totalActualInspected = 0;
                const long maxTotalUncompressed = 250L * 1024 * 1024;
                const long maxTotalInspected = 32L * 1024 * 1024;
                const int perEntryInspectCap = 65536;
                byte[] buf = new byte[perEntryInspectCap];

                foreach (var entry in archive.Entries)
                {
                    entryCount++;
                    string fullName = entry.FullName.Replace('\\', '/');

                    // Zip Slip protection
                    if (fullName.Contains("..") || fullName.StartsWith("/") || fullName.Contains(":"))
                        return new(false, "Blocked", $"Виявлено спробу Zip Slip у шляху: {entry.Name}", sha256, "LocalGuard");

                    totalDeclaredUncompressed += entry.Length;
                    if (totalDeclaredUncompressed > maxTotalUncompressed)
                        return new(false, "Blocked", "Перевищено ліміт розпакованого розміру (захист від Zip-бомби)", sha256, "LocalGuard");

                    if (entry.CompressedLength > 0 && entry.Length > 5 * 1024 * 1024 && (entry.Length / entry.CompressedLength) > 100)
                        return new(false, "Blocked", "Аномальний коефіцієнт стиснення (підозра на Zip-бомбу)", sha256, "LocalGuard");

                    if (string.IsNullOrEmpty(entry.Name)) continue;

                    string innerExt = Path.GetExtension(entry.Name).ToLowerInvariant();
                    if (DangerousInnerExtensions.Contains(innerExt))
                        return new(false, "Blocked", $"Заборонений виконуваний файл усередині архіву: {entry.Name}", sha256, "LocalGuard");

                    // Loop-read up to 64 KB (DeflateStream.Read may return partial chunks in .NET 6+)
                    using var es = entry.Open();
                    int totalRead = 0;
                    while (totalRead < perEntryInspectCap)
                    {
                        int n = es.Read(buf, totalRead, perEntryInspectCap - totalRead);
                        if (n <= 0) break;
                        totalRead += n;
                    }

                    totalActualInspected += totalRead;
                    if (totalActualInspected > maxTotalInspected)
                        return new(false, "Blocked", "Перевищено ліміт інспекції архіву (підозра на Zip-бомбу)", sha256, "LocalGuard");

                    if (totalRead >= 4)
                    {
                        var slice = buf.AsSpan(0, totalRead);
                        if (HasExecutableSignature(slice))
                            return new(false, "Blocked", $"Виявлено прихований виконуваний код у файлі: {entry.Name}", sha256, "LocalGuard");

                        string txt = Encoding.ASCII.GetString(slice);
                        if (txt.Contains(EicarSignature, StringComparison.Ordinal))
                            return new(false, "Blocked", $"Знайдено вірусну сигнатуру EICAR у файлі: {entry.Name}", sha256, "LocalGuard");

                        string low = txt.ToLowerInvariant();
                        foreach (var pat in SuspiciousPatterns)
                        {
                            if (low.Contains(pat))
                                return new(false, "Blocked", $"Підозрілий скрипт ({pat}) у файлі: {entry.Name}", sha256, "LocalGuard");
                        }
                    }
                }

                return new(true, "Clean", "OK", sha256, "LocalGuard");
            }
            catch
            {
                return new(false, "Blocked", "Пошкоджений або зашифрований ZIP-архів неможливо перевірити на віруси", sha256, "LocalGuard");
            }
        }

        private async Task<FileScanResult?> CheckVirusTotalHashAsync(string apiKey, string sha256)
        {
            try
            {
                var client = _httpFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(7);
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://www.virustotal.com/api/v3/files/{sha256}");
                req.Headers.Add("x-apikey", apiKey);

                using var resp = await client.SendAsync(req);
                if (!resp.IsSuccessStatusCode) return null;

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                if (!doc.RootElement.TryGetProperty("data", out var data) ||
                    !data.TryGetProperty("attributes", out var attrs) ||
                    !attrs.TryGetProperty("last_analysis_stats", out var stats))
                {
                    return null;
                }

                int malicious = stats.TryGetProperty("malicious", out var m) && m.ValueKind == JsonValueKind.Number ? m.GetInt32() : 0;
                int suspicious = stats.TryGetProperty("suspicious", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : 0;
                int harmless = stats.TryGetProperty("undetected", out var u) && u.ValueKind == JsonValueKind.Number ? u.GetInt32() : 0;

                if (malicious > 0 || suspicious > 1)
                    return new(false, "Blocked", $"VirusTotal заблокував файл (загроз: {malicious}, підозрілих: {suspicious})", sha256, "VirusTotal");

                return new(true, "Clean", $"VirusTotal: 0 загроз (перевірено {harmless}+ рушіїв)", sha256, "VirusTotal");
            }
            catch
            {
                return null;
            }
        }

        private static bool HasExecutableSignature(ReadOnlySpan<byte> b)
        {
            if (b.Length < 4) return false;
            if (b[0] == 0x4D && b[1] == 0x5A) return true; // Windows PE (MZ)
            if (b[0] == 0x7F && b[1] == 0x45 && b[2] == 0x4C && b[3] == 0x46) return true; // Linux ELF
            if ((b[0] == 0xCF && b[1] == 0xFA && b[2] == 0xED && b[3] == 0xFE) ||
                (b[0] == 0xFE && b[1] == 0xED && b[2] == 0xFA && b[3] == 0xCF)) return true; // Mach-O
            return false;
        }

        private static bool MatchesImageMagic(string ext, byte[] b)
        {
            if (b.Length < 12) return false;
            return ext switch
            {
                ".jpg" or ".jpeg" => StartsWith(b, 0xFF, 0xD8, 0xFF),
                ".png" => StartsWith(b, 0x89, 0x50, 0x4E, 0x47),
                ".gif" => StartsWith(b, 0x47, 0x49, 0x46, 0x38),
                ".webp" => StartsWith(b, 0x52, 0x49, 0x46, 0x46) && b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50,
                _ => false
            };
        }

        private static bool StartsWith(byte[] data, params byte[] sig)
        {
            if (data.Length < sig.Length) return false;
            for (int i = 0; i < sig.Length; i++)
                if (data[i] != sig[i]) return false;
            return true;
        }

        private static string ExtractAsciiPreview(byte[] bytes, int maxLen)
        {
            int len = Math.Min(bytes.Length, maxLen);
            return Encoding.ASCII.GetString(bytes, 0, len);
        }
    }
}
