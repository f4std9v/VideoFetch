using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using VideoFetch.Services.Sites;

namespace VideoFetch.Services;

/// <summary>
/// 用系统自带的 curl.exe（<c>%SystemRoot%\System32\curl.exe</c>，Win10 1803+ 默认就有）发请求。
///
/// 为什么需要它：MissAV 系站点（missav.ws / .ai / .live / missav123.com）和它的媒体 CDN
/// （surrit.com）都在 Cloudflare 后面。实测 Cloudflare 会把 .NET/Schannel 的 TLS 握手特征
/// （ClientHello 缺 status_request / ALPN 扩展、固定的密码套件顺序）判成脚本流量，
/// 对页面、m3u8 甚至分片一律返回 403（"Just a moment…" / "Attention Required!"）；
/// 而 Windows 自带的 curl.exe（同样是 Schannel，握手特征不同）对同样的请求返回 200。
/// 所以只有这几个域名的请求改走 curl.exe 子进程，其余站点仍然走 HttpClient。
/// </summary>
public static class CurlTransport
{
    public sealed record CurlResponse(int StatusCode, string ContentType, byte[] Body);

    public sealed record CurlFileResponse(int StatusCode, string ContentType, long Length);

    /// <summary>走 curl 的域名（见类注释）。</summary>
    private static readonly string[] Hosts =
        { "surrit.com", "missav.ws", "missav.ai", "missav.live", "missav123.com" };

    /// <summary>curl.exe 的完整路径；找不到时为 null（此时各调用方退回 HttpClient）。</summary>
    public static string? CurlPath { get; } = FindCurl();

    public static bool Available => CurlPath != null;

    private static string? FindCurl()
    {
        // 64 位进程里 SystemDirectory 就是真实的 System32
        var systemCurl = Path.Combine(Environment.SystemDirectory, "curl.exe");
        if (File.Exists(systemCurl)) return systemCurl;

        // 兜底：PATH 里的 curl（例如 Git for Windows 自带的）
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim('"'), "curl.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* 非法 PATH 项直接跳过 */ }
        }
        return null;
    }

    /// <summary>这个地址是否应该走 curl（域名命中且 curl 可用）。</summary>
    public static bool ShouldUse(string? url) => Available && ParserHelper.UrlMatches(url, Hosts);

    /// <summary>
    /// 用 curl 取回完整响应（4xx/5xx 也正常返回状态码，由调用方决定怎么处理）。
    /// </summary>
    public static async Task<CurlResponse> GetAsync(
        string url, IEnumerable<(string Name, string Value)>? headers, CancellationToken ct, int timeoutSeconds = 60)
    {
        var tempFile = TempFile();
        try
        {
            var written = await RunAsync(url, tempFile, headers, ct, timeoutSeconds, rangeStart: -1, rangeEnd: -1);
            var body = await File.ReadAllBytesAsync(tempFile, ct);
            return new CurlResponse(written.StatusCode, written.ContentType, body);
        }
        finally { TryDelete(tempFile); }
    }

    /// <summary>用 curl 把响应体直接写到 <paramref name="outputPath"/>（分片下载用）。</summary>
    public static async Task<CurlFileResponse> DownloadFileAsync(
        string url, string outputPath, IEnumerable<(string Name, string Value)>? headers, CancellationToken ct,
        int timeoutSeconds = 120, long rangeStart = -1, long rangeEnd = -1)
        => await RunAsync(url, outputPath, headers, ct, timeoutSeconds, rangeStart, rangeEnd);

    /// <summary>text/* / json / xml 这些不是媒体，别把错误页当视频存下来。</summary>
    public static bool IsTextualContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return false;
        return contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
               || contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
               || contentType.Contains("xml", StringComparison.OrdinalIgnoreCase);
    }

    private static string TempFile()
        => Path.Combine(Path.GetTempPath(), $"vf_curl_{Guid.NewGuid():N}.tmp");

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static async Task<CurlFileResponse> RunAsync(
        string url, string outputPath,
        IEnumerable<(string Name, string Value)>? headers,
        CancellationToken ct, int timeoutSeconds, long rangeStart, long rangeEnd)
    {
        if (CurlPath == null) throw new InvalidOperationException("curl.exe 不可用");

        var psi = new ProcessStartInfo
        {
            FileName = CurlPath,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };

        // 参数走 ArgumentList，省得自己拼引号（URL 里可能有空格/中文）
        var args = psi.ArgumentList;
        args.Add("-sS");                                       // 静默进度，但保留错误信息
        args.Add("-L");                                        // 跟随重定向
        args.Add("--compressed");                              // 自动解压（同时发 Accept-Encoding）
        args.Add("--connect-timeout"); args.Add("20");
        args.Add("--max-time"); args.Add(timeoutSeconds.ToString());
        args.Add("-A"); args.Add(HttpClientFactory.UserAgent);
        args.Add("-o"); args.Add(outputPath);
        args.Add("-w"); args.Add("\n%{http_code}|%{content_type}|%{size_download}");

        if (headers != null)
            foreach (var (name, value) in headers)
            {
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(value)) continue;
                args.Add("-H"); args.Add($"{name}: {value}");
            }

        if (rangeStart >= 0 && rangeEnd >= rangeStart)
        {
            args.Add("-r");
            args.Add($"{rangeStart}-{rangeEnd}");
        }

        var proxy = ResolveProxy(url);
        if (!string.IsNullOrEmpty(proxy))
        {
            args.Add("-x"); args.Add(proxy);
        }

        args.Add(url);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 curl.exe");

        // 取消时杀掉整个进程（curl 可能挂在读响应上）
        using var registration = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });

        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new HttpRequestException($"curl 执行失败: {ex.Message}", ex);
        }

        var stdout = await stdoutTask;
        var stderr = (await stderrTask).Trim();

        if (process.ExitCode != 0)
            throw new HttpRequestException($"curl 退出码 {process.ExitCode}: {Truncate(stderr, 200)}");

        // 最后一行是 -w 的输出：http_code|content_type|size_download
        var line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                         .LastOrDefault() ?? "";
        var parts = line.Split('|');
        if (parts.Length < 3 || !int.TryParse(parts[0], out var status))
            throw new HttpRequestException($"curl 输出无法解析: {Truncate(line, 120)}");

        var contentType = parts[1];
        var length = long.TryParse(parts[2], out var parsedLength) ? parsedLength : -1;
        return new CurlFileResponse(status, contentType, length);
    }

    private static string Truncate(string text, int max)
        => text.Length <= max ? text : text[..max] + "…";

    /// <summary>
    /// curl 没配 -x 时不认识系统（WinINET）代理，而 .NET 的 HttpClient 默认会用它。
    /// 这里把「应用里显式配置的代理」或「系统代理」交给 curl，两边行为保持一致。
    /// </summary>
    private static string? ResolveProxy(string url)
    {
        var configured = HttpClientFactory.CurrentProxy;
        if (!string.IsNullOrWhiteSpace(configured)) return configured;

        try
        {
            var target = new Uri(url);
            var proxy = HttpClient.DefaultProxy.GetProxy(target);
            return proxy != null && proxy != target ? proxy.ToString() : null;
        }
        catch
        {
            return null;
        }
    }
}
