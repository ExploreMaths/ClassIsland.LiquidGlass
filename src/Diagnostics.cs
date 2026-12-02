using System;
using System.IO;
using System.Reflection;

namespace ClassIsland.LiquidGlass;

/// <summary>
/// 排查用的文本日志。抓屏依赖系统行为，部分环境（驱动、远程会话、录屏软件挂钩）
/// 下表现不同，仅凭现象难以定位，因此把关键判定写入固定位置的文件。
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

                File.AppendAllText(_path, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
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
            Log($"==== 启动 插件 {version} ====");
            Log($"OS: {Environment.OSVersion} ({Environment.OSVersion.VersionString}) 64bit={Environment.Is64BitOperatingSystem} process64={Environment.Is64BitProcess}");
            Log($"CLR: {Environment.Version}  cores={Environment.ProcessorCount}");
            Log($"diag: {LogPath}");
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
