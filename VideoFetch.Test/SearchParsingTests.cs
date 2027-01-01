using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using VideoFetch.Models;
using VideoFetch.Services.Sites;

namespace VideoFetch.Test;

/// <summary>
/// 四个站点搜索结果的离线解析测试。
///
/// 之前完全没有覆盖：解析函数是 private，改一个选择器只能靠联网 --live
/// 才发现回归。现在把真实搜索页裁剪成夹具（每站点 2 个结果块），断言
/// 标题/链接/时长/站点这些字段都能解析出来。
/// </summary>
internal static class SearchParsingTests
{
    private static int _failed;
    private static readonly string FixtureDir = Path.Combine(AppContext.BaseDirectory, "Fixtures");

    public static bool Run()
    {
        Console.WriteLine("\n[search-parsing]");
        var before = _failed;

        Safe("xvideos", () => TestSite(
            "xvideos_search.html", SiteType.XVideos,
            html => XVideosParser.ParseSearchHtml(html),
            expectUrlPart: "/video.ufvhohd4fe6/real_sexo_amateur",
            expectTitle: "real sexo amateur",
            expectDuration: "11 min", expectSeconds: 660));

        Safe("xnxx", () => TestSite(
            "xnxx_search.html", SiteType.XNxx,
            html => XNxxParser.ParseSearchHtml(html),
            expectUrlPart: "video-z65sf7b",
            expectTitle: "First time Asian amateur fucked by Japan man",
            expectDuration: "11min", expectSeconds: 660));

        Safe("pornhub", () => TestSite(
            "pornhub_search.html", SiteType.PornHub,
            html => PornHubParser.ParseSearchResultsHtml(html),
            expectUrlPart: "viewkey=6a662d7e0cfee",
            expectTitle: "Busty Redhead Rides Him All Night",
            expectDuration: "10:52", expectSeconds: 652));

        Safe("pinse", TestPinSe);
        Safe("missav", TestMissAv);
        Safe("robustness", Robustness);

        return _failed == before;
    }

    private static void Safe(string name, Action test)
    {
        try { test(); }
        catch (Exception ex)
        {
            Console.WriteLine($"  FAIL  {name}: {ex.GetType().Name}: {ex.Message}");
            _failed++;
        }
    }

    private static string Fixture(string name)
    {
        var path = Path.Combine(FixtureDir, name);
        if (!File.Exists(path)) throw new FileNotFoundException($"缺少夹具 {name}", path);
        return File.ReadAllText(path);
    }

    /// <summary>三个基于 HtmlAgilityPack 的站点共用同一组结构断言。</summary>
    private static void TestSite(string fixture, SiteType site,
        Func<string, System.Collections.Generic.List<SearchResult>> parse,
        string expectUrlPart, string expectTitle,
        string expectDuration = "", int expectSeconds = 0)
    {
        Console.WriteLine($"-- {site}");
        var results = parse(Fixture(fixture));

        Check($"{site}: 解析出 2 条", results.Count == 2, results.Count.ToString());
        if (results.Count == 0) return;

        var first = results[0];
        Check($"{site}: 标题", first.Title == expectTitle, first.Title);
        Check($"{site}: 链接是绝对地址", first.Url.StartsWith("https://"), first.Url);
        Check($"{site}: 链接内容", first.Url.Contains(expectUrlPart), first.Url);
        Check($"{site}: 站点标记", results.All(r => r.Site == site));
        Check($"{site}: 链接唯一", results.Select(r => r.Url).Distinct().Count() == results.Count);
        Check($"{site}: 缩略图是绝对地址",
            !string.IsNullOrEmpty(first.ThumbnailUrl) && first.ThumbnailUrl.StartsWith("http"),
            first.ThumbnailUrl);
        Check($"{site}: 标题不含未解码的 HTML 标签",
            results.All(r => !r.Title.Contains('<')));
        Check($"{site}: 所有结果都解析出时长", results.All(r => r.DurationSeconds > 0),
            string.Join(", ", results.Select(r => $"'{r.Duration}'={r.DurationSeconds}")));
        if (expectDuration.Length > 0)
            Check($"{site}: 时长文案", first.Duration == expectDuration, first.Duration);
        if (expectSeconds > 0)
            Check($"{site}: 时长秒数", first.DurationSeconds == expectSeconds, first.DurationSeconds.ToString());
    }

    /// <summary>
    /// 91pinse 是正则解析，标题里带 &lt;mark&gt; 高亮标签要清掉，时长必须解析出来。
    /// </summary>
    private static void TestPinSe()
    {
        Console.WriteLine("-- PinSe");
        var results = PinSeParser.ParseSearchHtml(Fixture("pinse_search.html"));

        Check("pinse: 解析出 2 条", results.Count == 2, results.Count.ToString());
        if (results.Count == 0) return;

        var first = results[0];
        Check("pinse: 标题已去掉 mark 高亮", !first.Title.Contains("<mark"), first.Title);
        Check("pinse: 标题内容", first.Title.Contains("去隔壁"), first.Title);
        Check("pinse: 链接是绝对地址", first.Url.StartsWith("https://91pinse.com/v/"), first.Url);
        Check("pinse: 时长", first.Duration == "0:02:14", first.Duration);
        Check("pinse: 时长秒数", first.DurationSeconds == 134, first.DurationSeconds.ToString());
        Check("pinse: 站点标记", results.All(r => r.Site == SiteType.PinSe));
        Check("pinse: 缩略图是绝对地址", first.ThumbnailUrl.StartsWith("https://"), first.ThumbnailUrl);
    }

