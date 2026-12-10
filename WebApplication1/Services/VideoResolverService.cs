using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace WebApplication1.Services
{
    public record ResolvedVideoResult(
        bool Ok,
        string ResolvedUrl,
        string SourceType, // youtube | direct | embed | catalog
        string Title,
        string PosterUrl,
        bool AdFiltered,
        string Note);

    public record CleanedHlsResult(
        bool Ok,
        int StatusCode,
        string Content,
        string ContentType,
        string? Error = null);

    public class VideoResolverService
    {
        private readonly IHttpClientFactory _httpFactory;

        private const int MaxUrlLength = 2048;
        private const int MaxRedirects = 4;
        private const int MaxHtmlBytes = 1024 * 1024;    // 1 MB HTML cap
        private const int MaxManifestBytes = 2 * 1024 * 1024; // 2 MB HLS manifest cap
        private const string BrowserUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(400);

        // Shared SSRF-hardened HttpClient: manual redirect validation + DNS IP verification inside ConnectCallback
        private static readonly HttpClient SafeClient = CreateSafeHttpClient();

        private static readonly string[] KnownAdHosts =
        {
            "doubleclick.net", "googlesyndication.com", "googleadservices.com", "adservice.google.",
            "popads.net", "propellerads.com", "exoclick.com", "trafficjunky.net",
            "adsterra.com", "juicyads.com", "hilltopads.net", "clickadu.com",
            "mgid.com", "taboola.com", "outbrain.com", "1xbet", "parimatch", "pin-up"
        };

        private static readonly string[] KnownAdPathTokens =
        {
            "/ads/", "/adv/", "/adserver/", "/vast/", "/vmap/",
            "vast.xml", "vmap.xml", "preroll", "midroll", "postroll",
            "betting", "casino"
        };

        private static readonly Regex DirectMediaExtRegex =
            new(@"\.(?:m3u8|mp4|webm|m4v|mov)(?:[\?#].*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

        private static readonly Regex YouTubeRegex =
            new(@"(?:youtube\.com\/(?:watch\?v=|embed\/|shorts\/|live\/)|youtu\.be\/)([A-Za-z0-9_-]{6,})", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

        private static readonly Regex M3u8InHtmlRegex =
            new(@"(?:https?:)?//[^""'\s<>\\]+\.m3u8(?:[^""'\s<>\\]*)", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

        private static readonly Regex Mp4InHtmlRegex =
            new(@"(?:https?:)?//[^""'\s<>\\]+\.(?:mp4|webm)(?:[^""'\s<>\\]*)", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

        private static readonly Regex VideoSourceSrcRegex =
            new(@"<(?:video|source)\b[^>]*?\bsrc\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

        private static readonly Regex IframeSrcRegex =
            new(@"<iframe\b[^>]*?\bsrc\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

        private static readonly Regex DataPlayerRegex =
            new(@"\bdata-(?:src|url|file|stream|player)\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

        private static readonly Regex MetaTagRegex =
            new(@"<meta\b[^>]+>", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

        private static readonly Regex MetaPropertyRegex =
            new(@"\b(?:property|name)\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

        private static readonly Regex MetaContentRegex =
            new(@"\bcontent\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

        private static readonly Regex TitleTagRegex =
            new(@"<title[^>]*>([^<]+)</title>", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

        private static readonly Regex HlsUriAttrRegex =
            new(@"URI=""([^""]+)""", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

        private static readonly Regex HlsAdDateRangeRegex =
            new(@"(?:SCTE35|X-AD-|INTERSTITIAL|CLASS=""[^""]*\bad\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

        public VideoResolverService(IHttpClientFactory httpFactory)
        {
            _httpFactory = httpFactory;
        }

        private static HttpClient CreateSafeHttpClient()
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectTimeout = TimeSpan.FromSeconds(5),
                MaxConnectionsPerServer = 16,
                ConnectCallback = async (context, ct) =>
                {
                    var host = context.DnsEndPoint.Host;
                    IPAddress[] addresses = IPAddress.TryParse(host, out var literalIp)
                        ? new[] { literalIp }
                        : await Dns.GetHostAddressesAsync(host, ct);

                    if (addresses.Length == 0)
                        throw new InvalidOperationException("Не вдалося визначити IP-адресу сервера.");

                    // Reject if ANY DNS record resolves to a private, loopback, link-local, or internal address
                    foreach (var ip in addresses)
                    {
                        if (!IsPublicIpAddress(ip))
                            throw new UnauthorizedAccessException("Заборонено звернення до внутрішньої або локальної мережі.");
                    }

                    Exception? lastEx = null;
                    foreach (var ip in addresses)
                    {
                        var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                        {
                            NoDelay = true
                        };
                        try
                        {
                            await socket.ConnectAsync(new IPEndPoint(ip, context.DnsEndPoint.Port), ct);
                            return new NetworkStream(socket, ownsSocket: true);
                        }
                        catch (Exception ex)
                        {
                            socket.Dispose();
                            lastEx = ex;
                        }
                    }

                    throw lastEx ?? new SocketException((int)SocketError.HostUnreachable);
                }
            };

            return new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(10)
            };
        }

        public static bool IsPublicIpAddress(IPAddress ip)
        {
            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();

            if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.None))
                return false;

            byte[] b = ip.GetAddressBytes();
            if (b.Length == 4)
            {
                if (b[0] == 0) return false;                                // 0.0.0.0/8
                if (b[0] == 10) return false;                               // 10.0.0.0/8 (RFC 1918)
                if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false; // 100.64.0.0/10 (CGNAT / Railway / Tailscale)
                if (b[0] == 127) return false;                              // 127.0.0.0/8 (Loopback)
                if (b[0] == 169 && b[1] == 254) return false;               // 169.254.0.0/16 (Link-local / Cloud metadata)
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;  // 172.16.0.0/12 (RFC 1918)
                if (b[0] == 192 && b[1] == 0 && b[2] == 0) return false;    // 192.0.0.0/24
                if (b[0] == 192 && b[1] == 0 && b[2] == 2) return false;    // 192.0.2.0/24 (TEST-NET-1)
                if (b[0] == 192 && b[1] == 168) return false;               // 192.168.0.0/16 (RFC 1918)
                if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return false;// 198.18.0.0/15 (Benchmarking)
                if (b[0] == 198 && b[1] == 51 && b[2] == 100) return false; // 198.51.100.0/24 (TEST-NET-2)
                if (b[0] == 203 && b[1] == 0 && b[2] == 113) return false;  // 203.0.113.0/24 (TEST-NET-3)
                if (b[0] >= 224) return false;                              // 224.0.0.0/4 Multicast & 240.0.0.0/4 Reserved
                return true;
            }

            if (b.Length == 16)
            {
                if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6Teredo)
                    return false;
                if ((b[0] & 0xFE) == 0xFC) return false;                    // fc00::/7 Unique Local (Railway private network fd12::/16)
                if (b[0] == 0x20 && b[1] == 0x02) return false;             // 2002::/16 6to4 (can embed private IPv4)
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) return false; // 2001:db8::/32 Documentation
                return true;
            }

            return false;
        }

        public static bool IsSafePublicHttpUri(string rawUrl, out Uri? uri)
        {
            uri = null;
            if (string.IsNullOrWhiteSpace(rawUrl)) return false;
            string clean = rawUrl.Trim();
            if (clean.Length > MaxUrlLength) return false;

            if (!Uri.TryCreate(clean, UriKind.Absolute, out var parsed)) return false;
            if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return false;
            if (!string.IsNullOrEmpty(parsed.UserInfo)) return false;

            // Allow standard HTTP/HTTPS and unprivileged custom ports; block privileged non-web ports (SSH, SMTP, DNS, etc.)
            if (parsed.Port != 80 && parsed.Port != 443 && parsed.Port < 1024)
                return false;

            string host = parsed.DnsSafeHost.Trim().TrimEnd('.').ToLowerInvariant();
            if (string.IsNullOrEmpty(host)) return false;

            if (host is "localhost" or "127.0.0.1" or "::1" or "0.0.0.0" ||
                host.EndsWith(".localhost", StringComparison.Ordinal) ||
                host.EndsWith(".local", StringComparison.Ordinal) ||
                host.EndsWith(".internal", StringComparison.Ordinal) ||
                host.EndsWith(".lan", StringComparison.Ordinal) ||
                host.EndsWith(".home.arpa", StringComparison.Ordinal))
            {
                return false;
            }

            if (IPAddress.TryParse(host, out var ip))
            {
                if (!IsPublicIpAddress(ip)) return false;
            }
            else if (!host.Contains('.'))
            {
                // Reject single-label internal container hostnames (e.g. "postgres", "redis", "metadata")
                return false;
            }

            uri = parsed;
            return true;
        }

        public static bool IsAdOrTrackerUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return true;
            string trimmed = url.Trim();
            string low = trimmed.ToLowerInvariant();

            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var u))
            {
                string host = u.Host.ToLowerInvariant();
                foreach (var adHost in KnownAdHosts)
                {
                    if (host.Contains(adHost, StringComparison.Ordinal))
                        return true;
                }
            }
            else
            {
                foreach (var adHost in KnownAdHosts)
                {
                    if (low.Contains(adHost, StringComparison.Ordinal))
                        return true;
                }
            }

            foreach (var tok in KnownAdPathTokens)
            {
                if (low.Contains(tok, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        public static string CleanM3u8Manifest(string manifestText, Uri baseUri)
        {
            if (string.IsNullOrWhiteSpace(manifestText)) return manifestText;

            var lines = manifestText.Replace("\r\n", "\n").Split('\n');
            var output = new List<string>(lines.Length);
            bool skipNextSegment = false;
            bool insideAdDiscontinuity = false;
            bool nextLineIsVariantPlaylist = false;

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                string trimmed = line.Trim();

                if (string.IsNullOrEmpty(trimmed))
                {
                    output.Add(line);
                    continue;
                }

                // Strip SCTE-35 / CUE-OUT / CUE-IN / ad DATERANGE markers
                if (trimmed.StartsWith("#EXT-X-CUE-OUT", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("#EXT-OATCLS-SCTE35", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("#EXT-X-SCTE35", StringComparison.OrdinalIgnoreCase))
                {
                    insideAdDiscontinuity = true;
                    continue;
                }
                if (trimmed.StartsWith("#EXT-X-CUE-IN", StringComparison.OrdinalIgnoreCase))
                {
                    insideAdDiscontinuity = false;
                    continue;
                }
                if (trimmed.StartsWith("#EXT-X-DATERANGE", StringComparison.OrdinalIgnoreCase) &&
                    HlsAdDateRangeRegex.IsMatch(trimmed))
                {
                    continue;
                }

                if (trimmed.StartsWith("#EXT-X-DISCONTINUITY", StringComparison.OrdinalIgnoreCase))
                {
                    string nextUri = string.Empty;
                    for (int j = i + 1; j < Math.Min(i + 6, lines.Length); j++)
                    {
                        string probe = lines[j].Trim();
                        if (!string.IsNullOrEmpty(probe) && !probe.StartsWith('#'))
                        {
                            nextUri = probe;
                            break;
                        }
                    }

                    if (!string.IsNullOrEmpty(nextUri) && IsAdOrTrackerUrl(nextUri))
                    {
                        insideAdDiscontinuity = true;
                        continue;
                    }
                    if (insideAdDiscontinuity)
                    {
                        insideAdDiscontinuity = false;
                        continue;
                    }
                }

                if (insideAdDiscontinuity)
                    continue;

                if (trimmed.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
                {
                    nextLineIsVariantPlaylist = true;
                    output.Add(line);
                    continue;
                }

                if (trimmed.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
                {
                    string nextUri = string.Empty;
                    for (int j = i + 1; j < Math.Min(i + 4, lines.Length); j++)
                    {
                        string probe = lines[j].Trim();
                        if (string.IsNullOrEmpty(probe)) continue;
                        if (probe.StartsWith("#EXT-X-BYTERANGE", StringComparison.OrdinalIgnoreCase) ||
                            probe.StartsWith("#EXT-X-PROGRAM-DATE-TIME", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!probe.StartsWith('#')) nextUri = probe;
                        break;
                    }

                    if (!string.IsNullOrEmpty(nextUri) && IsAdOrTrackerUrl(nextUri))
                    {
                        skipNextSegment = true;
                        continue;
                    }
                    output.Add(line);
                    continue;
                }

                if (skipNextSegment)
                {
                    if (trimmed.StartsWith("#EXT-X-BYTERANGE", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith("#EXT-X-PROGRAM-DATE-TIME", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (!trimmed.StartsWith('#'))
                    {
                        skipNextSegment = false;
                        continue;
                    }
                    skipNextSegment = false;
                }

                // Rewrite relative segment / sub-playlist URLs
                if (!trimmed.StartsWith('#'))
                {
                    bool isVariant = nextLineIsVariantPlaylist;
                    nextLineIsVariantPlaylist = false;

                    if (IsAdOrTrackerUrl(trimmed)) continue;
                    if (Uri.TryCreate(baseUri, trimmed, out var abs))
                    {
                        string absStr = abs.ToString();
                        if (isVariant && absStr.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) && IsSafePublicHttpUri(absStr, out _))
                        {
                            output.Add($"/api/watchparty/clean-hls?url={Uri.EscapeDataString(absStr)}");
                        }
                        else
                        {
                            output.Add(absStr);
                        }
                        continue;
                    }
                }
                else if (trimmed.Contains("URI=\"", StringComparison.OrdinalIgnoreCase))
                {
                    string rewritten = HlsUriAttrRegex.Replace(trimmed, m =>
                    {
                        string rel = m.Groups[1].Value;
                        return Uri.TryCreate(baseUri, rel, out var absUri)
                            ? $"URI=\"{absUri}\""
                            : m.Value;
                    });
                    output.Add(rewritten);
                    continue;
                }

                output.Add(line);
            }

            return string.Join("\n", output);
        }

        public static (string Title, string Poster, List<string> Streams, List<string> Embeds) ExtractCandidatesFromHtml(string html, Uri pageUri)
        {
            if (string.IsNullOrWhiteSpace(html))
                return (string.Empty, string.Empty, new List<string>(), new List<string>());

            string title = string.Empty;
            string poster = string.Empty;

            // Parse <meta> tags regardless of property/content attribute order
            foreach (Match m in MetaTagRegex.Matches(html))
            {
                var propM = MetaPropertyRegex.Match(m.Value);
                if (!propM.Success) continue;
                string prop = propM.Groups[1].Value.Trim().ToLowerInvariant();
                if (prop != "og:title" && prop != "og:image" && prop != "twitter:title" && prop != "twitter:image")
                    continue;

                var contM = MetaContentRegex.Match(m.Value);
                if (!contM.Success) continue;
                string val = WebUtility.HtmlDecode(contM.Groups[1].Value).Trim();
                if (string.IsNullOrEmpty(val)) continue;

                if ((prop == "og:title" || (prop == "twitter:title" && string.IsNullOrEmpty(title))) && string.IsNullOrEmpty(title))
                    title = val;
                else if ((prop == "og:image" || (prop == "twitter:image" && string.IsNullOrEmpty(poster))) &&
                         string.IsNullOrEmpty(poster) &&
                         Uri.TryCreate(pageUri, val, out var pUri) &&
                         (pUri.Scheme == Uri.UriSchemeHttp || pUri.Scheme == Uri.UriSchemeHttps))
                {
                    poster = pUri.ToString();
                }
            }

            if (string.IsNullOrEmpty(title))
            {
                var tt = TitleTagRegex.Match(html);
                if (tt.Success) title = WebUtility.HtmlDecode(tt.Groups[1].Value).Trim();
            }

            if (title.Length > 180) title = title[..180];

            var streams = new List<string>();
            var embeds = new List<string>();

            static string NormalizeFoundUrl(string raw, Uri baseUri)
            {
                string clean = WebUtility.HtmlDecode(raw)
                    .Replace("\\/", "/")
                    .Replace("\\u0026", "&")
                    .Replace("\\u003d", "=")
                    .Trim();
                if (string.IsNullOrEmpty(clean)) return string.Empty;
                if (clean.StartsWith("//", StringComparison.Ordinal))
                    clean = baseUri.Scheme + ":" + clean;
                if (!Uri.TryCreate(baseUri, clean, out var u)) return string.Empty;
                return (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps) ? u.ToString() : string.Empty;
            }

            // Unescape JSON slashes on a copy so script-embedded URLs like https:\/\/cdn...\/master.m3u8 match cleanly
            string scanHtml = html.Contains("\\/", StringComparison.Ordinal)
                ? html.Replace("\\/", "/").Replace("\\u0026", "&")
                : html;

            foreach (Match m in M3u8InHtmlRegex.Matches(scanHtml))
            {
                string u = NormalizeFoundUrl(m.Value, pageUri);
                if (!string.IsNullOrEmpty(u) && !IsAdOrTrackerUrl(u) && !streams.Contains(u))
                    streams.Add(u);
            }

            foreach (Match m in Mp4InHtmlRegex.Matches(scanHtml))
            {
                string u = NormalizeFoundUrl(m.Value, pageUri);
                if (!string.IsNullOrEmpty(u) && !IsAdOrTrackerUrl(u) && !streams.Contains(u))
                    streams.Add(u);
            }

            foreach (Match m in VideoSourceSrcRegex.Matches(scanHtml))
            {
                string u = NormalizeFoundUrl(m.Groups[1].Value, pageUri);
                if (!string.IsNullOrEmpty(u) && !IsAdOrTrackerUrl(u) && !streams.Contains(u))
                    streams.Add(u);
            }

            foreach (Match m in DataPlayerRegex.Matches(scanHtml))
            {
                string u = NormalizeFoundUrl(m.Groups[1].Value, pageUri);
                if (string.IsNullOrEmpty(u) || IsAdOrTrackerUrl(u)) continue;
                if (DirectMediaExtRegex.IsMatch(u))
                {
                    if (!streams.Contains(u)) streams.Add(u);
                }
                else if (!embeds.Contains(u))
                {
                    embeds.Add(u);
                }
            }

            foreach (Match m in IframeSrcRegex.Matches(html))
            {
                string u = NormalizeFoundUrl(m.Groups[1].Value, pageUri);
                if (string.IsNullOrEmpty(u) || IsAdOrTrackerUrl(u)) continue;
                string low = u.ToLowerInvariant();
                if (low.Contains("facebook.com", StringComparison.Ordinal) ||
                    low.Contains("google.com/recaptcha", StringComparison.Ordinal) ||
                    low.Contains("challenges.cloudflare.com", StringComparison.Ordinal) ||
                    low.Contains("t.me", StringComparison.Ordinal))
                {
                    continue;
                }
                if (!embeds.Contains(u)) embeds.Add(u);
            }

            return (title, poster, streams, embeds);
        }

        public async Task<CleanedHlsResult> FetchAndCleanHlsManifestAsync(string rawUrl, CancellationToken ct = default)
        {
            if (!IsSafePublicHttpUri(rawUrl, out var manifestUri) || manifestUri == null)
                return new CleanedHlsResult(false, StatusCodes.Status400BadRequest, string.Empty, "text/plain", "Invalid HLS URL");

            try
            {
                var referer = new Uri($"{manifestUri.Scheme}://{manifestUri.Host}/");
                var (finalUri, contentType, text) = await FetchTextWithRedirectsAsync(
                    manifestUri, referer, MaxManifestBytes, allowVideoContentType: false, ct);

                if (!text.TrimStart().StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                {
                    return new CleanedHlsResult(
                        true,
                        StatusCodes.Status200OK,
                        text,
                        string.IsNullOrWhiteSpace(contentType) ? "application/vnd.apple.mpegurl" : contentType);
                }

                string cleaned = CleanM3u8Manifest(text, finalUri);
                return new CleanedHlsResult(true, StatusCodes.Status200OK, cleaned, "application/vnd.apple.mpegurl");
            }
            catch (UnauthorizedAccessException)
            {
                return new CleanedHlsResult(false, StatusCodes.Status403Forbidden, string.Empty, "text/plain", "Blocked internal URL");
            }
            catch (TaskCanceledException)
            {
                return new CleanedHlsResult(false, StatusCodes.Status504GatewayTimeout, string.Empty, "text/plain", "HLS upstream timeout");
            }
            catch (HttpRequestException ex)
            {
                int code = ex.StatusCode.HasValue ? (int)ex.StatusCode.Value : StatusCodes.Status502BadGateway;
                return new CleanedHlsResult(false, code, string.Empty, "text/plain", "HLS upstream unavailable");
            }
            catch
            {
                return new CleanedHlsResult(false, StatusCodes.Status502BadGateway, string.Empty, "text/plain", "Failed to fetch HLS manifest");
            }
        }

        public async Task<ResolvedVideoResult> ResolveAsync(string rawUrl, string? fallbackTitle = null, CancellationToken ct = default)
        {
            string input = (rawUrl ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(input))
                return new ResolvedVideoResult(false, "", "direct", "", "", false, "Вставте посилання на відео або сторінку.");

            if (input.Length > MaxUrlLength)
                return new ResolvedVideoResult(false, "", "direct", "", "", false, "Посилання занадто довге.");

            string cleanFallback = (fallbackTitle ?? string.Empty).Trim();
            if (cleanFallback.Length > 180) cleanFallback = cleanFallback[..180];

            // Safe local uploaded video (/uploads/videos/...)
            if (input.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase) && !input.Contains(".."))
            {
                return new ResolvedVideoResult(
                    true, input, "direct",
                    string.IsNullOrEmpty(cleanFallback) ? "Завантажене відео" : cleanFallback,
                    "", false, "Локальний відеофайл каталогу розпізнано.");
            }

            if (YouTubeRegex.IsMatch(input))
            {
                return new ResolvedVideoResult(
                    true, input, "youtube",
                    string.IsNullOrEmpty(cleanFallback) ? "YouTube відео" : cleanFallback,
                    "", true, "YouTube-потік розпізнано (без зовнішньої реклами).");
            }

            if (DirectMediaExtRegex.IsMatch(input))
            {
                if (!IsSafePublicHttpUri(input, out _))
                    return new ResolvedVideoResult(false, "", "direct", cleanFallback, "", false, "Некоректне або заборонене посилання на відео.");

                bool isHls = input.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
                string finalUrl = isHls
                    ? $"/api/watchparty/clean-hls?url={Uri.EscapeDataString(input)}"
                    : input;

                return new ResolvedVideoResult(
                    true, finalUrl, "direct",
                    string.IsNullOrEmpty(cleanFallback) ? "Відеопотік" : cleanFallback,
                    "", isHls, isHls ? "HLS-потік підключено через фільтр реклами." : "Прямий відеофайл розпізнано.");
            }

            if (!IsSafePublicHttpUri(input, out var pageUri) || pageUri == null)
                return new ResolvedVideoResult(false, "", "direct", cleanFallback, "", false, "Некоректне або недоступне посилання.");

            try
            {
                var (finalUri, contentType, html) = await FetchTextWithRedirectsAsync(
                    pageUri, pageUri, MaxHtmlBytes, allowVideoContentType: true, ct);

                // Handle URLs that serve video or HLS directly without a file extension
                if (IsVideoContentType(contentType))
                {
                    bool isHls = IsHlsContentType(contentType);
                    string directUrl = finalUri.ToString();
                    string playUrl = isHls
                        ? $"/api/watchparty/clean-hls?url={Uri.EscapeDataString(directUrl)}"
                        : directUrl;

                    return new ResolvedVideoResult(
                        true, playUrl, "direct",
                        string.IsNullOrEmpty(cleanFallback) ? finalUri.Host : cleanFallback,
                        "", isHls, isHls ? "HLS-потік розпізнано та підключено через фільтр реклами." : "Прямий відеопотік розпізнано.");
                }

                var (pageTitle, poster, streams, embeds) = ExtractCandidatesFromHtml(html, finalUri);
                string finalTitle = !string.IsNullOrEmpty(cleanFallback)
                    ? cleanFallback
                    : (!string.IsNullOrWhiteSpace(pageTitle) ? pageTitle : finalUri.Host);

                // If no direct stream on the outer page, inspect top 2 embedded player iframes (1 hop deep)
                if (streams.Count == 0 && embeds.Count > 0)
                {
                    foreach (var emb in embeds.Take(2))
                    {
                        if (!IsSafePublicHttpUri(emb, out var embUri) || embUri == null) continue;
                        try
                        {
                            var (embFinalUri, embType, embHtml) = await FetchTextWithRedirectsAsync(
                                embUri, finalUri, MaxHtmlBytes, allowVideoContentType: true, ct);

                            if (IsVideoContentType(embType))
                            {
                                streams.Add(embFinalUri.ToString());
                                break;
                            }

                            var (_, _, embStreams, _) = ExtractCandidatesFromHtml(embHtml, embFinalUri);
                            foreach (var s in embStreams)
                            {
                                if (!streams.Contains(s)) streams.Add(s);
                            }
                            if (streams.Count > 0) break;
                        }
                        catch { }
                    }
                }

                if (streams.Count > 0)
                {
                    string bestStream = streams.FirstOrDefault(s => s.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                                        ?? streams[0];
                    bool isHls = bestStream.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
                    string playUrl = isHls && IsSafePublicHttpUri(bestStream, out _)
                        ? $"/api/watchparty/clean-hls?url={Uri.EscapeDataString(bestStream)}"
                        : bestStream;

                    return new ResolvedVideoResult(
                        true, playUrl, "direct", finalTitle, poster, true,
                        isHls
                            ? "Знайдено чистий HLS-потік зі сторінки (рекламні вставки вирізано)!"
                            : "Знайдено прямий відеофайл зі сторінки (без реклами сайту)!");
                }

                if (embeds.Count > 0)
                {
                    string firstEmbed = embeds[0];
                    if (YouTubeRegex.IsMatch(firstEmbed))
                    {
                        return new ResolvedVideoResult(
                            true, firstEmbed, "youtube", finalTitle, poster, true,
                            "Знайдено вбудоване YouTube-відео зі сторінки!");
                    }

                    return new ResolvedVideoResult(
                        true, firstEmbed, "embed", finalTitle, poster, true,
                        "Знайдено вбудований плеєр (відкрито в ізольованому sandbox без спливаючих вікон).");
                }

                return new ResolvedVideoResult(
                    false, input, "direct", finalTitle, poster, false,
                    "На цій сторінці не знайдено відкритого відеопотоку (плеєр захищений або потребує входу). Спробуйте інше посилання або YouTube.");
            }
            catch (UnauthorizedAccessException)
            {
                return new ResolvedVideoResult(
                    false, "", "direct", cleanFallback, "", false,
                    "Заборонено звернення до внутрішньої або локальної адреси.");
            }
            catch (TaskCanceledException)
            {
                return new ResolvedVideoResult(
                    false, input, "direct", cleanFallback, "", false,
                    "Сайт не відповів вчасно (таймаут 10 с). Спробуйте інше посилання або YouTube.");
            }
            catch (HttpRequestException ex)
            {
                string statusHint = ex.StatusCode.HasValue ? $" (HTTP {(int)ex.StatusCode.Value})" : string.Empty;
                return new ResolvedVideoResult(
                    false, input, "direct", cleanFallback, "", false,
                    $"Не вдалося завантажити сторінку{statusHint}. Можливо, сайт блокує автоматичні запити.");
            }
            catch
            {
                return new ResolvedVideoResult(
                    false, input, "direct", cleanFallback, "", false,
                    "Не вдалося обробити це посилання. Спробуйте пряме посилання MP4/HLS або YouTube.");
            }
        }

        private static bool IsHlsContentType(string contentType) =>
            contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase);

        private static bool IsVideoContentType(string contentType) =>
            contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
            IsHlsContentType(contentType);

        private static bool IsTextLikeContentType(string contentType) =>
            string.IsNullOrEmpty(contentType) ||
            contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
            contentType.Contains("html", StringComparison.OrdinalIgnoreCase) ||
            contentType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
            contentType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
            contentType.Contains("javascript", StringComparison.OrdinalIgnoreCase) ||
            IsHlsContentType(contentType);

        private static async Task<(Uri FinalUri, string ContentType, string Text)> FetchTextWithRedirectsAsync(
            Uri initialUri,
            Uri refererUri,
            int maxBytes,
            bool allowVideoContentType,
            CancellationToken ct)
        {
            Uri currentUri = initialUri;
            Uri currentReferer = refererUri;

            for (int hop = 0; hop <= MaxRedirects; hop++)
            {
                if (!IsSafePublicHttpUri(currentUri.ToString(), out _))
                    throw new UnauthorizedAccessException("Redirect to unsafe address blocked.");

                using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
                req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
                req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                req.Headers.TryAddWithoutValidation("Accept-Language", "uk-UA,uk;q=0.9,en;q=0.8");
                req.Headers.Referrer = currentReferer;

                using var resp = await SafeClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

                int code = (int)resp.StatusCode;
                if (code is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location != null)
                {
                    if (hop == MaxRedirects)
                        throw new HttpRequestException("Too many redirects.");
                    if (!Uri.TryCreate(currentUri, resp.Headers.Location, out var nextUri))
                        throw new HttpRequestException("Invalid redirect target.");
                    currentReferer = currentUri;
                    currentUri = nextUri;
                    continue;
                }

                resp.EnsureSuccessStatusCode();

                string contentType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (allowVideoContentType && IsVideoContentType(contentType))
                {
                    // Direct video or HLS stream found without needing to download the body
                    return (currentUri, contentType, string.Empty);
                }

                if (!IsTextLikeContentType(contentType))
                {
                    throw new InvalidOperationException("Unsupported binary content type.");
                }

                using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var ms = new MemoryStream();
                byte[] buf = new byte[16384];
                int total = 0;
                while (total < maxBytes)
                {
                    int read = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, maxBytes - total)), ct);
                    if (read <= 0) break;
                    ms.Write(buf, 0, read);
                    total += read;
                }

                Encoding enc = Encoding.UTF8;
                string? charSet = resp.Content.Headers.ContentType?.CharSet;
                if (!string.IsNullOrWhiteSpace(charSet))
                {
                    try { enc = Encoding.GetEncoding(charSet.Trim('"', ' ')); }
                    catch { enc = Encoding.UTF8; }
                }

                return (currentUri, contentType, enc.GetString(ms.ToArray()));
            }

            throw new HttpRequestException("Too many redirects.");
        }
    }
}
