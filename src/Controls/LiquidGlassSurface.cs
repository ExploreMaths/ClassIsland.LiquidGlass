using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.LiquidGlass.Animation;
using ClassIsland.LiquidGlass.Models;
using ClassIsland.LiquidGlass.Backdrop;
using ClassIsland.LiquidGlass.Rendering;
using ClassIsland.LiquidGlass.Services;
using SkiaSharp;

namespace ClassIsland.LiquidGlass.Controls;

/// <summary>
/// 液态玻璃绘制面。插入主界面 GridRoot 的第 0 层，负责：
/// 1. 找出主界面每一行/整块岛屿的位置（包括“岛屿分离”模式）；
/// 2. 抓取窗口背后的桌面像素，交给 <see cref="GlassRenderer"/> 做折射；
/// 3. 在主界面长度变化时用 <see cref="LiquidWobble"/> 驱动晃动。
/// </summary>
public sealed class LiquidGlassSurface : Control
{
    private const double PaddingDip = 18;
    private const double Overscan = 32;

    private readonly GlassSettings _settings;
    private readonly Window _window;
    private readonly GlassRenderer _renderer = new();
    private readonly LiquidWobble _wobble = new();
    private static readonly bool DemoWobble =
        Environment.GetEnvironmentVariable("LG_DEMO_WOBBLE") == "1";

    private DateTime _demoStart;
    private readonly GlassStyle _style = new();

    private IBackdropSource? _source;
    private BackdropFrame? _frame;

    private ItemsControl? _itemsControl;
    private DispatcherTimer? _timer;

    private List<GlassRect> _rects = new();
    private PanelRect _panel;

    private SKPointI _surfaceOrigin;
    private float _pixelScale = 1;
    private DateTime _lastTick;
    private DateTime _lastCapture = DateTime.MinValue;
    private long _lastPaintLog;
    private long _lastShapeLog;

    private object? _appSettings;
    private bool _resolvedSettings;

    private readonly List<IDisposable> _retiredFrames = new();

    private readonly record struct PanelRect(double X, double Y, double Width, double Height);

    public LiquidGlassSurface(GlassSettings settings, Window window)
    {
        _settings = settings;
        _window = window;
        IsHitTestVisible = false;
        ClipToBounds = false;
        Focusable = false;

        // 负边距把绘制面撑到布局范围之外：玻璃晃动 / 投影会溢出岛屿边界，
        // 若紧贴 GridRoot 的尺寸，那部分会被裁掉，晃动就看不见了。
        Margin = new Thickness(-Overscan);
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;

        RenderOptions.SetEdgeMode(this, EdgeMode.Antialias);
    }

    /// <summary>上一次渲染是否走了 Skia 路径（用于在日志/设置页里提示）。</summary>
    public bool IsSkiaAvailable => _renderer.IsAvailable;

    public string? ShaderError => _renderer.ShaderError;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _itemsControl ??= FindItemsControl();
        _source ??= BackdropSourceFactory.Create(_settings, _window);

