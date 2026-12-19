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

    /// <summary>
    /// 参数的另一条通道：落盘文件。dwm 进程里读不到具名共享内存时（实测 err=2，
    /// 两端明明在同一会话），文件是最省事也最难被权限模型挡住的办法。
    /// 布局：0 魔数 4、4 版本 4、8 心跳 4、12 保留 4、16 起为 ParamsBlock。
    /// </summary>
    private const string ParamsFileName = "ClassIsland.LiquidGlass.dwmparams.bin";
    private const uint ParamsFileMagic = 0x3147504C;
    private const string ReaderFileName = "ClassIsland.LiquidGlass.dwmreader.bin";
    private const uint ReaderFileMagic = 0x31455244;
    private const int ParamsFileHeader = 16;
    private const string MappingNameReader = @"Local\ClassIsland.LiquidGlass.DwmReader";
    private const int BandCapacity = 8;
    private const int OccluderCapacity = 16;

    private const int GwHwndPrev = 3;
    private const uint GwOwner = 4;

    private IntPtr _mapping;
    private IntPtr _view;
    private bool _logged;
    private uint _diagOcc;
    private IntPtr _diagHwnd;
    private FileStream? _paramsFile;
    private byte[]? _paramsBytes;
    private GCHandle _paramsPin;
    private ParamsBlock? _lastBlock;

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

            var filePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "Temp", ParamsFileName);
            try
            {
                _paramsFile = new FileStream(filePath, FileMode.Create, FileAccess.ReadWrite,
                    FileShare.ReadWrite, 4096, FileOptions.None);
                _paramsBytes = new byte[Marshal.SizeOf<ParamsBlock>()];
                _paramsPin = GCHandle.Alloc(_paramsBytes, GCHandleType.Pinned);
                var header = new byte[ParamsFileHeader];
                BitConverter.GetBytes(ParamsFileMagic).CopyTo(header, 0);
                BitConverter.GetBytes(2u).CopyTo(header, 4);
                _paramsFile.Write(header, 0, header.Length);
                _paramsFile.Flush();
                Diagnostics.Log("[DWM] 参数文件已建立：" + filePath);
            }
            catch (Exception ex)
            {
                _paramsFile = null;
                Diagnostics.Log("[DWM] 参数文件建立失败：" + ex.Message);
            }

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
    public void Update(GlassRect[] rects, int originX, int originY, double scale, GlassStyle style,
        GlassSettings settings, Func<IntPtr>? glassHwnd)
    {
        if (_view == IntPtr.Zero && _paramsFile == null)
        {
            return;
        }

        // 无可见行时仍须落盘一帧 Active=0 的参数：载荷据此停止作画并把上一帧玻璃从合成帧里还原，
        // 否则玻璃会停在最后一帧不动，表现为长度与背景一起卡死。
        var block = new ParamsBlock
        {
            Version = 2,
            Active = rects.Length > 0 ? 1u : 0u,
            ScreenX = 0,
            ScreenY = 0,
            ScreenW = 0,
            ScreenH = 0,
            // 折射高度、折射量、模糊半径、阴影半径与描边一样都是逻辑像素，必须和条带几何使用同一个缩放系数，
            // 否则高 DPI 下玻璃的折射与模糊会比 DComp 路径弱一档（1.6 倍缩放时恰好差 60%）。
            RefractionHeight = (float)(Math.Max(1, style.RefractionHeight) * scale),
            RefractionAmount = (float)(style.RefractionAmount * scale),
            BlurRadius = (float)(style.BlurRadius * scale),
            Saturation = (float)style.Saturation,
            Brightness = (float)style.Brightness,
            Contrast = (float)style.Contrast,
            SurfaceOpacity = (float)style.SurfaceOpacity,
            HighlightOpacity = (float)style.HighlightOpacity,
            InnerShadowOpacity = (float)style.InnerShadowOpacity,
            StrokeWidth = (float)Math.Max(1.0, Math.Ceiling(0.5 * scale) * 2.0),
            StrokeBlur = (float)(0.25 * scale),
            ShadowRadius = (float)(style.ShadowRadius * scale),
            Chromatic = (uint)(style.ChromaticAberration ? 1 : 0),
            DepthEffect = (uint)(style.DepthEffect ? 1 : 0),
            HighlightStyle = style.HighlightStyle switch
            {
                Rendering.HighlightStyle.Ambient => 1u,
                Rendering.HighlightStyle.Plain => 2u,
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
        var walkSeen = 0;
        var walkVisible = 0;
        if (hwnd != IntPtr.Zero)
        {
            var walk = GetWindow(hwnd, GwHwndPrev);
            while (walk != IntPtr.Zero && occ < OccluderCapacity)
            {
                walkSeen++;
                if (IsWindowVisible(walk) && GetWindowRect(walk, out var rc) && rc.Right > rc.Left &&
                    rc.Bottom > rc.Top)
                {
                    walkVisible++;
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
        // 诊断：遮挡数量/玻璃句柄变化时记一条，排查「盖在玻璃上的窗口没有被保留」。
        if (occ != _diagOcc || hwnd != _diagHwnd)
        {
            _diagOcc = occ;
            _diagHwnd = hwnd;
            Diagnostics.Log($"[DWM] 遮挡变化：count={occ} 玻璃窗=0x{hwnd.ToInt64():X} Z序走过={walkSeen} 可见={walkVisible}" +
                            (occ > 0 ? $" 首个=({block.Occluders[0]},{block.Occluders[1]})-({block.Occluders[2]},{block.Occluders[3]})" : string.Empty));
        }
        _lastBlock = block;

        if (_view != IntPtr.Zero)
        {
            Marshal.StructureToPtr(block, _view, false);
        }

        if (_paramsFile != null)
        {
            try
            {
                if (_paramsBytes != null && _paramsPin.IsAllocated)
                {
                    Marshal.StructureToPtr(block, _paramsPin.AddrOfPinnedObject(), false);
                    _paramsFile.Seek(ParamsFileHeader, SeekOrigin.Begin);
                    _paramsFile.Write(_paramsBytes, 0, _paramsBytes.Length);
                    _paramsFile.Flush();
                }
            }
            catch (Exception)
            {
                // 宿主写盘失败不影响 DComp 路径；dwm 载荷会退回默认布置。
            }
        }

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
    public static uint ReadReaderTick(DateTime notBefore = default)
    {
        // 优先读文件里的心跳（载荷与宿主走文件通道时只有这里有值）。
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "Temp", ReaderFileName);
            // 上一次运行遗留的回传文件不能当成在线证据：写入时间早于本次写出器建立时刻的一律忽略。
            if (notBefore != default && File.GetLastWriteTimeUtc(path) < notBefore)
            {
                return 0;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite, 64, FileOptions.None);
            var buf = new byte[16];
            if (stream.Read(buf, 0, 16) == 16 && BitConverter.ToUInt32(buf, 0) == ReaderFileMagic)
            {
                var tick = BitConverter.ToUInt32(buf, 4);
                if (tick != 0)
                {
                    return tick;
                }
            }
        }
        catch (Exception)
        {
            // 回传文件还没建立时走下面的共享内存路径。
        }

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

    /// <summary>
    /// 读取载荷回传的背景原始亮度（0..1）；尚未回传或无效时返回负数。
    /// 载荷每约 70ms 把玻璃带中心 70% 区域的平均亮度写进回传文件（偏移 8，float）。
    /// </summary>
    public static float ReadReaderLuminance(DateTime notBefore = default)
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "Temp", ReaderFileName);
            if (notBefore != default && File.GetLastWriteTimeUtc(path) < notBefore)
            {
                return -1f;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite, 64, FileOptions.None);
            var buf = new byte[16];
            if (stream.Read(buf, 0, 16) != 16 || BitConverter.ToUInt32(buf, 0) != ReaderFileMagic)
            {
                return -1f;
            }

            var value = BitConverter.ToSingle(buf, 8);
            return float.IsFinite(value) && value > 0f && value <= 1.001f ? value : -1f;
        }
        catch (Exception)
        {
            return -1f;
        }
    }

    /// <summary>
    /// 宿主退出前写入一帧「零条带」，让载荷把上一帧玻璃从合成画面里还原。
    /// 否则载荷会一直按最后一份参数作画，ClassIsland 关了玻璃还留在桌面上。
    /// </summary>
    public void Deactivate()
    {
        if (!_lastBlock.HasValue)
        {
            return;
        }

        var block = _lastBlock.Value;
        block.Active = 0;
        block.BandCount = 0;
        block.OccluderCount = 0;
        _lastBlock = block;
        Diagnostics.Log("[DWM] 卸载：写入零条带，通知载荷清除玻璃");

        if (_view != IntPtr.Zero)
        {
            Marshal.StructureToPtr(block, _view, false);
        }

        if (_paramsFile != null && _paramsBytes != null && _paramsPin.IsAllocated)
        {
            try
            {
                Marshal.StructureToPtr(block, _paramsPin.AddrOfPinnedObject(), false);
                _paramsFile.Seek(ParamsFileHeader, SeekOrigin.Begin);
                _paramsFile.Write(_paramsBytes, 0, _paramsBytes.Length);
                _paramsFile.Flush();
            }
            catch (Exception)
            {
                // 退出阶段写盘失败不阻塞释放；载荷仍可凭共享内存读到零条带。
            }
        }
    }

    public void Dispose()
    {
        Deactivate();
        if (_paramsPin.IsAllocated)
        {
            _paramsPin.Free();
        }

        _paramsFile?.Dispose();
        _paramsFile = null;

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
