using System.Net.Http;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using VideoFetch.Models;

namespace VideoFetch.Services.Sites;

/// <summary>MissAV 请求失败且原因明确（被拦截 / 页面不存在）。消息会原样显示在界面上。</summary>
public class MissAVException : InvalidOperationException
{
    public MissAVException(string message) : base(message) { }
}

/// <summary>
/// MissAV（missav.ws 及其镜像）。
///
/// 页面约定：
///   视频页   /{lang}/{slug}         slug 里一定带数字（arm-377-uncensored-leak、092014_887）
///   搜索     /{lang}/search/{关键词}?page=N
///   分类     /{lang}/genres → /{lang}/genres/{名称}；榜单 /{lang}/new、/{lang}/today-hot …
///   链接里的 /dmNNN/ 前缀是广告归因跳转，去掉后同样能访问。
///
/// 站点特有的两件事：
///   1. Cloudflare —— missav.ws / missav.ai 对非浏览器客户端返回 JS 挑战页（HTTP 403
///      "Just a moment…"），纯 HttpClient 过不去；missav.live / missav123.com 实测直接放行。
///      所以页面请求一律按镜像列表轮询，用户给的域名优先。
///   2. 播放地址不在明文 HTML 里，而是藏在一段 Dean Edwards 打包脚本中：
///      eval(function(p,a,c,k,e,d){…}('…',16,16,'a|b|c'.split('|'),0,{}))
///      解包后得到 surrit.com 上的 m3u8。该 CDN 校验 Referer（下载引擎请求 m3u8 / 分片时
///      已经带上页面地址）。部分子列表是会员专属（HTTP 403），所以解析阶段逐个探测，
///      只把真正能取到的画质交给界面 —— 否则 "best" 会选中一个 403 的列表。
/// </summary>
public class MissAVParser : ISiteParser
{
    public SiteType Site => SiteType.MissAV;

    /// <summary>能识别的 MissAV 域名。顺序无关：实际请求顺序见 <see cref="PreferredMirrors"/>。</summary>
    public static readonly string[] Mirrors = { "missav.ws", "missav.ai", "missav.live", "missav123.com" };

    /// <summary>应用自己拼地址（搜索 / 分类）时的尝试顺序：实测直接放行的镜像排在前面。</summary>
    public static readonly string[] PreferredMirrors = { "missav.live", "missav123.com", "missav.ws", "missav.ai" };

    /// <summary>媒体 CDN（surrit.com）只认 MissAV 自己的 Referer。</summary>
    public const string MediaReferer = "https://missav.ws/";

    private static readonly string[] LanguagePrefixes =
        { "cn", "en", "ja", "ko", "ms", "th", "de", "fr", "vi", "id", "fil", "pt" };

