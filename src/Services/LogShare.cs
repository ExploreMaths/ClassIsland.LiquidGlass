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
/// 把诊断日志送到手机：打包成 zip，匿名上传到文件分享站，拿回一个短链接。
/// </summary>
/// <remarks>
/// 设计约束：
/// 1. 不需要任何账号或令牌，点了就传；
/// 2. 链接短码，在学校那台电脑上抄下来或拍张照就行，回家在任意设备打开即可下载，
///    两个网络之间不需要任何关系；
/// 3. 上传与下载都是普通 HTTPS，日志不经过本项目或任何开发者控制的服务器。
/// 通道按网络可达性依次尝试 filebin → qu.ax → gofile（部分网络会 TLS 重置 gofile，
/// file.io 已改版、0x0.st 已关站），任一成功即返回链接；链接有时效、应尽快用掉。
/// </remarks>
internal static class LogUploader
{
    private const string Endpoint = "https://upload.gofile.io/uploadfile";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ClassIsland-LiquidGlass/2.1.57");
        return client;
    }

    /// <summary>记录一条打包诊断；日志系统自身异常不能影响上传。</summary>
    private static void DiagnoseLog(string message)
    {
        try
        {
            Diagnostics.Log(message);
        }
        catch
        {
            // 忽略：诊断日志失败不影响打包。
        }
    }

    /// <summary>
    /// 按日期范围打包：插件日志按文件名取日期，宿主日志按文件名里的启动日期落日期。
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
                foreach (var (path, name, gz) in HostLogs(from, to))
                {
                    try
                    {
                        // 归档日志（.log.gz）解压后以原 .log 名放入，拿到就能直接看。
                        var entryName = "ClassIsland/" + (gz ? name[..^3] : name);
                        if (gz)
                        {
                            using var input = File.OpenRead(path);
                            using var gunzip = new GZipStream(input, CompressionMode.Decompress);
                            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
                            using var output = entry.Open();
                            gunzip.CopyTo(output);
                        }
                        else
                        {
                            zip.CreateEntryFromFile(path, entryName, CompressionLevel.Optimal);
                        }
                        added++;
                    }
                    catch
                    {
                        // 正在写的文件偶发被占用、压缩包损坏等，跳过即可。
                    }
                }
            }

            if (added == 0)
            {
                var entry = zip.CreateEntry("说明.txt");
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write($"所选范围（{from:yyyy-MM-dd} 至 {to:yyyy-MM-dd}）内没有找到日志。");
            }

            DiagnoseLog($"[LOG] 打包 {from:yyyy-MM-dd}~{to:yyyy-MM-dd} 含宿主={includeHost} 条目={added} 宿主目录=[{string.Join(";", HostLogDirectories())}]");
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

    /// <summary>
    /// 可能的宿主日志目录（去重）：宿主自己的常量优先，再退回约定路径。
    /// 便携版（folder 打包）的日志在安装目录 data\Logs，不在 %LOCALAPPDATA%\ClassIsland 下；
    /// 插件加载上下文取不到宿主常量真实值时，由后面的候选路径兜底。
    /// </summary>
    private static IEnumerable<string> HostLogDirectories()
    {
        var candidates = new List<string>();
        try
        {
            var path = ClassIsland.Core.CommonDirectories.AppLogFolderPath;
            if (!string.IsNullOrWhiteSpace(path))
            {
                candidates.Add(path);
            }
        }
        catch
        {
            // 宿主常量不可用时走下面的候选路径。
        }

        try
        {
            var root = ClassIsland.Core.CommonDirectories.AppRootFolderPath;
            if (!string.IsNullOrWhiteSpace(root) && root != "./")
            {
                candidates.Add(Path.Combine(root, "Logs"));
            }
        }
        catch
        {
            // 同上。
        }

        try
        {
            var proc = Path.GetDirectoryName(Environment.ProcessPath);
            if (!string.IsNullOrEmpty(proc))
            {
                candidates.Add(Path.Combine(proc, "data", "Logs"));
                candidates.Add(Path.Combine(proc, "Logs"));
            }

            if (!string.IsNullOrEmpty(AppContext.BaseDirectory))
            {
                candidates.Add(Path.Combine(AppContext.BaseDirectory, "data", "Logs"));
                candidates.Add(Path.Combine(AppContext.BaseDirectory, "Logs"));
            }
        }
        catch
        {
            // 同上。
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(local))
        {
            candidates.Add(Path.Combine(local, "ClassIsland", "Logs"));
            // 插件自身的诊断日志就落在 %LOCALAPPDATA%\ClassIsland，部分安装形态下宿主日志也在这里。
            candidates.Add(Path.Combine(local, "ClassIsland"));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            string full;
            try
            {
                full = Path.GetFullPath(candidate);
            }
            catch
            {
                continue;
            }

            if (seen.Add(full) && Directory.Exists(full))
            {
                yield return full;
            }
        }
    }

    /// <summary>从宿主日志文件名 log-yyyy-M-d-HH-mm-ss-n.log(.gz) 解析会话日期；解析失败退回修改时间。</summary>
    private static DateOnly HostLogDay(string path)
    {
        var name = Path.GetFileName(path);
        if (name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^3];
        }

        if (name.StartsWith("log-", StringComparison.OrdinalIgnoreCase))
        {
            var body = name[4..];
            var dot = body.LastIndexOf('.');
            if (dot > 0)
            {
                body = body[..dot];
            }

            var parts = body.Split('-');
            if (parts.Length >= 3 &&
                int.TryParse(parts[0], out var y) &&
                int.TryParse(parts[1], out var m) &&
                int.TryParse(parts[2], out var d))
            {
                try
                {
                    return new DateOnly(y, m, d);
                }
                catch
                {
                    // 日期字段异常，退回修改时间。
                }
            }
        }

        try
        {
            return DateOnly.FromDateTime(File.GetLastWriteTime(path));
        }
        catch
        {
            return DateOnly.MinValue;
        }
    }

    /// <summary>
    /// 宿主日志：当前会话是 log-*.log；之前每次启动的日志会在下一次启动时被宿主压缩成 log-*.log.gz
    /// （FileLoggerProvider.ProcessPreviousLogs），两种都要收——否则崩溃/重启那几次的日志永远传不上来。
    /// 文件名带启动日期，按文件名落日期（gz 的修改时间是下一次启动时刻，不能拿来判日期）。
    /// </summary>
    private static IEnumerable<(string Path, string Name, bool Gz)> HostLogs(DateOnly from, DateOnly to)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in HostLogDirectories())
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.GetFiles(dir);
            }
            catch
            {
                continue;
            }

            foreach (var path in files)
            {
                var name = Path.GetFileName(path);
                var isGz = name.EndsWith(".log.gz", StringComparison.OrdinalIgnoreCase);
                var isLog = name.EndsWith(".log", StringComparison.OrdinalIgnoreCase);
                if (!isGz && !isLog)
                {
                    continue;
                }

                if (!name.StartsWith("log-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!seen.Add(path))
                {
                    continue;
                }

                var day = HostLogDay(path);
                if (day < from || day > to)
                {
                    continue;
                }

                // 放进子目录，避免与插件日志同名混淆。
                yield return (path, name, isGz);
            }
        }
    }

    /// <summary>上传并返回下载页链接。依次尝试多条匿名通道，任一成功即返回；全部失败时汇总各通道的真实原因。</summary>
    /// <remarks>
    /// 通道顺序按当前网络可达性排列：gofile 在部分网络会被 TLS 重置（握手被远端强制关闭），
    /// file.io 已改为网页不再返回 JSON、0x0.st 已关闭上传；filebin 可直连、文件保留约 6 天，列首选。
    /// </remarks>
    /// <param name="zip">待上传的压缩包字节。</param>
    /// <param name="route">上传路线：auto 依次尝试全部通道；filebin / qu.ax / gofile 只用指定通道。</param>
    public static async Task<UploadResult> UploadAsync(byte[] zip, string route = "auto")
    {
        var errors = new List<string>();
        foreach (var (name, run) in Channels(route))
        {
            try
            {
                var result = await run(zip).ConfigureAwait(false);
                if (result.Ok)
                {
                    return result;
                }

                errors.Add($"{name}：{result.Error}");
            }
            catch (Exception ex)
            {
                errors.Add($"{name}：{Flatten(ex)}");
            }
        }

        return new UploadResult(false, null, string.Join("；", errors));
    }

    private static IEnumerable<(string Name, Func<byte[], Task<UploadResult>> Run)> Channels(string route)
    {
        // auto 时按可达性顺序全部尝试；指定路线时只保留该通道。
        if (route is "auto" or "filebin") yield return ("filebin", UploadFileBin);
        if (route is "auto" or "qu.ax") yield return ("qu.ax", UploadQuAx);
        if (route is "auto" or "gofile") yield return ("gofile", UploadGofile);
    }

    /// <summary>filebin：匿名、无需令牌，POST 原始字节到 /{bin}/{文件名}，返回 201。
    /// 链接打开后点一次「Proceed to download」即下载；文件约保留 6 天。</summary>
    private static async Task<UploadResult> UploadFileBin(byte[] zip)
    {
        var bin = "lg" + DateTime.UtcNow.ToString("yyyyMMdd") + "-" + Guid.NewGuid().ToString("N")[..6];
        var url = $"https://filebin.net/{bin}/liquidglass-log.zip";
        using var content = new ByteArrayContent(zip);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        using var response = await Http.PostAsync(url, content).ConfigureAwait(false);
        if ((int)response.StatusCode is 200 or 201)
        {
            return new UploadResult(true, url, null);
        }

        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return new UploadResult(false, null, $"HTTP {(int)response.StatusCode} {Shorten(body)}");
    }

    /// <summary>qu.ax：匿名，multipart 字段 files[]，返回 JSON 的 files[0].url。</summary>
    private static async Task<UploadResult> UploadQuAx(byte[] zip)
    {
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(zip);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        content.Add(file, "files[]", "liquidglass-log.zip");

        using var response = await Http.PostAsync("https://qu.ax/upload.php", content).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("files", out var files)
                && files.GetArrayLength() > 0
                && files[0].TryGetProperty("url", out var u)
                && u.GetString() is { Length: > 0 } url)
            {
                return new UploadResult(true, url, null);
            }
        }

        return new UploadResult(false, null, $"HTTP {(int)response.StatusCode} {Shorten(body)}");
    }

    /// <summary>gofile：返回 JSON 的 data.downloadPage。</summary>
    private static async Task<UploadResult> UploadGofile(byte[] zip)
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

    /// <summary>把异常连同内部异常串成一行，便于定位 SSL/连接被重置等根因。</summary>
    private static string Flatten(Exception ex)
    {
        var sb = new StringBuilder(ex.Message);
        for (var inner = ex.InnerException; inner != null; inner = inner.InnerException)
        {
            sb.Append(" ← ").Append(inner.Message);
        }

        return sb.ToString();
    }

    private static string Shorten(string text)
    {
        var flat = text.Replace('\n', ' ').Trim();
        return flat.Length > 160 ? flat[..160] : flat;
    }
}
