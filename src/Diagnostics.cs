using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;

namespace ClassIsland.LiquidGlass;

/// <summary>
/// 排查用文本日志。桌面抓取依赖系统行为，部分环境（驱动、远程会话、录屏软件挂钩）
/// 下表现不同，仅凭现象难以定位，因此将关键判定写入固定位置的文件。
/// 位置：%LOCALAPPDATA%\ClassIsland\liquidglass-diag-YYYYMMDD.log，按天分文件。
/// </summary>
internal static class Diagnostics
{
    /// <summary>保留天数，超过该天数的日志在换天时删除。</summary>
    private const int KeepDays = 14;

    private static readonly object Gate = new();
    private static string? _path;
    private static DateOnly _pathDate;
    private static bool _resolved;
    private static bool _enabled = true;

    public static string? LogPath
    {
        get
        {
            Resolve();
            return _path;
        }
    }

    /// <summary>日志目录；设置页的「传到手机」从这里取文件打包。</summary>
    public static string? LogDirectory
    {
        get
        {
            Resolve();
            return _path == null ? null : Path.GetDirectoryName(_path);
        }
    }

    /// <summary>已有的日志日期，按新到旧排列。文件名形如 liquidglass-diag-20261214.log。</summary>
    public static IReadOnlyList<DateOnly> AvailableDays()
    {
        var days = new List<DateOnly>();
        try
        {
            var dir = LogDirectory;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                return days;
            }

            foreach (var file in Directory.GetFiles(dir, "liquidglass-diag-*.log"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                var stamp = name.StartsWith("liquidglass-diag-", StringComparison.Ordinal)
                    ? name["liquidglass-diag-".Length..]
                    : "";
                if (DateOnly.TryParseExact(stamp, "yyyyMMdd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var day))
                {
                    days.Add(day);
                }
            }
        }
        catch
        {
            // 读不到就当作没有日志。
        }

        return days.Distinct().OrderByDescending(d => d).ToList();
    }

    public static void Log(string message)
    {
        if (!_enabled)
        {
            return;
        }

        try
        {
            Resolve();
            if (_path == null)
            {
                return;
            }

            lock (Gate)
            {
                // 当天只写一个文件，不按体积切分：排查时需要的时间顺序不能被打断。
                // 行首必须是「这条日志是什么」的标签，时间戳后置：
                // 排查时按标签扫一眼即可找到线索，需要对齐时刻再看行尾。
                // 用 FileShare.ReadWrite 打开：多进程/多线程同时写同一天的日志时，
                // File.AppendAllText 的默认共享模式会让后写的一方抛异常被吞掉，整行日志凭空丢失。
                var bytes = System.Text.Encoding.UTF8.GetBytes($"{message} | {DateTime.Now:HH:mm:ss.fff}{Environment.NewLine}");
                using var fs = new FileStream(_path!, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                fs.Write(bytes, 0, bytes.Length);
            }
        }
        catch
        {
            // 日志失败不能影响渲染。
        }
    }

    public static void LogEnvironment()
    {
        try
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "?";
            Log($"[INIT] 版本 {version}");
            Log($"[INIT] 系统 {Environment.OSVersion} x64={(Environment.Is64BitOperatingSystem)} 进程x64={(Environment.Is64BitProcess)}");
            Log($"[INIT] 运行时 {Environment.Version} 核心={Environment.ProcessorCount}");
            Log($"[INIT] 日志 {LogPath}");
        }
        catch (Exception ex)
        {
            Log("[ERR] 环境信息 " + ex.Message);
        }
    }

    /// <summary>按天分文件：文件名由当天日期决定。</summary>
    private static string BaseName(DateOnly date)
        => $"liquidglass-diag-{date.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log";

    private static void Resolve()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (_resolved && _pathDate == today)
        {
            return;
        }

        var firstResolve = !_resolved;
        _resolved = true;
        _pathDate = today;
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ClassIsland");
            Directory.CreateDirectory(dir);
            _path = Path.Combine(dir, BaseName(today));
            if (firstResolve)
            {
                Prune(dir, today);
            }
        }
        catch
        {
            _path = null;
            _enabled = false;
        }
    }

    /// <summary>删除超过保留天数的日志，仅在启动时执行一次。</summary>
    private static void Prune(string dir, DateOnly today)
    {
        try
        {
            var limit = today.AddDays(-KeepDays);
            foreach (var file in Directory.EnumerateFiles(dir, "liquidglass-diag-*.log"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                // 形如 liquidglass-diag-20261213，日期固定在第 16 位起 8 个字符
                var tail = name.Length == 24 ? name.Substring(16, 8) : string.Empty;
                if (tail.Length != 8
                    || !DateOnly.TryParseExact(tail, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    || date >= limit)
                {
                    continue;
                }

                try
                {
                    File.Delete(file);
                }
                catch
                {
                    // 旧版本按体积切分留下的 -N 文件可能正被占用，跳过即可。
                }
            }
        }
        catch
        {
            // 清理失败不影响写日志。
        }
    }
}
