using System;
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
    /// <summary>单个文件的上限，超出后另起一个编号文件，避免单日文件无限增长。</summary>
    private const long MaxBytes = 2 * 1024 * 1024;

    /// <summary>保留天数，超过该天数的日志在换天时删除。</summary>
    private const int KeepDays = 14;

    private static readonly object Gate = new();
    private static string? _path;
    private static DateOnly _pathDate;
    private static bool _resolved;
    private static bool _enabled = true;
    private static int _part;

    public static string? LogPath
    {
        get
        {
            Resolve();
            return _path;
        }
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
                var info = new FileInfo(_path);
                if (info.Exists && info.Length > MaxBytes)
                {
                    // 同一天写满后改用编号文件，原文件保留，便于回溯当天全过程。
                    _part++;
                    _path = Path.Combine(Path.GetDirectoryName(_path)!, BaseName(DateOnly.FromDateTime(DateTime.Now), _part));
                }

                File.AppendAllText(_path!, $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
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
            Log($"插件已启动，版本 {version}");
            Log($"操作系统：{Environment.OSVersion}，64 位系统={(Environment.Is64BitOperatingSystem ? "是" : "否")}，64 位进程={(Environment.Is64BitProcess ? "是" : "否")}");
            Log($"运行时：{Environment.Version}，核心数 {Environment.ProcessorCount}");
            Log($"日志位置：{LogPath}");
        }
        catch (Exception ex)
        {
            Log("LogEnvironment failed: " + ex.Message);
        }
    }

    /// <summary>按天分文件：文件名由当天日期决定。</summary>
    private static string BaseName(DateOnly date, int part)
    {
        var stamp = date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        return part == 0
            ? $"liquidglass-diag-{stamp}.log"
            : $"liquidglass-diag-{stamp}-{part}.log";
    }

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
        _part = 0;
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ClassIsland");
            Directory.CreateDirectory(dir);
            _path = Path.Combine(dir, BaseName(today, 0));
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
                // 形如 liquidglass-diag-20261213 或 liquidglass-diag-20261213-2
                var tail = name.Length is >= 24 and <= 26 ? name.Substring(16, 8) : string.Empty;
                if (tail.Length != 8
                    || !DateOnly.TryParseExact(tail, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    || date >= limit)
                {
                    continue;
                }

                File.Delete(file);
            }
        }
        catch
        {
            // 清理失败不影响写日志。
        }
    }
}