        _lastTick = DateTime.UtcNow;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, OnTick);
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer?.Stop();
        _timer = null;
        _renderer.Dispose();
        _source?.Dispose();
        _source = null;
        _frame?.Dispose();
        _frame = null;
        foreach (var f in _retiredFrames)
        {
            f.Dispose();
        }
        _retiredFrames.Clear();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_settings == null || !_settings.Enabled)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var dt = Math.Min(0.05, (now - _lastTick).TotalSeconds);
        _lastTick = now;

        if (IsInEditMode())
        {
            if (_rects.Count > 0)
            {
                _rects = new List<GlassRect>();
                InvalidateVisual();
            }
            return;
        }

        var rects = MeasureRects();
        Console.WriteLine("[LG-DIAG] rects=" + rects.Count);
        if (rects.Count == 0)
        {
            if (_rects.Count > 0)
            {
                _rects = rects;
                InvalidateVisual();
            }
            return;
        }

        _wobble.Stiffness = Math.Clamp(_settings.WobbleFrequency, 0.5, 12);
        _wobble.Damping = Math.Clamp(_settings.WobbleDamping, 0.05, 1.5);

        var panel = Union(rects);
        if (DemoWobble)
        {
            // 仅用于录制演示：把面板目标宽度按正弦拉动，复现"行变长/变短"时玻璃的晃动
            if (_demoStart == default)
            {
                _demoStart = now;
            }

            var t = (now - _demoStart).TotalSeconds;
            // 阶跃（像行里多/少了一个组件），这样才会激起弹簧的过冲
            var k = (int)(t / 2.4) % 2 == 0 ? 1.22 : 1.0;
            panel = new PanelRect(panel.X, panel.Y, Math.Max(80, panel.Width * k), panel.Height);
        }

        _wobble.SetTarget(panel.Width, panel.Height, dt);
        _wobble.Step(dt);
        _panel = panel;

        var wobbled = ApplyWobble(rects, panel);
        _rects = wobbled;

        var captured = false;
        var frameInterval = TimeSpan.FromMilliseconds(1000.0 / Math.Clamp(_settings.CaptureFrameRate, 5, 120));
        if (now - _lastCapture >= frameInterval)
        {
            captured = TryCapture();
            _lastCapture = now;
        }

        if (captured || !_wobble.IsIdle)
        {
            InvalidateVisual();
        }
    }

    private ItemsControl? FindItemsControl()
    {
        var byName = _window.FindControl<ItemsControl>("RootMainWindowLinesItemsControl");
        if (byName != null)
        {
            return byName;
        }

        foreach (var visual in _window.GetVisualDescendants())
        {
            if (visual is ItemsControl { Name: "RootMainWindowLinesItemsControl" } items)
            {
                return items;
            }
        }
        return null;
    }

    private bool IsInEditMode()
    {
        try
        {
            return _window.Classes.Contains("edit-mode");
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把 ItemsControl 里每个已实现的容器换算成本控件的坐标。</summary>
    private List<GlassRect> MeasureRects()
    {
        var list = new List<GlassRect>();
        var items = _itemsControl;
        if (items == null || !items.IsEffectivelyVisible)
        {
            return list;
        }

        var radius = ReadAppSetting<double>("RadiusX", 8);
        var separated = ReadAppSetting("IsIslandSeperated", false);

        foreach (var container in items.GetRealizedContainers())
        {
            if (!container.IsEffectivelyVisible || container.Bounds.Width < 1 || container.Bounds.Height < 1)
            {
                continue;
            }

            var matrix = container.TransformToVisual(this);
            if (matrix == null)
            {
                continue;
            }

            // 真正看得见的是容器里那条 .line-background 边框（宽度可能小于整行的容器），
            // 优先按它描出玻璃形状，找不到才退回容器本身。
            var shapes = new List<GlassRect>();
            var anyLineBorder = false;
            foreach (var border in container.GetVisualDescendants().OfType<Border>())
            {
                if (!border.Classes.Contains("line-background") && !border.Classes.Contains("LineBackground"))
                {
                    continue;
                }

                anyLineBorder = true;
                if (!border.IsEffectivelyVisible || border.Bounds.Width < 8 || border.Bounds.Height < 4)
                {
                    continue;
                }

                // 主题里有些行（例如只放文字的副行）虽然有 line-background 边框，但原版把它整体设成全透明，
                // 界面上并没有可见的岛屿。宿主主题用 Opacity 表达这件事（行底色不透明度），
                // 玻璃只做在真正可见的行上，否则会给空行凭空糊一块玻璃。
                if (border.Opacity < 0.02)
                {
                    continue;
                }

                var borderMatrix = border.TransformToVisual(this);
                if (borderMatrix == null)
                {
                    continue;
                }

                // border.Bounds 是「相对父容器」的坐标，而 borderMatrix 是「边框自身坐标系 → 本控件」，
                // 直接乘会把父容器里的偏移算两遍，玻璃就会整体偏到右边去。
                var shape = new Rect(0, 0, border.Bounds.Width, border.Bounds.Height)
                    .TransformToAABB(borderMatrix.Value);
                var bg = border.Background;
                var bgTxt = bg switch
                {
                    Avalonia.Media.ISolidColorBrush sb => sb.Color.ToString(),
                    null => "null",
                    _ => bg.ToString()
                };
                Console.WriteLine($"[LG-DIAG] border b={border.Bounds} aabb={shape} bg={bgTxt} op={border.Opacity} cr={border.CornerRadius} vis={border.IsVisible}");

                shapes.Add(new GlassRect(shape.X, shape.Y, shape.Width, shape.Height, radius));
            }

            if (shapes.Count > 0)
            {
                list.AddRange(shapes);
                continue;
            }

            // 这一行确实有行底色边框，但它是透明的（主题里没有可见岛屿）——原版界面本来就没有底色，
            // 这里不能退回容器矩形，否则会凭空给空行糊一块玻璃。
            if (anyLineBorder)
            {
                continue;
            }

            var rect = new Rect(0, 0, container.Bounds.Width, container.Bounds.Height)
                .TransformToAABB(matrix.Value);
            if (Environment.TickCount64 - _lastPaintLog > 2000)
            {
                Console.WriteLine($"[LG-DIAG] container bounds={container.Bounds} matrix={matrix.Value} aabb={rect} items={items.Bounds} ctrl={Bounds}");
            }
            list.Add(new GlassRect(rect.X, rect.Y, rect.Width, rect.Height, radius));
        }

        if (!separated && list.Count > 1)
        {
            var union = Union(list);
            return new List<GlassRect>
            {
                new(union.X, union.Y, union.Width, union.Height, radius)
            };
        }

        return list;
    }

    private static PanelRect Union(List<GlassRect> rects)
    {
        var minX = rects.Min(r => r.X);
        var minY = rects.Min(r => r.Y);
        var maxX = rects.Max(r => r.X + r.Width);
        var maxY = rects.Max(r => r.Y + r.Height);
        return new PanelRect(minX, minY, maxX - minX, maxY - minY);
    }

    private List<GlassRect> ApplyWobble(List<GlassRect> rects, PanelRect panel)
    {
        var strength = Math.Clamp(_settings.WobbleStrength, 0, 3);
        if (strength <= 0.001 || panel.Width <= 0 || panel.Height <= 0)
        {
            return rects;
        }

        var factorX = (panel.Width + (_wobble.Width - panel.Width) * strength) / panel.Width;
        if (DemoWobble && DateTime.Now.Second % 2 == 0 && DateTime.Now.Millisecond < 40)
        {
            Console.WriteLine($"[LG-DEMO] panel={panel.Width:0.0} wob={_wobble.Width:0.0} fx={factorX:0.000} idle={_wobble.IsIdle}");
        }
        var factorY = (panel.Height + (_wobble.Height - panel.Height) * strength) / panel.Height;
        factorX = Math.Clamp(factorX, 0.6, 1.6);
        factorY = Math.Clamp(factorY, 0.6, 1.6);
        if (Math.Abs(factorX - 1) < 0.0005 && Math.Abs(factorY - 1) < 0.0005)
        {
            return rects;
        }

        var result = new List<GlassRect>(rects.Count);
        foreach (var rect in rects)
        {
            var cx = rect.X + rect.Width / 2;
            var cy = rect.Y + rect.Height / 2;
            var w = rect.Width * factorX;
            var h = rect.Height * factorY;
            result.Add(new GlassRect(cx - w / 2, cy - h / 2, w, h,
                Math.Min(rect.Radius, Math.Min(w, h) / 2)));
        }
        return result;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        if (!_settings.Enabled || _rects.Count == 0 || !IsEffectivelyVisible)
        {
            return;
        }

        if (Environment.TickCount64 - _lastPaintLog > 1000)
        {
            _lastPaintLog = Environment.TickCount64;
            var tl = TopLevel.GetTopLevel(this);
            Console.WriteLine($"[LG-DIAG] op0={ReadAppSetting<double>("BackgroundOpacity", -1):0.00} n={_rects.Count} rects={string.Join(" | ", _rects.Select(r => $"{r.X:0},{r.Y:0} {r.Width:0}x{r.Height:0}"))} bounds={Bounds.Width:0}x{Bounds.Height:0} scale={_pixelScale} origin={_surfaceOrigin.X},{_surfaceOrigin.Y} frameRect={(_frame == null ? "null" : _frame.ScreenRect.Left + "," + _frame.ScreenRect.Top + " " + _frame.ScreenRect.Width + "x" + _frame.ScreenRect.Height)} rs={(tl == null ? -1 : tl.RenderScaling)} p2s0={this.PointToScreen(new Point(0, 0))} p2s1={this.PointToScreen(new Point(1, 1))}");
        }

        var op = new LiquidGlassDrawOperation(
            new Rect(0, 0, Bounds.Width, Bounds.Height),
            _rects.ToArray(),
            _frame,
            _surfaceOrigin,
            _pixelScale,
            BuildStyle(),
            _renderer);
        context.Custom(op);
    }

    private GlassStyle BuildStyle()
    {
        _style.RefractionHeight = _settings.RefractionHeight;
        _style.RefractionAmount = _settings.RefractionAmount;
        _style.BlurRadius = _settings.BlurRadius;
        _style.Saturation = _settings.Saturation;
        _style.SurfaceOpacity = _settings.SurfaceOpacity;
        _style.HighlightOpacity = _settings.HighlightOpacity;
        _style.InnerShadowOpacity = _settings.InnerShadowOpacity;
        _style.DepthEffect = _settings.DepthEffect;
        _style.ChromaticAberration = _settings.ChromaticAberration;
        _style.ShadowRadius = _settings.ShadowRadius;
        _style.RippleAmplitude = _wobble.RippleAmplitude * Math.Clamp(_settings.WobbleStrength, 0, 3);
        _style.RipplePhase = _wobble.RipplePhase;
        _style.RippleFrequency = _wobble.RippleFrequency;
        _style.RippleDecay = _wobble.RippleDecay;
        _style.RippleDirectionX = _wobble.RippleDirection.X;
        _style.RippleDirectionY = _wobble.RippleDirection.Y;
        _style.GlintPhase = _wobble.GlintPhase;
        _style.GlintAmount = _wobble.GlintAmplitude * Math.Clamp(_settings.WobbleStrength, 0, 3);
        return _style;
    }

    private bool TryCapture()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null || _source == null)
        {
            return false;
        }

        try
        {
            var origin = this.PointToScreen(new Point(0, 0));
            // PointToScreen 返回整数物理像素，用 1 DIP 步长会因取整把 1.6 变成 2；
            // 这里用 64 DIP 的跨度算比例，避免取整误差被放大到整块玻璃上。
            var unit = this.PointToScreen(new Point(64, 64));
            var scale = Math.Max(0.5f, (float)((unit.X - origin.X) / 64.0));
            if (!double.IsFinite(scale) || scale <= 0)
            {
                scale = (float)(topLevel.RenderScaling <= 0 ? 1 : topLevel.RenderScaling);
            }

            var pad = (int)Math.Ceiling(PaddingDip * scale);
            var width = (int)Math.Ceiling(Bounds.Width * scale) + pad * 2;
            var height = (int)Math.Ceiling(Bounds.Height * scale) + pad * 2;
            if (width <= 0 || height <= 0 || width > 8192 || height > 8192)
            {
                return false;
            }

            var screenRect = new SKRectI(origin.X - pad, origin.Y - pad,
                origin.X - pad + width, origin.Y - pad + height);

            var frame = _source.Capture(screenRect, scale);
            Console.WriteLine("[LG-DIAG] capture src=" + _source.GetType().Name + " rect=" + screenRect.Width + "x" + screenRect.Height + " frame=" + (frame != null));
            if (frame == null)
            {
                return false;
            }

            _surfaceOrigin = new SKPointI(origin.X, origin.Y);
            _pixelScale = scale;
            if (!System.IO.File.Exists("/tmp/lg_frame.png"))
            {
                using var data = frame.Image.Encode(SKEncodedImageFormat.Png, 90);
                System.IO.File.WriteAllBytes("/tmp/lg_frame.png", data.ToArray());
                Console.WriteLine($"[LG-DIAG] dumped frame {frame.Image.Width}x{frame.Image.Height}");
            }

            if (_frame != null)
            {
                _retiredFrames.Add(_frame);
            }
            if (_retiredFrames.Count > 2)
            {
                _retiredFrames[0].Dispose();
                _retiredFrames.RemoveAt(0);
            }
            _frame = frame;
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine("[LG-DIAG] capture failed: " + ex.GetType().Name + " " + ex.Message);
            return false;
        }
    }

    #region 读取宿主设置（通过反射，避免引用 ClassIsland 应用程序集）

    private void ResolveAppSettings()
    {
        if (_resolvedSettings)
        {
            return;
        }
        _resolvedSettings = true;

        try
        {
            var host = ClassIsland.Shared.IAppHost.Host;
            if (host == null)
            {
                return;
            }

            var serviceType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a =>
                {
                    try
                    {
                        return a.GetType("ClassIsland.Services.SettingsService");
                    }
                    catch
                    {
                        return null;
                    }
                })
                .FirstOrDefault(t => t != null);
            if (serviceType == null)
            {
                return;
            }

            var service = host.Services.GetService(serviceType);
            _appSettings = serviceType.GetProperty("Settings")?.GetValue(service);
        }
        catch
        {
            _appSettings = null;
        }
    }

    private T ReadAppSetting<T>(string name, T fallback)
    {
        ResolveAppSettings();
        if (_appSettings == null)
        {
            return fallback;
        }

        try
        {
            var prop = _appSettings.GetType().GetProperty(name);
            var value = prop?.GetValue(_appSettings);
            if (value is T typed)
            {
                return typed;
            }
        }
        catch
        {
            // ignored
        }
        return fallback;
    }

    #endregion
}
