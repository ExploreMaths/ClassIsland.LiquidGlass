using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>一次上传的结果。</summary>
internal sealed record UploadResult(bool Ok, string? Url, string Channel, string? Error);

/// <summary>
/// 把诊断日志送到手机：先把日志打包上传到公网临时文件站，再把链接给出来（可复制、也可扫码）。
/// </summary>
/// <remarks>
/// 走公网而不是局域网，是因为学校和家里不是同一个网络、手机也不一定带在身边：
/// 只要学校那台电脑能上网，链接就能在任何地方打开。
/// 通道按顺序尝试，第一个成功的就用；全部失败时把每个通道的错误一并返回，便于判断是网络还是服务的事。
/// </remarks>
internal static class LogUploader
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ClassIsland-LiquidGlass/2.1.35");
        return client;
    }

    /// <summary>把日志目录里最近的日志打成 zip；没有日志时放一条说明，避免给出空包。</summary>
    public static byte[] BuildZip()
    {
        var dir = Diagnostics.LogDirectory;
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            var added = 0;
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                var files = new DirectoryInfo(dir).GetFiles("liquidglass-diag-*.log")
                    .OrderByDescending(f => f.LastWriteTime)
                    .Take(3)
                    .ToList();
                foreach (var file in files)
                {
                    try
                    {
                        zip.CreateEntryFromFile(file.FullName, file.Name, CompressionLevel.Optimal);
                        added++;
                    }
                    catch
                    {
                        // 正在写的文件偶发被占用，跳过即可。
                    }
                }
            }

            if (added == 0)
            {
                var entry = zip.CreateEntry("说明.txt");
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write("没有找到日志文件。日志目录：" + (dir ?? "未知"));
            }
        }

        return buffer.ToArray();
    }

    /// <summary>纯文本形式，供 Gist 这类只收文本的通道使用。</summary>
    public static string BuildText(int maxChars = 400_000)
    {
        var dir = Diagnostics.LogDirectory;
        var builder = new StringBuilder();
        builder.AppendLine($"ClassIsland LiquidGlass 诊断日志  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        builder.AppendLine($"日志目录：{dir ?? "未知"}");
        builder.AppendLine();
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
        {
            foreach (var file in new DirectoryInfo(dir).GetFiles("liquidglass-diag-*.log")
                         .OrderByDescending(f => f.LastWriteTime)
                         .Take(3))
            {
                builder.AppendLine($"===== {file.Name} =====");
                try
                {
                    using var reader = new StreamReader(file.FullName, Encoding.UTF8);
                    var text = reader.ReadToEnd();
                    builder.AppendLine(text.Length > maxChars / 3 ? text[^(maxChars / 3)..] : text);
                }
                catch (Exception ex)
                {
                    builder.AppendLine("读取失败：" + ex.Message);
                }
                builder.AppendLine();
            }
        }
        else
        {
            builder.AppendLine("没有找到日志文件。");
        }

        return builder.ToString();
    }

    /// <summary>按顺序尝试各通道上传，返回第一个成功的结果。</summary>
    public static async Task<UploadResult> UploadAsync(string? githubToken, byte[] zip, string text)
    {
        var errors = new List<string>();

        if (!string.IsNullOrWhiteSpace(githubToken))
        {
            try
            {
                var url = await UploadGistAsync(githubToken!.Trim(), text).ConfigureAwait(false);
                return new UploadResult(true, url, "GitHub Gist", null);
            }
            catch (Exception ex)
            {
                errors.Add("Gist：" + ex.Message);
            }
        }

        try
        {
            var url = await UploadGofileAsync(zip).ConfigureAwait(false);
            return new UploadResult(true, url, "gofile.io", null);
        }
        catch (Exception ex)
        {
            errors.Add("gofile：" + ex.Message);
        }

        try
        {
            var url = await UploadTempShAsync(zip).ConfigureAwait(false);
            return new UploadResult(true, url, "temp.sh", null);
        }
        catch (Exception ex)
        {
            errors.Add("temp.sh：" + ex.Message);
        }

        return new UploadResult(false, null, "", string.Join("；", errors));
    }

    /// <summary>私有 Gist：链接在任何地方都能打开，且不带广告与跳转。</summary>
    private static async Task<string> UploadGistAsync(string token, string text)
    {
        var payload = new
        {
            description = "ClassIsland LiquidGlass 诊断日志 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            // 私有 Gist：只有拿到链接的人能看到。
            @public = false,
            files = new Dictionary<string, object>
            {
                ["liquidglass-diag.txt"] = new { content = text }
            }
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.github.com/gists");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.ParseAdd("ClassIsland-LiquidGlass");
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var response = await Http.SendAsync(request).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"HTTP {(int)response.StatusCode} {Shorten(body)}");
        }

        using var doc = JsonDocument.Parse(body);
        var url = doc.RootElement.TryGetProperty("html_url", out var node) ? node.GetString() : null;
        return url ?? throw new InvalidOperationException("返回里没有链接");
    }

    /// <summary>gofile：匿名上传，返回下载页。</summary>
    private static async Task<string> UploadGofileAsync(byte[] zip)
    {
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(zip);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        content.Add(file, "file", "liquidglass-log.zip");

        using var response = await Http.PostAsync("https://upload.gofile.io/uploadfile", content).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"HTTP {(int)response.StatusCode}");
        }

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out var data))
        {
            throw new InvalidOperationException("返回格式不符");
        }

        if (data.TryGetProperty("downloadPage", out var page) && page.GetString() is { Length: > 0 } url)
        {
            return url;
        }

        throw new InvalidOperationException("返回里没有链接");
    }

    /// <summary>temp.sh：返回直链文本。</summary>
    private static async Task<string> UploadTempShAsync(byte[] zip)
    {
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(zip);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        content.Add(file, "file", "liquidglass-log.zip");

        using var response = await Http.PostAsync("https://temp.sh/upload", content).ConfigureAwait(false);
        var body = (await response.Content.ReadAsStringAsync().ConfigureAwait(false)).Trim();
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"HTTP {(int)response.StatusCode}");
        }

        if (!body.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("返回的不是链接");
        }

        return body.Split('\n')[0].Trim();
    }

    private static string Shorten(string text)
    {
        var flat = text.Replace('\n', ' ').Trim();
        return flat.Length > 160 ? flat[..160] : flat;
    }
}

