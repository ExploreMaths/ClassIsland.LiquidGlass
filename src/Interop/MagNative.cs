using System;
using System.Runtime.InteropServices;

namespace ClassIsland.LiquidGlass.Interop;

/// <summary>
/// Windows Magnification API 互操作。
/// 选它的原因：MagSetWindowFilterList 可以把指定窗口从桌面捕获里过滤掉——
/// 内部抓屏不可见岛自己，但系统截图/截图工具走的是另一条路径、完全不受影响。
/// （用户侧「截屏时排除本窗口」仍用 SetWindowDisplayAffinity，由背景源按设置另行管理。）
/// </summary>
internal static class MagNative
{
    // 注意：SDK 里 EXCLUDE=0、INCLUDE=1。曾经写成 1（=INCLUDE，Win7+ 已不支持），
    // 调用返回 TRUE 但实际不过滤，玻璃照样抓到自己（1.3.25 独立复现实锤）。
    public const int MwFiltermodeExclude = 0;
    public const int MsShowmagnifiedcursor = 0x0001;

    /// <summary>GUID_WICPixelFormat32bppBGRA</summary>
    public static readonly Guid PixelFormat32BppBgra = new(0x6fddc324, 0x4e03, 0x4bfe, 0xb1, 0x85, 0x3d, 0x77, 0x76, 0x8d, 0xc9, 0x10);

    /// <summary>GUID_WICPixelFormat32bppPBGRA（Magnification 回调实际下发的格式）</summary>
    public static readonly Guid PixelFormat32BppPbgra = new(0xf5c7ad2d, 0x6a8d, 0x43dd, 0xa7, 0xa8, 0xa2, 0x99, 0x35, 0x26, 0x1a, 0xe9);

    [DllImport("user32.dll")]
    public static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [StructLayout(LayoutKind.Sequential)]
    public struct MagImageHeader
    {
        public int Width;
        public int Height;
        public Guid Format;
        public int Stride;
        public int Offset;
        public UIntPtr CbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MagTransform
    {
        public float M11, M12, M13;
        public float M21, M22, M23;
        public float M31, M32, M33;

        public static MagTransform Identity => new()
        {
            M11 = 1, M22 = 1, M33 = 1
        };
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void MagImageScalingCallback(
        IntPtr hwnd,
        IntPtr srcdata, MagImageHeader srcheader,
        IntPtr destdata, MagImageHeader destheader,
        Win32.RECT unclipped, Win32.RECT clipped, IntPtr dirty);

    [DllImport("Magnification.dll", SetLastError = true)]
    public static extern bool MagInitialize();

    [DllImport("Magnification.dll", SetLastError = true)]
    public static extern bool MagUninitialize();

    /// <summary>显示或隐藏放大内容里的系统光标。false = 抓帧不含鼠标。</summary>
    [DllImport("Magnification.dll", SetLastError = true)]
    public static extern bool MagShowSystemCursor(bool fShowCursor);

    [DllImport("Magnification.dll", SetLastError = true)]
    public static extern bool MagSetWindowSource(IntPtr hwnd, Win32.RECT rect);

    [DllImport("Magnification.dll", SetLastError = true)]
    public static extern bool MagSetWindowTransform(IntPtr hwnd, ref MagTransform transform);

    [DllImport("Magnification.dll", SetLastError = true)]
    public static extern bool MagSetWindowFilterList(IntPtr hwnd, int dwFilterMode, int count, IntPtr[] pHWND);

    // 返回值是「上一个回调」的原始函数指针。绝不能声明成委托类型：
    // CLR 会把返回值封送成委托，走 GetDelegateForFunctionPointerInternal 直接
    // 会触发 0x80131506 内部错误并终止进程（1.3.25 实测，已独立复现）。
    [DllImport("Magnification.dll", SetLastError = true)]
    public static extern IntPtr MagSetImageScalingCallback(IntPtr hwnd, MagImageScalingCallback? callback);

    // ---- 隐藏宿主窗口 ----

    public delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WndClass
    {
        public uint Style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern ushort RegisterClassW(ref WndClass lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName,
        uint dwStyle, int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    public static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, bool bErase);

    [DllImport("user32.dll")]
    public static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    public static extern IntPtr GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    public static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    public static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    public static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public Win32.POINT pt;
    }

    public const int WmDestroy = 0x0002;
    public const int WmQuit = 0x0012;
    public const uint WmAppCapture = 0x8000 + 0x42;
    public const uint PmRemove = 0x0001;
    public const uint WsPopup = 0x80000000;
    public const uint WsChild = 0x40000000;
    public const uint WsVisible = 0x10000000;
    public const uint WsExToolwindow = 0x00000080;
    public const uint WsExNoactivate = 0x08000000;
    public const uint WsExLayered = 0x00080000;
    public const uint WsExTransparent = 0x00000020;
    public const uint LwaAlpha = 0x00000002;
}
