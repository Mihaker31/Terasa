using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using WebApplication1.Data;

namespace WebApplication1.Services;

public sealed record R2Config(
    string AccountId,
    string AccessKeyId,
    string SecretAccessKey,
    string BucketName,
    string PublicBaseUrl,
    bool FromEnvironment)
{
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(AccountId) &&
        !string.IsNullOrWhiteSpace(AccessKeyId) &&
        !string.IsNullOrWhiteSpace(SecretAccessKey) &&
        !string.IsNullOrWhiteSpace(BucketName) &&
        !string.IsNullOrWhiteSpace(PublicBaseUrl);
}

public sealed record R2PresignedUpload(
    string UploadUrl,
    string PublicUrl,
    string ObjectKey,
    int ExpiresInSeconds);

public sealed record R2ConnectionTestResult(
    bool Ok,
    string Message,
    int StatusCode);

public class R2StorageService
{
    private const string Region = "auto";
    private const string Service = "s3";
    private const string EmptyPayloadSha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private static readonly Regex AccountIdRegex = new(@"^[a-fA-F0-9]{16,64}$", RegexOptions.Compiled);
    private static readonly Regex BucketRegex = new(@"^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$", RegexOptions.Compiled);

    public const string SettingAccountId = "R2AccountId";
    public const string SettingAccessKeyId = "R2AccessKeyId";
    public const string SettingSecretAccessKey = "R2SecretAccessKey";
    public const string SettingBucketName = "R2BucketName";
    public const string SettingPublicBaseUrl = "R2PublicBaseUrl";

    private readonly IHttpClientFactory _httpFactory;
    private readonly IConfiguration _config;

    public R2StorageService(IHttpClientFactory httpFactory, IConfiguration config)
    {
        _httpFactory = httpFactory;
        _config = config;
    }

    public async Task<R2Config> ResolveConfigAsync(AppDbContext db, CancellationToken ct = default)
    {
        var keys = new[]
        {
            SettingAccountId,
            SettingAccessKeyId,
            SettingSecretAccessKey,
            SettingBucketName,
            SettingPublicBaseUrl
        };

        var dbMap = await db.AppSettings
            .AsNoTracking()
            .Where(s => keys.Contains(s.Key))
            .ToDictionaryAsync(s => s.Key, s => (s.Value ?? string.Empty).Trim(), ct);

        string FromDb(string key) => dbMap.TryGetValue(key, out var val) ? val : string.Empty;
        string FromEnv(string envKey, string cfgKey) =>
            (Environment.GetEnvironmentVariable(envKey) ?? _config[cfgKey] ?? string.Empty).Trim();

        string dbAccount = FromDb(SettingAccountId);
        string dbAccess = FromDb(SettingAccessKeyId);
        string dbSecret = FromDb(SettingSecretAccessKey);
        string dbBucket = FromDb(SettingBucketName);
        string dbPublic = FromDb(SettingPublicBaseUrl);

        bool hasAnyDb = !string.IsNullOrEmpty(dbAccount)
                        || !string.IsNullOrEmpty(dbAccess)
                        || !string.IsNullOrEmpty(dbSecret)
                        || !string.IsNullOrEmpty(dbBucket)
                        || !string.IsNullOrEmpty(dbPublic);

        string accountId = !string.IsNullOrEmpty(dbAccount) ? dbAccount : FromEnv("R2_ACCOUNT_ID", "R2:AccountId");
        string accessKey = !string.IsNullOrEmpty(dbAccess) ? dbAccess : FromEnv("R2_ACCESS_KEY_ID", "R2:AccessKeyId");
        string secretKey = !string.IsNullOrEmpty(dbSecret) ? dbSecret : FromEnv("R2_SECRET_ACCESS_KEY", "R2:SecretAccessKey");
        string bucket = !string.IsNullOrEmpty(dbBucket) ? dbBucket : FromEnv("R2_BUCKET", "R2:BucketName");
        string publicUrl = !string.IsNullOrEmpty(dbPublic) ? dbPublic : FromEnv("R2_PUBLIC_URL", "R2:PublicBaseUrl");

        publicUrl = NormalizePublicBaseUrl(publicUrl);

        return new R2Config(
            AccountId: accountId.Trim(),
            AccessKeyId: accessKey.Trim(),
            SecretAccessKey: secretKey.Trim(),
            BucketName: bucket.Trim().ToLowerInvariant(),
            PublicBaseUrl: publicUrl,
            FromEnvironment: !hasAnyDb && !string.IsNullOrEmpty(accountId)
        );
    }