/// <summary>
/// 局域网直连：手机与电脑在同一个网络时，不用经过任何服务器。
/// 公网上传全部失败时作为兜底。
/// </summary>
/// <remarks>
/// 用 <see cref="TcpListener"/> 手写最小 HTTP 响应，而不是 <see cref="HttpListener"/>：
/// 后者的 <c>http://+:port/</c> 前缀需要事先注册 URL ACL，普通用户跑起来会直接抛 AccessDenied。
/// </remarks>
internal sealed class LogShare : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _zip;
    private readonly string _url;

    /// <summary>手机要访问的地址，形如 http://192.168.1.5:52341/。</summary>
    public string Url => _url;

    private LogShare(byte[] zip, int port, string host)
    {
        _zip = zip;
        _url = $"http://{host}:{port}/";
        _listener = new TcpListener(IPAddress.Any, port);
    }

    /// <summary>开始监听，页面只提供一个下载按钮。</summary>
    public static LogShare Start(byte[] zip)
    {
        var share = new LogShare(zip, PickPort(), PickHost());
        share._listener.Start();
        _ = Task.Run(() => share.ServeAsync(share._cts.Token));
        return share;
    }

    private async Task ServeAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            _ = Task.Run(() => Handle(client), token);
        }
    }

    private void Handle(TcpClient client)
    {
        try
        {
            using (client)
            using (var stream = client.GetStream())
            {
                var head = new StringBuilder();
                var buffer = new byte[1024];
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal)
                       && DateTime.UtcNow < deadline)
                {
                    var read = stream.Read(buffer, 0, buffer.Length);
                    if (read <= 0) break;
                    head.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                var firstLine = head.ToString().Split('\n').FirstOrDefault()?.Trim() ?? "";
                var path = firstLine.Split(' ').ElementAtOrDefault(1) ?? "/";

                if (path.StartsWith("/log", StringComparison.OrdinalIgnoreCase))
                {
                    Write(stream, "application/zip", _zip, "attachment; filename=\"liquidglass-log.zip\"");
                }
                else
                {
                    Write(stream, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(Page()), null);
                }
            }
        }
        catch
        {
            // 手机中途断开是常态，不影响服务继续。
        }
    }

    private static void Write(NetworkStream stream, string contentType, byte[] body, string? disposition)
    {
        var header = new StringBuilder();
        header.Append("HTTP/1.1 200 OK\r\n");
        header.Append("Content-Type: ").Append(contentType).Append("\r\n");
        header.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        if (disposition != null)
        {
            header.Append("Content-Disposition: ").Append(disposition).Append("\r\n");
        }
        header.Append("Connection: close\r\n\r\n");
        var head = Encoding.ASCII.GetBytes(header.ToString());
        stream.Write(head, 0, head.Length);
        stream.Write(body, 0, body.Length);
        stream.Flush();
    }

    private string Page() => $$"""
        <!doctype html><meta name="viewport" content="width=device-width,initial-scale=1">
        <title>液态玻璃诊断日志</title>
        <style>
          body{font-family:system-ui,-apple-system,"PingFang SC",sans-serif;margin:0;padding:28px 20px;background:#f6f7f9;color:#1b1d22}
          h1{font-size:20px;margin:0 0 6px}
          p{color:#5b616e;font-size:14px;line-height:1.7;margin:0 0 18px}
          a.btn{display:block;text-align:center;background:#2f6bff;color:#fff;text-decoration:none;padding:16px;border-radius:14px;font-size:17px;font-weight:600}
          code{font-size:12px;color:#8a909c;word-break:break-all}
        </style>
        <h1>液态玻璃诊断日志</h1>
        <p>点下面的按钮下载压缩包，再用微信或任意方式发回电脑即可。</p>
        <a class="btn" href="/log.zip">下载日志</a>
        <p style="margin-top:18px"><code>{{_url}}log.zip</code></p>
        """;

    private static string PickHost()
    {
        try
        {
            var addresses = Dns.GetHostAddresses(Dns.GetHostName())
                .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                .ToList();
            var preferred = addresses.FirstOrDefault(a => a.ToString().StartsWith("192.168."))
                            ?? addresses.FirstOrDefault(a => a.ToString().StartsWith("10."))
                            ?? addresses.FirstOrDefault();
            return preferred?.ToString() ?? "127.0.0.1";
        }
        catch
        {
            return "127.0.0.1";
        }
    }

    private static int PickPort()
    {
        var probe = new TcpListener(IPAddress.Any, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    public void Dispose()
    {
        try
        {
            _cts.Cancel();
            _listener.Stop();
        }
        catch
        {
            // 关闭失败不影响退出。
        }
        finally
        {
            _cts.Dispose();
        }
    }
}
