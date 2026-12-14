using System;
using System.Runtime.InteropServices;
using ClassIsland.LiquidGlass.Models;
using ClassIsland.LiquidGlass.Rendering;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>
/// 把玻璃的几何与材质写入一块具名共享内存，供 dwm 载荷在合成器内部绘制。
/// 载荷侧结构在 <c>tools/dwm-spike/dwm_pass.cpp</c> 的 <c>GlassParamsBlock</c>，
/// 两边字段顺序、类型与打包必须逐字节一致，改动时须同步。
/// </summary>
internal sealed class DwmParamsWriter : IDisposable
{
    private const string MappingName = @"Local\ClassIsland.LiquidGlass.DwmParams";
    private const string MappingNameGlobal = @"Global\ClassIsland.LiquidGlass.DwmParams";
    private const string MappingNameReader = @"Local\ClassIsland.LiquidGlass.DwmReader";
    private const int BandCapacity = 8;
    private const int OccluderCapacity = 16;

    private const int GwHwndPrev = 3;
    private const uint GwOwner = 4;

    private IntPtr _mapping;
    private IntPtr _view;
    private bool _logged;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BandParam
    {
        public int X, Y, W, H;
        public float Radius;
        public float Opacity;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct ParamsBlock
    {
        public uint Version;
        public uint Active;
        public uint BandCount;
        public int ScreenX, ScreenY;
        public uint ScreenW, ScreenH;
        public float RefractionHeight, RefractionAmount, BlurRadius;
        public float Saturation, Brightness, Contrast;
        public float SurfaceOpacity, HighlightOpacity, InnerShadowOpacity;
        public float StrokeWidth, StrokeBlur, ShadowRadius;
        public uint Chromatic, DepthEffect, HighlightStyle;
        public uint OccluderCount;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = BandCapacity)]
        public BandParam[] Bands;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = OccluderCapacity * 4)]
        public int[] Occluders;
    }

    /// <summary>建立共享内存；载荷未运行时也照常写入，等它接上即可读到最新一帧。</summary>
    public bool Start()
    {
        if (_view != IntPtr.Zero)
        {
            return true;
        }

        try
        {
            var size = (uint)Marshal.SizeOf<ParamsBlock>();
            // 载荷在 dwm.exe 内，未必与宿主处在同一会话命名空间；先建全局对象，
            // 权限不够（普通用户没有 SeCreateGlobalPrivilege）时退回本会话对象。
            _mapping = CreateFileMappingW(IntPtr.Zero, IntPtr.Zero, PageReadwrite, 0, size, MappingNameGlobal);
            if (_mapping == IntPtr.Zero)
            {
                Diagnostics.Log("[DWM] 全局参数块创建失败 err=" + Marshal.GetLastWin32Error() + "，退回会话内");
                _mapping = CreateFileMappingW(IntPtr.Zero, IntPtr.Zero, PageReadwrite, 0, size, MappingName);
            }
            if (_mapping == IntPtr.Zero)
            {
                Diagnostics.Log("[DWM] 参数块创建失败 err=" + Marshal.GetLastWin32Error());
                return false;
            }

            _view = MapViewOfFile(_mapping, FileMapWrite | FileMapRead, 0, 0, size);
            if (_view == IntPtr.Zero)
            {
                Diagnostics.Log("[DWM] 参数块映射失败 err=" + Marshal.GetLastWin32Error());
                return false;
            }

            uint sessionId = 0;
            ProcessIdToSessionId((uint)Environment.ProcessId, out sessionId);
            Diagnostics.Log("[DWM] 参数块已建立，等待合成器载荷读取；结构 " + size + " 字节，宿主会话 " + sessionId);
            return true;
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[DWM] 参数块初始化失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 写入一帧参数。<paramref name="rects"/> 为窗口内 DIP 坐标，
    /// <paramref name="origin"/> 为窗口左上角的屏幕物理像素坐标，<paramref name="scale"/> 为缩放。
    /// </summary>
    public void Update(GlassRect[] rects, int originX, int originY, double scale, GlassSettings settings,
        Func<IntPtr>? glassHwnd)
    {
        if (_view == IntPtr.Zero || rects.Length == 0)
        {
            return;
        }

        var style = settings;
        var block = new ParamsBlock
        {
            Version = 2,
            Active = 1,
            ScreenX = 0,
            ScreenY = 0,
            ScreenW = 0,
            ScreenH = 0,
            RefractionHeight = (float)Math.Max(1, style.ActiveRefractionHeight),
            RefractionAmount = (float)style.ActiveRefractionAmount,
            BlurRadius = (float)style.ActiveBlurRadius,
            Saturation = (float)style.ActiveSaturation,
            Brightness = 0,
            Contrast = 1,
            SurfaceOpacity = (float)style.ActiveSurfaceOpacity,
            HighlightOpacity = (float)style.ActiveHighlightOpacity,
            InnerShadowOpacity = (float)style.ActiveInnerShadowOpacity,
            StrokeWidth = (float)Math.Max(1.0, Math.Ceiling(0.5 * scale) * 2.0),
            StrokeBlur = (float)(0.25 * scale),
            ShadowRadius = (float)style.ActiveShadowRadius,
            Chromatic = (uint)(style.ActiveChromaticAberration ? 1 : 0),
            DepthEffect = (uint)(style.ActiveDepthEffect ? 1 : 0),
            HighlightStyle = style.ActiveHighlightStyle switch
            {
                "ambient" => 1u,
                "plain" => 2u,
                _ => 0u
            },
            Bands = new BandParam[BandCapacity],
            Occluders = new int[OccluderCapacity * 4]
        };

        // 屏幕尺寸取虚拟桌面整幅，作为合成帧坐标系；多显示器时以主屏为准。
        block.ScreenW = (uint)GetSystemMetricsSmCxScreen;
        block.ScreenH = (uint)GetSystemMetricsSmCyScreen;

        var count = 0u;
        foreach (var r in rects)
        {
            if (count >= BandCapacity)
            {
                break;
            }

            var x = originX + (int)Math.Round((r.X) * scale);
            var y = originY + (int)Math.Round((r.Y) * scale);
            var w = (int)Math.Round(r.Width * scale);
            var h = (int)Math.Round(r.Height * scale);
            if (w <= 0 || h <= 0)
            {
                continue;
            }

            block.Bands[count] = new BandParam
            {
                X = x,
                Y = y,
                W = w,
                H = h,
                Radius = (float)Math.Round(r.Radius * scale),
                Opacity = (float)Math.Min(1.0, Math.Max(0.0, r.Opacity))
            };
            count++;
        }

        block.BandCount = count;

        // 遮挡：从玻璃窗口沿 Z 序向上走，凡可见窗口的屏幕矩形都要在原样保留。
        var hwnd = glassHwnd?.Invoke() ?? IntPtr.Zero;
        var occ = 0u;
        if (hwnd != IntPtr.Zero)
        {
            var walk = GetWindow(hwnd, GwHwndPrev);
            while (walk != IntPtr.Zero && occ < OccluderCapacity)
            {
                if (IsWindowVisible(walk) && GetWindowRect(walk, out var rc) && rc.Right > rc.Left &&
                    rc.Bottom > rc.Top)
                {
                    block.Occluders[occ * 4] = rc.Left;
                    block.Occluders[occ * 4 + 1] = rc.Top;
                    block.Occluders[occ * 4 + 2] = rc.Right;
                    block.Occluders[occ * 4 + 3] = rc.Bottom;
                    occ++;
                }

                walk = GetWindow(walk, GwHwndPrev);
            }
        }

        block.OccluderCount = occ;

        Marshal.StructureToPtr(block, _view, false);

        if (!_logged)
        {
            _logged = true;
            Diagnostics.Log($"[DWM] 首帧参数：条带={count} 屏幕={block.ScreenW}×{block.ScreenH} " +
                            $"原点=({originX},{originY}) 缩放={scale:F2} 遮挡={occ}");
        }
    }

    /// <summary>
    /// 读取载荷的心跳帧计数；返回 0 表示载荷尚未连过（共享内存不存在或还没写）。
    /// 每帧都会增长，所以「连续两次取到不同的非零值」才是真的在线。
    /// </summary>
    public static uint ReadReaderTick()
    {
        var map = OpenFileMappingW(FileMapRead, false, MappingNameReader);
        if (map == IntPtr.Zero)
        {
            return 0;
        }

        try
        {
            var view = MapViewOfFile(map, FileMapRead, 0, 0, 4);
            if (view == IntPtr.Zero)
            {
                return 0;
            }

            try
            {
                return (uint)Marshal.ReadInt32(view);
            }
            finally
            {
                UnmapViewOfFile(view);
            }
        }
        finally
        {
            CloseHandle(map);
        }
    }

    public void Dispose()
    {
        if (_view != IntPtr.Zero)
        {
            UnmapViewOfFile(_view);
            _view = IntPtr.Zero;
        }

        if (_mapping != IntPtr.Zero)
        {
            CloseHandle(_mapping);
            _mapping = IntPtr.Zero;
        }
    }

    private const uint PageReadwrite = 0x04;
    private const uint FileMapWrite = 0x0002;
    private const uint FileMapRead = 0x0004;
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;

    private static int GetSystemMetricsSmCxScreen => GetSystemMetrics(SmCxScreen);
    private static int GetSystemMetricsSmCyScreen => GetSystemMetrics(SmCyScreen);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileMappingW(IntPtr hFile, IntPtr attributes, uint protect,
        uint maxHigh, uint maxLow, string name);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenFileMappingW(uint access, bool inherit, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint offsetHigh, uint offsetLow,
        UIntPtr bytes);

    [DllImport("kernel32.dll")]
    private static extern bool UnmapViewOfFile(IntPtr address);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
