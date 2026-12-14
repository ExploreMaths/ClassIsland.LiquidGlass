using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>一次上传的结果。</summary>
internal sealed record UploadResult(bool Ok, string? Url, string? Error);

/// <summary>
/// 把诊断日志送到手机：打包成 zip，匿名上传到 gofile.io，拿回一个短链接。
/// </summary>
/// <remarks>
/// 只走这一条通道，理由：
/// 1. 不需要任何账号或令牌，点了就传；
/// 2. 链接形如 https://gofile.io/d/XXXXXXXX，只有八位短码，在学校那台电脑上抄下来或拍张照就行，
///    回家在任意设备打开即可下载，两个网络之间不需要任何关系；
/// 3. 上传与下载都是普通 HTTPS，日志不会经过本项目或任何开发者控制的服务器。
/// 代价：文件在 gofile 上放久了不访问会被清理，所以拿到链接当天就该用掉。
/// </remarks>
internal static class LogUploader
{
    private const string Endpoint = "https://upload.gofile.io/uploadfile";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ClassIsland-LiquidGlass/2.1.36");
        return client;
    }

    /// <summary>
    /// 按日期范围打包：插件日志按文件名取日期，宿主日志按文件修改时间落日期。
    /// 范围为空时放一条说明，避免给出空包。
    /// </summary>
    /// <param name="from">起始日期（含）。</param>
    /// <param name="to">结束日期（含）。</param>
    /// <param name="includeHost">是否一并打包 ClassIsland 自身的日志。</param>
    public static byte[] BuildZip(DateOnly from, DateOnly to, bool includeHost)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            var added = 0;
            foreach (var (path, name) in PluginLogs(from, to))
            {
                try
                {
                    zip.CreateEntryFromFile(path, name, CompressionLevel.Optimal);
                    added++;
                }
                catch
                {
                    // 正在写的文件偶发被占用，跳过即可。
                }
            }

            if (includeHost)
            {
                foreach (var (path, name) in HostLogs(from, to))
                {
                    try
                    {
                        zip.CreateEntryFromFile(path, name, CompressionLevel.Optimal);
                        added++;
                    }
                    catch
                    {
                        // 同上。
                    }
                }
            }

            if (added == 0)
            {
                var entry = zip.CreateEntry("说明.txt");
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write($"所选范围（{from:yyyy-MM-dd} 至 {to:yyyy-MM-dd}）内没有找到日志。");
            }
        }

        return buffer.ToArray();
    }

    /// <summary>插件日志：按文件名里的日期筛选。</summary>
    private static IEnumerable<(string Path, string Name)> PluginLogs(DateOnly from, DateOnly to)
    {
        var dir = Diagnostics.LogDirectory;
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            yield break;
        }

        foreach (var day in Diagnostics.AvailableDays())
        {
            if (day < from || day > to)
            {
                continue;
            }

            var path = Path.Combine(dir, $"liquidglass-diag-{day:yyyyMMdd}.log");
            if (File.Exists(path))
            {
                yield return (path, Path.GetFileName(path));
            }
        }
    }

    /// <summary>宿主日志：文件名带启动时刻，按修改时间落日期。</summary>
    private static IEnumerable<(string Path, string Name)> HostLogs(DateOnly from, DateOnly to)
    {
        var dir = HostLogDirectory;
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            yield break;
        }

        foreach (var file in new DirectoryInfo(dir).GetFiles("*.log"))
        {
            var day = DateOnly.FromDateTime(file.LastWriteTime);
            if (day < from || day > to)
            {
                continue;
            }

            // 放进子目录，避免与插件日志同名混淆。
            yield return (file.FullName, "ClassIsland/" + file.Name);
        }
    }

    /// <summary>宿主日志目录：优先用宿主自己的常量，取不到再按约定路径拼。</summary>
    private static string? HostLogDirectory
    {
        get
        {
            try
            {
                var path = ClassIsland.Core.CommonDirectories.AppLogFolderPath;
                if (!string.IsNullOrWhiteSpace(path))
                {
                    return path;
                }
            }
            catch
            {
                // 宿主常量不可用时走下面的约定路径。
            }

            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local, "ClassIsland", "Logs");
        }
    }

    /// <summary>上传并返回下载页链接。</summary>
    public static async Task<UploadResult> UploadAsync(byte[] zip)
    {
        try
        {
            using var content = new MultipartFormDataContent();
            var file = new ByteArrayContent(zip);
            file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            content.Add(file, "file", "liquidglass-log.zip");

            using var response = await Http.PostAsync(Endpoint, content).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new UploadResult(false, null, $"服务器返回 HTTP {(int)response.StatusCode}");
            }

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("data", out var data)
                && data.TryGetProperty("downloadPage", out var page)
                && page.GetString() is { Length: > 0 } url)
            {
                return new UploadResult(true, url, null);
            }

            return new UploadResult(false, null, "返回里没有链接：" + Shorten(body));
        }
        catch (Exception ex)
        {
            return new UploadResult(false, null, ex.Message);
        }
    }

    private static string Shorten(string text)
    {
        var flat = text.Replace('\n', ' ').Trim();
        return flat.Length > 160 ? flat[..160] : flat;
    }
}
