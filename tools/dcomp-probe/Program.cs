using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

internal static class Probe
{
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private const uint WM_DESTROY = 0x0002;
    private const uint WM_PAINT = 0x000F;
    private const uint WM_QUIT = 0x0012;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName,
        int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll")] private static extern bool UpdateWindow(IntPtr hwnd);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(uint color);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private static readonly List<GCHandle> DelegateHandles = new();

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        => DefWindowProc(hwnd, msg, wParam, lParam);

    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static void Main()
    {
        Console.WriteLine("=== 玻璃架构前置验证 ===");
        Console.WriteLine("问题：自窗口用 WDA_EXCLUDEFROMCAPTURE 之后，Desktop Duplication 抓到的是");
        Console.WriteLine("      「玻璃窗口本身」，还是「玻璃背后的桌面」。后者成立，DirectComposition 方案才可行。\n");

        var rect = new Rectangle(200, 150, 640, 200);
        var backRect = new Rectangle(150, 100, 740, 300);

        var backWnd = CreateSolidWindow("ProbeBack", 0x00C8C800, backRect, topmost: false, clickThrough: false);
        var glassWnd = CreateSolidWindow("ProbeGlass", 0x00FF00FF, rect, topmost: true, clickThrough: true);

        var noExclude = Environment.GetEnvironmentVariable("PROBE_NO_EXCLUDE") == "1";
        var outName = Environment.GetEnvironmentVariable("PROBE_OUT") ?? "probe.png";
        if (noExclude)
        {
            Console.WriteLine("对照实验：不设 WDA_EXCLUDEFROMCAPTURE，玻璃窗口应当完整出现在抓取结果里。");
        }
        else
        {
            var affinityOk = SetWindowDisplayAffinity(glassWnd, WDA_EXCLUDEFROMCAPTURE);
            Console.WriteLine($"SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE) = {affinityOk}, err={Marshal.GetLastWin32Error()}");
        }
        UpdateWindow(backWnd);
        UpdateWindow(glassWnd);

        // PostQuitMessage 只投给调用线程自己的队列，工作线程投不到主线程的消息循环。
        var mainThreadId = GetCurrentThreadId();
        var worker = new Thread(() => RunProbe(glassWnd, backWnd, mainThreadId, outName)) { IsBackground = true };
        worker.Start();

        // GDI 窗口必须有消息循环才会响应 WM_PAINT，否则窗口是空的
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    private static void RunProbe(IntPtr glassWnd, IntPtr backWnd, uint mainThreadId, string outName)
    {
        try
        {
            Thread.Sleep(1200);

            var bounds = new Rectangle(0, 0, GetSystemMetrics(0), GetSystemMetrics(1));
            Console.WriteLine($"虚拟桌面 {bounds.Width}×{bounds.Height}");

            // 同一时刻用 GDI 抓一张做基准：如果这张也没有窗口，说明窗口根本没画到桌面上，
            // 那么 DD 的黑就不能怪到 WDA_EXCLUDEFROMCAPTURE 头上。
            using (var gdi = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(gdi))
                {
                    g.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
                }
                gdi.Save("gdi.png", ImageFormat.Png);
                var gi = SampleAverage(gdi, 520, 250, 12);
                var gr = SampleAverage(gdi, 170, 120, 8);
                Console.WriteLine($"GDI 基准：玻璃内 R{gi.R} G{gi.G} B{gi.B} / 背景圈 R{gr.R} G{gr.G} B{gr.B}（存 gdi.png）");
            }

            using var factory = CreateFactory();
            using var device = CreateDevice(factory, out var context);
            Console.WriteLine($"D3D 设备：{DescribeAdapter(device)}");

            DumpOutputs(factory);

            IDXGIOutputDuplication duplication;
            Rectangle outputRect;
            try
            {
                duplication = DuplicateOutput(device, factory, bounds, out outputRect);
            }
            catch (Exception ex)
            {
                Console.WriteLine("结论：无法验证 —— 这台机器建不起 Desktop Duplication。");
                Console.WriteLine($"      {ex.GetType().Name}: {ex.Message}");
                return;
            }
            using var _dup = duplication;
            Console.WriteLine($"DD 已建立，覆盖区域 {outputRect}");

            var sw = Stopwatch.StartNew();
            var frame = Grab(duplication, device, context, bounds);
            sw.Stop();
            Console.WriteLine($"首帧抓取 {sw.ElapsedMilliseconds}ms，整屏 {frame.Width}×{frame.Height}");
            frame.Save(outName, ImageFormat.Png);

            var inside = SampleAverage(frame, 520, 250, 12);
            var ring = SampleAverage(frame, 170, 120, 8);
            var desktop = SampleAverage(frame, bounds.Width - 40, bounds.Height - 40, 8);
            Console.WriteLine($"玻璃内   (520,250) 平均色 = R{inside.R} G{inside.G} B{inside.B}");
            Console.WriteLine($"背景圈   (170,120) 平均色 = R{ring.R} G{ring.G} B{ring.B}");
            Console.WriteLine($"桌面角落 右下角    平均色 = R{desktop.R} G{desktop.G} B{desktop.B}");

            var ringPainted = ring.G > 140 && ring.B > 140 && ring.R < 120;
            var isBlack = inside.R < 20 && inside.G < 20 && inside.B < 20;
            var isMagenta = inside.R > 180 && inside.G < 90 && inside.B > 180;
            var isCyan = inside.G > 150 && inside.B > 150 && inside.R < 110;

            Console.WriteLine();
            Console.WriteLine(ringPainted
                ? "背景窗口确认已绘制（DD 里能看到青色圈）。"
                : "DD 里没看到青色圈 —— 与 gdi.png 对比，判断是 DD 取不到内容还是窗口没绘制。");
            Console.WriteLine(isCyan
                ? "结论：通过 —— 玻璃区域抓到的是背后的青色，DD 把自窗口当成透明的洞。"
                : isMagenta
                    ? "结论：失败 —— 玻璃区域是它自己的品红，排除没生效。"
                    : isBlack
                        ? "结论：需要对照 —— 玻璃区纯黑，但必须先确认 DD 这次拿到了真实桌面（看背景圈）。"
                        : "结论：不确定 —— 看 probe.png。");

            var times = new List<long>();
            var total = Stopwatch.StartNew();
            var frames = 0;
            while (total.ElapsedMilliseconds < 1500)
            {
                var t = Stopwatch.StartNew();
                using var tex = Acquire(duplication, device, out var res, out var info);
                if (tex == null) { Thread.Sleep(1); continue; }
                t.Stop();
                times.Add(t.ElapsedMilliseconds);
                frames++;
                if (frames == 1)
                {
                    Console.WriteLine($"帧信息：AccumulatedFrames={info.AccumulatedFrames} LastPresentTime={info.LastPresentTime} 表面 {tex.Description.Width}×{tex.Description.Height} {tex.Description.Format}");
                }
            }
            Console.WriteLine($"\n1.5s 内抓到 {frames} 帧，acquire 耗时 p50={P50(times)}ms max={times.DefaultIfEmpty().Max()}ms");
        }
        catch (Exception ex)
        {
            Console.WriteLine("异常：" + ex.GetType().Name + " " + ex.Message);
            Console.WriteLine(ex.StackTrace);
        }
        finally
        {
            try { DestroyWindow(glassWnd); DestroyWindow(backWnd); } catch { }
            Console.WriteLine($"完成，截图见 {outName}");
            Console.Out.Flush();
            PostThreadMessage(mainThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private static long P50(List<long> v)
    {
        if (v.Count == 0) return -1;
        var s = v.OrderBy(x => x).ToList();
        return s[s.Count / 2];
    }

    private static IntPtr CreateSolidWindow(string cls, uint bgr, Rectangle rect, bool topmost, bool clickThrough)
    {
        var wndProc = new WndProcDelegate(WndProc);
        DelegateHandles.Add(GCHandle.Alloc(wndProc));
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProc),
            hInstance = GetModuleHandle(null),
            hbrBackground = CreateSolidBrush(bgr),
            lpszClassName = cls
        };
        RegisterClassEx(ref wc);

        var ex = WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        if (topmost) ex |= WS_EX_TOPMOST;
        if (clickThrough) ex |= WS_EX_TRANSPARENT;

        var hwnd = CreateWindowEx(ex, cls, cls, WS_POPUP, rect.X, rect.Y, rect.Width, rect.Height,
            IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        ShowWindow(hwnd, 5);
        return hwnd;
    }

    private static IDXGIFactory2 CreateFactory()
        => DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);

    private static ID3D11Device CreateDevice(IDXGIFactory2 factory, out ID3D11DeviceContext context)
    {
        var result = D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_0 }, out var device, out context);
        if (result.Failure)
        {
            result = D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_0 }, out device, out context);
            Console.WriteLine("硬件设备创建失败，退回 WARP：" + result);
        }
        return device;
    }

    private static string DescribeAdapter(ID3D11Device device)
    {
        try
        {
            using var adapter1 = device.QueryInterface<IDXGIDevice>().QueryInterface<IDXGIAdapter1>();
            var d = adapter1.Description1;
            return $"{d.Description} (vendor {d.VendorId:X4}, device {d.DeviceId:X4})";
        }
        catch (Exception ex)
        {
            return "无法读取：" + ex.Message;
        }
    }

    private static void DumpOutputs(IDXGIFactory2 factory)
    {
        for (uint a = 0; a < 8; a++)
        {
            if (factory.EnumAdapters1(a, out var adapter).Failure || adapter == null) break;
            using (adapter)
            {
                var ad = adapter.Description1;
                Console.WriteLine($"适配器 {a}: {ad.Description}");
                for (uint o = 0; o < 8; o++)
                {
                    if (adapter.EnumOutputs(o, out var output).Failure || output == null) break;
                    using (output)
                    {
                        var od = output.Description;
                        Console.WriteLine($"  输出 {o}: {od.DeviceName.Trim()} 桌面坐标 {od.DesktopCoordinates} 已连接={od.AttachedToDesktop}");
                    }
                }
            }
        }
    }

    private static IDXGIOutputDuplication DuplicateOutput(ID3D11Device device, IDXGIFactory2 factory,
        Rectangle bounds, out Rectangle outputRect)
    {
        outputRect = Rectangle.Empty;
        IDXGIOutputDuplication? best = null;
        var bestArea = -1;

        for (uint a = 0; a < 8; a++)
        {
            if (factory.EnumAdapters1(a, out var adapter).Failure || adapter == null) break;
            using (adapter)
            {
                for (uint o = 0; o < 8; o++)
                {
                    if (adapter.EnumOutputs(o, out var output).Failure || output == null) break;
                    using (output)
                    {
                        var od = output.Description;
                        var r = od.DesktopCoordinates;
                        var area = (int)(r.Right - r.Left) * (int)(r.Bottom - r.Top);
                        if (area <= bestArea) continue;
                        try
                        {
                            using var output1 = output.QueryInterface<IDXGIOutput1>();
                            var dup = output1.DuplicateOutput(device);
                            best?.Dispose();
                            best = dup;
                            bestArea = area;
                            outputRect = new Rectangle((int)r.Left, (int)r.Top,
                                (int)(r.Right - r.Left), (int)(r.Bottom - r.Top));
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"  适配器 {a} 输出 {o} DuplicateOutput 失败：{ex.GetType().Name} {ex.Message}");
                        }
                    }
                }
            }
        }

        if (best == null) throw new InvalidOperationException("所有输出的 DuplicateOutput 都失败");
        return best;
    }

    /// <summary>
    /// 取一帧。注意：必须在拷贝完成之后才能 ReleaseFrame，
    /// 提前释放会让表面内容未定义（runner 上那版就是这么拿到整屏零帧的）。
    /// </summary>
    private static ID3D11Texture2D? Acquire(IDXGIOutputDuplication duplication, ID3D11Device device,
        out IDXGIResource? resource, out OutduplFrameInfo info)
    {
        resource = null;
        info = default;
        try
        {
            duplication.AcquireNextFrame(100, out info, out resource);
        }
        catch
        {
            resource?.Dispose();
            resource = null;
            return null;
        }

        if (resource == null) return null;
        return resource.QueryInterface<ID3D11Texture2D>();
    }

    private static Bitmap Grab(IDXGIOutputDuplication duplication, ID3D11Device device,
        ID3D11DeviceContext context, Rectangle rect)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var tex = Acquire(duplication, device, out var res, out var info);
            if (tex == null) { Thread.Sleep(30); continue; }

            try
            {
                var desc = tex.Description;
                using var staging = device.CreateTexture2D(new Texture2DDescription
                {
                    Width = desc.Width,
                    Height = desc.Height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = desc.Format,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging,
                    CPUAccessFlags = CpuAccessFlags.Read,
                    BindFlags = BindFlags.None,
                    MiscFlags = ResourceOptionFlags.None
                });

                context.CopyResource(staging, tex);
                var mapped = context.Map(staging, 0, MapMode.Read);
                try
                {
                    Console.WriteLine($"帧信息：AccumulatedFrames={info.AccumulatedFrames} 表面 {desc.Width}×{desc.Height} {desc.Format} RowPitch={mapped.RowPitch}");

                    var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
                    var data = bmp.LockBits(new Rectangle(0, 0, rect.Width, rect.Height),
                        ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                    var swap = desc.Format == Format.R8G8B8A8_UNorm;
                    for (var y = 0; y < rect.Height; y++)
                    {
                        var src = IntPtr.Add(mapped.DataPointer, (int)((rect.Y + y) * mapped.RowPitch + rect.X * 4));
                        ConvertRow(src, IntPtr.Add(data.Scan0, y * data.Stride), rect.Width, swap);
                    }
                    bmp.UnlockBits(data);
                    return bmp;
                }
                finally
                {
                    context.Unmap(staging, 0);
                }
            }
            finally
            {
                // 拷贝完才释放
                try { duplication.ReleaseFrame(); } catch { }
                res?.Dispose();
                tex.Dispose();
            }
        }
        throw new InvalidOperationException("没抓到帧");
    }

    private static unsafe void ConvertRow(IntPtr src, IntPtr dst, int width, bool swapRb)
    {
        if (!swapRb)
        {
            Buffer.MemoryCopy(src.ToPointer(), dst.ToPointer(), width * 4, width * 4);
            return;
        }
        var s = (byte*)src;
        var d = (byte*)dst;
        for (var i = 0; i < width; i++)
        {
            d[i * 4 + 0] = s[i * 4 + 2];
            d[i * 4 + 1] = s[i * 4 + 1];
            d[i * 4 + 2] = s[i * 4 + 0];
            d[i * 4 + 3] = 255;
        }
    }

    private static Color SampleAverage(Bitmap bmp, int cx, int cy, int half)
    {
        long r = 0, g = 0, b = 0, n = 0;
        for (var y = Math.Max(0, cy - half); y < Math.Min(bmp.Height, cy + half); y++)
        for (var x = Math.Max(0, cx - half); x < Math.Min(bmp.Width, cx + half); x++)
        {
            var c = bmp.GetPixel(x, y);
            r += c.R; g += c.G; b += c.B; n++;
        }
        return n == 0 ? Color.Empty : Color.FromArgb((int)(r / n), (int)(g / n), (int)(b / n));
    }
}
