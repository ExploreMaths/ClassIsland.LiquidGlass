using ClassIsland.LiquidGlass.Rendering.Dcomp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.LiquidGlass.Animation;
using ClassIsland.LiquidGlass.Models;
using ClassIsland.LiquidGlass.Interop;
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

    /// <summary>弹簧/投影超出布局边界的余量（DIP），交给交换链留白，避免过冲被裁掉。</summary>
    private const double SpringMarginDip = 64;
    private const double Overscan = 32;

    private readonly GlassSettings _settings;
    private readonly Window _window;
    private readonly LiquidWobble _wobble = new();
    private int _dirtyVersion;
    private DateTime _lastGeometryLog = DateTime.MinValue;
    private double _lastTextSyncGray = -1;
    private static readonly bool DemoWobble =
        Environment.GetEnvironmentVariable("LG_DEMO_WOBBLE") == "1";

    // 仅 E2E：模拟课前/课后倒计时那根逐帧缩短的进度条，每 30 秒从 100% 缩到 70% 再来，
    // 用来在 CI 上复现「倒计时期间内存涨到 1.4GiB」。
    private static readonly bool DemoShrink =
        Environment.GetEnvironmentVariable("LG_DEMO_SHRINK") == "1";

    private DateTime _shrinkStart;
    private bool geometryLoggedDemo;

    private DateTime _demoStart;
    private readonly GlassStyle _style = new();


    private ItemsControl? _itemsControl;
    private DispatcherTimer? _timer;

    private List<GlassRect> _rects = new();
    private PanelRect _panel;


    /// <summary>窗口物理比例（GetWindowRect ÷ TopLevel.Bounds）。TopLevel.RenderScaling
    /// 在岛窗口里返回 ≈1.0，拿它换算会把玻璃按 1.0 倍画、边框发糊。</summary>
    private float _windowPixelScale;
    // [LG-STAT] 埋点：每 2 秒一行，把「抓了多久一次、烘了几次、被拦了几次」摊开看。
    private int _statTicks;

    // 自动前景色（对应上游 Experiments 里的 Adaptive luminance glass）：
    // 每隔一段时间量一次玻璃背后背景的平均亮度，亮就黑字、暗就白字，中间灰阶过渡。
    private float _luminanceTarget = 0.5f;
    private float _luminanceCurrent = 0.5f;

    // 文字反色的「同帧门控」：亮度算出要翻档时先挂起，等 DComp 循环把带新参数的那一帧
    // Present 上屏（PresentedVersion ≥ 提交时的参数版本）之后，才在同一个 UI tick 里改文字，
    // 这样眼睛看到的是「这一帧玻璃的明暗」和「这一帧文字的颜色」同时变。
    private double _pendingGray = -1;
    private int _pendingAckVersion;
    private DateTime _pendingSince;

    // 主界面里有少数文本把颜色写成了本地值（例如「无作业日」和课表汇总），
    // 宿主切换前景色时不会带着它们走，这里单独记录并校正。
    private readonly List<(WeakReference<TextBlock> Target, IBrush? Original)> _patchedText = new();
    private DateTime _lastTextSync;
    // 上一次文本跟色时用的档位：档位一变就立刻重刷，不再等 2 秒节流（用户实测文字变色明显慢于画面）。

    // 宽度变化 / 文本重建时会新建 TextBlock，它们带的是宿主默认画刷（深色主题下就是白字），
    // 而兜底同步是 1 秒一次——这就是「主界面宽度一变，文本闪一下白色」。
    // 布局一稳定就立刻补色，不再等兜底节流。
    private bool _layoutTextDirty;
    private bool _syncingText;
    private double _appliedGray = -1;
    private object? _originalForeground;
    private object? _originalForegroundEnabled;
    private bool _foregroundSaved;

    // 全自适应（AdaptiveFull）：材质本身也跟着亮度走，这里存平滑后的当帧值。
    private double _dynBrightness;
    private double _dynContrast = 1;
    private double _dynBlur = 8;
    private double _dynSaturation = 1.5;
    private bool _dynInitialized;

    // 诊断用（LG_PERF=1 时每两秒打印一次绘制次数与平均耗时）
    internal static double PerfDrawMs;
    internal static int PerfDrawCount;
    private static readonly bool PerfEnabled = Environment.GetEnvironmentVariable("LG_PERF") == "1";
    private static long _perfLastTick;

    internal static void ReportPerf()
    {
        if (!PerfEnabled)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (now - _perfLastTick < 2000)
        {
            return;
        }

        _perfLastTick = now;
        var avg = PerfDrawMs / Math.Max(1, PerfDrawCount);
        Console.WriteLine($"[LG-PERF] bakes={PerfDrawCount} avg={avg:0.0}ms");
        Diagnostics.Log($"[LG-PERF] bakes={PerfDrawCount} avg={avg:0.0}ms");
        PerfDrawMs = 0;
        PerfDrawCount = 0;
    }
    private DateTime _lastTick;
    private DateTime _lastTickErrorLog;

    // 内存自救：宿主的 MemoryWatchDog 到 1.4GiB 会直接把进程杀掉（用户机器上实测被杀了 50 次）。
    // 在被杀之前先把能扔的图形缓存扔掉、强制回收一次，把峰值压回去。
    private DateTime _lastMemGuardCheck;
    private DateTime _lastMemGuardForce;
    private object? _appSettings;
    private bool _resolvedSettings;

    private static System.Reflection.PropertyInfo? _notificationPlayingProp;
    private static object? _notificationHost;
    private static bool _notifProbeLogged;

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

    /// <summary>2.0 只剩 DirectComposition 一条渲染路径，Skia 光栅化器已移除。
    /// 保留这两个属性只为兼容设置页/诊断的旧调用点。</summary>
    public bool IsSkiaAvailable => false;

    public string? ShaderError => LastCompositionError;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _itemsControl ??= FindItemsControl();

        if (CompositionEnabled())
        {
            StartDcomp();
        }

        _lastTick = DateTime.UtcNow;
        // 优先级必须是 Input 而不是 Render：挂在 Render 上的定时器会被宿主每帧重绘
        // （时钟/进度条/文本）饿住，实测设定 17ms 实际 70~90ms 才跑一拍，抓屏只剩 11~17 次/秒，
        // 这就是「背景明显慢半拍、拖影」的根因。改成 Input 后 tick 41~47 次/秒、抓屏 30~43 次/秒。
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Input, OnTick);
        _timer.Start();

        // 设置页改了预设或参数时，几何没变也要重新烘焙一次
        _settings.PropertyChanged += OnSettingsChanged;

        // 布局（宽度、行内容、模板重建）一变就标记，下一次 tick 立刻补色
        LayoutUpdated += OnLayoutUpdatedText;

        if (Environment.GetEnvironmentVariable("LG_DUMP_TEXT") == "1")
        {
            DispatcherTimer.RunOnce(DumpText, TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>诊断用：把主窗口里每条文字的颜色、透明度、可用状态打出来。</summary>
    private void DumpText()
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top == null)
            {
                Diagnostics.Log("文字导出：未取到窗口");
                return;
            }

            var count = 0;
            foreach (var tb in top.GetVisualDescendants().OfType<TextBlock>())
            {
                if (string.IsNullOrWhiteSpace(tb.Text))
                {
                    continue;
                }

                if (++count > 120)
                {
                    break;
                }

                var brush = tb.Foreground as ISolidColorBrush;
                var fg = brush == null ? "-" : $"#{brush.Color.A:X2}{brush.Color.R:X2}{brush.Color.G:X2}{brush.Color.B:X2}";
                var inherit = tb.Foreground == null ? "继承" : "本地";
                string where = "-";
                var tm = tb.TransformToVisual(this);
                if (tm != null)
                {
                    var tr = new Rect(0, 0, tb.Bounds.Width, tb.Bounds.Height).TransformToAABB(tm.Value);
                    where = $"({tr.X:F1},{tr.Y:F1}) {tr.Width:F1}×{tr.Height:F1}";
                }
                Diagnostics.Log($"文字 [{count}]「{tb.Text!.Trim()}」颜色={fg} {inherit} 透明度={tb.Opacity:0.00} 可用={(tb.IsEnabled ? "是" : "否")} 控件内={where} 父级={tb.Parent?.GetType().Name}");
            }

            Diagnostics.Log($"文字导出完成，共 {count} 条");
        }
        catch (Exception ex)
        {
            Diagnostics.Log("文字导出失败：" + ex.Message);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _settings.PropertyChanged -= OnSettingsChanged;
        _backdrop?.Dispose();
        _backdrop = null;
        _backdropTried = false;
        _timer?.Stop();
        _timer = null;
        RestoreForeground();
        RestorePatchedText();

        base.OnDetachedFromVisualTree(e);
    }

    private void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        MarkDirty();
    }

    /// <summary>标记玻璃需要重画，并记一次版本号（DComp 下几何/参数变化会直接转发给循环，这里只留一致性）。</summary>
    private void MarkDirty()
    {
        _dirtyVersion++;
        InvalidateVisual();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        try
        {
            OnTickCore(sender, e);
        }
        catch (Exception ex)
        {
            // 定时器在 UI 线程上跑：任何漏网异常都会变成未处理异常带走整个进程。
            // 吞掉并限频记录，宁可玻璃一时不刷新，不让 CI 闪退。
            if ((DateTime.UtcNow - _lastTickErrorLog).TotalSeconds > 5)
            {
                _lastTickErrorLog = DateTime.UtcNow;
                Diagnostics.Log($"OnTick 异常（已吞，防闪退）：{ex.GetType().Name} {ex.Message}");
            }
        }
    }

    /// <summary>
    /// 内存自救：工作集超过 1.1GiB 就清图形缓存并强制 GC，宁可贵一次几十毫秒，
    /// 也不要被宿主的 1.4GiB 看门狗直接杀掉（用户机器上一天被杀 50 次）。
    /// </summary>
    private void MemoryGuard()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastMemGuardCheck).TotalSeconds < 3)
        {
            return;
        }

        _lastMemGuardCheck = now;

        long workingSet;
        try
        {
            using var proc = System.Diagnostics.Process.GetCurrentProcess();
            proc.Refresh();
            workingSet = proc.WorkingSet64;
        }
        catch
        {
            return;
        }

        const long Threshold = 1100L * 1024 * 1024;
        if (workingSet < Threshold)
        {
            return;
        }

        if ((now - _lastMemGuardForce).TotalSeconds < 20)
        {
            return;
        }

        _lastMemGuardForce = now;
        var before = workingSet / 1048576;

        try
        {
            _backdrop?.TrimCaches();
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);
            GC.WaitForPendingFinalizers();
        }
        catch
        {
            // 自救失败也不能把进程带走
        }

        long after = before;
        try
        {
            using var proc = System.Diagnostics.Process.GetCurrentProcess();
            proc.Refresh();
            after = proc.WorkingSet64 / 1048576;
        }
        catch
        {
            // ignored
        }

        Diagnostics.Log($"[MEM] 工作集 {before}MB 超过 1.1GiB，已回收图形缓存并强制 GC → {after}MB");
    }

    private void OnTickCore(object? sender, EventArgs e)
    {
        MemoryGuard();

        if (_settings == null || !_settings.Enabled)
        {
            return;
        }

        _statTicks++;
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

        // 2.0 只有 DirectComposition 一条渲染路径：没有 backdrop 就不再画玻璃，
        // 失败原因记在 LastCompositionError，设置页会显示出来。
        if (_backdrop == null)
        {
            SetTickInterval(false, idle: true);
            return;
        }

        if (_backdrop.HasStopped)
        {
            Diagnostics.Log("[DComp] 帧循环已停（捕获排除未生效等），本次运行不再绘制玻璃");
            _backdrop.Dispose();
            _backdrop = null;
            SetTickInterval(false, idle: true);
            return;
        }

        var rects = MeasureRects();
        if (rects.Count == 0)
        {
            // 没有任何可见的行：把玻璃收起来，但保留低频巡检，等行重新出现再恢复。
            if (_rects.Count > 0)
            {
                _rects = rects;
                _backdrop.Hide();
                Diagnostics.Log("没有可见的行，玻璃隐藏");
            }

            SetTickInterval(false, idle: true);
            return;
        }

        // 自适应预设的模糊/饱和度全部来自亮度，DComp 路径没有旧抓屏管线，
        // 必须自己把亮度送进 StepAdaptive*，否则 _dynBlur 永远是初值。
        _backdrop.SettingsAdaptive = _settings.ActiveAdaptiveBackground || _settings.ActiveAdaptiveForeground;
        SyncNotificationForeground();
        StepForegroundFreeze();
        if (_settings.ActiveAdaptiveBackground || _settings.ActiveAdaptiveForeground)
        {
            StepAdaptiveForeground(dt);
            StepAdaptiveBackground(dt);
        }

        // 弹簧与预设无关：五个预设都走这一套，只在长度（X）上跟随
        rects = StepSpring(rects, now, dt);

        if (DemoShrink)
        {
            if (_shrinkStart == default)
            {
                _shrinkStart = now;
            }

            var tDemo = (now - _shrinkStart).TotalSeconds % 30.0;
            var kDemo = 1.0 - tDemo / 30.0 * 0.30;
            var panelDemo = Union(rects);
            var shrunk = new List<GlassRect>(rects.Count);
            foreach (var r in rects)
            {
                shrunk.Add(new GlassRect(r.X, r.Y, Math.Max(40, r.Width * kDemo), r.Height,
                    r.Radius, r.Opacity));
            }

            if (!geometryLoggedDemo)
            {
                geometryLoggedDemo = true;
                Diagnostics.Log($"[DEMO] 倒计时收缩压测开启，基准面板 {panelDemo.Width:0}×{panelDemo.Height:0}");
            }

            rects = shrunk;
        }

        _rects = rects;
        var ver = ForwardToBackdrop(rects);
        // 新参数已经提交进循环：把版本号记到挂起的文字反色上，等它上屏再翻
        if (_pendingGray >= 0 && _pendingAckVersion <= 0 && ver > 0)
        {
            _pendingAckVersion = ver;
        }

        ApplyPendingForegroundIfPresented();
        SyncTextForeground();

        // 有挂起的文字反色时要逐帧盯 Present 回执，不能退到 250ms 的巡检节奏；
        // 弹簧没停之前也必须是 16ms，否则一步跨几十毫秒，晃动会被抽成几帧的台阶。
        var springing = !_wobble.IsIdle;
        SetTickInterval(springing, idle: _pendingGray < 0 && !springing);
    }

    /// <summary>动画期间按 60fps 走，其余时间按「截取帧率」巡检，避免空转。</summary>
    private void SetTickInterval(bool animating, bool idle = false)
    {
        if (_timer == null)
        {
            return;
        }

        // 有挂起的文字反色时按 8ms 跑，等 Present 回执的窗口越短越好
        // idle：没有可见行时的低频巡检，只用来等行重新出现
        var want = _pendingGray >= 0
            ? 8.0
            : idle
                // 自适应前景要在背景变暗/变亮后尽快翻档：空闲巡检不能压到 250ms，
                // 否则采样点稀疏，倒计时结束后文字要等两三拍才反色。
                ? (_settings.ActiveAdaptiveForeground ? 100.0 : 250.0)
                : animating
                    ? 16.0
                    : 1000.0 / Math.Clamp(_settings.CaptureFrameRate, 1, 120);
        if (Math.Abs(_timer.Interval.TotalMilliseconds - want) > 1)
        {
            _timer.Interval = TimeSpan.FromMilliseconds(want);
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

        var dumpGeom = Environment.GetEnvironmentVariable("LG_DUMP_GEOM") == "1";
        foreach (var container in items.GetRealizedContainers())
        {
            if (!container.IsEffectivelyVisible || container.Bounds.Width < 1 || container.Bounds.Height < 1)
            {
                continue;
            }

            if (dumpGeom)
            {
                var cm = container.TransformToVisual(this);
                var cr = new Rect(0, 0, container.Bounds.Width, container.Bounds.Height)
                    .TransformToAABB(cm ?? default);
                Diagnostics.Log($"[GEOM] 行容器 {container.GetType().Name} 局部=({container.Bounds.X:F1},{container.Bounds.Y:F1}) {container.Bounds.Width:F1}×{container.Bounds.Height:F1} 控件内=({cr.X:F1},{cr.Y:F1}) {cr.Width:F1}×{cr.Height:F1}");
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
                if (dumpGeom)
                {
                    var bm = border.TransformToVisual(this);
                    var br = new Rect(0, 0, border.Bounds.Width, border.Bounds.Height)
                        .TransformToAABB(bm ?? default);
                    Diagnostics.Log($"[GEOM]   行底边框 局部=({border.Bounds.X:F1},{border.Bounds.Y:F1}) {border.Bounds.Width:F1}×{border.Bounds.Height:F1} 控件内=({br.X:F1},{br.Y:F1}) {br.Width:F1}×{br.Height:F1} 透明度={RowOpacity(border):0.00} 背景={border.Background}");
                }
                if (!border.IsEffectivelyVisible || border.Bounds.Width < 8 || border.Bounds.Height < 4)
                {
                    continue;
                }

                // 主题里有些行（例如只放文字的副行）虽然有 line-background 边框，但界面把它整体设成全透明，
                // 并没有可见的岛屿。透明度可能写在边框上，也可能写在外层容器甚至行元素上，
                // 因此按祖先链累乘后的实际不透明度判断；只看边框自身会把看不见的行也算进来，
                // 多行合并后玻璃就会被撑大或整体下移。全透明的行不产生岛。
                var visualOpacity = RowOpacity(border);
                if (visualOpacity < 0.02)
                {
                    continue;
                }

                // 玻璃的透明度不跟岛的「背景不透明度」走，也不乘行自己的「不透明度」——
                // 岛只要有背景（BackgroundOpacity > 0）就整块显示满不透明的玻璃，BackgroundOpacity=0
                // 就没有岛，整行不出玻璃。岛那层半透明底色已经被本插件置空，玻璃再乘一次 0.5
                // 只会和背后没折射过的桌面混叠，把折射、色散全冲淡。
                var islandOpacity = Math.Clamp(border.Opacity, 0.0, 1.0);
                if (islandOpacity <= 0.001)
                {
                    continue;
                }

                // 悬浮淡出（IsLineFaded 把 MainWindowLine 的 Opacity 打到 0.05）仍要跟着玻璃走；
                // 整条链里还含岛 α 与行不透明度设置，先除回去，只留淡出与窗口级不透明度。
                var rowSettingOpacity = ReadRowSettingOpacity(container);
                var fade = visualOpacity / Math.Max(islandOpacity * rowSettingOpacity, 0.000001);
                var alpha = Math.Clamp(fade, 0.0, 1.0);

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
                shapes.Add(new GlassRect(shape.X, shape.Y, shape.Width, shape.Height, radius, alpha));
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
            list.Add(new GlassRect(rect.X, rect.Y, rect.Width, rect.Height, radius));
        }

        // 合并成整岛只看真的会画出来的行；Opacity=0 的行没有岛，不能把它也并进来撑大玻璃
        var visible = list.FindAll(r => r.Opacity >= 0.02);
        if (visible.Count == 0)
        {
            return new List<GlassRect>();
        }

        if (!separated && visible.Count > 1)
        {
            var union = Union(visible);
            var unionOpacity = visible.Max(r => r.Opacity);
            return new List<GlassRect>
            {
                new(union.X, union.Y, union.Width, union.Height, radius, unionOpacity)
            };
        }

        return visible;
    }

    /// <summary>
    /// 这一行实际的不透明度：沿祖先链一直乘到窗口本身（包含玻璃控件自身与主窗口的 Opacity）。
    /// 主界面在鼠标悬浮时会整体/逐行淡掉，玻璃是独立的分层窗口，不跟着乘就会「文字淡了、玻璃还在」。
    /// </summary>
    private double RowOpacity(Visual visual)
    {
        var opacity = 1.0;
        Visual? current = visual;
        while (current != null)
        {
            opacity *= current.Opacity;
            if (opacity < 0.002)
            {
                return 0;
            }

            current = current.GetVisualParent();
        }

        return Math.Clamp(opacity, 0.0, 1.0);
    }

    /// <summary>
    /// 这一行自己在「行设置」里设的不透明度（MainWindowLineSettings/ComponentSettings.Opacity）。
    /// 它只决定这一行看不看得见，不参与玻璃的透明度计算；取不到时按 1 处理。
    /// </summary>
    private static double ReadRowSettingOpacity(Control container)
    {
        var context = container.DataContext;
        if (context == null)
        {
            return 1.0;
        }

        try
        {
            var property = context.GetType().GetProperty("Opacity");
            if (property?.GetValue(context) is double value)
            {
                return Math.Clamp(value, 0.0, 1.0);
            }
        }
        catch
        {
            // ignored
        }

        return 1.0;
    }

    /// <summary>
    /// 记录玻璃实际使用的矩形与绘制面范围，用于定位"玻璃与文字错位"。
    /// 节流到每秒一条，避免逐帧刷屏。
    /// </summary>
    private void LogGeometry(List<GlassRect> rects)
    {
        var now = DateTime.Now;
        if ((now - _lastGeometryLog).TotalSeconds < 1)
        {
            return;
        }

        _lastGeometryLog = now;
        var builder = new StringBuilder();
        foreach (var rect in rects)
        {
            builder.Append($"({rect.X:F0},{rect.Y:F0}) {rect.Width:F0}×{rect.Height:F0}；");
        }

        var parentBounds = (Parent as Visual)?.Bounds ?? default;
        Diagnostics.Log(
            $"玻璃范围 位置=({Bounds.X:F0},{Bounds.Y:F0}) 尺寸={Bounds.Width:F0}×{Bounds.Height:F0} " +
            $"父级={parentBounds.Width:F0}×{parentBounds.Height:F0} 各行矩形={builder.ToString().TrimEnd('；')}");
    }

    private static PanelRect Union(List<GlassRect> rects)
    {
        var minX = rects.Min(r => r.X);
        var minY = rects.Min(r => r.Y);
        var maxX = rects.Max(r => r.X + r.Width);
        var maxY = rects.Max(r => r.Y + r.Height);
        return new PanelRect(minX, minY, maxX - minX, maxY - minY);
    }

    /// <summary>
    /// 推进一次弹簧，并把「弹簧当前长度」应用到玻璃带上。两个渲染路径共用，
    /// 与预设无关：transparent / surface / adaptive / adaptivefull / custom 都有。
    /// <para>
    /// 只跟随长度（X）：主界面变长变短时玻璃先慢半拍、再带着一次过冲弹回，
    /// 组件突然出现的那一下就是「被拉长」的感觉。高度不跟弹簧——增删行时岛屿会在窗内
    /// 重新居中，整块纵向缩放会把玻璃画到行外面去（Issue #1 Bug 1 那个「瞬移半高」）。
    /// </para>
    /// </summary>
    private List<GlassRect> StepSpring(List<GlassRect> rects, DateTime now, double dt)
    {
        _wobble.Stiffness = Math.Clamp(_settings.WobbleFrequency, 0.5, 12);
        _wobble.Damping = Math.Clamp(_settings.WobbleDamping, 0.05, 1.5);

        var panel = Union(rects);
        if (DemoWobble)
        {
            // 仅用于录制/压测：把面板目标宽度阶跃拉动，复现「行里多/少了一个组件」
            if (_demoStart == default)
            {
                _demoStart = now;
            }

            var t = (now - _demoStart).TotalSeconds;
            var k = (int)(t / 2.4) % 2 == 0 ? 1.22 : 1.0;
            panel = new PanelRect(panel.X, panel.Y, Math.Max(80, panel.Width * k), panel.Height);
        }

        _wobble.SetTarget(panel.Width, panel.Height, dt);
        _wobble.Step(dt);
        _panel = panel;

        return ApplySpringWidth(rects, panel);
    }

    private List<GlassRect> ApplySpringWidth(List<GlassRect> rects, PanelRect panel)
    {
        var strength = Math.Clamp(_settings.WobbleStrength, 0, 3);
        if (strength <= 0.001 || panel.Width <= 0)
        {
            return rects;
        }

        var factor = (panel.Width + (_wobble.Width - panel.Width) * strength) / panel.Width;
        // 上限卡在交换链留白能装下的比例：玻璃比布局宽出去的那一截会被窗口边缘裁掉，
        // 所以「过冲」最多只能到 margin 用满为止；收窄方向没有裁切问题，留 0.5 的余量。
        var headroom = SpringMarginDip * 2.0 / panel.Width;
        factor = Math.Clamp(factor, Math.Max(0.5, 1.0 - headroom), Math.Min(1.6, 1.0 + headroom));
        if (Math.Abs(factor - 1) < 0.0005)
        {
            return rects;
        }

        // 以面板中心为锚点缩放：岛在窗口里是居中的，变长时左右同时长出去才像「被拉开」
        var centerX = panel.X + panel.Width / 2;
        var result = new List<GlassRect>(rects.Count);
        foreach (var r in rects)
        {
            var w = r.Width * factor;
            var cx = centerX + (r.X + r.Width / 2 - centerX) * factor;
            result.Add(new GlassRect(cx - w / 2, r.Y, w, r.Height,
                Math.Min(r.Radius, Math.Min(w, r.Height) / 2), r.Opacity));
        }

        return result;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        // 2.0 起玻璃全部由 DirectComposition 的分层窗口绘制，这里保持全透明，
        // 让下面的背景窗口透上来；旧的 Skia 烘焙贴图路径已经移除。
    }

    /// <summary>
    /// 提醒是否正在播放。提醒主机具体类（ClassIsland.Services.NotificationHostService）的
    /// IsNotificationsPlaying 是 public，接口上却是 internal——反射读取，任何一步失败都视为无提醒。
    /// </summary>
    private static bool IsNotificationPlaying()
    {
        try
        {
            if (_notificationHost == null)
            {
                var host = ClassIsland.Shared.IAppHost.Host;
                if (host == null)
                {
                    return false;
                }

                // 关键：提醒服务在 DI 里是按接口注册的
                // （AddSingleton<INotificationHostService, NotificationHostService>），
                // 拿实现类型去 GetService 永远是 null。之前就是这样：_notificationHost 一直为空、
                // 属性缓存却被填上，之后每次 GetValue(null) 抛 TargetException 被吞掉，
                // IsNotificationsPlaying 恒为 false —— 提醒期间文本照样被自适应刷色。
                var serviceType = AppDomain.CurrentDomain.GetAssemblies()
                    .Select(a =>
                    {
                        try
                        {
                            return a.GetType("ClassIsland.Core.Abstractions.Services.INotificationHostService");
                        }
                        catch
                        {
                            return null;
                        }
                    })
                    .FirstOrDefault(t => t != null);

                var services = host.Services;
                object? svc = null;
                if (serviceType != null && services != null)
                {
                    svc = services.GetService(serviceType);
                }

                if (!_notifProbeLogged)
                {
                    _notifProbeLogged = true;
                    var registered = "无法枚举";
                    try
                    {
                        var f = services?.GetType().GetField("_realizedServices",
                                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                                ?? services?.GetType().GetField("_services",
                                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        if (f?.GetValue(services) is System.Collections.IDictionary dict)
                        {
                            var names = new List<string>();
                            foreach (var k in dict.Keys)
                            {
                                names.Add(k is Type ty ? ty.FullName ?? ty.Name : k?.ToString() ?? "?");
                            }

                            registered = string.Join(" | ", names.Take(60));
                        }
                    }
                    catch (Exception ex)
                    {
                        registered = "枚举异常 " + ex.GetType().Name;
                    }

                    Diagnostics.Log($"提醒探测：svcType={serviceType?.FullName ?? "未找到"} svc={(svc != null)} " +
                                    $"services={services?.GetType().FullName ?? "null"} 已注册=[{registered}]");
                }

                if (svc == null)
                {
                    return false;
                }

                _notificationHost = svc;
                _notificationPlayingProp = serviceType?.GetProperty("IsNotificationsPlaying")
                                           ?? svc.GetType().GetProperty("IsNotificationsPlaying");
            }

            return _notificationPlayingProp?.GetValue(_notificationHost) is true;
        }
        catch
        {
            return false;
        }
    }

    private bool _notificationPlaying;
    private long _lastNotifProbe;

    /// <summary>提醒开始的时刻。冻结只在波纹动画那一段生效，见 <see cref="ForegroundFrozen"/>。</summary>
    private DateTime _notificationStartedAt = DateTime.MinValue;

    /// <summary>
    /// 主题色遮罩（波纹）铺开期间冻结文字取色：这段时间一律回到宿主原生画刷，不写任何颜色。
    /// <para>
    /// 遮罩铺开时宿主会把 <c>GridContentRoot</c> 的 Opacity 压到 0，画面上只剩遮罩自己的文字，
    /// 它用的是 <c>TextOnAccentFillColorPrimaryBrush</c>（主题色上的对比色，浅色主题就是白字），
    /// 本来就是对的；而收拢过程中遮罩文字和岛上的行会同时可见，
    /// 这时「整岛一个颜色」必然有一种是错的——遮罩上的字必须白，岛上的行必须跟着背景自适应。
    /// 所以这里既不改遮罩里的文字、也不在遮罩期间改岛上的文字，颜色各归各的。
    /// </para>
    /// </summary>
    private bool ForegroundFrozen => false;

    /// <summary>主题色遮罩当前是否铺开（波纹/整岛刷色）。铺开期间文字一律用宿主原生画刷。</summary>
    private bool _maskOpen;

    /// <summary>
    /// 遮罩开合只做一件事：铺开时把之前写过的文字颜色全部还原（含宿主的前景色设置），
    /// 收回时清掉档位缓存，让自适应在下一帧重新判定。
    /// <para>
    /// 绝不能按「主题色上的对比色」整岛刷一遍：遮罩收拢时遮罩文字和岛上行同时可见，
    /// 统一刷黑会把遮罩上的白字刷成黑（压深蓝糊掉），统一刷白会把亮壁纸上的行刷成白（看不见）。
    /// </para>
    /// </summary>
    private void SetMaskOpen(bool open)
    {
        if (open == _maskOpen) return;
        _maskOpen = open;

        // 岛上的行始终按背景自适应（波纹期间也一样），只是遮罩自己的字永远跳过。
        // 之前这里把颜色还原成宿主原生画刷，深色壁纸下就等于强制黑字——用户实测中暗底波纹期间整行变黑。
        // 现在开合只记日志：档位、已打过的文字颜色都不动，遮罩收回时自然就还是自适应那一档。
        // 开合各强制刷一次：铺开时压在遮罩上的行要立刻翻成对比色，收回时要立刻回自适应
        _lastTextSync = DateTime.MinValue;
        _lastTextSyncGray = -1;
        Diagnostics.Log(open
            ? "主题色遮罩：铺开（遮罩上的行用对比色，其余仍自适应）"
            : "主题色遮罩：收回（岛上文字回自适应）");
    }

    private long _lastMaskProbe;
    private bool _maskActive;
    /// <summary>遮罩矩形（控件坐标）。非空表示有文字压在主题色上，要用对比色。</summary>
    private Rect _maskRect;
    private int _maskLogged;

    /// <summary>
    /// 整岛是否真的被刷成了主题色（波纹/提醒的斜切遮罩正在铺开）。
    /// 只有这种情况才该用「主题色上的对比色」；准备上课 120 秒倒计时、下课倒计时那类
    /// 只是普通玻璃行 + 一根进度条，文字必须照常按背景亮度自适应。
    /// </summary>
    private bool AccentMaskActive()
    {
        var now = Environment.TickCount64;
        if (now - _lastMaskProbe < 80) return _maskActive;
        _lastMaskProbe = now;

        var active = false;
        var maskRect = default(Rect);
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top != null)
            {
                foreach (var v in top.GetVisualDescendants())
                {
                    if (v.GetType().Name != "SlantedMaskControl") continue;
                    if (v is not Control c || !c.IsVisible || c.Bounds.Height < 8) continue;
                    var op = v.GetType().GetProperty("IsOpened")?.GetValue(v);
                    if (op is not true) continue;
                    active = true;
                    // 遮罩自身的矩形（换算到本控件坐标）：落在里面的文字要用主题色上的对比色，
                    // 露在玻璃上的行仍然按背景亮度自适应——波纹收拢时两者同屏，不能整岛一个颜色。
                    var m = c.TransformToVisual(this);
                    if (m != null)
                    {
                        maskRect = new Rect(0, 0, c.Bounds.Width, c.Bounds.Height).TransformToAABB(m.Value);
                    }
                    break;
                }
            }
        }
        catch
        {
            active = false;
        }

        _maskRect = active ? maskRect : default;

        if (active != _maskActive && _maskLogged++ < 40)
        {
            Diagnostics.Log($"主题色遮罩：{(active ? "铺开中（文字用对比色）" : "已收回（文字回自适应）")}");
        }

        _maskActive = active;
        return active;
    }

    /// <summary>
    /// 波纹提醒期间把宿主前景色还原成原生值，结束后再交还给背景亮度自适应。
    /// （Issue #1 Bug 2：波纹特效把整个主界面刷成主题色，文字该用宿主主题自己的对比色；
    /// 自适应若还按着玻璃背后的壁纸亮度强制黑/白，浅色主题下黑字直接糊掉。
    /// 旧做法只是在 UpdateLuminance 里冻结亮度目标，提醒前已经被强制的颜色不会还原。）
    /// </summary>
    private void SyncNotificationForeground()
    {
        // 每 tick（16ms）反射一次 IsNotificationsPlaying 太贵，100ms 一次足够。
        var probeAt = Environment.TickCount64;
        if (probeAt - _lastNotifProbe < 100)
        {
            return;
        }

        _lastNotifProbe = probeAt;
        var playing = IsNotificationPlaying();
        if (playing == _notificationPlaying)
        {
            // 遮罩铺开/收回都在这里切状态：铺开时把文字还给宿主原生画刷，收回时重新交还自适应。
            if (playing && AccentMaskActive() != _maskOpen)
            {
                SetMaskOpen(AccentMaskActive());
            }
            return;
        }

        _notificationPlaying = playing;
        if (playing)
        {
            _notificationStartedAt = DateTime.UtcNow;
            _freezeLifted = false;
            _pendingGray = -1;
            _pendingAckVersion = 0;
            // 波纹/倒计时都一样：提醒本身不改文字颜色。
            // 遮罩铺开就交给宿主原生画刷（遮罩上的字由它自己的对比色画），
            // 没收遮罩就继续按玻璃背后的背景亮度自适应。
            SetMaskOpen(AccentMaskActive());
            _appliedGray = -1;
            Diagnostics.Log(AccentMaskActive()
                ? "提醒开始：遮罩铺开，文字交还宿主原生画刷"
                : "提醒开始：无遮罩，文字继续按背景自适应");
        }
        else
        {
            // 提醒结束：遮罩已收回，重新测量背景亮度并按需写回自适应前景色
            SetMaskOpen(AccentMaskActive());
            _appliedGray = -1;
            _freezeLifted = false;
            Diagnostics.Log("波纹提醒结束：恢复自适应前景色");
        }
    }

    /// <summary>
    /// 主题色上的对比色档位：1=白字，0=黑字。
    /// 取宿主自己的 <c>TextOnAccentFillColorPrimaryBrush</c>（遮罩正文用的就是这个），
    /// 拿不到就按遮罩底色 <c>AccentFillColorDefaultBrush</c> 的亮度反推，再不行按深色遮罩给白字。
    /// </summary>
    private static double AccentForegroundTier()
    {
        try
        {
            var app = Application.Current;
            if (app != null &&
                app.TryGetResource("TextOnAccentFillColorPrimaryBrush", out var onAccent) &&
                onAccent is ISolidColorBrush fg)
            {
                var c = fg.Color;
                var lum = (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
                return lum >= 0.5 ? 1.0 : 0.0;
            }

            if (app != null &&
                app.TryGetResource("AccentFillColorDefaultBrush", out var accent) &&
                accent is ISolidColorBrush bg)
            {
                var c = bg.Color;
                var lum = (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
                return lum >= 0.5 ? 0.0 : 1.0;
            }
        }
        catch
        {
            // 资源拿不到就走兜底
        }

        return 1.0;
    }

    /// <summary>
    /// 冻结窗口过去、但提醒还在放（长时间倒计时就是这种）时，把自适应前景色重新接回来：
    /// 先作废亮度缓存逼一次重新测量，再放开文本刷新的节流，让第一帧就把文字翻对。
    /// </summary>
    private void StepForegroundFreeze()
    {
        if (ForegroundFrozen)
        {
            _freezeLifted = false;
            return;
        }

        if (_freezeLifted)
        {
            return;
        }

        _freezeLifted = true;
        if (!_notificationPlaying)
        {
            return;
        }

        _lastTextSync = DateTime.MinValue;
        Diagnostics.Log("提醒冻结窗口结束（提醒仍在播放）：恢复自适应前景色");
    }

    private bool _freezeLifted = true;

    /// <summary>把亮度平滑成灰度前景色写回宿主设置（约 1 秒到位，和上游 tween(1000) 接近）。</summary>
    private void StepAdaptiveForeground(double dt)
    {
        if (!_settings.ActiveAdaptiveForeground || ForegroundFrozen)
        {
            return;
        }

        // 仅 E2E 用：合成亮度阶跃（0.08↔0.95，1.5s 一换），用来确定性地验证「文字反色同帧」
        if (Environment.GetEnvironmentVariable("LG_FAKE_LUM_SWING") == "1" && _backdrop != null)
        {
            _luminanceTarget = (Environment.TickCount64 / 1500) % 2 == 0 ? 0.08f : 0.95f;
        }

        // 平滑只喂材质（Adaptive Full 的 brightness/contrast/blur）；文字取色用本帧原始采样，
        // 否则「画面当帧就换了、文字还要滑 0.3s 才到位」，肉眼就是文字比画面慢一拍。
        var before = _luminanceCurrent;
        _luminanceCurrent += (_luminanceTarget - _luminanceCurrent) * (float)Math.Min(1.0, dt / 0.3);
        if (Environment.GetEnvironmentVariable("LG_DIAG") == "1" &&
            Math.Abs(_luminanceTarget - before) > 0.05)
        {
            Diagnostics.Log($"[SYNC] 亮度目标={_luminanceTarget:F3} 平滑={_luminanceCurrent:F3}（原 {before:F3}）");
        }

        var lum = _luminanceTarget;

        // 只取两档：暗 → 纯白，亮 → 纯黑，不经过中间灰阶。
        // 阈值带迟滞：已经白字的，要到明显变亮才转黑；已经黑字的，要到明显变暗才转白。
        // 否则背景亮度恰好在边界附近时会来回闪。
        const float ToWhite = 0.42f;
        const float ToBlack = 0.60f;

        // 首次判定直接按暗阈值二分，避免启动瞬间先白一下再翻黑
        var wasWhite = _appliedGray >= 0 ? _appliedGray >= 0.5 : lum <= ToWhite;
        double level;
        if (wasWhite)
        {
            level = lum >= ToBlack ? 0.0 : 1.0;
        }
        else
        {
            level = lum <= ToWhite ? 1.0 : 0.0;
        }

        if (Math.Abs(level - _appliedGray) < 0.001)
        {
            // 已经是对的档位：撤销没落地的挂起
            _pendingGray = -1;
            _pendingAckVersion = 0;
            return;
        }

        // 只有材质会随亮度变（Adaptive Full）时才需要等新玻璃帧上屏，
        // 材质固定的档（默认 Adaptive / Transparent 等）等不到任何画面变化，直接落地。
        if (_backdrop == null || !_settings.ActiveAdaptiveBackground)
        {
            ApplyForegroundLevel(level);
            return;
        }

        if (Math.Abs(_pendingGray - level) > 0.001)
        {
            _pendingGray = level;
            _pendingAckVersion = 0;     // ForwardToBackdrop 提交后填真实版本号
            _pendingSince = DateTime.UtcNow;
        }
    }

    /// <summary>把文字真正翻到某一档（写宿主前景色 + 记录档位，SyncTextForeground 随之重刷）。</summary>
    private void ApplyForegroundLevel(double level)
    {
        _pendingGray = -1;
        _pendingAckVersion = 0;

        try
        {
            if (!_foregroundSaved)
            {
                _originalForeground = ReadAppSetting<object?>("CustomForegroundColor", null);
                _originalForegroundEnabled = ReadAppSetting<object?>("IsCustomForegroundColorEnabled", null);
                _foregroundSaved = true;
            }

            _appliedGray = level;
            LogAdaptive(level);
            // 先直接刷看得见的文本（快路径，不等宿主重绑样式），再写宿主设置：
            // 宿主的 CustomForegroundColor 是把 TextFillColor*Brush 这套资源整体换色，
            // 天气图标（PathIcon）、课表里的分隔线（Border 背景）、「距上课还剩…秒」这些
            // 不是 TextBlock 的元素只有走这套资源才会跟着反色——只刷 TextBlock 会把它们漏掉。
            // 遮罩里的字用的是 TextOnAccentFillColorPrimaryBrush，不在这套资源里，不会被牵连。
            SyncTextForeground();

            var v = (byte)Math.Round(level * 255);
            WriteAppSetting("CustomForegroundColor", Avalonia.Media.Color.FromRgb(v, v, v));
            WriteAppSetting("IsCustomForegroundColorEnabled", true);
        }
        catch
        {
            // 宿主设置拿不到就算了，不影响玻璃本身
        }
    }

    /// <summary>
    /// 挂起的文字反色：等带新参数的玻璃帧真正上屏后再落地。
    /// 超时 50ms（≈3 帧）兜底：循环真卡住时也不能让文字永远不变。
    /// </summary>
    private void ApplyPendingForegroundIfPresented()
    {
        if (_pendingGray < 0)
        {
            return;
        }

        var waited = (DateTime.UtcNow - _pendingSince).TotalMilliseconds;
        if (_backdrop != null && _pendingAckVersion > 0 &&
            _backdrop.PresentedVersion < _pendingAckVersion &&
            waited < 50)
        {
            return;
        }

        if (_backdrop != null)
        {
            Diagnostics.Log($"[SYNC] 文字反色→{(_pendingGray >= 0.5 ? "白" : "黑")} " +
                            $"挂起 {waited:F0}ms 玻璃版本 v={_pendingAckVersion} 已上屏={_backdrop.PresentedVersion}");
        }

        ApplyForegroundLevel(_pendingGray);
    }

    /// <summary>
    /// 让主界面里颜色写死的文本跟随当前前景色。只处理灰阶颜色，
    /// 彩色文字（倒计时绿字、标签白字）保持原样。
    /// </summary>
    /// <summary>布局发生变化（宽度变化、文本重建）时，下一个 tick 必须重扫文本并补色。</summary>
    private void OnLayoutUpdatedText(object? sender, EventArgs e)
    {
        if (_syncingText)
        {
            return;
        }

        _layoutTextDirty = true;
    }

    private void SyncTextForeground()
    {
        if (!_settings.ActiveAdaptiveForeground)
        {
            RestorePatchedText();
            return;
        }

        if (ForegroundFrozen)
        {
            return;
        }

        if (_appliedGray < 0)
        {
            return;
        }

        var now = DateTime.UtcNow;
        // 档位切换（黑↔白）必须立刻跟：之前统一 2 秒节流，背景明暗一跳，
        // 玻璃画面当帧就换了，文字却要等到下一次节流点，最多滞后 2 秒。
        // 布局一变（宽度变化、文本重建）也要立刻补一次：新建的 TextBlock 带的是宿主默认画刷，
        // 等 1 秒兜底就会看到「宽度一变文本闪一下白色」。
        var grayChanged = Math.Abs(_appliedGray - _lastTextSyncGray) > 0.001;
        var layoutDirty = _layoutTextDirty;
        _layoutTextDirty = false;
        if (!grayChanged && !layoutDirty && (now - _lastTextSync).TotalSeconds < 1)
        {
            return;
        }

        _lastTextSync = now;
        _lastTextSyncGray = _appliedGray;

        if (grayChanged)
        {
            Diagnostics.Log($"文本跟色（档位切换）灰度={_appliedGray:0.000}");
        }

        var top = TopLevel.GetTopLevel(this);
        if (top == null)
        {
            return;
        }

        var wantWhite = _appliedGray >= 0.5;
        var adaptiveTarget = wantWhite ? Colors.White : Colors.Black;
        var adaptiveLum = wantWhite ? 1.0 : 0.0;

        // 遮罩铺开时，压在主题色上的字要用对比色，和遮罩里的「即将上课/上课」一致
        var maskRect = _maskRect;
        var hasMask = maskRect.Width > 1 && maskRect.Height > 1;

        var repainted = 0;
        _syncingText = true;
        try
        {
            foreach (var tb in top.GetVisualDescendants().OfType<TextBlock>())
            {
                // 遮罩（波纹）里的字用自己的对比色，不参与背景自适应
                if (IsInsideAccentMask(tb))
                {
                    continue;
                }

                if (tb.Foreground is not ISolidColorBrush brush)
                {
                    LogTextSkip(tb, "非纯色画刷");
                    continue;
                }

                var c = brush.Color;
                if (c.A == 0)
                {
                    continue;
                }

                // 有彩色倾向的保持不动
                var max = Math.Max(c.R, Math.Max(c.G, c.B));
                var min = Math.Min(c.R, Math.Min(c.G, c.B));
                if (max - min > 24)
                {
                    continue;
                }

                // 容差不能放大：0.35 会把 CI 的次级文字（约 0.65 的灰）判成「已经够白了」而不改，
                // 深色壁纸下那行就一直是深灰压深灰（实测「距离中考还有 554天」那行看不见）。
                // 只要不是纯黑/纯白，就按档位压到端点，保证可读。
                var onMask = false;
                if (hasMask)
                {
                    var tm = tb.TransformToVisual(this);
                    if (tm != null)
                    {
                        var r = new Rect(0, 0, tb.Bounds.Width, tb.Bounds.Height).TransformToAABB(tm.Value);
                        // 用相交而不是中心点：遮罩下沿那道半透明斜切扫过第二行时，
                        // 只要有一块面积压在蓝色上，这一行也要翻成对比色，否则就是黑字压蓝。
                        onMask = r.Intersects(maskRect);
                    }
                }

                var target = onMask ? AccentContrastColor() : adaptiveTarget;
                var targetLum = onMask ? (IsLightColor(target) ? 0.0 : 1.0) : adaptiveLum;

                var lum = (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

                // 抓「闪白」：档位要黑字，这块文本却是白的 —— 说明它刚被宿主重建、
                // 换回了默认画刷，我们这一帧才补回来，中间那几帧肉眼就是闪一下白。
                // 只记是谁，不改行为；用户报的这个 bug 不是每次都能复现，靠这条日志抓现行。
                if (!wantWhite && !onMask && lum > 0.85 && c.A >= 200)
                {
                    LogWhiteFlash(tb);
                }

                if (Math.Abs(lum - targetLum) < 0.12 && c.A >= 240)
                {
                    continue;
                }

                // 彩色胶囊上的白字不能跟着背景亮度走：「明天」「生信语体化道英数」这些是画在
                // 自己的色块上的，色块颜色跟玻璃外面的明暗没关系。硬改成黑字就变成
                // 「黑字压蓝绿胶囊」（用户实测截图），所以祖先链上有饱和背景色就直接跳过。
                if (HasChromaticSurface(tb))
                {
                    LogTextSkip(tb, "彩色底");
                    continue;
                }

                RememberText(tb, tb.Foreground);
                // alpha 也拉满：半透明的次级文字压在深色背景上同样看不见
                tb.Foreground = new SolidColorBrush(Color.FromRgb(target.R, target.G, target.B));
                repainted++;
            }
        }
        finally
        {
            _syncingText = false;
        }

        if (layoutDirty && !grayChanged && repainted > 0)
        {
            Diagnostics.Log($"[TEXT] 布局变化后补色 {repainted} 个文本（原来要等 1 秒兜底）");
        }
    }

    private DateTime _lastWhiteFlashLog;

    /// <summary>档位要黑字却遇到白字时记一条（限频 500ms），用于定位「宽度变化时闪白」到底是哪块文本。</summary>
    private void LogWhiteFlash(TextBlock tb)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastWhiteFlashLog).TotalMilliseconds < 500)
        {
            return;
        }

        _lastWhiteFlashLog = now;
        var chain = new List<string>();
        Visual? node = tb;
        for (var i = 0; i < 5 && node != null; i++)
        {
            var name = node is StyledElement se && !string.IsNullOrEmpty(se.Name) ? $"#{se.Name}" : string.Empty;
            chain.Add(node.GetType().Name + name);
            node = node.GetVisualParent();
        }

        Diagnostics.Log($"[TEXT] 抓到白字（档位要黑）：\"{tb.Text}\" 类={string.Join(">", tb.Classes)} 祖先={string.Join("<", chain)}");
    }

    /// <summary>
    /// 主题色上应该用的对比色（遮罩里的「即将上课」「上课」就是这个颜色）。
    /// 取宿主的 <c>TextOnAccentFillColorPrimaryBrush</c>，与遮罩内文字完全一致；取不到就退回白。
    /// </summary>
    private Color AccentContrastColor()
    {
        try
        {
            if (this.TryFindResource("TextOnAccentFillColorPrimaryBrush", out var res) && res is ISolidColorBrush sb)
            {
                return sb.Color;
            }
        }
        catch
        {
            // ignored
        }

        return Colors.White;
    }

    private static bool IsLightColor(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0 >= 0.5;

    /// <summary>
    /// 文本是否画在主题色遮罩里（波纹的斜切遮罩 / 遮罩根 Border 之内）。
    /// 这些字的颜色由宿主按 <c>TextOnAccentFillColorPrimaryBrush</c> 决定，插件不能改。
    /// </summary>
    private static bool IsInsideAccentMask(Visual? node)
    {
        for (var depth = 0; depth < 14 && node != null; depth++)
        {
            if (node.GetType().Name == "SlantedMaskControl") return true;
            if (node is StyledElement se && se.Name is "OverlayMask" or "OverlayMaskShadowRoot" or "OverlayMaskContent") return true;
            node = node.GetVisualParent();
        }

        return false;
    }

    /// <summary>
    /// 文本是否压在「自己画的彩色表面」上（胶囊、标签、高亮块）。
    /// 这类色块不随窗外明暗变化，色块上的字也就不该被自适应前景色改写。
    /// 只看最近 12 层祖先，避免一路走到窗口根把整屏壁纸当成背景色。
    /// </summary>
    private static bool HasChromaticSurface(TextBlock tb)
    {
        Visual? node = tb;
        for (var depth = 0; depth < 12 && node != null; depth++)
        {
            IBrush? background = node switch
            {
                Border border => border.Background,
                Panel panel => panel.Background,
                TemplatedControl templated => templated.Background,
                _ => null
            };

            if (background is ISolidColorBrush solid && solid.Color.A >= 24)
            {
                var c = solid.Color;
                var max = Math.Max(c.R, Math.Max(c.G, c.B));
                var min = Math.Min(c.R, Math.Min(c.G, c.B));
                if (max - min > 24)
                {
                    return true;
                }
            }

            node = node.GetVisualParent();
        }

        return false;
    }

    private readonly HashSet<string> _textSkipLogged = new();

    /// <summary>诊断用：记下哪些文字块没被跟色、为什么（同一个文本只记一次）。</summary>
    private void LogTextSkip(TextBlock tb, string reason)
    {
        if (Environment.GetEnvironmentVariable("LG_DIAG") != "1" || _textSkipLogged.Count >= 60) return;
        var text = tb.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        if (text.Length > 16) text = text[..16];
        if (_textSkipLogged.Add(reason + "|" + text))
        {
            Diagnostics.Log($"文字跳过（{reason}）：{text}");
        }
    }

    private void RememberText(TextBlock tb, IBrush? original)
    {
        // 宿主每次重建岛的内容都会换一批 TextBlock：不清理死引用的话，列表只增不减，
        // 还连带把每个旧 TextBlock 的原画刷（强引用）一直留在内存里。
        if (_patchedText.Count > 128)
        {
            _patchedText.RemoveAll(e => !e.Target.TryGetTarget(out _));
        }

        foreach (var entry in _patchedText)
        {
            if (entry.Target.TryGetTarget(out var t) && ReferenceEquals(t, tb))
            {
                return;
            }
        }

        _patchedText.Add((new WeakReference<TextBlock>(tb), original));
    }

    /// <summary>关闭自适应时把改过的文字颜色放回去。</summary>
    private void RestorePatchedText()
    {
        if (_patchedText.Count == 0)
        {
            return;
        }

        foreach (var (target, original) in _patchedText)
        {
            if (target.TryGetTarget(out var tb))
            {
                tb.Foreground = original;
            }
        }

        _patchedText.Clear();
    }

    private DateTime _lastAdaptiveLog;
    private double _lastAdaptiveLevel = -1;

    /// <summary>前景色判定变化时记一条，便于定位“背景很暗但文字没反白”。</summary>
    private void LogAdaptive(double level)
    {
        var now = DateTime.UtcNow;
        if (level == _lastAdaptiveLevel && (now - _lastAdaptiveLog).TotalSeconds < 5)
        {
            return;
        }

        _lastAdaptiveLog = now;
        _lastAdaptiveLevel = level;
        Diagnostics.Log($"前景色 背景亮度={_luminanceCurrent:0.000}，档位={level:0.00}，取白色={(level >= 0.5 ? "是" : "否")}");
    }

    /// <summary>
    /// 全自适应：亮度先映射成上游那条 <c>l = sign(x)·x²</c> 曲线（x = 2·luminance − 1），
    /// 再分别算出 brightness / contrast / blur：越亮越白越糊（blur 8→16dp、contrast 1→0），
    /// 越暗越暗越清（brightness 0.1→−0.2、blur 8→2dp）。saturation 固定 1.5。
    /// 只在量化后真的变了才置脏重烘焙，避免每帧白烧 GPU。
    /// </summary>
    private void StepAdaptiveBackground(double dt)
    {
        if (!_settings.ActiveAdaptiveBackground)
        {
            _dynInitialized = false;
            return;
        }

        var x = _luminanceCurrent * 2f - 1f;
        var l = MathF.Sign(x) * x * x;

        var targetBrightness = l > 0f ? Lerp(0.1f, 0.5f, l) : Lerp(0.1f, -0.2f, -l);
        var targetContrast = l > 0f ? Lerp(1f, 0f, l) : 1f;
        var targetBlur = l > 0f ? Lerp(8f, 16f, l) : Lerp(8f, 2f, -l);
        const double targetSaturation = 1.5;

        if (!_dynInitialized)
        {
            _dynBrightness = targetBrightness;
            _dynContrast = targetContrast;
            _dynBlur = targetBlur;
            _dynSaturation = targetSaturation;
            _dynInitialized = true;
            MarkDirty();
            return;
        }

        // 亮度本身已在 StepAdaptiveForeground 里做过 0.3s 平滑，这里只做量化限流。
        var brightness = Math.Round(targetBrightness * 100) / 100;
        var contrast = Math.Round(targetContrast * 100) / 100;
        var blur = Math.Round(targetBlur * 4) / 4;

        if (Math.Abs(brightness - _dynBrightness) < 0.0001 &&
            Math.Abs(contrast - _dynContrast) < 0.0001 &&
            Math.Abs(blur - _dynBlur) < 0.0001)
        {
            return;
        }

        _dynBrightness = brightness;
        _dynContrast = contrast;
        _dynBlur = blur;
        _dynSaturation = targetSaturation;
        MarkDirty();
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;


    // DirectComposition 路径（LG_RENDER=dcomp）：玻璃画在独立的分层窗口里，
    // 本控件只负责量矩形与转发参数，不再烘焙、不再回读。
    private BackdropWindow? _backdrop;
    private bool _backdropTried;

    /// <summary>上一次 DComp 启动失败的原因；设置页把它显示出来，免得用户以为自己在跑 2.0。</summary>
    public static string? LastCompositionError { get; private set; }

    /// <summary>是否走 DirectComposition。2.0 默认开启；LG_RENDER=legacy 或设置页关掉才回落旧路径。</summary>
    private bool CompositionEnabled()
    {
        var env = Environment.GetEnvironmentVariable("LG_RENDER");
        if (string.Equals(env, "legacy", StringComparison.OrdinalIgnoreCase))
        {
            LastCompositionError = "环境变量 LG_RENDER=legacy，强制使用旧路径";
            return false;
        }

        if (string.Equals(env, "dcomp", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return _settings.UseComposition;
    }

    private void StartDcomp()
    {
        if (_backdropTried)
        {
            return;
        }

        _backdropTried = true;
        try
        {
            var hwnd = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (BackdropWindow.TryStart(hwnd, out var window, out var error) && window != null)
            {
                _backdrop = window;
                // DComp 路径不吃 _frame（那是旧抓屏烘焙路径的东西），亮度必须来自交换链的
                // 8×8 降采样回读，否则自适应前景/背景永远停在 0.5、文字根本不反色。
                _backdrop.Luminance += v =>
                {
                    _luminanceTarget = (float)v;
                };
                // 上屏回执一到就把挂起的文字反色丢回 UI 线程，不再等下一个 16ms tick
                _backdrop.Presented += v =>
                {
                    if (_pendingGray >= 0 && _pendingAckVersion > 0 && v >= _pendingAckVersion)
                    {
                        Avalonia.Threading.Dispatcher.UIThread.Post(ApplyPendingForegroundIfPresented);
                    }
                };
                LastCompositionError = null;
                Diagnostics.Log("[DComp] 已启用：DD 抓屏 + GPU 着色 + 合成器提交");
            }
            else
            {
                LastCompositionError = error;
                Diagnostics.Log("[DComp] 启动失败，回落旧的抓屏烘焙路径：" + error);
            }
        }
        catch (Exception ex)
        {
            // 典型：cipx 里漏了 Vortice.*.dll，JIT 到这里才抛 FileNotFoundException。
            // 必须吞掉并回落，否则整个控件的挂载流程会中断，玻璃直接不出现。
            LastCompositionError = ex.GetType().Name + " " + ex.Message;
            Diagnostics.Log("[DComp] 初始化异常，回落旧路径：" + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>
    /// 把当前玻璃矩形与材质参数交给 DComp 窗口。坐标是物理像素——
    /// 换算方法与 TryBeginCapture 完全一致（TranslatePoint × GetWindowRect/Bounds），
    /// 不能用 PointToScreen，它的缩放链在岛窗口上是错的。
    /// </summary>
    private int ForwardToBackdrop(List<GlassRect> rects)
    {
        try
        {
            if (!TryGetScreenRect(out var px))
            {
                return 0;
            }

            var scale = _windowPixelScale > 0.05f ? _windowPixelScale : 1f;
            var style = BuildStyle();
            // 弹簧会把玻璃拉出布局边界（过冲）最多一两成，投影也本来就该露在形状外面。
            // 交换链/窗口按 32 DIP 外扩，多的区域清成全透明，不然过冲的那一截会被裁掉。
            var margin = (int)Math.Ceiling(SpringMarginDip * scale);
            var pxI = new System.Drawing.Rectangle(
                (int)Math.Round(px.X) - margin, (int)Math.Round(px.Y) - margin,
                (int)Math.Round(px.Width) + margin * 2, (int)Math.Round(px.Height) + margin * 2);

            // 控件本身比玻璃带大：上游给玻璃留了 32 DIP 的投影边距，
            // 真正要画的只是每条玻璃带（rects 的坐标是控件局部、DIP）。
            // 仅供 E2E 诊断：把行透明度强制成某个值，用来把「折射后的画面」从 50% 混叠里摘出来
            var forceAlpha = float.TryParse(Environment.GetEnvironmentVariable("LG_FORCE_ALPHA"), out var fa)
                ? Math.Clamp(fa, 0f, 1f)
                : (float?)null;
            var bands = new List<GlassLayer>(rects.Count);
            foreach (var r in rects)
            {
                if (r.Width < 2 || r.Height < 2) continue;
                // 玻璃带坐标跟着窗口外扩同样的量，保持与控件本地的相对位置
                bands.Add(new GlassLayer(
                    new System.Drawing.Rectangle(
                        (int)Math.Round(r.X * scale) + margin, (int)Math.Round(r.Y * scale) + margin,
                        (int)Math.Round(r.Width * scale), (int)Math.Round(r.Height * scale)),
                    r.Radius * scale,
                    forceAlpha ?? r.Opacity));
            }

            if (bands.Count == 0) return 0;

            if (Environment.GetEnvironmentVariable("LG_DUMP_GEOM") == "1")
            {
                var sb = new System.Text.StringBuilder();
                foreach (var b in bands) sb.Append($"({b.Rect.X},{b.Rect.Y}) {b.Rect.Width}×{b.Rect.Height} α={b.Opacity:0.00}；");
                Diagnostics.Log($"[GEOM] 控件=({Bounds.Width:F0}×{Bounds.Height:F0}) pxI={pxI.X},{pxI.Y} {pxI.Width}×{pxI.Height} 玻璃带={sb.ToString().TrimEnd('；')}");
            }

            return _backdrop!.Update(pxI, bands, new BackdropStyle(
                CornerRadius: rects[0].Radius * scale,
                RefractionHeight: style.RefractionHeight * scale,
                RefractionAmount: style.RefractionAmount * scale,
                BlurRadius: style.BlurRadius * scale,
                Saturation: style.Saturation,
                Brightness: style.Brightness,
                Contrast: style.Contrast,
                SurfaceOpacity: style.SurfaceOpacity,
                HighlightOpacity: style.HighlightOpacity,
                InnerShadowOpacity: style.InnerShadowOpacity,
                ChromaticAberration: style.ChromaticAberration,
                DepthEffect: style.DepthEffect,
                Scale: scale,
                ShadowRadius: style.ShadowRadius * scale,
                HighlightStyle: style.HighlightStyle));
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[DComp] 转发参数失败：" + ex.Message);
        }

        return 0;
    }

    private bool TryGetScreenRect(out Avalonia.Rect rect)
    {
        rect = default;
        var top = TopLevel.GetTopLevel(this);
        var hwnd = top?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (top == null || hwnd == IntPtr.Zero || !Win32.GetWindowRect(hwnd, out var wrc))
        {
            return false;
        }

        var tl0 = this.TranslatePoint(new Point(0, 0), top) ?? default;
        var tl64 = this.TranslatePoint(new Point(64, 64), top) ?? new Point(64, 64);
        var layoutX = (tl64.X - tl0.X) / 64.0;
        var layoutY = (tl64.Y - tl0.Y) / 64.0;
        var winX = top.Bounds.Width > 1 ? (wrc.Right - wrc.Left) / top.Bounds.Width : 1;
        var winY = top.Bounds.Height > 1 ? (wrc.Bottom - wrc.Top) / top.Bounds.Height : 1;
        if (!(layoutX > 0)) layoutX = 1;
        if (!(layoutY > 0)) layoutY = 1;
        if (!(winX > 0)) winX = 1;
        if (!(winY > 0)) winY = 1;

        if (Environment.GetEnvironmentVariable("LG_DUMP_GEOM") == "1")
        {
            Diagnostics.Log($"[GEOM] 窗口={wrc.Left},{wrc.Top} {wrc.Right - wrc.Left}×{wrc.Bottom - wrc.Top} top={top.Bounds.Width:F1}×{top.Bounds.Height:F1} 控件原点=({tl0.X:F1},{tl0.Y:F1}) winScale=({winX:F2},{winY:F2})");
        }
        var x = wrc.Left + tl0.X * winX;
        var y = wrc.Top + tl0.Y * winY;
        var w = Bounds.Width * layoutX * winX;
        var h = Bounds.Height * layoutY * winY;
        if (w < 1 || h < 1)
        {
            return false;
        }

        _windowPixelScale = (float)(layoutX * winX);
        rect = new Avalonia.Rect(Math.Round(x), Math.Round(y), Math.Round(w), Math.Round(h));
        return true;
    }

    private GlassStyle BuildStyle()
    {
        // 预设优先：选了 transparent / surface / adaptive 时，用户填的数值不参与计算
        _style.RefractionHeight = _settings.ActiveRefractionHeight;
        _style.RefractionAmount = _settings.ActiveRefractionAmount;
        _style.BlurRadius = _settings.ActiveBlurRadius;
        _style.Saturation = _settings.ActiveSaturation;

        if (_settings.ActiveAdaptiveBackground)
        {
            // 全自适应：材质参数改由亮度算出来的当帧值接管
            _style.Brightness = _dynBrightness;
            _style.Contrast = _dynContrast;
            _style.BlurRadius = _dynBlur;
            _style.Saturation = _dynSaturation;
        }
        else
        {
            _style.Brightness = 0;
            _style.Contrast = 1;
        }
        _style.SurfaceOpacity = _settings.ActiveSurfaceOpacity;
        _style.HighlightOpacity = _settings.ActiveHighlightOpacity;
        _style.HighlightStyle = _settings.ActiveHighlightStyle switch
        {
            "ambient" => HighlightStyle.Ambient,
            "plain" => HighlightStyle.Plain,
            _ => HighlightStyle.Default
        };
        _style.InnerShadowOpacity = _settings.ActiveInnerShadowOpacity;
        _style.DepthEffect = _settings.ActiveDepthEffect;
        _style.ChromaticAberration = _settings.ActiveChromaticAberration;
        _style.ShadowRadius = _settings.ActiveShadowRadius;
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

    /// <summary>插件退出时把宿主的文字颜色设置还原，别把用户的配置改掉。</summary>
    private void RestoreForeground()
    {
        if (!_foregroundSaved)
        {
            return;
        }

        _foregroundSaved = false;
        try
        {
            if (_originalForeground != null)
            {
                WriteAppSetting("CustomForegroundColor", _originalForeground);
            }

            if (_originalForegroundEnabled != null)
            {
                WriteAppSetting("IsCustomForegroundColorEnabled", _originalForegroundEnabled);
            }
        }
        catch
        {
            // ignored
        }
    }

    private void WriteAppSetting(string name, object? value)
    {
        ResolveAppSettings();
        if (_appSettings == null)
        {
            return;
        }

        try
        {
            var prop = _appSettings.GetType().GetProperty(name);
            prop?.SetValue(_appSettings, value);
        }
        catch
        {
            // ignored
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
