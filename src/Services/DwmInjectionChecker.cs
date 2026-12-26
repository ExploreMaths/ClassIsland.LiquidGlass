using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ClassIsland.LiquidGlass.Services;

public enum DwmCheckStatus
{
    Pending,
    Running,
    Pass,
    Warn,
    Fail,
    Skipped
}

public sealed class DwmCheckItem
{
    public DwmCheckItem(string key, string title)
    {
        Key = key;
        Title = title;
    }

    public string Key { get; }
    public string Title { get; }
    public DwmCheckStatus Status { get; set; } = DwmCheckStatus.Pending;
    public string Detail { get; set; } = "等待检测";
}

public sealed class DwmInjectionReport
{
    public List<DwmCheckItem> Items { get; } = new();
    public bool IsRunning { get; set; } = true;

    public bool CoreSupported =>
        Items.Where(i => i.Key != "hookcfg").All(i => i.Status == DwmCheckStatus.Pass);

    public bool HookConfigReady =>
        Items.Any(i => i.Key == "hookcfg" && i.Status == DwmCheckStatus.Pass);

    public string SummaryTitle
    {
        get
        {
            if (IsRunning)
            {
                return "正在检测本机环境…";
            }

            if (!CoreSupported)
            {
                return "当前环境不支持直接注入";
            }

            return HookConfigReady ? "支持 DWM 合成器路径" : "支持注入，但缺少挂钩配置";
        }
    }

    public string SummaryDetail
    {
        get
        {
            if (IsRunning)
            {
                return "正在逐项检查管理员权限、进程访问权限、模块基址与符号配置，请稍候（可能弹出系统授权窗口）。";
            }

            if (!CoreSupported)
            {
                return "存在未通过的必需项。DWM 路径不会被启用，仍保持原来的插件自绘（DComp）路径。";
            }

            return HookConfigReady
                ? "全部核心检测项均已通过，可以启用 DWM 合成器路径。点击确认后插件将自动注入载荷并切换。"
                : "注入权限没有问题，但未检测到有效的 DWM 挂钩符号配置（dwm-hook-probe.txt）。启用后载荷不会挂钩合成流程，可能看不到玻璃，需先生成匹配本机系统版本的配置。";
        }
    }
}

/// <summary>
/// DWM 注入可行性检测器：本地只读检查 + 管理员子进程只读探针。
/// 探针脚本只做 OpenProcess、小块内存分配后立即释放、模块基址比对，绝不注入线程。
/// </summary>
public static class DwmInjectionChecker
{
    private const string HookConfigPathName = "dwm-hook-probe.txt";

    public static string GetHookConfigPath()
    {
        var win = Environment.GetEnvironmentVariable("SystemRoot");
        if (string.IsNullOrEmpty(win))
        {
            win = @"C:\Windows";
        }
        return Path.Combine(win, "Temp", HookConfigPathName);
    }

    public static string GetDwmDir()
    {
        var dir = Path.GetDirectoryName(typeof(DwmInjectionChecker).Assembly.Location);
        if (string.IsNullOrEmpty(dir))
        {
            dir = AppContext.BaseDirectory;
        }
        return Path.Combine(dir, "dwm");
    }

