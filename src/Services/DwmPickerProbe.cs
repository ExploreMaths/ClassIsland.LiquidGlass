using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.LiquidGlass.Views;
using ClassIsland.Shared;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>
/// CI E2E 探针（仅当环境变量 <c>LG_DWM_PICKER_PROBE</c> 指向输出目录时启用）：
/// 验证设置页「渲染路径」选择 DWM 时的弹窗检测流程：
/// 1) 模拟权限不足时：弹窗检测不通过、不能点启用、DwmComposite 保持 false、下拉框退回 DComp；
/// 2) 真实检测（runner 管理员环境）通过时：确认前不启用，点击启用后 DwmComposite=true 并自动注入，
///    随后切回 DComp 能安全还原且玻璃表面仍然存活。
/// 输出各阶段结果 JSON 与弹窗真实渲染截图。
/// </summary>
public static class DwmPickerProbe
{
    private static string? _outDir;
    private static bool _started;

    private sealed class Result
    {
        public bool passed { get; set; }
        public bool phase1WindowOpened { get; set; }
        public bool phase1UnsupportedRejected { get; set; }
        public bool phase1StayedOff { get; set; }
        public bool phase1ComboReverted { get; set; }
        public bool phase1EnableDisabled { get; set; }
        public bool phase1EnableButtonVisible { get; set; }
        public bool phase2WindowOpened { get; set; }
        public bool phase2CoreSupported { get; set; }
        public bool phase2HookConfigReady { get; set; }
        public bool phase2EnableEnabled { get; set; }
        public bool phase2StayedOffBeforeConfirm { get; set; }
        public bool phase2EnabledAfterConfirm { get; set; }
        public bool phase2ComboUpdatedAfterConfirm { get; set; }
        public bool phase2DwmPidUnchanged { get; set; }
        public bool phase2NoVehException { get; set; }
        public bool phase2DuplicateScriptSkipped { get; set; }
        public bool phase2DwmPidUnchangedAfterDuplicate { get; set; }
        public bool phase2NoVehAfterDuplicate { get; set; }
        public uint phase2ReaderTickA { get; set; }
        public uint phase2ReaderTickB { get; set; }
        public bool phase2SwitchedBackOff { get; set; }
        public bool surfaceAliveAfterSwitchBack { get; set; }
        public string details { get; set; } = "";
        public string? error { get; set; }
    }

    public static void StartIfRequested()
    {
        var dir = Environment.GetEnvironmentVariable("LG_DWM_PICKER_PROBE");
        if (string.IsNullOrWhiteSpace(dir) || _started)
        {
            return;
        }
        _started = true;
        _outDir = dir;
        Diagnostics.Log($"[DwmPickerProbe] 已就绪，输出目录 {dir}");
        DispatcherTimer.RunOnce(() => { _ = RunAsync(); }, TimeSpan.FromSeconds(5));
    }

