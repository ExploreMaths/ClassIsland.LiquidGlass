using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using ClassIsland.LiquidGlass.Backdrop;
using ClassIsland.LiquidGlass.Services;
using SkiaSharp;

namespace ClassIsland.LiquidGlass.Rendering;

/// <summary>
/// 独立 WGL GPU 烘焙线程。ClassIsland 主进程在虚拟显示器上 ANGLE 初始化失败、
/// Avalonia 落到软件渲染（lease.GrContext 为空），所以借宿主的 GRContext 走不通。
/// 这里自建隐藏窗口 + WGL 上下文 + GRContext.MakeGl，烘焙在专用线程上跑：
/// 同一套 GlassRenderer 绘制调用全部走显卡，最后 ReadPixels 回读成 CPU 图。
/// 初始化任何一步失败都返回 false，调用方保持 CPU 烘焙，行为与之前完全一致。
/// </summary>
internal sealed class GpuBakeEngine
{
    public sealed class Request
    {
        public required SKImageInfo Info;
        public required float RenderScale;
        public required GlassRect[] Rects;
        public required BackdropFrame? Frame;
        public required float PixelScale;
        public required SKPointI Origin;
        public required GlassStyle Style;
        public required Action<SKImage?> Done;
    }

    private readonly BlockingCollection<Request> _queue = new();
    private Thread? _thread;
    private volatile bool _ready;

    /// <summary>启动烘焙线程并初始化 GL；失败返回 false（线程退出，不再尝试）。</summary>
    public bool Start()
    {
        _thread = new Thread(Main) { IsBackground = true, Name = "LiquidGlassGpuBake" };
        _thread.Start();
        // 最多等 3 秒初始化结果
        for (var i = 0; i < 300 && !_ready && _thread.IsAlive; i++)
        {
            Thread.Sleep(10);
        }

        return _ready;
    }

    public void Enqueue(Request request) => _queue.Add(request);

