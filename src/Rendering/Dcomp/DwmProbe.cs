using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ClassIsland.LiquidGlass.Rendering.Dcomp;

/// <summary>
/// DWM 侧信息的探测与采集。这里只做两件事：确认「注入 DWM」在本机是否可行，
/// 以及从 DWM 自己的统计里读出玻璃窗口是否有丢拍。两者都不修改 DWM 状态。
/// </summary>
internal static class DwmProbe
{
    /// <summary>PROCESS_QUERY_LIMITED_INFORMATION：查询受限信息，受保护进程通常也允许。</summary>
    private const uint ProcessQueryLimitedInformation = 0x1000;

    /// <summary>PROCESS_VM_READ：读进程内存，注入的前置条件。</summary>
    private const uint ProcessVmRead = 0x0010;

    /// <summary>PROCESS_VM_WRITE：写进程内存，注入的前置条件。</summary>
    private const uint ProcessVmWrite = 0x0020;

    /// <summary>PROCESS_CREATE_THREAD：在目标进程内起线程，注入的前置条件。</summary>
    private const uint ProcessCreateThread = 0x0002;

    /// <summary>
    /// 探测能否对 dwm.exe 建立可用于注入的句柄。dwm.exe 自 Windows 8.1 起是受保护进程（PPL），
    /// 用户态进程拿不到 VM_WRITE / CREATE_THREAD，因此这里预期失败，并把具体错误码记下来作为证据。
    /// </summary>
    public static void LogInjectionFeasibility()
    {
        try
        {
            Process? dwm = null;
            foreach (var proc in Process.GetProcessesByName("dwm"))
            {
                dwm = proc;
                break;
            }

            if (dwm == null)
            {
                Diagnostics.Log("[DWM] 未找到 dwm.exe 进程");
                return;
            }

            var pid = dwm.Id;
            dwm.Dispose();

            var query = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            var queryErr = query == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
            if (query != IntPtr.Zero)
            {
                CloseHandle(query);
            }

            // 逐个尝试注入所需的权限，哪一个被拒都记录下来。
            var vmRead = TryOpen(pid, ProcessVmRead, out var readErr);
            var vmWrite = TryOpen(pid, ProcessVmWrite, out var writeErr);
            var createThread = TryOpen(pid, ProcessCreateThread, out var threadErr);

            Diagnostics.Log($"[DWM] dwm.exe pid={pid} 受限查询={(query != IntPtr.Zero ? "允许" : "拒绝 err=" + queryErr)} " +
                            $"VM_READ={(vmRead ? "允许" : "拒绝 err=" + readErr)} " +
                            $"VM_WRITE={(vmWrite ? "允许" : "拒绝 err=" + writeErr)} " +
                            $"CREATE_THREAD={(createThread ? "允许" : "拒绝 err=" + threadErr)}");
            if (!vmWrite || !createThread)
            {
                Diagnostics.Log("[DWM] 注入不可行：dwm.exe 为受保护进程，用户态无法获得写入与建线程权限");
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[DWM] 注入可行性探测失败：" + ex.GetType().Name + " " + ex.Message);
        }
    }

    private static bool TryOpen(int pid, uint access, out int err)
    {
        err = 0;
        var h = OpenProcess(access, false, pid);
        if (h == IntPtr.Zero)
        {
            err = Marshal.GetLastWin32Error();
            return false;
        }

        CloseHandle(h);
        return true;
    }

    /// <summary>
    /// 读取 DWM 对该窗口的合成统计。cFramesMissed / cFramesDropped 是 DWM 自己计数，
    /// 比自己用时间戳推断「有没有跨拍」更直接。
    /// </summary>
    public static bool TryReadStats(IntPtr hwnd, out DwmTimingInfo info, out string error)
    {
        info = default;
        error = string.Empty;
        info.cbSize = (uint)Marshal.SizeOf<DwmTimingInfo>();
        try
        {
            var hr = DwmGetCompositionTimingInfo(hwnd, ref info);
            if (hr != 0)
            {
                error = "HRESULT 0x" + hr.ToString("X8");
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + " " + ex.Message;
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DwmTimingInfo
    {
        public uint cbSize;
        public ulong rateRefresh;
        public ulong qpcRefreshPeriod;
        public ulong rateCompose;
        public ulong qpcVBlank;
        public ulong cRefresh;
        public uint cDXRefresh;
        public ulong qpcCompose;
        public ulong cFrame;
        public uint cDXPresent;
        public ulong qpcFrame;
        public ulong cRefreshFrame;
        public ulong cFrameSubmitted;
        public uint cDXPresentSubmitted;
        public ulong cFrameConfirmed;
        public uint cDXPresentConfirmed;
        public ulong cRefreshConfirmed;
        public uint cDXRefreshConfirmed;
        public ulong cFramesLate;
        public uint cFramesOutstanding;
        public ulong cFrameDisplayed;
        public ulong qpcFrameDisplayed;
        public ulong cRefreshFrameDisplayed;
        public ulong cFrameComplete;
        public ulong qpcFrameComplete;
        public ulong cFramePending;
        public ulong qpcFramePending;
        public ulong cFramesDisplayed;
        public ulong cFramesComplete;
        public ulong cFramesPending;
        public ulong cFramesAvailable;
        public ulong cFramesDropped;
        public ulong cFramesMissed;
        public ulong cRefreshNextDisplayed;
        public ulong cRefreshNextPresented;
        public ulong cRefreshesDisplayed;
        public ulong cRefreshesPresented;
        public ulong cRefreshStarted;
        public ulong cPixelsReceived;
        public ulong cPixelsDrawn;
        public ulong cBuffersEmpty;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetCompositionTimingInfo(IntPtr hwnd, ref DwmTimingInfo info);
}
