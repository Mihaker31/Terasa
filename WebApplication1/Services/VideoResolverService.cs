using System.Net;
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

    public class VideoResolverService
    {
        private readonly IHttpClientFactory _httpFactory;

        private static readonly string[] KnownAdSegments =
        {
            "doubleclick.net", "googlesyndication.com", "adservice.", "/ads/", "/adv/",
            "vast", "vmap", "preroll", "midroll", "postroll", "popads", "propellerads",
            "exoclick", "trafficjunky", "adsterra", "betting", "casino", "1xbet", "parimatch", "pin-up"
        };

        private static readonly Regex DirectMediaExtRegex =
            new(@"\.(?:m3u8|mp4|webm|m4v|mov)(?:[\?#].*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex YouTubeRegex =
            new(@"(?:youtube\.com\/(?:watch\?v=|embed\/|shorts\/|live\/)|youtu\.be\/)([A-Za-z0-9_-]{6,})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex M3u8InHtmlRegex =
            new(@"(?:https?:)?\\?/\\?/[^""'\s<>\\]+\.m3u8(?:[^""'\s<>\\]*)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex Mp4InHtmlRegex =
            new(@"(?:https?:)?\\?/\\?/[^""'\s<>\\]+\.(?:mp4|webm)(?:[^""'\s<>\\]*)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex IframeSrcRegex =
            new(@"<iframe[^>]+src=[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex DataPlayerRegex =
            new(@"data-(?:src|url|file|stream|player)=[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex OgTitleRegex =
            new(@"<meta[^>]+property=[""']og:title[""'][^>]+content=[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex TitleTagRegex =
            new(@"<title[^>]*>([^<]+)</title>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex OgImageRegex =
            new(@"<meta[^>]+property=[""']og:image[""'][^>]+content=[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public VideoResolverService(IHttpClientFactory httpFactory)
        {
            _httpFactory = httpFactory;
        }

        public static bool IsAdOrTrackerUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return true;
            string low = url.Trim().ToLowerInvariant();
            return KnownAdSegments.Any(seg => low.Contains(seg, StringComparison.Ordinal));
        }

        public static string CleanM3u8Manifest(string manifestText, Uri baseUri)
        {
            if (string.IsNullOrWhiteSpace(manifestText)) return manifestText;

            var lines = manifestText.Replace("\r\n", "\n").Split('\n');
            var output = new List<string>(lines.Length);
            bool skipNextSegment = false;
            bool insideAdDiscontinuity = false;

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                string trimmed = line.Trim();

                if (string.IsNullOrEmpty(trimmed))
                {
                    output.Add(line);
                    continue;
                }

                // Strip SCTE-35 / CUE-OUT / CUE-IN / DATERANGE ad markers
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
                    (trimmed.Contains("SCTE35", StringComparison.OrdinalIgnoreCase) ||
                     trimmed.Contains("AD", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (trimmed.StartsWith("#EXT-X-DISCONTINUITY", StringComparison.OrdinalIgnoreCase))
                {
                    // Look ahead to check if the upcoming segment points to an ad domain
                    string nextUri = string.Empty;
                    for (int j = i + 1; j < Math.Min(i + 5, lines.Length); j++)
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

                if (trimmed.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
                {
                    string nextUri = (i + 1 < lines.Length) ? lines[i + 1].Trim() : string.Empty;
                    if (!string.IsNullOrEmpty(nextUri) && !nextUri.StartsWith('#') && IsAdOrTrackerUrl(nextUri))
                    {
                        skipNextSegment = true;
                        continue;
                    }
                    output.Add(line);
                    continue;
                }

                if (skipNextSegment && !trimmed.StartsWith('#'))
                {
                    skipNextSegment = false;
                    continue;
                }

                // Rewrite relative segment / sub-playlist URLs to absolute URLs so proxied playback works
                if (!trimmed.StartsWith('#'))
                {
                    if (IsAdOrTrackerUrl(trimmed)) continue;
                    if (Uri.TryCreate(baseUri, trimmed, out var abs))
                    {
                        output.Add(abs.ToString());
                        continue;
                    }
                }
                else if (trimmed.Contains("URI=\"", StringComparison.OrdinalIgnoreCase))
                {
                    string rewritten = Regex.Replace(trimmed, @"URI=""([^""]+)""", m =>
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
            string title = string.Empty;
            var ogT = OgTitleRegex.Match(html);
            if (ogT.Success) title = WebUtility.HtmlDecode(ogT.Groups[1].Value).Trim();
            else
            {
                var tt = TitleTagRegex.Match(html);
                if (tt.Success) title = WebUtility.HtmlDecode(tt.Groups[1].Value).Trim();
            }

            string poster = string.Empty;
            var ogI = OgImageRegex.Match(html);
            if (ogI.Success && Uri.TryCreate(pageUri, WebUtility.HtmlDecode(ogI.Groups[1].Value).Trim(), out var pUri))
                poster = pUri.ToString();

            var streams = new List<string>();
            var embeds = new List<string>();

            static string NormalizeFoundUrl(string raw, Uri baseUri)
            {
                string clean = raw.Replace("\\/", "/").Replace("\\u0026", "&").Trim();
                if (clean.StartsWith("//")) clean = baseUri.Scheme + ":" + clean;
                return Uri.TryCreate(baseUri, clean, out var u) ? u.ToString() : string.Empty;
            }

            foreach (Match m in M3u8InHtmlRegex.Matches(html))
            {
                string u = NormalizeFoundUrl(m.Value, pageUri);
                if (!string.IsNullOrEmpty(u) && !IsAdOrTrackerUrl(u) && !streams.Contains(u))
                    streams.Add(u);
            }

            foreach (Match m in Mp4InHtmlRegex.Matches(html))
            {
                string u = NormalizeFoundUrl(m.Value, pageUri);
                if (!string.IsNullOrEmpty(u) && !IsAdOrTrackerUrl(u) && !streams.Contains(u))
                    streams.Add(u);
            }

            foreach (Match m in DataPlayerRegex.Matches(html))
            {
                string u = NormalizeFoundUrl(m.Groups[1].Value, pageUri);
                if (string.IsNullOrEmpty(u) || IsAdOrTrackerUrl(u)) continue;
                if (DirectMediaExtRegex.IsMatch(u) && !streams.Contains(u)) streams.Add(u);
                else if (!embeds.Contains(u)) embeds.Add(u);
            }

            foreach (Match m in IframeSrcRegex.Matches(html))
            {
                string u = NormalizeFoundUrl(m.Groups[1].Value, pageUri);
                if (string.IsNullOrEmpty(u) || IsAdOrTrackerUrl(u)) continue;
                string low = u.ToLowerInvariant();
                if (low.Contains("facebook.com") || low.Contains("google.com/recaptcha") || low.Contains("t.me"))
                    continue;
                if (!embeds.Contains(u)) embeds.Add(u);
            }

            return (title, poster, streams, embeds);
        }

        public static bool IsSafePublicHttpUri(string rawUrl, out Uri? uri)
        {
            uri = null;
            if (string.IsNullOrWhiteSpace(rawUrl)) return false;
            if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var parsed)) return false;
            if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return false;

            string host = parsed.Host.ToLowerInvariant();
            if (host is "localhost" or "127.0.0.1" or "::1" or "0.0.0.0" ||
                host.EndsWith(".local") || host.EndsWith(".internal"))
                return false;

            if (IPAddress.TryParse(host, out var ip))
            {
                byte[] b = ip.GetAddressBytes();
                if (b.Length == 4)
                {
                    if (b[0] == 10 || b[0] == 127 || b[0] == 0) return false;
                    if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;
                    if (b[0] == 192 && b[1] == 168) return false;
                    if (b[0] == 169 && b[1] == 254) return false;
                }
            }

            uri = parsed;
            return true;
        }

        public async Task<ResolvedVideoResult> ResolveAsync(string rawUrl, string? fallbackTitle = null, CancellationToken ct = default)
        {
            string input = (rawUrl ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(input))
                return new ResolvedVideoResult(false, "", "direct", "", "", false, "Вставте посилання на відео або сторінку.");

            if (YouTubeRegex.IsMatch(input))
            {
                return new ResolvedVideoResult(
                    true, input, "youtube",
                    string.IsNullOrWhiteSpace(fallbackTitle) ? "YouTube відео" : fallbackTitle.Trim(),
                    "", true, "YouTube-потік розпізнано (без зовнішньої реклами).");
            }

            if (DirectMediaExtRegex.IsMatch(input))
            {
                bool isHls = input.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
                string finalUrl = isHls && IsSafePublicHttpUri(input, out _)
                    ? $"/api/watchparty/clean-hls?url={Uri.EscapeDataString(input)}"
                    : input;

                return new ResolvedVideoResult(
                    true, finalUrl, "direct",
                    string.IsNullOrWhiteSpace(fallbackTitle) ? "Відеопотік" : fallbackTitle.Trim(),
                    "", isHls, isHls ? "HLS-потік підключено через фільтр реклами." : "Прямий відеофайл розпізнано.");
            }

            if (!IsSafePublicHttpUri(input, out var pageUri) || pageUri == null)
                return new ResolvedVideoResult(false, input, "direct", fallbackTitle ?? "", "", false, "Некоректне або недоступне посилання.");

            try
            {
                string html = await FetchHtmlPageAsync(pageUri, pageUri, ct);
                var (pageTitle, poster, streams, embeds) = ExtractCandidatesFromHtml(html, pageUri);
                string finalTitle = !string.IsNullOrWhiteSpace(fallbackTitle)
                    ? fallbackTitle.Trim()
                    : (!string.IsNullOrWhiteSpace(pageTitle) ? pageTitle : pageUri.Host);

                // If no direct stream on the outer page, inspect top 2 embedded player iframes (1 hop deep)
                if (streams.Count == 0 && embeds.Count > 0)
                {
                    foreach (var emb in embeds.Take(2))
                    {
                        if (!IsSafePublicHttpUri(emb, out var embUri) || embUri == null) continue;
                        try
                        {
                            string embHtml = await FetchHtmlPageAsync(embUri, pageUri, ct);
                            var (_, _, embStreams, _) = ExtractCandidatesFromHtml(embHtml, embUri);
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
                    // Prefer .m3u8 HLS stream first, otherwise first .mp4
                    string bestStream = streams.FirstOrDefault(s => s.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                                        ?? streams[0];
                    bool isHls = bestStream.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
                    string playUrl = isHls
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
                    return new ResolvedVideoResult(
                        true, embeds[0], "embed", finalTitle, poster, true,
                        "Знайдено вбудований плеєр (відкрито в ізольованому sandbox без спливаючих вікон).");
                }

                return new ResolvedVideoResult(
                    false, input, "direct", finalTitle, poster, false,
                    "На цій сторінці не знайдено відкритого відеопотоку (плеєр захищений або потребує входу). Спробуйте інше посилання або YouTube.");
            }
            catch (Exception ex)
            {
                return new ResolvedVideoResult(
                    false, input, "direct", fallbackTitle ?? "", "", false,
                    $"Не вдалося завантажити сторінку ({ex.Message}).");
            }
        }

        private async Task<string> FetchHtmlPageAsync(Uri targetUri, Uri refererUri, CancellationToken ct)
        {
            var client = _httpFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(10);
            using var req = new HttpRequestMessage(HttpMethod.Get, targetUri);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            req.Headers.TryAddWithoutValidation("Accept-Language", "uk-UA,uk;q=0.9,en;q=0.8");
            req.Headers.Referrer = refererUri;

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            byte[] buf = new byte[16384];
            int total = 0;
            const int maxBytes = 1024 * 1024; // Cap HTML read at 1 MB
            while (total < maxBytes)
            {
                int read = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, maxBytes - total)), ct);
                if (read <= 0) break;
                ms.Write(buf, 0, read);
                total += read;
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }
    }
}