    private static async Task RunAsync()
    {
        var res = new Result();
        try
        {
            Directory.CreateDirectory(_outDir!);
            IAppHost.GetService<IUriNavigationService>()
                .Navigate(new Uri("classisland://app/settings/classisland.liquidglass.settings"));

            LiquidGlassSettingsPage? page = null;
            ComboBox? combo = null;
            for (var i = 0; i < 60 && page == null; i++)
            {
                await Task.Delay(500);
                page = FindPage();
            }
            if (page == null)
            {
                throw new InvalidOperationException("未找到设置页实例");
            }

            for (var i = 0; i < 40 && combo == null; i++)
            {
                combo = page.GetVisualDescendants().OfType<ComboBox>().FirstOrDefault(c => c.Name == "DwmRenderPathBox");
                if (combo == null) await Task.Delay(500);
            }
            if (combo == null)
            {
                throw new InvalidOperationException("未找到 DwmRenderPathBox 下拉框");
            }

            // ---- Phase 1: simulated insufficient permission ----
            Environment.SetEnvironmentVariable("LG_DWM_CHECK_SIMULATE", "no-permission");
            combo.SelectedIndex = 1;

            var win1 = await WaitForNewCheckWindowAsync(null, 40_000);
            res.phase1WindowOpened = win1 != null;
            if (win1 == null) throw new InvalidOperationException("Phase 1 检测弹窗未打开");
            await WaitForCompletionAsync(win1, 40_000);
            await Task.Delay(600);

            res.phase1UnsupportedRejected = win1.LastReport != null && !win1.LastReport.CoreSupported;
            res.phase1StayedOff = win1.ProbeSettings.DwmComposite == false;
            res.phase1ComboReverted = combo.SelectedIndex == 0;
            res.phase1EnableDisabled = !win1.EnableButtonEnabled;
            res.phase1EnableButtonVisible = win1.EnableButtonVisible;
            CaptureWindowContent(win1, Path.Combine(_outDir!, "dwm-check-unsupported.png"));
            win1.CloseForProbe();
            await Task.Delay(500);
            Environment.SetEnvironmentVariable("LG_DWM_CHECK_SIMULATE", null);

            // ---- Phase 2: real check on elevated runner ----
            combo.SelectedIndex = 1;
            var win2 = await WaitForNewCheckWindowAsync(win1, 40_000);
            res.phase2WindowOpened = win2 != null;
            if (win2 == null) throw new InvalidOperationException("Phase 2 检测弹窗未打开");
            await WaitForCompletionAsync(win2, 90_000);
            await Task.Delay(800);

            res.phase2CoreSupported = win2.LastReport != null && win2.LastReport.CoreSupported;
            res.phase2HookConfigReady = win2.LastReport != null && win2.LastReport.HookConfigReady;
            res.phase2EnableEnabled = win2.EnableButtonEnabled;
            res.phase2StayedOffBeforeConfirm = win2.ProbeSettings.DwmComposite == false;
            CaptureWindowContent(win2, Path.Combine(_outDir!, "dwm-check-supported.png"));

            var dwmProcsBefore = System.Diagnostics.Process.GetProcessesByName("dwm");
            var dwmPidBefore = dwmProcsBefore.Length > 0 ? dwmProcsBefore[0].Id : -1;
            foreach (var pr in dwmProcsBefore) pr.Dispose();

            win2.ConfirmForProbe();
            for (var i = 0; i < 30; i++)
            {
                await Task.Delay(300);
                if (win2.ProbeSettings.DwmComposite == true) break;
            }
            // 载荷远程注入需 ~1-2 秒，且 DWM 在桌面静止时可能不触发 PostRender；
            // 持续轻移检测窗口 6 秒迫使 DWM 合成出帧，验证载荷画帧且 dwm.exe 全程不崩溃重启。
            var basePos = win2.Position;
            for (var i = 0; i < 30; i++)
            {
                win2.Position = new PixelPoint(basePos.X + (i % 2 == 0 ? 8 : 0), basePos.Y + (i % 4 == 0 ? 4 : 0));
                await Task.Delay(200);
            }
            res.phase2ReaderTickA = DwmParamsWriter.ReadReaderTick();
            await Task.Delay(800);
            res.phase2ReaderTickB = DwmParamsWriter.ReadReaderTick();
            win2.Position = basePos;

            var dwmProcsAfter = System.Diagnostics.Process.GetProcessesByName("dwm");
            var dwmPidAfter = dwmProcsAfter.Length > 0 ? dwmProcsAfter[0].Id : -1;
            foreach (var pr in dwmProcsAfter) pr.Dispose();
            res.phase2DwmPidUnchanged = dwmPidBefore > 0 && dwmPidAfter == dwmPidBefore;
            res.details += $"DWM PID: {dwmPidBefore} -> {dwmPidAfter}; readerTick: {res.phase2ReaderTickA} -> {res.phase2ReaderTickB}" + Environment.NewLine;

            var passLogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp", "dwm-pass.log");
            res.phase2NoVehException = !File.Exists(passLogPath) ||
                !ReadSharedText(passLogPath).Contains("VEH 异常");

            // 重复注入安全测试：对已注入的 dwm.exe 再跑一次 dwm-spike.ps1，必须走跳过分支且不引发崩溃或 VEH 异常。
            try
            {
                var asmDir = Path.GetDirectoryName(typeof(DwmPickerProbe).Assembly.Location)!;
                var spScript = Path.Combine(asmDir, "dwm", "dwm-spike.ps1");
                var spDll = Path.Combine(asmDir, "dwm", "dwm_pass.dll");
                if (File.Exists(spScript) && File.Exists(spDll))
                {
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{spScript}\" -Target \"{spDll}\" -Keep -NoSelfElevate",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    using var dupProc = System.Diagnostics.Process.Start(psi)!;
                    var outTask = dupProc.StandardOutput.ReadToEndAsync();
                    var errTask = dupProc.StandardError.ReadToEndAsync();
                    var exited = await Task.Run(() => dupProc.WaitForExit(45000));
                    if (exited)
                    {
                        Task.WaitAll(new Task[] { outTask, errTask }, 5000);
                        var combined = (outTask.IsCompleted ? outTask.Result : "") + "\n" + (errTask.IsCompleted ? errTask.Result : "");
                        res.phase2DuplicateScriptSkipped = dupProc.ExitCode == 0 && combined.Contains("SKIP_ALREADY_LOADED");
                        res.details += $"Duplicate script exit={dupProc.ExitCode} skipped={res.phase2DuplicateScriptSkipped}" + Environment.NewLine;
                    }
                    else
                    {
                        try { dupProc.Kill(true); } catch { }
                        res.details += "Duplicate script timed out" + Environment.NewLine;
                    }
                    await Task.Delay(3000);
                    var dwmAfterDup = System.Diagnostics.Process.GetProcessesByName("dwm");
                    var dupPid = dwmAfterDup.Length > 0 ? dwmAfterDup[0].Id : -1;
                    foreach (var pr in dwmAfterDup) pr.Dispose();
                    res.phase2DwmPidUnchangedAfterDuplicate = dwmPidBefore > 0 && dupPid == dwmPidBefore;
                    var passLogDup = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp", "dwm-pass.log");
                    res.phase2NoVehAfterDuplicate = !File.Exists(passLogDup) || !ReadSharedText(passLogDup).Contains("VEH 异常");
                }
            }
            catch (Exception dupEx)
            {
                res.details += "Duplicate check error: " + dupEx.Message + Environment.NewLine;
            }

            res.phase2EnabledAfterConfirm = win2.ProbeSettings.DwmComposite == true;
            res.phase2ComboUpdatedAfterConfirm = combo.SelectedIndex == 1;

            // Switch back to DComp: surface must be cleanly rebuilt and alive.
            combo.SelectedIndex = 0;
            await Task.Delay(2500);
            res.phase2SwitchedBackOff = win2.ProbeSettings.DwmComposite == false;
            var current = Controls.LiquidGlassSurface.Current;
            res.surfaceAliveAfterSwitchBack = current != null && current.GetVisualParent() != null;

            if (win1.LastReport != null)
            {
                res.details += "P1: " + string.Join("; ", win1.LastReport.Items.Select(i => i.Title + "=" + i.Status + "(" + i.Detail + ")")) + "\n";
            }
            if (win2.LastReport != null)
            {
                res.details += "P2: " + string.Join("; ", win2.LastReport.Items.Select(i => i.Title + "=" + i.Status + "(" + i.Detail + ")"));
            }

            res.passed = res.phase1WindowOpened && res.phase1UnsupportedRejected && res.phase1StayedOff &&
                         res.phase1ComboReverted && res.phase1EnableDisabled && res.phase1EnableButtonVisible &&
                         res.phase2WindowOpened && res.phase2CoreSupported && res.phase2EnableEnabled &&
                         res.phase2StayedOffBeforeConfirm && res.phase2EnabledAfterConfirm &&
                         res.phase2ComboUpdatedAfterConfirm && res.phase2SwitchedBackOff &&
                         res.phase2DwmPidUnchanged && res.phase2NoVehException &&
                         res.phase2DuplicateScriptSkipped && res.phase2DwmPidUnchangedAfterDuplicate &&
                         res.phase2NoVehAfterDuplicate &&
                         res.surfaceAliveAfterSwitchBack;
        }
        catch (Exception ex)
        {
            res.error = ex.GetType().Name + ": " + ex.Message;
            Diagnostics.Log("[DwmPickerProbe] 异常：" + res.error);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LG_DWM_CHECK_SIMULATE", null);
            try
            {
                File.WriteAllText(Path.Combine(_outDir!, "dwm-picker-result.json"),
                    JsonSerializer.Serialize(res, new JsonSerializerOptions { WriteIndented = true }));
                Diagnostics.Log($"[DwmPickerProbe] 完成 passed={res.passed}");
            }
            catch (Exception ex)
            {
                Diagnostics.Log("[DwmPickerProbe] 写结果失败：" + ex.Message);
            }
        }
    }