    /// <summary>
    /// MissAV 卡片：链接靠"去掉语言前缀后只剩一个带数字的 slug"识别，缩略图在 data-src
    /// （src 是 1x1 占位图），时长在右下角角标里。
    /// </summary>
    private static void TestMissAv()
    {
        Console.WriteLine("-- MissAV");
        var results = MissAVParser.ParseSearchHtml(Fixture("missav_search.html"), "https://missav.live/cn/search/amateur");

        Check("missav: 解析出 3 条", results.Count == 3, results.Count.ToString());
        if (results.Count == 0) return;

        var first = results[0];
        Check("missav: 链接是绝对地址", first.Url.StartsWith("https://"), first.Url);
        Check("missav: 链接指向视频页", MissAVParser.IsVideoUrl(first.Url), first.Url);
        Check("missav: 链接唯一", results.Select(r => r.Url).Distinct().Count() == results.Count);
        Check("missav: 站点标记", results.All(r => r.Site == SiteType.MissAV));
        Check("missav: 标题非空且不含标签", results.All(r => r.Title.Length > 0 && !r.Title.Contains('<')),
            string.Join(" | ", results.Select(r => r.Title)));
        Check("missav: 所有结果都解析出时长", results.All(r => r.DurationSeconds > 0),
            string.Join(", ", results.Select(r => $"'{r.Duration}'={r.DurationSeconds}")));
        Check("missav: 缩略图是 CDN 绝对地址（不是 data: 占位图）",
            results.All(r => r.ThumbnailUrl.StartsWith("https://") && !r.ThumbnailUrl.StartsWith("data:")),
            string.Join(" | ", results.Select(r => r.ThumbnailUrl)));

        // 搜索 / 分类地址
        Check("missav: 搜索地址（中文界面用 /cn/）",
            MissAVParser.BuildSearchUrl("波多野", 1, "zh-CN") == "https://missav.live/cn/search/%E6%B3%A2%E5%A4%9A%E9%87%8E",
            MissAVParser.BuildSearchUrl("波多野", 1, "zh-CN"));
        Check("missav: 搜索翻页",
            MissAVParser.BuildSearchPath("amateur", 3, "en-US") == "/en/search/amateur?page=3",
            MissAVParser.BuildSearchPath("amateur", 3, "en-US"));
        Check("missav: 类别浏览地址",
            MissAVParser.BuildCategoryPath("ハイビジョン", 2, "zh-CN") == "/cn/genres/%E3%83%8F%E3%82%A4%E3%83%93%E3%82%B8%E3%83%A7%E3%83%B3?page=2",
            MissAVParser.BuildCategoryPath("ハイビジョン", 2, "zh-CN"));
        Check("missav: 榜单入口补语言前缀",
            MissAVParser.BuildCategoryPath("/ja/new", 1, "zh-CN") == "/cn/new",
            MissAVParser.BuildCategoryPath("/ja/new", 1, "zh-CN"));
        Check("missav: 带 dm 前缀的榜单入口也能用",
            MissAVParser.BuildCategoryPath("/dm540/ja/today-hot", 2, "en-US") == "/en/today-hot?page=2",
            MissAVParser.BuildCategoryPath("/dm540/ja/today-hot", 2, "en-US"));
    }

    /// <summary>垃圾输入不能抛异常，返回空列表即可。</summary>
    private static void Robustness()
    {
        Console.WriteLine("-- robustness");
        var junk = "<html><body><div>没有任何视频</div></body></html>";

        Check("robustness: MissAV 空页面返回 0",
            MissAVParser.ParseSearchHtml(junk, "https://missav.live/").Count == 0);
        Check("robustness: XVideos 空页面返回 0",
            XVideosParser.ParseSearchHtml(junk).Count == 0);
        Check("robustness: XNxx 空页面返回 0",
            XNxxParser.ParseSearchHtml(junk).Count == 0);
        Check("robustness: PornHub 空页面返回 0",
            PornHubParser.ParseSearchResultsHtml(junk).Count == 0);
        Check("robustness: PinSe 空页面返回 0",
            PinSeParser.ParseSearchHtml(junk).Count == 0);

        Check("robustness: 空字符串不抛异常",
            XVideosParser.ParseSearchHtml("").Count == 0 &&
            PinSeParser.ParseSearchHtml("").Count == 0);

        // 时长格式：允许 "0:02:14" / "12:34"，不允许空串混进有效结果
        var durations = PinSeParser.ParseSearchHtml(Fixture("pinse_search.html"))
            .Select(r => r.Duration).ToList();
        Check("robustness: 时长格式正确",
            durations.All(d => Regex.IsMatch(d, @"^\d+(:\d+){1,2}$")),
            string.Join(",", durations));
    }

    private static void Check(string name, bool condition, string? actual = null)
    {
        Console.WriteLine(condition
            ? $"  PASS  {name}"
            : $"  FAIL  {name}" + (actual is null ? "" : $"  (实际: {actual})"));
        if (!condition) _failed++;
    }
}