    private static readonly Regex TimePattern = new(@"^\d{1,3}:\d{2}(?::\d{2})?$", RegexOptions.Compiled);
    private static readonly Regex M3u8Url = new(@"https?://[a-z0-9.-]+/[^\s'""\\;<>]+\.m3u8", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PackedScript = new(
        @"eval\(function\(p,a,c,k,e,d\)\{.*?\}\(\s*'(.*?)'\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*'([^']*)'\s*\.split\('\|'\)",
        RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex WordToken = new(@"\b\w+\b", RegexOptions.Compiled);
    private static readonly Regex VariantResolution = new(@"RESOLUTION=\d+x(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SiteSuffix = new(@"\s*[-|]\s*MissAV.*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public bool CanHandle(string url) => IsVideoUrl(url);

    /// <summary>主机名是否是 MissAV 的某个镜像（含子域）。</summary>
    public static bool IsMirror(string? host)
        => host != null && Mirrors.Any(m =>
            host.Equals(m, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + m, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 视频页判定：去掉 /dmNNN/ 和语言前缀后只剩一个路径段，且该段含数字。
    /// 这样 /ja/search/xxx、/ja/genres、/ja/new、/dm540/ja/new 都不会当成视频。
    /// </summary>
    public static bool IsVideoUrl(string? url)
    {
        if (!ParserHelper.UrlMatches(url, Mirrors)) return false;

        var segments = SplitPath(new Uri(url!.Trim()).AbsolutePath);
        return segments.Count == 1 && segments[0].Any(char.IsDigit);
    }

    private static List<string> SplitPath(string absolutePath)
    {
        var segments = absolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (segments.Count > 0 && Regex.IsMatch(segments[0], @"^dm\d+$", RegexOptions.IgnoreCase)) segments.RemoveAt(0);
        if (segments.Count > 0 && LanguagePrefixes.Contains(segments[0], StringComparer.OrdinalIgnoreCase)) segments.RemoveAt(0);
        return segments;
    }

    // ══════════════════════════════════════════════════════
    //  FETCH VIDEO INFO
    // ══════════════════════════════════════════════════════

    public async Task<VideoInfo?> FetchVideoInfoAsync(string url, CancellationToken ct = default)
    {
        url = url.Trim();
        var uri = new Uri(url);
        // 保留用户给的链接路径（含语言前缀），只把域名换成可达的镜像
        var html = await FetchPageAsync(uri.AbsolutePath + uri.Query, uri.Host, ct, h => h.Contains("og:title"));

        var info = ParseDetailHtml(html, url);
        try
        {
            await KeepReachableStreamsAsync(info, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // 探测失败（网络抖动等）不该连带让解析失败：保留解包出来的全部画质
            AppLog.Warn($"MissAV 画质探测失败，保留未探测的画质列表: {ex.Message}");
        }
        return info;
    }

    /// <summary>
    /// 详情页 HTML → VideoInfo（纯函数，不含网络请求）。
    /// 标题 / 封面 / 时长 / 出演者都在 og:* meta 里；m3u8 要解包打包脚本。
    /// </summary>
    public static VideoInfo ParseDetailHtml(string html, string url)
    {
        var info = new VideoInfo { Url = url, Site = SiteType.MissAV };
        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var title = Meta(doc, "og:title");
        if (title.Length == 0)
            title = SiteSuffix.Replace(ParserHelper.GetAttrOrInner(doc.DocumentNode.SelectSingleNode("//title"), ""), "").Trim();
        info.Title = title;

        info.ThumbnailUrl = Meta(doc, "og:image");
        info.Author = Meta(doc, "og:video:actor");

        // 时长是秒数（og:video:duration="7273"）→ 统一成 h:mm:ss，和列表卡片一致
        if (int.TryParse(Meta(doc, "og:video:duration"), out var seconds) && seconds > 0)
            info.Duration = TimeSpan.FromSeconds(seconds).ToString(@"h\:mm\:ss");

        // 分类："ジャンル:" 一行里的 /genres/ 链接（导航栏也有 /genres/，但 class 不同）
        info.Categories = ParserHelper.CollectLinkTexts(
            doc,
            "//a[contains(@class,'text-nord13') and contains(@href,'/genres/')]");

        foreach (var m3u8 in ExtractM3u8Urls(html))
        {
            var name = System.IO.Path.GetFileNameWithoutExtension(m3u8);
            if (name.Equals("playlist", StringComparison.OrdinalIgnoreCase))
            {
                AddStream(info, "hls", m3u8, "Best (HLS)");
                continue;
            }

            var quality = Regex.Match(m3u8, @"/(\d{3,4})p/", RegexOptions.IgnoreCase);
            if (quality.Success)
                AddStream(info, $"hls_{quality.Groups[1].Value}", m3u8, $"{quality.Groups[1].Value}p (HLS)");
            else
                AddStream(info, $"hls_{name}", m3u8, $"HLS ({name})");
        }
        return info;
    }

    private static string Meta(HtmlDocument doc, string property)
    {
        var values = doc.DocumentNode.SelectNodes($"//meta[@property='{property}']")
                     ?.Select(n => ParserHelper.DecodeEntities(n.GetAttributeValue("content", "")).Trim())
                      .Where(v => v.Length > 0)
                   ?? Enumerable.Empty<string>();
        return string.Join(", ", values);
    }

    private static void AddStream(VideoInfo info, string key, string url, string label)
    {
        if (info.StreamUrls.ContainsKey(key)) return;
        info.StreamUrls[key] = url;
        info.Qualities.Add(new QualityOption(label, key));
    }

    /// <summary>
    /// 页面里的全部 m3u8 地址（去重、保持出现顺序）。先解包所有打包脚本，
    /// 一个都没有时退回直接在 HTML 里找（站点改版不再打包时仍能用）。
    /// </summary>
    public static List<string> ExtractM3u8Urls(string html)
    {
        var urls = new List<string>();

        void Collect(string text)
        {
            foreach (Match m in M3u8Url.Matches(text))
                if (!urls.Contains(m.Value)) urls.Add(m.Value);
        }

        if (!string.IsNullOrEmpty(html))
        {
            foreach (Match m in PackedScript.Matches(html))
            {
                var unpacked = UnpackPacked(m.Value);
                if (unpacked != null) Collect(unpacked);
            }
            if (urls.Count == 0) Collect(html);
        }
        return urls;
    }

    /// <summary>
    /// 解开 Dean Edwards 的 p,a,c,k,e,d 打包：
    ///   eval(function(p,a,c,k,e,d){…}('载荷',a,c,'k1|k2|…'.split('|'),0,{}))
    /// 载荷里每个完整单词（按 a 进制表示的序号）替换成 k 里对应的词即可。
    /// 只做文本替换，不执行任何脚本。
    /// </summary>
    public static string? UnpackPacked(string packed)
    {
        var m = PackedScript.Match(packed ?? "");
        if (!m.Success) return null;

        var payload = m.Groups[1].Value;
        if (!int.TryParse(m.Groups[2].Value, out var a) || !int.TryParse(m.Groups[3].Value, out var c)) return null;
        // 进制非法会让序号死循环 / 字典无限大，直接放弃
        if (a is < 2 or > 62 || c < 0 || c > 200000) return null;

        var keys = m.Groups[4].Value.Split('|');
        var lookup = new Dictionary<string, string>(c);
        for (var i = 0; i < c; i++)
        {
            var token = ToBase(i, a);
            lookup[token] = i < keys.Length && keys[i].Length > 0 ? keys[i] : token;
        }

        return WordToken.Replace(payload, match => lookup.TryGetValue(match.Value, out var word) ? word : match.Value);
    }

    private const string BaseDigits = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";

    private static string ToBase(int value, int baseLength)
    {
        if (value == 0) return "0";
        var sb = new System.Text.StringBuilder();
        while (value > 0)
        {
            sb.Insert(0, BaseDigits[value % baseLength]);
            value /= baseLength;
        }
        return sb.ToString();
    }

    // ── 画质探测 ─────────────────────────────────────────────

    /// <summary>
    /// 只保留真正能取到的画质。
    ///   - master（playlist.m3u8）先展开成各分辨率子列表，再探测；
    ///   - 子列表返回 403 / 404 的（会员专属、已下架）从界面上去掉；
    ///   - 网络类异常不删（不能因为一次超时把能用的画质弄没）；
    ///   - 一个都没探测通过时什么都不删，让下载阶段报出真实的 HTTP 错误，
    ///     而不是在界面上显示"没有画质"。
    /// </summary>
    private static async Task KeepReachableStreamsAsync(VideoInfo info, CancellationToken ct)
    {
        var removed = new List<string>();

        // 1. 展开 master：里面可能有打包脚本没列出的分辨率（360p / 480p）
        if (info.StreamUrls.TryGetValue("hls", out var master))
        {
            foreach (var (height, url) in await ExpandMasterAsync(master, ct))
                AddStream(info, $"hls_{height}", url, $"{height}p (HLS)");
        }

        // 2. 逐个探测
        var reachable = 0;
        foreach (var (key, url) in info.StreamUrls.ToList())
        {
            if (key == "hls") continue;

            int status;
            try { status = await ProbeAsync(url, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { continue; }                      // 网络异常：保留

            if (status == 200) reachable++;
            else if (status is 403 or 404 or 410) removed.Add(key);
        }

        // 3. master 只是容器：有具体分辨率可用时不再单独提供
        if (info.StreamUrls.Keys.Any(k => k != "hls"))
            removed.Add("hls");

        if (reachable == 0) return;
        foreach (var key in removed) RemoveStream(info, key);
    }

    private static void RemoveStream(VideoInfo info, string key)
    {
        info.StreamUrls.Remove(key);
        info.Qualities.RemoveAll(q => q.Value == key);
    }

    /// <summary>取 master playlist，返回 (高度, 子列表绝对地址)。取不到就返回空列表。</summary>
    private static async Task<List<(int Height, string Url)>> ExpandMasterAsync(string master, CancellationToken ct)
    {
        var result = new List<(int, string)>();
        try
        {
            var text = await FetchTextAsync(master, MediaReferer, ct);
            var height = 0;
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
                {
                    var m = VariantResolution.Match(line);
                    height = m.Success && int.TryParse(m.Groups[1].Value, out var h) ? h : 0;
                }
                else if (line.Length > 0 && line[0] != '#' && height > 0)
                {
                    result.Add((height, ParserHelper.AbsoluteUrl(master, line)));
                    height = 0;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn($"MissAV master playlist 读取失败，只用打包脚本里的画质: {ex.Message}");
        }
        return result;
    }

    private static async Task<int> ProbeAsync(string url, CancellationToken ct)
    {
        if (CurlTransport.ShouldUse(url))
        {
            var res = await CurlTransport.GetAsync(url, MediaHeaders(MediaReferer), ct, timeoutSeconds: 30);
            return res.StatusCode;
        }

        using var resp = await HttpClientFactory.GetClient().SendAsync(
            MediaRequest(url), HttpCompletionOption.ResponseHeadersRead, ct);
        return (int)resp.StatusCode;
    }

    private static async Task<string> FetchTextAsync(string url, string referer, CancellationToken ct)
    {
        if (CurlTransport.ShouldUse(url))
        {
            var res = await CurlTransport.GetAsync(url, MediaHeaders(referer), ct, timeoutSeconds: 30);
            if (res.StatusCode < 200 || res.StatusCode >= 300)
                throw new HttpRequestException($"HTTP {res.StatusCode} for {url}");
            return System.Text.Encoding.UTF8.GetString(res.Body);
        }

        using var resp = await HttpClientFactory.GetClient().SendAsync(MediaRequest(url, referer), ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private static (string, string)[] MediaHeaders(string referer)
        => referer.Length > 0 ? new[] { ("Referer", referer) } : Array.Empty<(string, string)>();

    private static HttpRequestMessage MediaRequest(string url, string referer = "")
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (referer.Length > 0) req.Headers.TryAddWithoutValidation("Referer", referer);
        return req;
    }

    // ══════════════════════════════════════════════════════
    //  SEARCH / LIST PAGES
    // ══════════════════════════════════════════════════════

    /// <summary>搜索地址。<paramref name="lang"/> 为空时取界面语言（中文界面用 /cn/，标题是中文）。</summary>
    public static string BuildSearchUrl(string query, int page = 1, string? lang = null)
        => $"https://{PreferredMirrors[0]}{BuildSearchPath(query, page, lang)}";

    public static string BuildSearchPath(string query, int page = 1, string? lang = null)
    {
        var path = $"/{SiteLanguage(lang)}/search/{Uri.EscapeDataString((query ?? "").Trim())}";
        return page > 1 ? $"{path}?page={page}" : path;
    }

    /// <summary>界面语言 → 站点语言前缀。</summary>
    public static string SiteLanguage(string? lang = null)
    {
        lang ??= LanguageService.CurrentLanguage;
        return lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "cn" : "en";
    }

    public async Task<List<SearchResult>> SearchAsync(string query, int page = 1, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return new List<SearchResult>();
        return await FetchListAsync(BuildSearchPath(query, page), ct);
    }

    // ══════════════════════════════════════════════════════
    //  CATEGORIES
    // ══════════════════════════════════════════════════════

    public async Task<List<CategoryItem>> GetCategoriesAsync(CancellationToken ct = default)
    {
        try
        {
            var html = await FetchPageAsync($"/{SiteLanguage()}/genres", null, ct);
            return CategoryParsing.ParseMissAV(html);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn($"MissAV 分类加载失败: {ex.Message}");
            return new List<CategoryItem>();
        }
    }

    /// <summary>
    /// 浏览分类。Key 两种形态：路径（"/cn/new"，榜单入口）或类别名（"ハイビジョン"）。
    /// </summary>
    public async Task<List<SearchResult>> BrowseCategoryAsync(string categoryKey, int page = 1, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(categoryKey)) return new List<SearchResult>();
        try
        {
            return await FetchListAsync(BuildCategoryPath(categoryKey, page), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn($"MissAV 分类浏览失败（{categoryKey}）: {ex.Message}");
            return new List<SearchResult>();
        }
    }

    public static string BuildCategoryPath(string categoryKey, int page = 1, string? lang = null)
    {
        var langCode = SiteLanguage(lang);
        var path = (categoryKey ?? "").Trim();

        if (path.StartsWith('/'))
        {
            path = Regex.Replace(path, @"^/dm\d+(?=/|$)", "", RegexOptions.IgnoreCase);
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            // 已有语言前缀就替换（/ja/new → /cn/new），没有就补在最前（/new → /cn/new）
            path = segments.Length > 0 && LanguagePrefixes.Contains(segments[0], StringComparer.OrdinalIgnoreCase)
                ? $"/{langCode}/{string.Join("/", segments.Skip(1))}"
                : $"/{langCode}/{string.Join("/", segments)}";
        }
        else
        {
            path = $"/{langCode}/genres/{Uri.EscapeDataString(path)}";
        }

        return page > 1 ? $"{path}?page={page}" : path;
    }

    // ══════════════════════════════════════════════════════
    //  HTML PARSING
    // ══════════════════════════════════════════════════════

    /// <summary>
    /// 搜索 / 分类 / 榜单页共用同一套卡片：
    ///   &lt;div class="thumbnail group"&gt;
    ///     &lt;a href="https://missav.ws/ja/xxx"&gt;&lt;img data-src="…" alt="标题"&gt;&lt;/a&gt;
    ///     &lt;span class="absolute bottom-1 right-1 …"&gt;2:58:52&lt;/span&gt;
    ///     &lt;div class="my-2 …"&gt;&lt;a href="…"&gt;标题&lt;/a&gt;&lt;/div&gt;
    ///   &lt;/div&gt;
    /// </summary>
    public static List<SearchResult> ParseSearchHtml(string html, string pageUrl)
    {
        var results = new List<SearchResult>();
        if (string.IsNullOrEmpty(html)) return results;

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var cards = doc.DocumentNode.SelectNodes("//div[contains(@class,'thumbnail')]")
                  ?? doc.DocumentNode.SelectNodes("//a[img]/..");
        if (cards == null) return results;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in cards)
        {
            // 详情页的"推荐"是 &lt;template x-for&gt; 里的客户端模板，不是真实结果
            if (IsClientTemplate(card)) continue;

            // 只认视频页链接：广告 / 导航 / 分页都靠 IsVideoUrl 过滤掉
            string? url = null;
            foreach (var a in card.SelectNodes(".//a[@href]") ?? Enumerable.Empty<HtmlNode>())
            {
                var href = a.GetAttributeValue("href", "").Trim();
                if (href.Length == 0 || href[0] == '#') continue;
                var candidate = ParserHelper.AbsoluteUrl(pageUrl, href);
                if (IsVideoUrl(candidate)) { url = candidate; break; }
            }
            if (url == null || !seen.Add(url)) continue;

            var img = card.SelectSingleNode(".//img");
            var titleNode = card.SelectSingleNode(".//div[contains(@class,'my-2')]//a")
                         ?? card.SelectSingleNode(".//*[contains(@class,'truncate')]//a");
            var title = ParserHelper.DecodeEntities(titleNode?.InnerText ?? "");
            if (title.Length == 0 && img != null) title = ParserHelper.DecodeEntities(img.GetAttributeValue("alt", ""));
            title = Regex.Replace(title, "<[^>]*>", "").Trim();

            // 时长在右下角的角标里；版式变了就退回从整张卡片的文本里抓
            var duration = card.SelectNodes(".//span")
                              ?.Select(s => s.InnerText.Trim())
                               .FirstOrDefault(t => TimePattern.IsMatch(t))
                           ?? "";
            if (duration.Length == 0) duration = DurationText.Extract(card.InnerText);

            var thumb = ParserHelper.GetThumbUrl(img);
            // 未懒加载时 src 是 1x1 的 data: 占位图，不能当缩略图
            if (thumb.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) thumb = "";

            results.Add(new SearchResult
            {
                Title = title,
                Url = url,
                Duration = duration,
                ThumbnailUrl = thumb,
                Site = SiteType.MissAV
            });
        }
        return results;
    }

    private static bool IsClientTemplate(HtmlNode node)
    {
        for (var n = node; n != null; n = n.ParentNode)
        {
            if (n.Name.Equals("template", StringComparison.OrdinalIgnoreCase)) return true;
            var xShow = n.GetAttributeValue("x-show", "");
            if (xShow.Contains("recommendItems", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    // ══════════════════════════════════════════════════════
    //  HTTP
    // ══════════════════════════════════════════════════════

    private static async Task<List<SearchResult>> FetchListAsync(string pathAndQuery, CancellationToken ct)
    {
        var html = await FetchPageAsync(pathAndQuery, null, ct);
        return ParseSearchHtml(html, $"https://{PreferredMirrors[0]}{pathAndQuery}");
    }

    /// <summary>
    /// 按镜像轮询取页面。<paramref name="preferredHost"/> 是用户链接里的域名，排第一；
    /// 其余按 <see cref="PreferredMirrors"/>。所有镜像都被 Cloudflare 拦下时抛
    /// <see cref="MissAVException"/>，否则最后一个错误作为普通异常抛出。
    /// </summary>
    private static async Task<string> FetchPageAsync(
        string pathAndQuery, string? preferredHost, CancellationToken ct, Func<string, bool>? validate = null)
    {
        var order = new List<string>();
        if (preferredHost != null && Mirrors.Contains(preferredHost, StringComparer.OrdinalIgnoreCase)) order.Add(preferredHost);
        foreach (var host in PreferredMirrors)
            if (!order.Contains(host, StringComparer.OrdinalIgnoreCase)) order.Add(host);

        var blocked = 0;
        Exception? last = null;

        foreach (var host in order)
        {
            var url = $"https://{host}{pathAndQuery}";
            try
            {
                var (status, html) = await GetPageAsync(url, host, ct);

                if (IsChallengePage(status, html)) { blocked++; continue; }
                if (status < 200 || status >= 300)
                {
                    last = new HttpRequestException($"HTTP {status} from {host}");
                    continue;
                }
                if (validate != null && !validate(html)) continue;

                return html;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                last = ex;
                AppLog.Warn($"MissAV 镜像 {host} 请求失败，换下一个: {ex.Message}");
            }
        }

        if (blocked > 0 && blocked == order.Count)
            throw new MissAVException(LanguageService.GetString("MissAV_Blocked"));

        throw new MissAVException(string.Format(
            LanguageService.GetString("MissAV_NotFound"), last?.Message ?? $"HTTP error"));
    }

    /// <summary>
    /// 取一页 HTML。curl 可用时走 curl.exe —— Cloudflare 会拦 .NET/Schannel 的握手特征，
    /// curl 的能过（见 CurlTransport 注释）；curl 不可用时退回 HttpClient。
    /// 4xx/5xx 也正常返回状态码和响应体，由调用方判断是不是挑战页。
    /// </summary>
    private static async Task<(int Status, string Html)> GetPageAsync(string url, string host, CancellationToken ct)
    {
        if (CurlTransport.Available)
        {
            var resp = await CurlTransport.GetAsync(url, new[]
            {
                ("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8"),
                ("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8,ja;q=0.7"),
                ("Referer", $"https://{host}/"),
                ("Origin", $"https://{host}"),
            }, ct);
            return (resp.StatusCode, System.Text.Encoding.UTF8.GetString(resp.Body));
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Referrer = new Uri($"https://{host}/");
        req.Headers.TryAddWithoutValidation("Origin", $"https://{host}");
        using var response = await HttpClientFactory.GetClient().SendAsync(req, ct);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>Cloudflare 的 JS 挑战页（"Just a moment…"）。</summary>
    public static bool IsChallengePage(int statusCode, string? html)
    {
        if (string.IsNullOrEmpty(html)) return false;
        if (statusCode is not (403 or 503 or 429)) return false;
        return html.Contains("Just a moment", StringComparison.OrdinalIgnoreCase)
            || html.Contains("challenge-platform", StringComparison.OrdinalIgnoreCase)
            || html.Contains("cf-chl", StringComparison.OrdinalIgnoreCase);
    }
}
