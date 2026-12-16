// 整屏录制：Magnification API 的图像回调拿到的是 DWM 最终合成画面，
// 不受 SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE) 影响——
// 桌面复制 / Windows.Graphics.Capture 都拍不到被排除的玻璃窗口，放大镜可以。
// 用途：在真实合成画面里观察「移动方块经过玻璃」的侧缘缺口（Issue #3 第1条）。
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

internal static class MagRec
{
    [DllImport("Magnification.dll")]
    private static extern bool MagInitialize();
    [DllImport("Magnification.dll")]
    private static extern bool MagUninitialize();
    [DllImport("Magnification.dll")]
    private static extern bool MagSetFullscreenTransform(float magLevel, int xOffset, int yOffset);
    [DllImport("Magnification.dll")]
    private static extern bool MagSetImageScalingCallback(IntPtr hwnd, MagImageScalingCallback callback);

    private delegate bool MagImageScalingCallback(IntPtr hwnd, IntPtr srcdata, MagImageHeader srcheader,
        IntPtr destdata, MagImageHeader destheader, Rect unclipped, Rect clipped, IntPtr dirty);

    [StructLayout(LayoutKind.Sequential)]
    private struct MagImageHeader
    {
        public uint Width;
        public uint Height;
        public Guid Format;
        public uint Stride;
        public uint Offset;
        public uint CbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private static string _outDir = ".";
    private static int _index;
    private static int _maxFrames = 180;
    private static int _cropY = 0;
    private static int _cropH = 400;
    private static readonly object _gate = new();
    private static DateTime _lastSave = DateTime.MinValue;
    private static int _minIntervalMs = 50;
    private static MagImageScalingCallback _cb;

    [STAThread]
    private static int Main(string[] args)
    {
        // 参数：outDir frames cropY cropH minIntervalMs
        if (args.Length > 0) _outDir = args[0];
        if (args.Length > 1) int.TryParse(args[1], out _maxFrames);
        if (args.Length > 2) int.TryParse(args[2], out _cropY);
        if (args.Length > 3) int.TryParse(args[3], out _cropH);
        if (args.Length > 4) int.TryParse(args[4], out _minIntervalMs);
        Directory.CreateDirectory(_outDir);

        if (!MagInitialize())
        {
            Console.WriteLine("MAG init failed");
            return 2;
        }

        // 1.0 倍 = 不放大，仅借用回调拿整屏合成帧。
        if (!MagSetFullscreenTransform(1.0f, 0, 0))
        {
            Console.WriteLine("MAG transform failed");
            MagUninitialize();
            return 3;
        }

        var form = new System.Windows.Forms.Form
        {
            Width = 64,
            Height = 64,
            ShowInTaskbar = false,
            FormBorderStyle = System.Windows.Forms.FormBorderStyle.None,
            StartPosition = System.Windows.Forms.FormStartPosition.Manual,
            Location = new Point(-2000, -2000)
        };
        form.Show();
        var hostWnd = form.Handle;
        Console.WriteLine($"MAG host={hostWnd}");
        _cb = OnFrame;
        if (!MagSetImageScalingCallback(hostWnd, _cb))
        {
            Console.WriteLine("MAG callback failed");
            MagUninitialize();
            return 4;
        }
        Console.WriteLine("MAG ready");

        // 回调由消息循环驱动。
        var sw = DateTime.UtcNow;
        while (_index < _maxFrames && (DateTime.UtcNow - sw).TotalSeconds < 90)
        {
            System.Windows.Forms.Application.DoEvents();
            Thread.Sleep(4);
        }

        Console.WriteLine($"MAG done frames={_index}");
        MagUninitialize();
        return 0;
    }

    private static bool OnFrame(IntPtr hwnd, IntPtr srcdata, MagImageHeader srcheader,
        IntPtr destdata, MagImageHeader destheader, Rect unclipped, Rect clipped, IntPtr dirty)
    {
        try
        {
            lock (_gate)
            {
                if (_index >= _maxFrames) return true;
                // 帧率节流：放大镜回调按桌面刷新率触发，不节流会在几秒内录满，
                // 覆盖不到滑窗脚本的高速档。
                if ((DateTime.UtcNow - _lastSave).TotalMilliseconds < _minIntervalMs) return true;
                _lastSave = DateTime.UtcNow;
                var w = (int)srcheader.Width;
                var h = (int)srcheader.Height;
                if (w <= 0 || h <= 0 || srcdata == IntPtr.Zero) return true;
                var stride = (int)srcheader.Stride;
                if (stride <= 0) stride = w * 4;

                var y0 = Math.Clamp(_cropY, 0, h - 1);
                var ch = Math.Min(_cropH, h - y0);
                using var bmp = new Bitmap(w, ch, PixelFormat.Format32bppArgb);
                var data = bmp.LockBits(new Rectangle(0, 0, w, ch), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                for (var y = 0; y < ch; y++)
                {
                    var src = srcdata + (y0 + y) * stride;
                    Marshal.Copy(src, _rowBuf(w * 4), 0, w * 4);
                    Marshal.Copy(_rowBuf(w * 4), 0, data.Scan0 + y * data.Stride, w * 4);
                }
                bmp.UnlockBits(data);
                bmp.Save(Path.Combine(_outDir, $"m_{_index:0000}.jpg"), ImageFormat.Jpeg);
                _index++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("MAG frame error " + ex.Message);
        }
        return true;
    }

    private static byte[] _buf;
    private static byte[] _rowBuf(int n)
    {
        if (_buf == null || _buf.Length < n) _buf = new byte[n];
        return _buf;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string title,
        uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassW(ref WndClass wc);
    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wparam, IntPtr lparam);
    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wparam, IntPtr lparam);
    [StructLayout(LayoutKind.Sequential)]
    private struct WndClass
    {
        public uint Style;
        public WndProc Proc;
        public int ClsExtra;
        public int WndExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public string MenuName;
        public string ClassName;
    }

    private static WndProc _wndProc;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string name);

    private static IntPtr CreateHiddenWindow()
    {
        _wndProc = (h, m, w, l) => DefWindowProcW(h, m, w, l);
        var instance = GetModuleHandleW(null);
        var wc = new WndClass { Proc = _wndProc, ClassName = "LgMagRecHost", Instance = instance };
        var atom = RegisterClassW(ref wc);
        Console.WriteLine($"MAG register atom={atom} err={Marshal.GetLastWin32Error()} inst={instance}");
        var hwnd = CreateWindowExW(0x00000008, "LgMagRecHost", "LgMagRec", 0x80000000, 0, 0, 64, 64,
            IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        Console.WriteLine($"MAG create hwnd={hwnd} err={Marshal.GetLastWin32Error()}");
        return hwnd;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out NativeMessage msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref NativeMessage msg);
    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref NativeMessage msg);
}
