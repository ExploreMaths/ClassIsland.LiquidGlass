using System;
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
                foreach (var file in new DirectoryInfo(dir).GetFiles("liquidglass-diag-*.log")
                             .OrderByDescending(f => f.LastWriteTime)
                             .Take(3))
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
