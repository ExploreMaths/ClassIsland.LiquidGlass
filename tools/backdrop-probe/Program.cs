using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Windows.Graphics.DirectX;


// 探针：桌面窗口上 BackdropBrush 到底采到什么？
// 判别设计：底层只铺左半边（12 条竖色条，x∈[0,450)），玻璃层横跨 x∈[100,800)。
//   玻璃区 x∈[100,450)：显示色条 → 采到了同 target 的下层 visual
//   玻璃区 x∈[450,800)：显示桌面壁纸 → 采到了窗口背后的桌面；显示黑/透明 → 只采同 target
// 结果决定「0 帧 + 折射」这条路成不成立。

internal static class Program
{
    [ComImport]
    [Guid("29E691FA-4567-4DCA-B319-D0F207EB6807")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICompositorDesktopInterop
    {
        void CreateDesktopWindowTarget(IntPtr hwnd, bool isTopmost, out IntPtr result);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string src, int len, out IntPtr hstr);

    [DllImport("combase.dll")]
    private static extern int RoRegisterActivationFactories(IntPtr[] classIds, IntPtr[] callbacks, uint count, out IntPtr cookie);

    // Win2D 的 WinRT 类在非打包进程里没有 manifest 注册，必须自己把它们挂到激活表上。
    private static void RegisterWin2D()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Microsoft.Graphics.Canvas.dll");
        Log($"Win2D 文件存在={File.Exists(path)}");
        var mod = LoadLibraryExW(path, IntPtr.Zero, 0x00000008);
        if (mod == IntPtr.Zero)
            mod = LoadLibraryExW(path, IntPtr.Zero, 0x00000001);
        Log($"Win2D h={mod} err={Marshal.GetLastWin32Error()}");
        if (mod == IntPtr.Zero) return;
        var fn = GetProcAddress(mod, "DllGetActivationFactory");
        Log($"DllGetActivationFactory=0x{fn.ToInt64():X}");
        if (fn == IntPtr.Zero) return;

        string[] ids =
        {
            "Microsoft.Graphics.Canvas.CanvasDevice",
            "Microsoft.Graphics.Canvas.CanvasBitmap",
            "Microsoft.Graphics.Canvas.Effects.DisplacementMapEffect",
            "Microsoft.Graphics.Canvas.Effects.ColorMatrixEffect",
            "Microsoft.Graphics.Canvas.Effects.GaussianBlurEffect",
            "Microsoft.Graphics.Canvas.Effects.CompositeEffect"
        };
        var hids = new IntPtr[ids.Length];
        for (var i = 0; i < ids.Length; i++) WindowsCreateString(ids[i], ids[i].Length, out hids[i]);
        var cbs = new IntPtr[ids.Length];
        for (var i = 0; i < ids.Length; i++) cbs[i] = fn;
        var hr = RoRegisterActivationFactories(hids, cbs, (uint)ids.Length, out var cookie);
        Log($"RoRegisterActivationFactories hr=0x{hr:X8}");
    }

    // 造一张透镜位移图：越靠边推得越狠，边界处回落，形成凸透镜般的放大
    private static byte[] LensMap(int n, float strength)
    {
        var buf = new byte[n * n * 4];
        for (var y = 0; y < n; y++)
        for (var x = 0; x < n; x++)
        {
            var fx = (x + 0.5f) / n - 0.5f;
            var fy = (y + 0.5f) / n - 0.5f;
            var r = MathF.Sqrt(fx * fx + fy * fy) * 2f;
            var k = r < 1f ? strength * r * (1f - r) * 2f : 0f;
            float dx = -fx * k, dy = -fy * k;
            var i = (y * n + x) * 4;
            buf[i + 0] = 0;
            buf[i + 1] = (byte)Math.Clamp(128 + dy * 127, 0, 255);
            buf[i + 2] = (byte)Math.Clamp(128 + dx * 127, 0, 255);
            buf[i + 3] = 255;
        }
        return buf;
    }

    private const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int SW_SHOW = 5;