    public static string? ValidateConfigInputs(string accountId, string bucketName, string publicBaseUrl)
    {
        if (!AccountIdRegex.IsMatch(accountId))
            return "Account ID має містити 16–64 hex-символи (знайдіть його у Cloudflare Dashboard → R2).";

        if (!BucketRegex.IsMatch(bucketName))
            return "Назва бакета має містити лише малі латинські літери, цифри, дефіси або крапки (3–63 символи).";

        if (!Uri.TryCreate(publicBaseUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return "Публічний URL бакета має починатися з https:// (наприклад, https://pub-xxxx.r2.dev або власний домен).";

        return null;
    }

    public static string NormalizePublicBaseUrl(string? raw)
    {
        string clean = (raw ?? string.Empty).Trim().TrimEnd('/');
        return clean;
    }

    public R2PresignedUpload CreatePresignedPutUrl(
        R2Config cfg,
        string subDir,
        string extension,
        int expiresSeconds = 3600)
    {
        if (!cfg.IsConfigured)
            throw new InvalidOperationException("Cloudflare R2 не налаштовано.");

        var validationErr = ValidateConfigInputs(cfg.AccountId, cfg.BucketName, cfg.PublicBaseUrl);
        if (validationErr is not null)
            throw new InvalidOperationException(validationErr);

        expiresSeconds = Math.Clamp(expiresSeconds, 60, 21600);

        string safeSubDir = subDir.Equals("audio", StringComparison.OrdinalIgnoreCase) ? "audio" : "videos";
        string cleanExt = extension.StartsWith('.') ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant();
        string fileName = $"{safeSubDir}_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..10]}{cleanExt}";
        string objectKey = $"cinema/{safeSubDir}/{fileName}";

        DateTime utcNow = DateTime.UtcNow;
        string amzDate = utcNow.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
        string dateStamp = utcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

        string host = $"{cfg.AccountId}.r2.cloudflarestorage.com";
        string credentialScope = $"{dateStamp}/{Region}/{Service}/aws4_request";
        string canonicalUri = $"/{AwsUriEncode(cfg.BucketName, encodeSlash: true)}/{AwsUriEncode(objectKey, encodeSlash: false)}";

        var queryParams = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["X-Amz-Algorithm"] = "AWS4-HMAC-SHA256",
            ["X-Amz-Credential"] = $"{cfg.AccessKeyId}/{credentialScope}",
            ["X-Amz-Date"] = amzDate,
            ["X-Amz-Expires"] = expiresSeconds.ToString(CultureInfo.InvariantCulture),
            ["X-Amz-SignedHeaders"] = "host"
        };

        string canonicalQuery = string.Join("&",
            queryParams.Select(kv => $"{AwsUriEncode(kv.Key, true)}={AwsUriEncode(kv.Value, true)}"));

        string canonicalHeaders = $"host:{host}\n";
        string signedHeaders = "host";

        string canonicalRequest = string.Join("\n",
            "PUT",
            canonicalUri,
            canonicalQuery,
            canonicalHeaders,
            signedHeaders,
            "UNSIGNED-PAYLOAD");

        string stringToSign = string.Join("\n",
            "AWS4-HMAC-SHA256",
            amzDate,
            credentialScope,
            Sha256Hex(canonicalRequest));

        byte[] signingKey = DeriveSigningKey(cfg.SecretAccessKey, dateStamp, Region, Service);
        string signature = HmacSha256Hex(signingKey, stringToSign);

        string uploadUrl = $"https://{host}{canonicalUri}?{canonicalQuery}&X-Amz-Signature={signature}";
        string publicUrl = $"{cfg.PublicBaseUrl}/{objectKey}";

        return new R2PresignedUpload(uploadUrl, publicUrl, objectKey, expiresSeconds);
    }

    public async Task<R2ConnectionTestResult> TestConnectionAsync(R2Config cfg, CancellationToken ct = default)
    {
        if (!cfg.IsConfigured)
            return new R2ConnectionTestResult(false, "Не заповнені всі обов'язкові параметри R2.", 400);

        var validationErr = ValidateConfigInputs(cfg.AccountId, cfg.BucketName, cfg.PublicBaseUrl);
        if (validationErr is not null)
            return new R2ConnectionTestResult(false, validationErr, 400);

        try
        {
            using var req = CreateSignedRequest(HttpMethod.Head, cfg, objectKey: null);
            var client = _httpFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(10);
            using var resp = await client.SendAsync(req, ct);

            int code = (int)resp.StatusCode;
            if (resp.IsSuccessStatusCode)
                return new R2ConnectionTestResult(true, $"Підключення до бакета «{cfg.BucketName}» успішне.", code);

            return code switch
            {
                403 => new R2ConnectionTestResult(false, "Доступ заборонено (403). Перевірте Access Key ID, Secret Key та права токена R2 (Object Read & Write).", code),
                404 => new R2ConnectionTestResult(false, $"Бакет «{cfg.BucketName}» не знайдено (404). Перевірте Account ID і точну назву бакета.", code),
                _ => new R2ConnectionTestResult(false, $"Cloudflare R2 повернув код {code}. Перевірте параметри підключення.", code)
            };
        }
        catch (TaskCanceledException)
        {
            return new R2ConnectionTestResult(false, "Таймаут підключення до Cloudflare R2.", 504);
        }
        catch
        {
            return new R2ConnectionTestResult(false, "Не вдалося встановити з'єднання з Cloudflare R2.", 502);
        }
    }

    public string? TryExtractObjectKey(string? mediaUrl, R2Config cfg)
    {
        if (string.IsNullOrWhiteSpace(mediaUrl) || !cfg.IsConfigured)
            return null;

        string cleanUrl = mediaUrl.Trim();
        string prefix = cfg.PublicBaseUrl + "/";
        if (!cleanUrl.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;

        string rawKey = cleanUrl[prefix.Length..];
        int qIdx = rawKey.IndexOfAny(['?', '#']);
        if (qIdx >= 0) rawKey = rawKey[..qIdx];

        string decoded = Uri.UnescapeDataString(rawKey).TrimStart('/');
        if (string.IsNullOrWhiteSpace(decoded) || decoded.Contains(".."))
            return null;

        if (!decoded.StartsWith("cinema/", StringComparison.OrdinalIgnoreCase))
            return null;

        return decoded;
    }

    public async Task<bool> DeleteObjectAsync(R2Config cfg, string objectKey, CancellationToken ct = default)
    {
        if (!cfg.IsConfigured || string.IsNullOrWhiteSpace(objectKey))
            return false;

        if (ValidateConfigInputs(cfg.AccountId, cfg.BucketName, cfg.PublicBaseUrl) is not null)
            return false;

        try
        {
            using var req = CreateSignedRequest(HttpMethod.Delete, cfg, objectKey);
            var client = _httpFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);
            using var resp = await client.SendAsync(req, ct);
            return resp.IsSuccessStatusCode || (int)resp.StatusCode == 404;
        }
        catch
        {
            return false;
        }
    }

    private static HttpRequestMessage CreateSignedRequest(HttpMethod method, R2Config cfg, string? objectKey)
    {
        DateTime utcNow = DateTime.UtcNow;
        string amzDate = utcNow.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
        string dateStamp = utcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

        string host = $"{cfg.AccountId}.r2.cloudflarestorage.com";
        string credentialScope = $"{dateStamp}/{Region}/{Service}/aws4_request";
        string canonicalUri = string.IsNullOrWhiteSpace(objectKey)
            ? $"/{AwsUriEncode(cfg.BucketName, encodeSlash: true)}"
            : $"/{AwsUriEncode(cfg.BucketName, encodeSlash: true)}/{AwsUriEncode(objectKey, encodeSlash: false)}";

        string canonicalHeaders =
            $"host:{host}\n" +
            $"x-amz-content-sha256:{EmptyPayloadSha256}\n" +
            $"x-amz-date:{amzDate}\n";

        const string signedHeaders = "host;x-amz-content-sha256;x-amz-date";

        string canonicalRequest = string.Join("\n",
            method.Method,
            canonicalUri,
            string.Empty,
            canonicalHeaders,
            signedHeaders,
            EmptyPayloadSha256);

        string stringToSign = string.Join("\n",
            "AWS4-HMAC-SHA256",
            amzDate,
            credentialScope,
            Sha256Hex(canonicalRequest));

        byte[] signingKey = DeriveSigningKey(cfg.SecretAccessKey, dateStamp, Region, Service);
        string signature = HmacSha256Hex(signingKey, stringToSign);

        string authHeader =
            $"AWS4-HMAC-SHA256 Credential={cfg.AccessKeyId}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}";

        var req = new HttpRequestMessage(method, $"https://{host}{canonicalUri}");
        req.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        req.Headers.TryAddWithoutValidation("x-amz-content-sha256", EmptyPayloadSha256);
        req.Headers.TryAddWithoutValidation("Authorization", authHeader);
        req.Headers.Host = host;
        return req;
    }

    private static byte[] DeriveSigningKey(string secretKey, string dateStamp, string region, string service)
    {
        byte[] kSecret = Encoding.UTF8.GetBytes("AWS4" + secretKey);
        byte[] kDate = HmacSha256(kSecret, dateStamp);
        byte[] kRegion = HmacSha256(kDate, region);
        byte[] kService = HmacSha256(kRegion, service);
        return HmacSha256(kService, "aws4_request");
    }

    private static byte[] HmacSha256(byte[] key, string data)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
    }

    private static string HmacSha256Hex(byte[] key, string data) =>
        Convert.ToHexString(HmacSha256(key, data)).ToLowerInvariant();

    private static string Sha256Hex(string data) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data))).ToLowerInvariant();

    private static string AwsUriEncode(string value, bool encodeSlash)
    {
        var sb = new StringBuilder(value.Length * 2);
        foreach (byte b in Encoding.UTF8.GetBytes(value))
        {
            char c = (char)b;
            bool isUnreserved = (c >= 'A' && c <= 'Z')
                                || (c >= 'a' && c <= 'z')
                                || (c >= '0' && c <= '9')
                                || c == '-' || c == '_' || c == '.' || c == '~';

            if (isUnreserved || (!encodeSlash && c == '/'))
                sb.Append(c);
            else
                sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}
