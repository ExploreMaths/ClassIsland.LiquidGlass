using System;
using System.IO;
using System.Reflection;

namespace ClassIsland.LiquidGlass;

/// <summary>
/// 排查用文本日志。桌面抓取依赖系统行为，部分环境（驱动、远程会话、录屏软件挂钩）
/// 下表现不同，仅凭现象难以定位，因此将关键判定写入固定位置的文件。
/// 位置：%LOCALAPPDATA%\ClassIsland\liquidglass-diag.log
/// </summary>
internal static class Diagnostics
{
    private const long MaxBytes = 2 * 1024 * 1024;
    private static readonly object Gate = new();
    private static string? _path;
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
                    File.Move(_path, _path + ".1", true);
                }

                File.AppendAllText(_path, $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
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

    private static void Resolve()
    {
        if (_resolved)
        {
            return;
        }

        _resolved = true;
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ClassIsland");
            Directory.CreateDirectory(dir);
            _path = Path.Combine(dir, "liquidglass-diag.log");
        }
        catch
        {
            _path = null;
            _enabled = false;
        }
    }
}
