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
    private static readonly int W = 1200;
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

            var compositor = new Compositor();
            var interop = WinRT.CastExtensions.As<ICompositorDesktopInterop>(compositor);
            interop.CreateDesktopWindowTarget(_hwnd, true, out var targetPtr);
            var target = WinRT.MarshalInspectable<DesktopWindowTarget>.FromAbi(targetPtr);
            var root = compositor.CreateContainerVisual();
            root.RelativeSizeAdjustment = System.Numerics.Vector2.One;
            target.Root = root;
            Log("compositor + target ok");

            // 底层：8px 竖条纹，用来量缩放
            for (var x = 0; x < W; x += 8)
            {
                var v = compositor.CreateSpriteVisual();
                v.Size = new System.Numerics.Vector2(8, H);
                v.Offset = new System.Numerics.Vector3(x, 0, 0);
                v.Brush = compositor.CreateColorBrush(((x / 8) & 1) == 0
                    ? Windows.UI.Color.FromArgb(255, 255, 255, 255)
                    : Windows.UI.Color.FromArgb(255, 10, 10, 10));
                root.Children.InsertAtTop(v);
            }
            Log("条纹底层 ok（周期 8px）");

            // 红色标记块（不对称），用于判定 backdrop 采样是否随缩放移动
            var mark = compositor.CreateSpriteVisual();
            mark.Size = new System.Numerics.Vector2(60, 60);
            mark.Offset = new System.Numerics.Vector3(660, 90, 0);
            mark.Brush = compositor.CreateColorBrush(Windows.UI.Color.FromArgb(255, 220, 20, 20));
            root.Children.InsertAtTop(mark);
            var mark2 = compositor.CreateSpriteVisual();
            mark2.Size = new System.Numerics.Vector2(60, 60);
            mark2.Offset = new System.Numerics.Vector3(940, 90, 0);
            mark2.Brush = compositor.CreateColorBrush(Windows.UI.Color.FromArgb(255, 20, 120, 220));
            root.Children.InsertAtTop(mark2);
            Log("标记块 ok（红 660..720、蓝 940..1000）");

            // A：原样 backdrop
            var a = compositor.CreateSpriteVisual();
            a.Size = new System.Numerics.Vector2(220, 160);
            a.Offset = new System.Numerics.Vector3(60, 70, 0);
            a.Brush = compositor.CreateBackdropBrush();
            root.Children.InsertAtTop(a);

            // B：backdrop + 1.12 倍缩放（中心不动）
            var b = compositor.CreateSpriteVisual();
            b.Size = new System.Numerics.Vector2(220, 160);
            b.Offset = new System.Numerics.Vector3(340, 70, 0);
            b.CenterPoint = new System.Numerics.Vector3(110, 80, 0);
            b.Scale = new System.Numerics.Vector3(1.12f, 1.12f, 1f);
            b.Brush = compositor.CreateBackdropBrush();
            root.Children.InsertAtTop(b);
            Log("B 面板缩放 1.12 已挂");

            // C：backdrop + 1.30 倍缩放（强一点，便于量）
            var c = compositor.CreateSpriteVisual();
            c.Size = new System.Numerics.Vector2(220, 160);
            c.Offset = new System.Numerics.Vector3(620, 70, 0);
            c.CenterPoint = new System.Numerics.Vector3(110, 80, 0);
            c.Scale = new System.Numerics.Vector3(1.30f, 1.30f, 1f);
            c.Brush = compositor.CreateBackdropBrush();
            root.Children.InsertAtTop(c);
            Log("C 面板缩放 1.30 已挂");

            // D：backdrop 进效果图，图内 Transform2D 缩放 1.30
            var d = compositor.CreateSpriteVisual();
            d.Size = new System.Numerics.Vector2(220, 160);
            d.Offset = new System.Numerics.Vector3(900, 70, 0);
            var tf = new Transform2DEffect
            {
                Source = new CompositionEffectSourceParameter("Backdrop"),
                TransformMatrix = System.Numerics.Matrix3x2.CreateScale(1.30f)
            };
            var fac = compositor.CreateEffectFactory(tf);
            var br = fac.CreateBrush();
            br.SetSourceParameter("Backdrop", compositor.CreateBackdropBrush());
            d.Brush = br;
            root.Children.InsertAtTop(d);
            Log("D 面板：效果图内 Transform2D 1.30 已挂");

            ShowWindow(_hwnd, SW_SHOW);
            SetWindowPos(_hwnd, IntPtr.Zero, 40, 140, W, H, 0x0040);
            Log("窗口已显示");
        }
        catch (Exception ex)
        {
            Log("失败：" + ex.Message.Replace("\n", " ").Trim());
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