    private static IntPtr _hwnd;
    private static readonly int W = 900;
    private static readonly int H = 300;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(int exStyle, string cls, string title, int style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr h, int cmd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG m, IntPtr h, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool DispatchMessageW(ref MSG m);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int code);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr h, out RECT r);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    private static void Log(string s)
    {
        Console.WriteLine("[PROBE] " + s);
        Console.Out.Flush();
    }

    private static Windows.System.DispatcherQueueController? _dqc;
    private static readonly ManualResetEventSlim Done = new(false);

    private static void Main()
    {
        // 系统 WUC 的 Compositor 要求线程上有 DispatcherQueue；19041 只提供专用线程版本。
        _dqc = Windows.System.DispatcherQueueController.CreateOnDedicatedThread();
        _dqc.DispatcherQueue.TryEnqueue(() => { Create(); Done.Set(); });
        if (!Done.Wait(TimeSpan.FromSeconds(30)))
        {
            Log("创建超时");
            return;
        }

        // 截屏必须在主线程：Compositor 的提交要在它自己的 DispatcherQueue 上跑完
        Thread.Sleep(2500);
        Shot(0);
        Thread.Sleep(1200);
        Shot(1);
        Thread.Sleep(1200);
        Shot(2);
        Log("结束");
    }

    private static void Create()
    {
        try
        {
            _hwnd = CreateWindowExW(WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOPMOST,
                "STATIC", "backdrop probe", WS_POPUP, 40, 140, W, H, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            Log($"hwnd={_hwnd} lastError={Marshal.GetLastWin32Error()}");
            if (_hwnd == IntPtr.Zero) return;

            RegisterWin2D();
            var compositor = new Compositor();
            Log("compositor ok");

            var interop = WinRT.CastExtensions.As<ICompositorDesktopInterop>(compositor);
            interop.CreateDesktopWindowTarget(_hwnd, true, out var targetPtr);
            var target = WinRT.MarshalInspectable<DesktopWindowTarget>.FromAbi(targetPtr);
            Log("DesktopWindowTarget ok");

            var root = compositor.CreateContainerVisual();
            root.RelativeSizeAdjustment = System.Numerics.Vector2.One;
            target.Root = root;

            var colors = new[]
            {
                Color.FromArgb(230, 30, 30), Color.FromArgb(30, 200, 30), Color.FromArgb(30, 30, 230),
                Color.FromArgb(240, 210, 20), Color.FromArgb(30, 200, 200), Color.FromArgb(220, 30, 180),
                Color.FromArgb(230, 30, 30), Color.FromArgb(30, 200, 30), Color.FromArgb(30, 30, 230),
                Color.FromArgb(240, 210, 20), Color.FromArgb(30, 200, 200), Color.FromArgb(220, 30, 180)
            };
            var barW = 450f / colors.Length;
            for (var i = 0; i < colors.Length; i++)
            {
                var v = compositor.CreateSpriteVisual();
                v.Size = new System.Numerics.Vector2(barW, H);
                v.Offset = new System.Numerics.Vector3(i * barW, 0, 0);
                var c = colors[i];
                v.Brush = compositor.CreateColorBrush(Windows.UI.Color.FromArgb(255, c.R, c.G, c.B));
                root.Children.InsertAtTop(v);
            }
            Log("底层色条 ok（x∈[0,450)）");

            // 玻璃层：backdrop 直接喂位移图，横跨到无内容的右半边
            var glass = compositor.CreateSpriteVisual();
            glass.Size = new System.Numerics.Vector2(700, 160);
            glass.Offset = new System.Numerics.Vector3(100, 70, 0);

            var device = CanvasDevice.GetSharedDevice();
            Log("CanvasDevice ok");
            var mapBytes = LensMap(256, 0.09f);
            using var map = CanvasBitmap.CreateFromBytes(device, mapBytes, 256, 256,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, 96);
            Log("位移图 ok（256×256）");

            try
            {
                var effect = new DisplacementMapEffect
                {
                    Source = new CompositionEffectSourceParameter("Backdrop"),
                    Displacement = map,
                    Amount = 26f
                };
                var factory = compositor.CreateEffectFactory(effect);
                Log("位移效果工厂 ok");
                var brush = factory.CreateBrush();
                brush.SetSourceParameter("Backdrop", compositor.CreateBackdropBrush());
                glass.Brush = brush;
            }
            catch (Exception ex)
            {
                Log("位移被拒：" + ex.Message.Replace("\n", " ").Trim());
                var blur = new GaussianBlurEffect
                {
                    Source = new CompositionEffectSourceParameter("Backdrop"),
                    BlurAmount = 14f
                };
                var factory = compositor.CreateEffectFactory(blur);
                var brush = factory.CreateBrush();
                brush.SetSourceParameter("Backdrop", compositor.CreateBackdropBrush());
                glass.Brush = brush;
                Log("对照：backdrop → 模糊 已接上");
            }
            root.Children.InsertAtTop(glass);
            Log("backdrop → DisplacementMap → glass 已接上");

            var tint = compositor.CreateSpriteVisual();
            tint.Size = glass.Size;
            tint.Offset = glass.Offset;
            tint.Brush = compositor.CreateColorBrush(Windows.UI.Color.FromArgb(40, 255, 255, 255));
            root.Children.InsertAtTop(tint);
            Log("白色边界层 ok");

            ShowWindow(_hwnd, SW_SHOW);
            SetWindowPos(_hwnd, IntPtr.Zero, 40, 140, W, H, 0x0040);
            Log("窗口已显示");
        }
        catch (Exception ex)
        {
            Log("失败：" + ex);
        }
    }

    private static void Shot(int i)
    {
        try
        {
            GetWindowRect(_hwnd, out var r);
            var bmp = new Bitmap(r.right - r.left, r.bottom - r.top);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(r.left, r.top, 0, 0, bmp.Size);
            }
            var dir = Environment.GetEnvironmentVariable("LG_DUMP_DIR") ?? ".";
            var path = Path.Combine(dir, $"backdrop-probe-{i}.png");
            bmp.Save(path, ImageFormat.Png);
            bmp.Dispose();
            Log($"截图 {i} → {path}（{r.right - r.left}×{r.bottom - r.top}）");
        }
        catch (Exception ex)
        {
            Log($"截图 {i} 失败：{ex.Message}");
        }
    }
}
