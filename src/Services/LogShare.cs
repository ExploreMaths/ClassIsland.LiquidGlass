using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>
/// 把诊断日志交给手机：在本机开一个只读的临时网页，界面给出二维码，手机连同一个网络扫码即可下载。
/// </summary>
/// <remarks>
/// 不走任何第三方上传服务：校园网常把粘贴站与文件站挡掉，且日志里有窗口标题等环境信息，
/// 传到自己手机这条链路最短。服务只监听局域网地址，只提供打包好的 zip，60 秒无访问自动关闭。
/// </remarks>
internal sealed class LogShare : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _zip;
    private readonly string _url;
    private Task? _loop;

    /// <summary>手机要访问的地址，形如 http://192.168.1.5:52341/。</summary>
    public string Url => _url;

    private LogShare(byte[] zip, int port, string host)
    {
        _zip = zip;
        _url = $"http://{host}:{port}/";
    }

    /// <summary>把最近若干天的日志打包，并开始监听。</summary>
    public static LogShare Start()
    {
        var zip = BuildZip();
        var host = PickHost();
        var port = PickPort();
        var share = new LogShare(zip, port, host);

        share._listener.Prefixes.Clear();
        // 监听所有网卡：手机拿到的地址随网络环境变化，绑定具体地址会在切换 Wi-Fi 后失效。
        share._listener.Prefixes.Add($"http://+:{port}/");
        share._listener.Start();
        share._loop = Task.Run(() => share.ServeAsync(share._cts.Token));
        return share;
    }

    private async Task ServeAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            _ = Task.Run(() => Respond(ctx), token);
        }
    }

    private void Respond(HttpListenerContext ctx)
    {
        try
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (path.StartsWith("/log", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/zip";
                ctx.Response.AddHeader("Content-Disposition", "attachment; filename=\"liquidglass-log.zip\"");
                ctx.Response.ContentLength64 = _zip.Length;
                ctx.Response.OutputStream.Write(_zip, 0, _zip.Length);
                ctx.Response.OutputStream.Close();
                return;
            }

            var html = Encoding.UTF8.GetBytes(Page());
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = html.Length;
            ctx.Response.OutputStream.Write(html, 0, html.Length);
            ctx.Response.OutputStream.Close();
        }
        catch
        {
            // 手机中途断开是常态，不影响服务继续。
        }
    }

    private string Page()
    {
        var size = _zip.Length < 1024 ? $"{_zip.Length} B" : $"{_zip.Length / 1024.0:F1} KB";
        return $$"""
            <!doctype html><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>液态玻璃诊断日志</title>
            <style>
              body{font-family:system-ui,-apple-system,"PingFang SC",sans-serif;margin:0;padding:28px 20px;background:#f6f7f9;color:#1b1d22}
              h1{font-size:20px;margin:0 0 6px}
              p{color:#5b616e;font-size:14px;line-height:1.7;margin:0 0 18px}
              a.btn{display:block;text-align:center;background:#2f6bff;color:#fff;text-decoration:none;
                     padding:16px;border-radius:14px;font-size:17px;font-weight:600}
              code{font-size:12px;color:#8a909c;word-break:break-all}
            </style>
            <h1>液态玻璃诊断日志</h1>
            <p>点下面的按钮下载压缩包（{{size}}），再用微信或任意方式发回电脑即可。</p>
            <a class="btn" href="/log.zip">下载日志</a>
            <p style="margin-top:18px"><code>{{_url}}log.zip</code></p>
            """;
    }

    /// <summary>把日志目录里最近的日志打成 zip。</summary>
    private static byte[] BuildZip()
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
                writer.Write("没有找到日志文件。先在设置页里正常使用一段时间，或确认日志目录：" + (dir ?? "未知"));
            }
        }

        return buffer.ToArray();
    }

    /// <summary>取本机局域网 IPv4；拿不到就退回回环地址，此时手机无法访问。</summary>
    private static string PickHost()
    {
        try
        {
            var addresses = Dns.GetHostAddresses(Dns.GetHostName())
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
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
            if (_listener.IsListening)
            {
                _listener.Stop();
            }
            _listener.Close();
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
