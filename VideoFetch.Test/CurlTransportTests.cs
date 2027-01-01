using System;
using VideoFetch.Services;

namespace VideoFetch.Test;

/// <summary>
/// curl 传输层的离线测试：只测纯逻辑（域名路由、内容类型判定）。
/// 真发请求的验证靠 --info / --live。
/// </summary>
internal static class CurlTransportTests
{
    private static int _failed;

    public static bool Run()
    {
        Console.WriteLine("\n[curl-transport]");
        var before = _failed;

        Safe("hosts", HostRouting);
        Safe("content-type", ContentTypes);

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

    private static void HostRouting()
    {
        // 需要 curl 的域名（Cloudflare 拦 .NET 握手特征）
        if (!CurlTransport.Available)
        {
            Console.WriteLine("  SKIP  curl-transport: 本机没有 curl.exe，跳过域名路由断言");
            return;
        }

        Check("curl: surrit 媒体走 curl", CurlTransport.ShouldUse("https://surrit.com/x/playlist.m3u8"));
        Check("curl: missav 镜像走 curl",
            CurlTransport.ShouldUse("https://missav.ws/ja/arm-377")
            && CurlTransport.ShouldUse("https://missav.live/cn/new")
            && CurlTransport.ShouldUse("https://missav123.com/x"));
        Check("curl: 其它站点仍走 HttpClient",
            !CurlTransport.ShouldUse("https://www.pornhub.com/view_video.php?viewkey=x")
            && !CurlTransport.ShouldUse("https://www.xvideos.com/video.1/x")
            && !CurlTransport.ShouldUse("https://91pinse.com/v/1"));
        Check("curl: 相似域名 / 查询串不算",
            !CurlTransport.ShouldUse("https://notsurrit.com/x")
            && !CurlTransport.ShouldUse("https://evil.com/?u=surrit.com")
            && !CurlTransport.ShouldUse(""));
    }

    private static void ContentTypes()
    {
        Check("curl: 文本类内容识别",
            CurlTransport.IsTextualContentType("text/html; charset=utf-8")
            && CurlTransport.IsTextualContentType("application/xml")
            && CurlTransport.IsTextualContentType("application/json"));
        Check("curl: 媒体类型放行",
            !CurlTransport.IsTextualContentType("image/jpeg")
            && !CurlTransport.IsTextualContentType("video/mp4")
            && !CurlTransport.IsTextualContentType("application/vnd.apple.mpegurl")
            && !CurlTransport.IsTextualContentType(null)
            && !CurlTransport.IsTextualContentType(""));
    }

    private static void Check(string name, bool condition)
    {
        Console.WriteLine(condition ? $"  PASS  {name}" : $"  FAIL  {name}");
        if (!condition) _failed++;
    }
}
