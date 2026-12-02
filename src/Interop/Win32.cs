using System;
using System.Runtime.InteropServices;

namespace ClassIsland.LiquidGlass.Interop;

/// <summary>
/// 捕获窗口背后的桌面像素、以及把窗口从捕获结果中排除所需的 Win32 入口。
/// 与 AndroidLiquidGlass 中「把背景绘制到前景」的 LayerBackdrop 对应：
/// 前者记录 Compose 图层，这里记录窗口下方由 DWM 合成的桌面内容。
/// </summary>
internal static class Win32
{
    public const int SrcCopy = 0x00CC0020;
    public const int CaptureBlt = 0x40000000;
    public const uint WdaNone = 0x00000000;
    public const uint WdaExcludeFromCapture = 0x00000011;

    public const int SpiGetDesktopWallpaper = 0x0073;
    public const int SpiGetWorkArea = 0x0030;

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public int Colors;
    }

    [DllImport("user32.dll")]
    public static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint affinity);

    /// <summary>SM_REMOTESESSION：当前会话是否为远程桌面。</summary>
    public const int SmRemoteSession = 0x1000;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SystemParametersInfoW(uint action, uint param, IntPtr value, uint winIni);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SystemParametersInfoW(uint action, uint param, System.Text.StringBuilder value, uint winIni);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int index);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleDC(IntPtr hDc);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleBitmap(IntPtr hDc, int width, int height);

    [DllImport("gdi32.dll")]
    public static extern IntPtr SelectObject(IntPtr hDc, IntPtr obj);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteDC(IntPtr hDc);

    [DllImport("gdi32.dll")]
    public static extern bool BitBlt(IntPtr destDc, int x, int y, int width, int height,
        IntPtr srcDc, int srcX, int srcY, uint rop);

    [DllImport("gdi32.dll")]
    public static extern int GetDIBits(IntPtr hDc, IntPtr hBitmap, uint start, uint lines,
        IntPtr bits, ref BitmapInfo info, uint usage);
}