    private void Main()
    {
        IntPtr hwnd = IntPtr.Zero, hdc = IntPtr.Zero, hglrc = IntPtr.Zero;
        GRContext? gr = null;
        try
        {
            var wc = new WNDCLASS { lpszClassName = "LiquidGlassGpuBake", lpfnWndProc = DefWndProc };
            RegisterClass(ref wc);
            hwnd = CreateWindowEx(0, wc.lpszClassName, "LiquidGlassGpuBake", 0,
                0, 0, 16, 16, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                Diagnostics.Log("GPU烘焙：创建隐藏窗口失败，保持 CPU");
                return;
            }

            hdc = GetDC(hwnd);
            var pfd = new PIXELFORMATDESCRIPTOR
            {
                nSize = (ushort)Marshal.SizeOf<PIXELFORMATDESCRIPTOR>(),
                nVersion = 1,
                dwFlags = PFD_DRAW_TO_WINDOW | PFD_SUPPORT_OPENGL | PFD_DOUBLEBUFFER,
                iPixelType = PFD_TYPE_RGBA,
                cColorBits = 32,
                cAlphaBits = 8,
                cDepthBits = 24,
                cStencilBits = 8,
                iLayerType = PFD_MAIN_PLANE
            };
            var fmt = ChoosePixelFormat(hdc, ref pfd);
            if (fmt == 0 || !SetPixelFormat(hdc, fmt, ref pfd))
            {
                Diagnostics.Log("GPU烘焙：SetPixelFormat 失败，保持 CPU");
                return;
            }

            hglrc = wglCreateContext(hdc);
            if (hglrc == IntPtr.Zero || !wglMakeCurrent(hdc, hglrc))
            {
                Diagnostics.Log("GPU烘焙：WGL 上下文失败，保持 CPU");
                return;
            }

            using var iface = GRGlInterface.Create();
            if (iface == null)
            {
                Diagnostics.Log("GPU烘焙：GRGlInterface 创建失败，保持 CPU");
                return;
            }

            gr = GRContext.CreateGl(iface);
            if (gr == null)
            {
                Diagnostics.Log("GPU烘焙：GRContext.CreateGl 失败，保持 CPU");
                return;
            }

            // GPU 线程自己的渲染器：SkSL 只在 GPU 表面安全（CPU 表面 RuntimeEffect 会崩），
            // 主线程那个实例保持 Legacy。模糊底图等缓存也按线程各自持有，避免跨线程共享。
            using var renderer = new GlassRenderer { UseSksl = true };
            if (!renderer.IsAvailable)
            {
                Diagnostics.Log($"GPU烘焙：SkSL 编译失败（{renderer.ShaderError}），保持 CPU");
                return;
            }

            _ready = true;
            Diagnostics.Log("GPU烘焙：独立 WGL 上下文就绪（SkSL 着色器路径）");

            foreach (var req in _queue.GetConsumingEnumerable())
            {
                SKImage? image = null;
                var swDraw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    using var surface = SKSurface.Create(gr, false, req.Info);
                    if (surface != null)
                    {
                        var canvas = surface.Canvas;
                        canvas.Clear(SKColors.Transparent);
                        canvas.Save();
                        canvas.Scale(req.RenderScale);
                        renderer.Draw(canvas, req.Rects, req.Frame, req.PixelScale, req.Origin, req.Style);
                        canvas.Restore();
                        canvas.Flush();
                        gr.Flush();
                        var drawMs = swDraw.ElapsedMilliseconds;
                        swDraw.Restart();
                        // 回读成 CPU 位图：主窗口是软件渲染，GPU 纹理贴不上屏，
                        // 回读 4MB 约 2~3ms，仍比纯 CPU 烘焙快一倍以上。
                        var raster = new SKBitmap(req.Info);
                        if (surface.ReadPixels(req.Info, raster.GetPixels(), req.Info.RowBytes, 0, 0))
                        {
                            image = SKImage.FromBitmap(raster);
                        }
                        LogOnce($"GPU烘焙计时：绘制={drawMs}ms 回读={swDraw.ElapsedMilliseconds}ms " +
                                $"{req.Info.Width}×{req.Info.Height}");
                    }
                }
                catch (Exception ex)
                {
                    LogOnce($"GPU烘焙异常（回落CPU处理该帧）：{ex.GetType().Name} {ex.Message}\n{ex.StackTrace}");
                }

                req.Done(image);
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"GPU烘焙：初始化异常 {ex.GetType().Name} {ex.Message}，保持 CPU");
        }
        finally
        {
            if (hglrc != IntPtr.Zero)
            {
                wglMakeCurrent(IntPtr.Zero, IntPtr.Zero);
                wglDeleteContext(hglrc);
            }

            if (hdc != IntPtr.Zero)
            {
                ReleaseDC(hwnd, hdc);
            }

            if (hwnd != IntPtr.Zero)
            {
                DestroyWindow(hwnd);
            }

            gr?.Dispose();
        }
    }

    private static readonly System.Collections.Generic.HashSet<string> _once = new();

    private static void LogOnce(string message)
    {
        lock (_once)
        {
            if (_once.Add(message))
            {
                Diagnostics.Log(message);
            }
        }
    }

    // ---- Win32 / WGL ----

    private const uint PFD_DRAW_TO_WINDOW = 0x00000004;
    private const uint PFD_SUPPORT_OPENGL = 0x00000020;
    private const uint PFD_DOUBLEBUFFER = 0x00000001;
    private const byte PFD_TYPE_RGBA = 0;
    private const byte PFD_MAIN_PLANE = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct PIXELFORMATDESCRIPTOR
    {
        public ushort nSize, nVersion;
        public uint dwFlags;
        public byte iPixelType, cColorBits, cRedBits, cRedShift, cGreenBits, cGreenShift,
            cBlueBits, cBlueShift, cAlphaBits, cAlphaShift, cAccumBits, cAccumRedBits,
            cAccumGreenBits, cAccumBlueBits, cAccumAlphaBits, cDepthBits, cStencilBits,
            cAuxBuffers, iLayerType, bReserved;
        public uint dwLayerMask, dwVisibleMask, dwDamageMask;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static readonly WndProcDelegate WndProcStub = DefWindowProcShim;
    private static readonly IntPtr DefWndProc = Marshal.GetFunctionPointerForDelegate(WndProcStub);

    // 必须转 DefWindowProc：全返回 0 会让 WM_NCCREATE 失败，CreateWindowEx 直接返回空
    private static IntPtr DefWindowProcShim(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        => DefWindowProcW(hWnd, msg, wParam, lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClass(ref WNDCLASS lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint dwExStyle, string lpClassName, string lpWindowName,
        uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu,
        IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("gdi32.dll")]
    private static extern int ChoosePixelFormat(IntPtr hdc, ref PIXELFORMATDESCRIPTOR ppfd);

    [DllImport("gdi32.dll")]
    private static extern bool SetPixelFormat(IntPtr hdc, int format, ref PIXELFORMATDESCRIPTOR ppfd);

    [DllImport("opengl32.dll")]
    private static extern IntPtr wglCreateContext(IntPtr hdc);

    [DllImport("opengl32.dll")]
    private static extern bool wglMakeCurrent(IntPtr hdc, IntPtr hglrc);

    [DllImport("opengl32.dll")]
    private static extern bool wglDeleteContext(IntPtr hglrc);
}
