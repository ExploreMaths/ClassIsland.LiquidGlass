using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.LiquidGlass.Models;
using ClassIsland.LiquidGlass.Views;
using ClassIsland.Shared;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>
/// E2E 探针：把「液态玻璃」设置页整页离屏渲染成一张 PNG，供挑选图标时对照。
///
/// 只截当前可见区域不够用：自定义材质一栏展开后整页有一千多像素高，
/// 靠滚动截图会切段且难对齐。这里直接新建一个设置页实例，量出整页高度后
/// 用 <see cref="RenderTargetBitmap"/> 一次性渲染，并按 2 倍缩放保存。
///
/// 由环境变量 <c>LG_SETTINGS_SHOT</c> 指向标志文件启用，仅 CI 使用；
/// <c>LG_SETTINGS_SHOT_OUT</c> 指定输出路径。
/// </summary>
public static class SettingsShotProbe
{
    private static string? _flag;
    private static string? _output;
    private static bool _started;

    public static void StartIfRequested()
    {
        var flag = Environment.GetEnvironmentVariable("LG_SETTINGS_SHOT");
        if (string.IsNullOrWhiteSpace(flag) || _flag != null)
        {
            return;
        }

        _flag = flag;
        _output = Environment.GetEnvironmentVariable("LG_SETTINGS_SHOT_OUT") ?? "settings-page.png";
        Diagnostics.Log($"[Shot] 已就绪，等待标志文件 {flag}");
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => Poll());
        timer.Start();
    }

    private static void Poll()
    {
        if (_started || _flag == null || !File.Exists(_flag))
        {
            return;
        }

        _started = true;
        try
        {
            IAppHost.GetService<IUriNavigationService>()
                .Navigate(new Uri("classisland://app/settings/classisland.liquidglass.settings"));
            Diagnostics.Log("[Shot] 已导航到液态玻璃设置页");
            DispatcherTimer.RunOnce(Render, TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[Shot] 导航失败：" + ex.GetType().Name + " " + ex.Message);
        }
    }

    private static void Render()
    {
        try
        {
            var page = FindPage();
            if (page == null)
            {
                Diagnostics.Log("[Shot] 没有在可视树里找到设置页");
                return;
            }

            var scroll = page.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            var body = (scroll?.Content as Control) ?? page;

            // 滚回顶部并关掉入场动画：页面带 animated-intro，滚动偏移与动画中间态
            // 会让截图出现「半透明残缺的标题」「内容被裁掉一截」。
            if (scroll != null)
            {
                scroll.Offset = new Vector(0, 0);
            }

            body.Classes.Remove("animated-intro");
            body.Opacity = 1;
            body.RenderTransform = null;

            // 让上面的改动先走一轮布局，再截图。
            DispatcherTimer.RunOnce(() => Capture(page, body, scroll), TimeSpan.FromMilliseconds(800));
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[Shot] 准备渲染失败：" + ex.GetType().Name + " " + ex.Message);
        }
    }

    private static void Capture(LiquidGlassSettingsPage page, Control body, ScrollViewer? scroll)
    {
        try
        {
            var size = body.Bounds.Size;
            Diagnostics.Log($"[Shot] 设置页控件 {size.Width:F0}×{size.Height:F0}，滚动内容高度 {(scroll?.Extent.Height ?? 0):F0}");

            // 滚动视图里内容往往是「按视口宽度、自然高度」排好的，Bounds 就是整页尺寸。
            var width = size.Width > 200 ? size.Width : 880;
            var height = size.Height > 200 ? size.Height : (scroll?.Extent.Height ?? 0);
            if (height < 200)
            {
                Diagnostics.Log("[Shot] 页面高度异常，放弃渲染");
                return;
            }

            const double scale = 2.0;
            var bitmap = new RenderTargetBitmap(
                new PixelSize((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale)),
                new Vector(96 * scale, 96 * scale));
            using (bitmap)
            {
                // 用离屏副本承载同一棵子树不可行（模板依赖窗口），直接渲染可视树里的内容控件。
                bitmap.Render(body);
                var dir = Path.GetDirectoryName(_output);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                bitmap.Save(_output);
            }

            Diagnostics.Log($"[Shot] 设置页已渲染 {width:F0}×{height:F0} → {_output}");
            // 顺带截「高级」与「关于」子页：高级页核对对比表/下拉/日志入口，关于页核对图标/版本卡片与链接行。
            DispatcherTimer.RunOnce(() =>
            {
                try
                {
                    IAppHost.GetService<IUriNavigationService>()
                        .Navigate(new Uri("classisland://app/settings/classisland.liquidglass.advanced"));
                    DispatcherTimer.RunOnce(RenderAdvancedNow, TimeSpan.FromSeconds(3));
                }
                catch (Exception ex)
                {
                    Diagnostics.Log("[Shot] 导航高级页失败：" + ex.Message);
                }
            }, TimeSpan.FromSeconds(1));
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[Shot] 渲染失败：" + ex.GetType().Name + " " + ex.Message);
        }
    }

    private static void RenderAdvancedNow() => CaptureSubPage<LiquidGlassAdvancedSettingsPage>(
        "settings-advanced-page.png", () =>
        {
            // 高级页截完后接着截「关于」子页。
            DispatcherTimer.RunOnce(() =>
            {
                try
                {
                    IAppHost.GetService<IUriNavigationService>()
                        .Navigate(new Uri("classisland://app/settings/classisland.liquidglass.about"));
                    DispatcherTimer.RunOnce(RenderAboutNow, TimeSpan.FromSeconds(3));
                }
                catch (Exception ex) { Diagnostics.Log("[Shot] 导航关于页失败：" + ex.Message); }
            }, TimeSpan.FromSeconds(1));
        });

    private static void RenderAboutNow() => CaptureSubPage<LiquidGlassAboutSettingsPage>(
        "settings-about-page.png", () =>
        {
            // 关于页截完后先到顶层「组件」页截整个设置窗口（含新增的侧边栏入口），
            // 再回到「基本」并展开侧边栏「液态玻璃」下拉，渲染原有的整窗/侧栏截图。
            DispatcherTimer.RunOnce(() =>
            {
                try
                {
                    IAppHost.GetService<IUriNavigationService>()
                        .Navigate(new Uri("classisland://app/settings/classisland.liquidglass.components"));
                    DispatcherTimer.RunOnce(RenderComponentsWindowWithSidebar, TimeSpan.FromSeconds(3));
                }
                catch (Exception ex) { Diagnostics.Log("[Shot] 导航组件页失败：" + ex.Message); }
            }, TimeSpan.FromSeconds(1.5));
        });

    private static void RenderComponentsWindowWithSidebar()
    {
        RenderWindowWithSidebar(false, "settings-components-window.png", "settings-components-sidebar.png", true, () =>
        {
            DispatcherTimer.RunOnce(() =>
            {
                try
                {
                    IAppHost.GetService<IUriNavigationService>()
                        .Navigate(new Uri("classisland://app/settings/classisland.liquidglass.settings"));
                    DispatcherTimer.RunOnce(() => RenderWindowWithSidebar(), TimeSpan.FromSeconds(3));
                }
                catch (Exception ex) { Diagnostics.Log("[Shot] 回基本页准备侧栏截图失败：" + ex.Message); }
            }, TimeSpan.FromSeconds(1.5));
        });
    }

    /// <summary>截一张子页（高级 / 关于）：找到当前可视树里的页面，去掉入场动画后整页离屏渲染到 out 目录。</summary>
    private static void CaptureSubPage<T>(string fileName, Action after) where T : Control
    {
        try
        {
            var lifetime = Application.Current?.ApplicationLifetime as
                Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
            T? page = null;
            if (lifetime != null)
            {
                foreach (var w in lifetime.Windows)
                {
                    page = w.GetVisualDescendants().OfType<T>().FirstOrDefault();
                    if (page != null) break;
                }
            }
            if (page == null)
            {
                Diagnostics.Log($"[Shot] 未在可视树找到 {typeof(T).Name}，跳过 {fileName}");
                return;
            }
            var scroll = page.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            var body = (scroll?.Content as Control) ?? page;
            if (scroll != null) scroll.Offset = new Vector(0, 0);
            body.Classes.Remove("animated-intro");
            body.Opacity = 1;
            body.RenderTransform = null;

            DispatcherTimer.RunOnce(() =>
            {
                try
                {
                    var size = body.Bounds.Size;
                    var width = size.Width > 200 ? size.Width : 880;
                    var height = size.Height > 200 ? size.Height : (scroll?.Extent.Height ?? 0);
                    if (height < 200) return;
                    const double scale = 2.0;
                    var bitmap = new RenderTargetBitmap(
                        new PixelSize((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale)),
                        new Vector(96 * scale, 96 * scale));
                    using (bitmap)
                    {
                        bitmap.Render(body);
                        var dir = Path.GetDirectoryName(_output) ?? ".";
                        var path = Path.Combine(dir, fileName);
                        bitmap.Save(path);
                        Diagnostics.Log($"[Shot] {typeof(T).Name} 已渲染 {width:F0}×{height:F0} → {path}");
                    }
                    after();
                }
                catch (Exception ex)
                {
                    Diagnostics.Log($"[Shot] {fileName} 渲染失败：" + ex.Message);
                }
            }, TimeSpan.FromMilliseconds(800));
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"[Shot] {fileName} 准备渲染失败：" + ex.Message);
        }
    }

    private static void RenderWindowWithSidebar(bool selectBasic = true,
        string fullName = "settings-window-real.png", string sideName = "settings-sidebar-real.png",
        bool componentsOnly = false, Action? after = null)
    {
        try
        {
            var lifetime = Application.Current?.ApplicationLifetime as
                Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
            Window? win = null;
            if (lifetime != null)
            {
                foreach (var w in lifetime.Windows)
                {
                    var matched = componentsOnly
                        ? w.GetVisualDescendants().OfType<LiquidGlassComponentsSettingsPage>().Any()
                        : w.GetVisualDescendants().OfType<LiquidGlassSettingsPage>().Any();
                    if (matched)
                    {
                        win = w;
                        break;
                    }
                }
            }
            if (win == null)
            {
                Diagnostics.Log("[Shot] 未找到含基本设置页的设置窗口，跳过侧栏屏幕截图");
                return;
            }

            try { win.WindowState = WindowState.Normal; win.Activate(); } catch { }

            var navView = win.GetVisualDescendants()
                .OfType<FluentAvalonia.UI.Controls.NavigationView>().FirstOrDefault();
            if (navView != null) navView.IsPaneOpen = true;

            FluentAvalonia.UI.Controls.NavigationViewItem? groupItem = null;
            foreach (var item in win.GetVisualDescendants()
                         .OfType<FluentAvalonia.UI.Controls.NavigationViewItem>())
            {
                if (item.Content as string == "液态玻璃" && item.MenuItems.Count > 0)
                {
                    groupItem = item;
                    break;
                }
            }
            if (groupItem != null)
            {
                groupItem.IsExpanded = true;
                if (selectBasic)
                {
                    var basicItem = groupItem.MenuItems
                        .OfType<FluentAvalonia.UI.Controls.NavigationViewItem>()
                        .FirstOrDefault(x => x.Content as string == "基本");
                    if (basicItem != null && navView != null)
                    {
                        navView.SelectedItem = basicItem;
                    }
                }
            }

            // 先等一拍确保窗口已激活到前台，再抓屏幕真实像素
            var hwnd = GetHandle(win);
            if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);

            DispatcherTimer.RunOnce(() =>
            {
                try
                {
                    if (groupItem != null) groupItem.IsExpanded = true;
                    if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);
                    var scale = 1.0;
                    var dir = Path.GetDirectoryName(_output) ?? ".";
                    var fullPath = Path.Combine(dir, fullName);
                    var sidePath = Path.Combine(dir, sideName);

                    // 用 Avalonia 布局坐标与 Win32 屏幕像素矩形换算缩放倍率，以便精确裁出左侧导航栏宽度
                    double logicalWidth = win.Bounds.Width > 400 ? win.Bounds.Width : 1200;
                    // sideLogicalWidth=360 按实际像素缩放倍率换算裁切像素宽度
                    if (CaptureWithAvalonia(win, fullPath, sidePath, 360, out int pxWOut, out int pxHOut, hwnd))
                    {
                        scale = pxWOut / logicalWidth;
                        Diagnostics.Log($"[Shot] 真实屏幕截图已保存：{fullPath} ({pxWOut}×{pxHOut})，侧栏裁图 scale={scale:F2}");
                    }
                    else
                    {
                        Diagnostics.Log("[Shot] GDI 屏幕抓取失败");
                    }
                    after?.Invoke();
                }
                catch (Exception ex)
                {
                    Diagnostics.Log("[Shot] 屏幕侧栏截图失败：" + ex.GetType().Name + " " + ex.Message);
                }
            }, TimeSpan.FromSeconds(2.5));
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[Shot] 侧栏屏幕截图准备失败：" + ex.Message);
        }
    }

    private static IntPtr GetHandle(Window w)
    {
        try { return w.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero; }
        catch { return IntPtr.Zero; }
    }

    private static bool CaptureWithAvalonia(Window win, string path, string sidePath, int sideLogicalWidth, out int pxW, out int pxH, IntPtr hwnd)
    {
        pxW = 0; pxH = 0;
        if (hwnd == IntPtr.Zero) return false;
        var r = new W32Rect();
        if (!GetWindowRect(hwnd, ref r)) return false;
        // 去掉不可见的 DWM 边框阴影（左右各约 7~10px 取保守 8px，避免裁进内容），按屏幕实际矩形抓取
        int x = r.Left + 8;
        int y = r.Top;
        int w = (r.Right - r.Left) - 16;
        int h = r.Bottom - r.Top;
        if (w < 300 || h < 300) return false;

        IntPtr screenDc = IntPtr.Zero, memDc = IntPtr.Zero, bmp = IntPtr.Zero, oldObj = IntPtr.Zero;
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            memDc = CreateCompatibleDC(screenDc);
            bmp = CreateCompatibleBitmap(screenDc, w, h);
            oldObj = SelectObject(memDc, bmp);
            const uint SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000;
            if (!BitBlt(memDc, 0, 0, w, h, screenDc, x, y, SRCCOPY | CAPTUREBLT)) return false;

            var bmi = new Bmi();
            bmi.Header.Size = 40;
            bmi.Header.Width = w;
            bmi.Header.Height = -h; // top-down
            bmi.Header.Planes = 1;
            bmi.Header.BitCount = 32;
            bmi.Header.Compression = 0;
            int stride = w * 4;
            var bytes = new byte[stride * h];
            var handle = System.Runtime.InteropServices.GCHandle.Alloc(bytes, System.Runtime.InteropServices.GCHandleType.Pinned);
            try
            {
                IntPtr ptr = handle.AddrOfPinnedObject();
                if (GetDIBits(memDc, bmp, 0, (uint)h, ptr, ref bmi, 0) == 0) return false;
                // GDI 32bpp alpha 通道常为 0，统一置 255 保证不透明
                for (int i = 3; i < bytes.Length; i += 4) bytes[i] = 255;
            }
            finally { handle.Free(); }

            var wb = new Avalonia.Media.Imaging.WriteableBitmap(
                new PixelSize(w, h), new Vector(96, 96),
                Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Opaque);
            using (var fb = wb.Lock())
            {
                for (int row = 0; row < h; row++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(
                        bytes, row * stride, IntPtr.Add(fb.Address, row * fb.RowBytes), stride);
                }
            }
            wb.Save(path);
            // 同步裁出左侧导航栏区域（360 逻辑像素宽，按屏幕像素比例缩放）
            double scaleX = w / (win.Bounds.Width > 400 ? win.Bounds.Width : w);
            int cropW = Math.Min(w, Math.Max(220, (int)Math.Round(sideLogicalWidth * scaleX)));
            var sideWb = new Avalonia.Media.Imaging.WriteableBitmap(
                new PixelSize(cropW, h), new Vector(96, 96),
                Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Opaque);
            using (var sfb = sideWb.Lock())
            {
                for (int row = 0; row < h; row++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(
                        bytes, row * stride, IntPtr.Add(sfb.Address, row * sfb.RowBytes), cropW * 4);
                }
            }
            sideWb.Save(sidePath);
            pxW = w; pxH = h;
            return true;
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldObj);
            if (bmp != IntPtr.Zero) DeleteObject(bmp);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct W32Rect { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct BmiHeader
    {
        public uint Size; public int Width, Height; public ushort Planes, BitCount;
        public uint Compression, SizeImage; public int XPelsPerMeter, YPelsPerMeter;
        public uint ClrUsed, ClrImportant;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Bmi { public BmiHeader Header; public uint Colors; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, ref W32Rect lpRect);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int wWidth, int hHeight, IntPtr hdcSrc, int xSrc, int ySrc, uint rop);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines, IntPtr lpvBits, ref Bmi lpbi, uint uUsage);

    private static LiquidGlassSettingsPage? FindPage()
    {
        var lifetime = Application.Current?.ApplicationLifetime as
            Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
        if (lifetime == null)
        {
            return null;
        }

        foreach (var window in lifetime.Windows)
        {
            var hit = window.GetVisualDescendants().OfType<LiquidGlassSettingsPage>().FirstOrDefault();
            if (hit != null)
            {
                return hit;
            }
        }

        return null;
    }
}