    private static string ReadSharedText(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, System.Text.Encoding.UTF8);
            return sr.ReadToEnd();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static async Task<DwmInjectionCheckWindow?> WaitForNewCheckWindowAsync(DwmInjectionCheckWindow? previous, int timeoutMs)
    {
        var start = Environment.TickCount;
        while (Environment.TickCount - start < timeoutMs)
        {
            var found = FindWindows<DwmInjectionCheckWindow>().FirstOrDefault(w => !ReferenceEquals(w, previous));
            if (found != null) return found;
            await Task.Delay(250);
        }
        return null;
    }

    private static async Task WaitForCompletionAsync(DwmInjectionCheckWindow win, int timeoutMs)
    {
        var start = Environment.TickCount;
        while (Environment.TickCount - start < timeoutMs)
        {
            if (win.IsCheckComplete) return;
            await Task.Delay(250);
        }
        throw new TimeoutException("弹窗检测超时未完成");
    }

    private static System.Collections.Generic.List<T> FindWindows<T>() where T : Window
    {
        var list = new System.Collections.Generic.List<T>();
        if (Application.Current?.ApplicationLifetime is
            Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime lifetime)
        {
            foreach (var w in lifetime.Windows)
            {
                if (w is T typed) list.Add(typed);
            }
        }
        return list;
    }

    private static void CaptureWindowContent(Window win, string path)
    {
        var body = (Control)win.Content!;
        var size = body.Bounds.Size;
        if (size.Width < 50 || size.Height < 50)
        {
            size = new Size(win.ClientSize.Width > 50 ? win.ClientSize.Width : 640,
                win.ClientSize.Height > 50 ? win.ClientSize.Height : 560);
        }

        const double scale = 2.0;
        var bmp = new RenderTargetBitmap(
            new PixelSize((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale)),
            new Vector(96 * scale, 96 * scale));
        using (bmp)
        {
            bmp.Render(body);
            bmp.Save(path);
        }
        Diagnostics.Log($"[DwmPickerProbe] 弹窗截图已保存 {path} ({size.Width:F0}x{size.Height:F0})");
    }

    private static LiquidGlassSettingsPage? FindPage()
    {
        if (Application.Current?.ApplicationLifetime is
            Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime lifetime)
        {
            foreach (var window in lifetime.Windows)
            {
                var hit = window.GetVisualDescendants().OfType<LiquidGlassSettingsPage>().FirstOrDefault();
                if (hit != null) return hit;
            }
        }
        return null;
    }
}