    public static bool IsCurrentProcessElevated()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static async Task RunAsync(IProgress<DwmCheckItem>? progress, CancellationToken ct = default)
    {
        var items = new List<DwmCheckItem>
        {
            new("os", "系统版本与会话") { Status = DwmCheckStatus.Pending, Detail = "等待检测" },
            new("files", "载荷与脚本文件") { Status = DwmCheckStatus.Pending, Detail = "等待检测" },
            new("dwm", "桌面窗口管理器进程（dwm.exe）") { Status = DwmCheckStatus.Pending, Detail = "等待检测" },
            new("admin", "管理员授权令牌") { Status = DwmCheckStatus.Pending, Detail = "等待授权与检测" },
            new("open", "打开 dwm.exe 与内存操作权限") { Status = DwmCheckStatus.Pending, Detail = "等待管理员授权后检测" },
            new("base", "kernel32.dll 模块基址一致性") { Status = DwmCheckStatus.Pending, Detail = "等待检测" },
            new("hookcfg", "DWM 挂钩符号配置") { Status = DwmCheckStatus.Pending, Detail = "等待检测" }
        };

        void Report(DwmCheckItem item) => progress?.Report(item);

        DwmCheckItem Find(string key) => items.First(i => i.Key == key);

        // 1. OS
        var os = Find("os");
        os.Status = DwmCheckStatus.Running;
        Report(os);
        if (!OperatingSystem.IsWindows() || Environment.OSVersion.Version.Build < 10240)
        {
            os.Status = DwmCheckStatus.Fail;
            os.Detail = $"仅支持 Windows 10 及以上系统（当前 {Environment.OSVersion.Version}）。";
        }
        else if (!Environment.UserInteractive)
        {
            os.Status = DwmCheckStatus.Fail;
            os.Detail = "当前不是交互式桌面会话，无法操作桌面合成器 dwm.exe。";
        }
        else
        {
            os.Status = DwmCheckStatus.Pass;
            os.Detail = $"Windows 构建 {Environment.OSVersion.Version.Build}，交互式桌面会话正常。";
        }
        Report(os);

        // 2. Files
        var files = Find("files");
        files.Status = DwmCheckStatus.Running;
        Report(files);
        var dwmDir = GetDwmDir();
        string[] required = { "dwm_pass.dll", "dwm-spike.ps1", "glass.hlsl" };
        var missing = required
            .Select(n => Path.Combine(dwmDir, n))
            .Where(p => !File.Exists(p) || new FileInfo(p).Length == 0)
            .Select(Path.GetFileName)
            .ToList();
        var scriptPath = ResolveCheckScriptPath(dwmDir);
        if (scriptPath == null)
        {
            missing.Add("check-inject.ps1");
        }

        if (missing.Count > 0)
        {
            files.Status = DwmCheckStatus.Fail;
            files.Detail = "缺少或损坏文件：" + string.Join("、", missing) + $"。请重新安装完整插件包（含 dwm 目录：{dwmDir}）。";
        }
        else
        {
            files.Status = DwmCheckStatus.Pass;
            files.Detail = "dwm_pass.dll、glass.hlsl 与检测/注入脚本均已就绪。";
        }
        Report(files);

        // 3. dwm.exe
        var dwmItem = Find("dwm");
        dwmItem.Status = DwmCheckStatus.Running;
        Report(dwmItem);
        var dwmPid = 0;
        try
        {
            var currentSession = Process.GetCurrentProcess().SessionId;
            var all = Process.GetProcessesByName("dwm");
            var chosen = all.FirstOrDefault(p => p.SafeSessionId() == currentSession) ?? all.FirstOrDefault();
            if (chosen != null)
            {
                dwmPid = chosen.Id;
                dwmItem.Status = DwmCheckStatus.Pass;
                dwmItem.Detail = $"已定位当前会话的 dwm.exe（PID {dwmPid}，Session {chosen.SessionId}）。";
                foreach (var p in all)
                {
                    if (!ReferenceEquals(p, chosen)) p.Dispose();
                }
                chosen.Dispose();
            }
            else
            {
                dwmItem.Status = DwmCheckStatus.Fail;
                dwmItem.Detail = "未找到运行中的 dwm.exe 进程。";
            }
        }
        catch (Exception ex)
        {
            dwmItem.Status = DwmCheckStatus.Fail;
            dwmItem.Detail = "枚举 dwm.exe 失败：" + ex.Message;
        }
        Report(dwmItem);

        // Hook config can be checked locally right away.
        var hook = Find("hookcfg");
        EvaluateHookConfig(hook);
        Report(hook);

        var admin = Find("admin");
        var open = Find("open");
        var bas = Find("base");

        // Simulation hook for automated E2E negative-path testing (inert unless env explicitly set).
        var simulate = Environment.GetEnvironmentVariable("LG_DWM_CHECK_SIMULATE");
        if (string.Equals(simulate, "no-permission", StringComparison.OrdinalIgnoreCase))
        {
            admin.Status = DwmCheckStatus.Pass;
            admin.Detail = "已获得管理员令牌（模拟）。";
            Report(admin);

            open.Status = DwmCheckStatus.Running;
            Report(open);
            await Task.Delay(400, ct);
            open.Status = DwmCheckStatus.Fail;
            open.Detail = "打开 dwm.exe 被拒绝（Win32 错误 5：拒绝访问）。可能被 PPL 保护或第三方安全软件拦截，请关闭相关防护后重试。（测试模拟）";
            Report(open);

            bas.Status = DwmCheckStatus.Skipped;
            bas.Detail = "打开进程句柄失败，跳过基址比对。";
            Report(bas);
            return;
        }

        admin.Status = DwmCheckStatus.Running;
        admin.Detail = "正在准备管理员授权…";
        Report(admin);
        open.Status = DwmCheckStatus.Running;
        open.Detail = "等待管理员授权以检测进程访问权限（如弹出系统授权窗口请点击「是」）…";
        Report(open);

        if (missing.Count > 0 || dwmPid == 0 || scriptPath == null)
        {
            admin.Status = DwmCheckStatus.Skipped;
            admin.Detail = "前置检查未通过，跳过权限检测。";
            open.Status = DwmCheckStatus.Skipped;
            open.Detail = "前置检查未通过，跳过。";
            bas.Status = DwmCheckStatus.Skipped;
            bas.Detail = "前置检查未通过，跳过。";
            Report(admin);
            Report(open);
            Report(bas);
            return;
        }

        var targetDll = Path.Combine(dwmDir, "dwm_pass.dll");
        var outFile = Path.Combine(Path.GetTempPath(), "ClassIsland.LiquidGlass", "dwm-cap-" + Guid.NewGuid().ToString("N") + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
        try
        {
            if (File.Exists(outFile)) File.Delete(outFile);
        }
        catch { /* ignore */ }

        var psi = new ProcessStartInfo
        {
            FileName = GetPowerShellExe(),
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        var args = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\" -Target \"{targetDll}\" -OutFile \"{outFile}\" -NoSelfElevate";
        psi.Arguments = args;

        if (IsCurrentProcessElevated())
        {
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
        }
        else
        {
            psi.Verb = "runas";
        }

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc == null)
            {
                throw new InvalidOperationException("无法启动检测进程。");
            }

            if (!psi.UseShellExecute)
            {
                // 标准句柄重定向到管道，避免 PowerShell 及其子进程分配新控制台窗口；异步排空防缓冲死锁。
                _ = Task.Run(async () => { try { await proc.StandardOutput.ReadToEndAsync(); } catch { } });
                _ = Task.Run(async () => { try { await proc.StandardError.ReadToEndAsync(); } catch { } });
            }

            using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(); } catch { } });
            var exited = await Task.Run(() => proc.WaitForExit(120_000), CancellationToken.None);
            if (!exited)
            {
                try { proc.Kill(); } catch { }
                MarkAdminFail(admin, open, bas, "检测超时（120 秒内未完成）。");
                Report(admin); Report(open); Report(bas);
                return;
            }

            if (!File.Exists(outFile))
            {
                MarkAdminFail(admin, open, bas, "检测脚本未输出结果（可能被安全软件拦截），退出码 " + SafeExitCode(proc) + "。");
                Report(admin); Report(open); Report(bas);
                return;
            }

            string json;
            using (var sr = new StreamReader(outFile, Encoding.UTF8, true))
            {
                json = await sr.ReadToEndAsync();
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var elevated = GetBool(root, "elevated");
            if (!elevated)
            {
                var msg = GetStr(root, "errorMessage");
                MarkAdminFail(admin, open, bas, string.IsNullOrEmpty(msg)
                    ? "未获得管理员权限。"
                    : "未获得管理员权限：" + msg);
                Report(admin); Report(open); Report(bas);
                return;
            }

            admin.Status = DwmCheckStatus.Pass;
            admin.Detail = "已获得管理员令牌，可发起提权操作。";
            Report(admin);

            var openOk = GetBool(root, "openProcessOk");
            var openErr = GetInt(root, "openProcessErr");
            var allocOk = GetBool(root, "allocOk");
            var allocErr = GetInt(root, "allocErr");
            var scriptPid = GetInt(root, "dwmPid");
            var scriptSession = GetInt(root, "dwmSessionId");
            if (scriptPid > 0)
            {
                dwmItem.Detail = $"dwm.exe PID {scriptPid}（Session {scriptSession}），目标进程确认在线。";
                Report(dwmItem);
            }

            if (openOk && allocOk)
            {
                open.Status = DwmCheckStatus.Pass;
                open.Detail = "OpenProcess（线程创建/读写内存/查询）与 VirtualAllocEx/VirtualFreeEx 验证全部通过。";
            }
            else
            {
                open.Status = DwmCheckStatus.Fail;
                open.Detail = BuildOpenFailureDetail(openOk, openErr, allocErr, GetStr(root, "errorMessage"));
            }
            Report(open);

            var kMatch = GetBool(root, "kernel32Match");
            var lBase = GetStr(root, "localKernel32");
            var rBase = GetStr(root, "remoteKernel32");
            if (!openOk)
            {
                bas.Status = DwmCheckStatus.Skipped;
                bas.Detail = "进程句柄打开失败，跳过基址比对。";
            }
            else if (kMatch)
            {
                bas.Status = DwmCheckStatus.Pass;
                bas.Detail = $"本机与 dwm.exe 中 kernel32.dll 基址一致（{rBase}），LoadLibrary 注入方式兼容。";
            }
            else
            {
                bas.Status = DwmCheckStatus.Fail;
                bas.Detail = $"基址不一致（本机 {lBase}，目标 {rBase}，枚举模块数={GetInt(root, "moduleCount")}）。无法直接远程加载载荷。";
            }
            Report(bas);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            MarkAdminFail(admin, open, bas, "已取消系统管理员授权（UAC）。需要管理员权限才能完成注入支持检测，可点击「重新检测」再次授权。");
            Report(admin); Report(open); Report(bas);
        }
        catch (OperationCanceledException)
        {
            MarkAdminFail(admin, open, bas, "检测已取消。");
            Report(admin); Report(open); Report(bas);
        }
        catch (Exception ex)
        {
            MarkAdminFail(admin, open, bas, "检测过程出错：" + ex.GetType().Name + " " + ex.Message);
            Report(admin); Report(open); Report(bas);
        }
        finally
        {
            proc?.Dispose();
            try { if (File.Exists(outFile)) File.Delete(outFile); } catch { }
        }
    }

    private static void EvaluateHookConfig(DwmCheckItem hook)
    {
        var path = GetHookConfigPath();
        try
        {
            if (!File.Exists(path))
            {
                hook.Status = DwmCheckStatus.Warn;
                hook.Detail = $"未找到 {path}。缺少该配置时载荷注入后不会挂钩合成器；启用前需用 tools/dwm-spike/resolve-symbols.ps1 生成匹配本机系统的符号配置。";
                return;
            }

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buf = new byte[Math.Min(1024, (int)Math.Max(0, fs.Length))];
            var read = fs.Read(buf, 0, buf.Length);
            var text = Encoding.UTF8.GetString(buf, 0, read);
            var hasHook = text.Contains("PostRender") || text.Contains("PreRender");
            var m = Regex.Match(text, @"=0x([0-9A-Fa-f]+)");
            if (hasHook && m.Success && Convert.ToUInt64(m.Groups[1].Value, 16) != 0)
            {
                hook.Status = DwmCheckStatus.Pass;
                hook.Detail = "已找到挂钩配置文件（包含 PreRender/PostRender 非零 RVA），载荷可据此定位合成入口。";
            }
            else
            {
                hook.Status = DwmCheckStatus.Warn;
                hook.Detail = "配置文件存在但内容缺少有效的 PreRender/PostRender RVA，需要重新解析符号生成。";
            }
        }
        catch (Exception ex)
        {
            hook.Status = DwmCheckStatus.Warn;
            hook.Detail = "读取挂钩配置失败：" + ex.Message;
        }
    }

    private static string? ResolveCheckScriptPath(string dwmDir)
    {
        var primary = Path.Combine(dwmDir, "check-inject.ps1");
        if (File.Exists(primary)) return primary;
        var asmDir = Path.GetDirectoryName(typeof(DwmInjectionChecker).Assembly.Location);
        if (!string.IsNullOrEmpty(asmDir))
        {
            var fallback = Path.Combine(asmDir, "check-inject.ps1");
            if (File.Exists(fallback)) return fallback;
        }
        return null;
    }

    private static string GetPowerShellExe()
    {
        var sys = Environment.SystemDirectory;
        var p = Path.Combine(sys, "WindowsPowerShell", "v1.0", "powershell.exe");
        return File.Exists(p) ? p : "powershell.exe";
    }

    private static void MarkAdminFail(DwmCheckItem admin, DwmCheckItem open, DwmCheckItem bas, string detail)
    {
        admin.Status = DwmCheckStatus.Fail;
        admin.Detail = detail;
        open.Status = DwmCheckStatus.Skipped;
        open.Detail = "未获得管理员权限，无法检测打开 dwm.exe 权限。";
        bas.Status = DwmCheckStatus.Skipped;
        bas.Detail = "未获得管理员权限，跳过基址比对。";
    }

    private static string BuildOpenFailureDetail(bool openOk, int openErr, int allocErr, string scriptMsg)
    {
        if (!openOk)
        {
            string reason = openErr switch
            {
                5 => "拒绝访问（错误 5）。dwm.exe 可能受 PPL 保护或被安全软件拦截。",
                87 => "参数错误（错误 87）。目标会话句柄无效。",
                0 => "",
                _ => $"Win32 错误 {openErr}。"
            };
            return string.IsNullOrEmpty(reason)
                ? "无法以注入所需权限打开 dwm.exe。" + (string.IsNullOrEmpty(scriptMsg) ? "" : $"（{scriptMsg}）")
                : "无法以注入所需权限打开 dwm.exe：" + reason;
        }

        return $"进程句柄可打开，但无法在 dwm.exe 中分配内存（VirtualAllocEx Win32 错误 {allocErr}）。{scriptMsg}";
    }

    private static int SafeExitCode(Process p)
    {
        try { return p.ExitCode; } catch { return -1; }
    }

    private static bool GetBool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static int GetInt(JsonElement e, string name)
    {
        if (e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i))
        {
            return i;
        }
        return 0;
    }

    private static string GetStr(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    [SupportedOSPlatform("windows")]
    private static int SafeSessionId(this Process p)
    {
        try { return p.SessionId; } catch { return -1; }
    }
}
