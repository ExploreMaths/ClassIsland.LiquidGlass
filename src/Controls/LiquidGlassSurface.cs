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
using ClassIsland.LiquidGlass.Backdrop;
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
    private readonly GlassRenderer _renderer = new();
    private readonly LiquidWobble _wobble = new();
    private static readonly bool DemoWobble =
        Environment.GetEnvironmentVariable("LG_DEMO_WOBBLE") == "1";

    // 仅 E2E：模拟课前/课后倒计时那根逐帧缩短的进度条，每 30 秒从 100% 缩到 70% 再来，
    // 用来在 CI 上复现「倒计时期间内存涨到 1.4GiB」。
    private static readonly bool DemoShrink =
        Environment.GetEnvironmentVariable("LG_DEMO_SHRINK") == "1";

    private DateTime _shrinkStart;
    private bool geometryLoggedDemo;

    private DateTime _demoStart;

    // 仅拍摄宣传片素材：等标志文件出现后触发一次「弹簧示例」，
    // 形变幅度与正式版设置页的示例一致（宽度从 55% 由真实弹簧拉回 100%）。
    private static readonly string SpringPreviewFlag =
        Environment.GetEnvironmentVariable("LG_SPRING_PREVIEW") ?? string.Empty;
    private DateTime _springPreviewStart = DateTime.MinValue;
    private readonly string _springStepDir = Environment.GetEnvironmentVariable("LG_SPRING_STEP_DIR") ?? string.Empty;
    private int _springStepToken = -1;
    private double _springStepSimTime;
    private bool _springStepInit;
    private double _springStepFixedTargetW = -1;
        private List<GlassRect> _springStepBaseRects = null;
        private PanelRect _springStepBasePanel;
    private int _lastLoggedStepToken = -1;
    private readonly Dictionary<TextBlock, string> _springStepTexts = new();
    private bool _springPreviewCollapsed;
    private bool _springPreviewWatcherStarted;
    private readonly GlassStyle _style = new();

    private IBackdropSource? _source;
    private BackdropFrame? _frame;

    private ItemsControl? _itemsControl;
    private DispatcherTimer? _timer;

    private List<GlassRect> _rects = new();
    private PanelRect _panel;

    private SKPointI _surfaceOrigin;
    private float _pixelScale = 1;

    // 烘焙缓存：把整块玻璃先画成一张位图，窗口因为时钟/文字变化重绘时只贴这张图，
    // 不再重跑一遍折射与高光（这是闲置时 CPU 占用的主要来源）。
    // 用引用计数外壳而不是裸 SKImage：渲染线程的绘制操作可能比这边退役得晚好几帧，
    // 直接 Dispose 会让它在已释放的位图上 DrawImage（sk_canvas_draw_image_rect 越界读，进程闪退）。
    private SharedBakedImage? _baked;

    // 自动模式的分辨率上限用「窗口物理比例」实测（GetWindowRect ÷ TopLevel.Bounds）：
    // TopLevel.RenderScaling 在岛窗口里返回 ≈1.0，拿它封顶会把烘焙压到 1.0 倍、边框发糊。
    private float _windowPixelScale;
    // 抓屏耗时滑动均值：一帧要占多少毫秒，就至少给它几倍的时间，避免抓屏排队堆积。
    private float _captureCostEma;
    // 最近一次换帧的时刻：之后 400ms 内视为「背景还在动」，按约 30 次/秒抓，
    // 超过这段时间都没有变化才退避到 66ms（约 15 次/秒）。
    private DateTime _motionUntil = DateTime.MinValue;

    // [LG-STAT] 埋点：每 2 秒一行，把「抓了多久一次、烘了几次、被拦了几次」摊开看。
    private int _statCaptures;
    private int _statBakes;
    private int _statGeom;
    private int _statBlocked;
    private int _statTicks;
    private int _statFail;
    private DateTime _lastStatLog = DateTime.MinValue;
    private float _bakedScale;
    private bool _dirty = true;
    private int _dirtyVersion;
    private bool _bakeInFlight;
    private bool _dumpedLegacy;
    private bool _detachPending;

    // 自动前景色（对应上游 Experiments 里的 Adaptive luminance glass）：
    // 每隔一段时间量一次玻璃背后背景的平均亮度，亮就黑字、暗就白字，中间灰阶过渡。
    private float _luminanceTarget = 0.5f;
    private float _luminanceCurrent = 0.5f;
    private bool _luminanceMeasured;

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
    private double _lastTextSyncGray = -1;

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

    // 诊断用（LG_PERF=1 时每两秒打印一次烘焙次数与平均耗时）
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
    private DateTime _lastCapture = DateTime.MinValue;
    // 端到端计时：最近一次抓屏发起时刻（TickCount64）、该帧对应的发起时刻，以及日志节流点。
    private long _captureStartMs;
    private long _frameStartMs;
    private long _lastE2eLogMs;
    // 异步抓屏：在途标记 + 几何串号（几何变化时递增，让旧几何的在途抓帧落地时作废）
    private bool _captureInFlight;
    private int _captureSerial;
    private DateTime _lastGeometryLog = DateTime.MinValue;
    private DateTime _lastRulerLog = DateTime.MinValue;
    private long _lastPaintLog;
    private long _lastShapeLog;

    private object? _appSettings;
    private bool _resolvedSettings;
    private int _memoryLogCounter;
    private bool _movedRetire;
    private Size _knownBounds;
    private int _idleStreak;
    private int _lastBakeRequestMs = -1000;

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

    /// <summary>上一次渲染是否走了 Skia 路径（用于在日志/设置页里提示）。</summary>
    public bool IsSkiaAvailable => _renderer.IsAvailable;

    public string? ShaderError => _renderer.ShaderError;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _itemsControl ??= FindItemsControl();
        _source ??= BackdropSourceFactory.Create(_settings, _window);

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

        if (!string.IsNullOrWhiteSpace(SpringPreviewFlag) && !_springPreviewWatcherStarted)
        {
            _springPreviewWatcherStarted = true;
            _ = WatchSpringPreviewAsync(SpringPreviewFlag);
        }
    }

    private async Task WatchSpringPreviewAsync(string flagPath)
    {
        Diagnostics.Log("[SPRING] 等标志 " + flagPath);
        for (var i = 0; i < 900 && !System.IO.File.Exists(flagPath); i++)
        {
            await Task.Delay(200);
        }

        if (!System.IO.File.Exists(flagPath))
        {
            Diagnostics.Log("[SPRING] 等标志超时");
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            Diagnostics.Log("[SPRING] 触发");
            _springPreviewCollapsed = false;
            _springPreviewStart = DateTime.UtcNow;
            _springStepToken = -1;
            _springStepSimTime = 0.0;
            _springStepInit = false;
        });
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
        _source?.Dispose();
        _source = null;
        RestoreForeground();
        RestorePatchedText();
        _baked?.Release();
        _baked = null;
        _movedRetire = false;
        _dirty = true;

        // 后台烘焙可能正在用渲染器和当前帧，等它回来再释放，避免跨线程释放。
        if (_bakeInFlight)
        {
            _detachPending = true;
        }
        else
        {
            DisposeRendererAndFrames();
        }

        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>烘焙图退役入口。渲染线程可能还压着绘制引用（卡顿期间会积压两帧以上），
    /// 这里只归还「所有权」那一份租约，底下的位图要等渲染线程最后一笔绘制 Dispose 才真正释放。
    /// 2026-12-03 崩溃实案：直接 Dispose 导致 sk_canvas_draw_image_rect 越界读。</summary>
    private void RetireBaked(SharedBakedImage? image)
    {
        image?.Release();
    }

    /// <summary>渲染器、当前帧与退役帧的统一下葬处。后台烘焙在跑时不能调用——
    /// 它手里握着这些对象的引用，提前 Dispose 等于让它在已释放的位图上画画。</summary>
    private void DisposeRendererAndFrames()
    {
        _renderer.Dispose();
        if (_captureInFlight)
        {
            // 逐像素对比搬到抓屏线程上了：这里若把当前帧 Dispose 掉，
            // 那边正在读的 SKPixmap 就悬空了（越界读、进程闪退）。
            // 卸载是终态，剩下的这几帧不再显式释放，交给 SKImage 的终结器。
            _frame = null;
            _retiredFrames.Clear();
            return;
        }

        _frame?.Dispose();
        _frame = null;
        foreach (var f in _retiredFrames)
        {
            f.Dispose();
        }

        _retiredFrames.Clear();
    }

    private void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        MarkDirty();
    }

    /// <summary>标记玻璃需要重画，并记一次版本号，供后台烘焙判断是否已经有更新的请求。</summary>
    private void MarkDirty()
    {
        _dirty = true;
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
    /// 内存自救：工作集超过 1.1GiB 就退役烘焙帧并强制 GC，宁可贵一次几十毫秒，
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
            if (_baked != null && !_bakeInFlight)
            {
                RetireBaked(_baked);
                _baked = null;
            }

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

        var rects = MeasureRects();
        if (rects.Count == 0)
        {
            // 没有任何可见的行：玻璃不绘制，也就不需要按刷新率抓屏与重烘焙。
            // 只保留低频巡检，等行重新出现时再恢复，避免整块空转。
            if (_rects.Count > 0)
            {
                _rects = rects;
                MarkDirty();
                Diagnostics.Log("没有可见的行，玻璃暂停绘制与抓屏");
            }

            if (_baked != null && !_bakeInFlight)
            {
                // 2026-12-03 崩溃实案（事件 1000/1026）：翻摆期间此处每次直接 Dispose，
                // 渲染线程还压着引用 → sk_canvas_draw_image_rect 越界读、进程闪退。
                // 走同一套两格退役轮换，与烘焙完成分支一致。
                RetireBaked(_baked);
                _baked = null;
            }

            SetTickInterval(false, idle: true);
            return;
        }

        if (_backdrop != null && _backdrop.HasStopped)
        {
            Diagnostics.Log("[DComp] 帧循环已停（捕获排除未生效等），回落到旧抓屏烘焙路径");
            _backdrop.Dispose();
            _backdrop = null;
        }

        if (_backdrop != null)
        {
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
            return;
        }

        var wobbled = StepSpring(rects, now, dt);

        // 几何变化必须重画；抓屏仍按刷新率进行，但抓到的内容与上一帧相同就不换帧、不重烘焙。
        var geometryChanged = !SameGeometry(wobbled, _rects);
        _rects = wobbled;
        var wobbling = !_wobble.IsIdle || (_springStepDir.Length > 0 && _springPreviewStart != DateTime.MinValue);
        if (geometryChanged)
        {
            _statGeom++;
            _lastCapture = DateTime.MinValue;
            _idleStreak = 0;
            _captureSerial++;
            LogGeometry(wobbled);
        }

        // 实时桌面：静止时按「截取帧率」巡检；晃动/动画期间 tick 会提到 16ms，这时必须用同一个帧率
        // 二次限流，否则会跑到 60fps，设置里写的帧率就不作数了。
        // 静态图片（file）内容不会变，几秒刷新一次足够。
        // 静止退避：连续抓到相同内容时抓屏间隔成倍拉长，但上限收紧到 66ms（约 15 次/秒）——
        // 再长就会「背景变了玻璃还不知道」，肉眼上是慢半拍。
        // 运动窗口：最近 400ms 内换过帧说明背景在动，这时按 32ms（约 30 次/秒）抓；
        // 否则「刚好不变的那一拍」会立刻退回慢速，运动的节奏被打成锯齿。
        // 占空比闸门：抓一帧要 X ms 就至少给它 2X 的间隔（上限 120ms），
        // 否则请求排队堆积，每帧都在队列里变旧，比降频更卡。
        var live = _source?.IsLive ?? false;
        var rateMs = 1000.0 / Math.Clamp(_settings.CaptureFrameRate, 1, 120);
        var motion = now < _motionUntil;
        var intervalMs = live
            ? ((wobbling || motion)
                ? Math.Max(rateMs, 32.0)
                : Math.Min(rateMs * (1 << Math.Min(_idleStreak, 3)), 66.0))
            : 5000.0;
        if (live)
        {
            intervalMs = Math.Max(intervalMs, 20.0);
            if (_captureCostEma > 0.01f)
            {
                intervalMs = Math.Max(intervalMs, Math.Min(_captureCostEma * 2.0, 120.0));
            }
        }

        // 抓屏全异步：UI tick 只算几何并发起请求，阻塞往返（5~12ms）在线程池线程上等，
        // 结果回 UI 线程换帧。之前同步等待会把 16ms tick 挤成 25~33ms，连续变化时玻璃
        // 更新率腰斩、跟手卡顿（2026-12-05 滚动条纹实测）。
        if ((_lastCapture == DateTime.MinValue || (now - _lastCapture).TotalMilliseconds >= intervalMs)
            && !_captureInFlight)
        {
            if (TryBeginCapture())
            {
                _lastCapture = now;
                _statCaptures++;
            }
        }
        else if (_captureInFlight)
        {
            // 上一次还没回来：这不是「间隔没到」，是真的被在途请求拦住了
            Interlocked.Increment(ref _statBlocked);
        }

        // 帧内容没变时也要把第一次的亮度量出来，否则静态壁纸下会一直沿用初值；
        // 换帧后的亮度刷新移到了 CompleteCapture。
        if (!_luminanceMeasured)
        {
            UpdateLuminance();
        }

        SyncNotificationForeground();
        StepForegroundFreeze();
        StepAdaptiveForeground(dt);
        StepAdaptiveBackground(dt);
        ApplyPendingForegroundIfPresented();

        if (geometryChanged || wobbling)
        {
            MarkDirty();
        }

        // Issue #1 Bug 1「瞬移半高」：增删行时主窗口高度变化、岛屿在窗内重新居中，
        // 玻璃行整体平移约半高；旧烘焙图带着旧原点继续画，要等下一次抓屏+重烘才归位。
        // 这里的对策：检测到原点/尺寸变化立刻抓一帧同步（不等静止退避，否则要错位到
        // 下一次抓屏）；原点未同步期间暂停重烘（避免拿旧原点烘错位图）；旧图不丢弃，
        // Render 里按原始尺寸 1:1 贴着（Bounds 变了也不再拉伸），新烘焙落地前玻璃
        // 位置依然正确，视觉上不再「跳一下再弹回」。
        if (VisualRoot != null)
        {
            var posNow = this.PointToScreen(new Point(0, 0));
            var tol = Math.Max(2.0, _pixelScale * 1.5);
            var moved = Math.Abs(posNow.X - _surfaceOrigin.X) > tol || Math.Abs(posNow.Y - _surfaceOrigin.Y) > tol;
            var boundsChanged = Math.Abs(Bounds.Width - _knownBounds.Width) > 1.5 ||
                                Math.Abs(Bounds.Height - _knownBounds.Height) > 1.5;
            _knownBounds = Bounds.Size;
            if (moved || boundsChanged)
            {
                // 注意：这里绝不能递增 _captureSerial——移动期间原点一直与 _surfaceOrigin 有差，
                // 每 tick 递增会把所有在途抓帧打成旧帧（落地即弃），原点永远同步不上、
                // 移动永远成立，形成作废死锁（2026-12-05 实测）。移动中的抓帧自带一致性
                // （矩形与原点同一次 tick 算出），落地后下一帧自然追上。
                _lastCapture = DateTime.MinValue;
                _idleStreak = 0;
                _dirty = true;
                if (moved && !_movedRetire)
                {
                    _movedRetire = true;
                    Diagnostics.Log("窗口位置/尺寸跳变，保持旧图并立即同步原点");
                }
            }
            if (!moved && _movedRetire)
            {
                // 原点已由抓屏刷新，恢复重烘
                _movedRetire = false;
                _dirty = true;
            }
        }

        SyncTextForeground();

        // 约每 3 分钟记一次内存占用：2026-12-04 实机 MLE（CI 看门狗 1.5GiB 杀进程，KillCount=8）
        // 需要区分「CI 自身增长」与「插件泄漏」，进程工作集与插件持有的帧/烘焙图分开记。
        var memEvery = int.TryParse(Environment.GetEnvironmentVariable("LG_MEM_LOG_EVERY"), out var me) && me > 0 ? me : 6000;
        if (++_memoryLogCounter >= memEvery)
        {
            _memoryLogCounter = 0;
            try
            {
                var ws = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / 1048576;
                var gc = GC.GetTotalMemory(false) / 1048576;
                Diagnostics.Log($"内存 进程={ws}MB 托管={gc}MB 帧缓存={_retiredFrames.Count + (_frame != null ? 1 : 0)} " +
                              $"烘焙={(_baked != null ? 1 : 0)}");
            }
            catch
            {
                // ignored
            }
        }

        SetTickInterval(wobbling || DemoWobble);
        LogStat(now, intervalMs);
    }

    /// <summary>
    /// [LG-STAT] 每 2 秒一行：抓屏/烘焙/几何变化的实际频率，加上「设定间隔 vs 实际间隔」。
    /// 排查「设了 60 帧却只跑 12 次」这类问题时，看这一行比看单帧日志快得多。
    /// </summary>
    private void LogStat(DateTime now, double intervalMs)
    {
        if (!PerfEnabled)
        {
            return;
        }

        if (_lastStatLog == DateTime.MinValue)
        {
            _lastStatLog = now;
            return;
        }

        var secs = (now - _lastStatLog).TotalSeconds;
        if (secs < 2)
        {
            return;
        }

        _lastStatLog = now;
        var captures = Interlocked.Exchange(ref _statCaptures, 0);
        var bakes = Interlocked.Exchange(ref _statBakes, 0);
        var geom = Interlocked.Exchange(ref _statGeom, 0);
        var blocked = Interlocked.Exchange(ref _statBlocked, 0);
        var ticks = Interlocked.Exchange(ref _statTicks, 0);
        var fail = Interlocked.Exchange(ref _statFail, 0);
        Diagnostics.Log(
            $"[LG-STAT] 抓屏={captures / secs:0.0}/s 烘焙={bakes / secs:0.0}/s 几何变={geom / secs:0.0}/s " +
            $"空闲={(_idleStreak > 0 ? "是" : "否")} 抓屏成本={_captureCostEma:0}ms " +
            $"tick={_timer?.Interval.TotalMilliseconds:0}ms 间隔={intervalMs:0}ms " +
            $"被拦={blocked / secs:0.0}/s tick数={ticks / secs:0.0}/s 失败={fail / secs:0.0}/s");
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

    private static bool SameGeometry(List<GlassRect> a, List<GlassRect> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (Math.Abs(a[i].X - b[i].X) > 0.02 || Math.Abs(a[i].Y - b[i].Y) > 0.02 ||
                Math.Abs(a[i].Width - b[i].Width) > 0.02 || Math.Abs(a[i].Height - b[i].Height) > 0.02 ||
                Math.Abs(a[i].Opacity - b[i].Opacity) > 0.01)
            {
                return false;
            }
        }

        return true;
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
        if (_springStepDir.Length > 0 && _springPreviewStart != DateTime.MinValue)
        {
            const double stepDtSim = 1.0 / 120.0; // 240 令牌覆盖完整 2.0s 真实弹簧（ripple/glint 全部衰减归零）
            int tok = _springStepToken;
            try
            {
                var tokFile = System.IO.Path.Combine(_springStepDir, "next_token.txt");
                if (System.IO.File.Exists(tokFile))
                {
                    var raw = System.IO.File.ReadAllText(tokFile).Trim(' ', '\r', '\n', '\uFEFF');
                    if (int.TryParse(raw, out var rt) && rt > _springStepToken && rt <= 10000) tok = rt;
                }
            }
            catch { }

            if (!_springStepInit)
            {
                _springStepBaseRects = new List<GlassRect>(rects);
                _springStepBasePanel = Union(_springStepBaseRects);
                _springStepFixedTargetW = _springStepBasePanel.Width;
                _springStepInit = true;
                try
                {
                    var top = TopLevel.GetTopLevel(this);
                    var tbs = (top != null ? top.GetVisualDescendants() : this.GetVisualDescendants())
                        .OfType<TextBlock>().ToList();
                    foreach (var tb in tbs)
                    {
                        if (!_springStepTexts.ContainsKey(tb)) _springStepTexts[tb] = tb.Text ?? string.Empty;
                    }
                }
                catch { }
                var shortW = Math.Max(80, _springStepFixedTargetW * 0.55);
                _wobble.Reset(_springStepFixedTargetW, _springStepBasePanel.Height);
                _wobble.SetCurrent(shortW, _springStepBasePanel.Height);
                _springStepSimTime = 0.0;
                Diagnostics.Log($"[SPRING-STEP] 初始化 {_springStepFixedTargetW:0.##}→{shortW:0.##}，冻结文本 {_springStepTexts.Count} 个");
            }
            var fixedTW = _springStepFixedTargetW;

            // 冻结宿主时钟/天气等文本，避免慢速逐帧采集时数字随墙钟跳动
            if (_springStepTexts.Count > 0)
            {
                foreach (var kv in _springStepTexts)
                {
                    try { if (kv.Key != null && kv.Key.Text != kv.Value) kv.Key.Text = kv.Value; } catch { }
                }
            }

            if (tok > _springStepToken)
            {
                var targetT = tok * stepDtSim;
                while (_springStepSimTime < targetT - 1e-9)
                {
                    var d = Math.Min(0.001, targetT - _springStepSimTime);
                    _wobble.SetTarget(fixedTW, _springStepBasePanel.Height, d);
                    _wobble.Step(d);
                    _springStepSimTime += d;
                }
                _springStepToken = tok;
                try { System.IO.File.WriteAllText(System.IO.Path.Combine(_springStepDir, "cur_token.txt"), tok.ToString()); } catch { }
            }

            _panel = _springStepBasePanel;
            var appliedRects = ApplySpringWidth(_springStepBaseRects, _springStepBasePanel, true);
            if (tok == _springStepToken && _lastLoggedStepToken != tok)
            {
                _lastLoggedStepToken = tok;
                var wOut = appliedRects.Count > 0 ? appliedRects[0].Width : fixedTW;
                Diagnostics.Log($"[SPRING-W] tok={tok} w={wOut:0.###} panel={_springStepBasePanel.Width:0.##} rip={_wobble.RippleAmplitude:0.####} gl={_wobble.GlintAmplitude:0.####}");
            }
            return appliedRects;
        }
        var previewing = false;
        var slowmo = double.TryParse(Environment.GetEnvironmentVariable("LG_SPRING_SLOWMO"), out var sm) && sm >= 1 ? sm : 1.0;
        if (_springPreviewStart != DateTime.MinValue)
        {
            var elapsed = (now - _springPreviewStart).TotalSeconds;
            if (!_springPreviewCollapsed)
            {
                _springPreviewCollapsed = true;
                previewing = true;
                var shortWidth = Math.Max(80, panel.Width * 0.55);
                // 目标保持布局宽度，把当前几何压到最短，让真实弹簧拉回去（含过冲）。
                _wobble.Reset(panel.Width, panel.Height);
                _wobble.SetCurrent(shortWidth, panel.Height);
                Diagnostics.Log($"[SPRING] 示例 {panel.Width:0}→{shortWidth:0}");
            }
            else if (elapsed > 2.0 * slowmo)
            {
                _springPreviewStart = DateTime.MinValue;
                _springPreviewCollapsed = false;
            }
            else
            {
                previewing = true;
            }
        }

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

        var stepDt = previewing ? dt / slowmo : dt;
        _wobble.SetTarget(panel.Width, panel.Height, stepDt);
        _wobble.Step(stepDt);
        _panel = panel;

        if (previewing)
        {
            Diagnostics.Log($"[SPRING] 帧 {_wobble.Width:0}/{panel.Width:0} 强度={_settings.WobbleStrength:0.##}");
        }

        return ApplySpringWidth(rects, panel, previewing);
    }

    private List<GlassRect> ApplySpringWidth(List<GlassRect> rects, PanelRect panel, bool forceSpring = false)
    {
        var strength = Math.Clamp(_settings.WobbleStrength, 0, 3);
        if (strength <= 0.001 && forceSpring)
        {
            strength = 1.0;
        }
        if (strength <= 0.001 || panel.Width <= 0)
        {
            return rects;
        }

        var factor = (panel.Width + (_wobble.Width - panel.Width) * strength) / panel.Width;
        // 上限卡在交换链留白能装下的比例：玻璃比布局宽出去的那一截会被窗口边缘裁掉，
        // 所以「过冲」最多只能到 margin 用满为止；收窄方向没有裁切问题，留 0.5 的余量。
        var headroom = SpringMarginDip * 2.0 / panel.Width;
        // 收窄方向不会越出窗口，不受交换链留白限制；否则示例只能缩到约 89%。
        factor = Math.Clamp(factor, 0.5, Math.Min(1.6, 1.0 + headroom));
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

    /// <summary>玻璃层的实际分辨率：自动模式跟随「窗口物理比例」（封顶在那里），不再降采样后放大
    /// 导致发虚；手动模式按用户指定的上限（Issue #1 Bug 3：4K/359% 机器上旧默认 1.5 会把
    /// 玻璃放大 2.4 倍）。Render 与换帧直启烘焙共用，两处必须一致。
    ///
    /// 2026-12-06：自动模式的封顶从写死的 3.0 改成实测的窗口物理比例。
    /// 岛根自己带 1.6 布局缩放，再乘系统 1.5，总比例 2.4，烘焙出 2714×361——
    /// 而玻璃实际只显示 1696×225 物理像素，多烘的那 40% 全靠 GPU 回读，实测回读 35ms。
    /// 封顶到窗口物理比例后回读 9ms、端到端 63→16ms，三档截图（2.4/1.5/1.0）肉眼看不出
    /// 2.4 与 1.5 的差别，1.0 才明显发糊。</summary>
    private float CurrentRenderScale()
    {
        var targetScale = _pixelScale > 0.05f ? _pixelScale : 1f;
        // 自动模式最高 2.0：超过 200% 缩放肉眼已经看不出差别，但每张烘焙纹理的内存是平方放大
        //（用户机器日志里出现过 2.25~3.6 的渲染比例 + 每帧重烘焙，这是内存冲 1.4GiB 的主要放大器）。
        var cap = _settings.MaxRenderScaleAuto
            ? (_windowPixelScale > 0.05f ? Math.Clamp(_windowPixelScale, 1.0f, 2.0f) : 2.0f)
            : Math.Clamp(_settings.MaxRenderScale <= 0 ? 1.5 : _settings.MaxRenderScale, 0.5, 3.0);
        return Math.Min(targetScale, (float)cap);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        if (!_settings.Enabled || _rects.Count == 0 || !IsEffectivelyVisible)
        {
            return;
        }

        if (_backdrop != null)
        {
            // DComp 路径：玻璃由独立的分层窗口画，这里保持全透明，让下面的窗口透上来
            return;
        }

        var renderScale = CurrentRenderScale();

        // 烘焙合流：_bakeInFlight 本身串行化（同时最多一笔在烘），不再加最小间隔门限——
        // 25ms 门限会让连续变化时玻璃额外滞后一拍（用户要求与桌面画面尽量同步）。
        // 冗余中间帧仍被天然丢弃：烘焙期间到达的新帧只置脏，完成后立刻续烘最新帧。
        var bakeDue = _baked == null || _dirty || Math.Abs(renderScale - _bakedScale) > 0.01f;
        if (bakeDue && !_bakeInFlight && !_movedRetire)
        {
            _lastBakeRequestMs = Environment.TickCount;
            RequestBake(renderScale);
        }

        if (_baked == null)
        {
            return;
        }

        // 按烘焙时的原始尺寸 1:1 贴图，不随当前 Bounds 拉伸：增删行时窗口高度先变、
        // 新烘焙后到，旧图若被拉进新 Bounds 会瞬间变形（视觉上也是「瞬移」的一部分）。
        var dipW = _bakedScale > 0.01f ? _baked.Width / _bakedScale : Bounds.Width;
        var dipH = _bakedScale > 0.01f ? _baked.Height / _bakedScale : Bounds.Height;
        context.Custom(new BakedGlassDrawOperation(new Rect(0, 0, dipW, dipH), _baked));
    }

    /// <summary>
    /// 量一次玻璃背后背景的平均亮度（0~1，Rec.709 系数），做法和上游一致：
    /// 把玻璃区域缩到 5×5 再取 25 个像素的均值。
    /// </summary>
    private void UpdateLuminance()
    {
        // 提醒播放期间保持 CI 原生颜色、一行不改：波纹特效窗口盖在主界面之上，亮度采样根本采不到它，
        // 这时改文字色只会添乱（Issue #1 Bug 2：浅色主题色+黑字）。冻结目标值，提醒结束自然回归。
        if (IsNotificationPlaying())
        {
            return;
        }

        if (_frame == null || _rects.Count == 0 || _pixelScale <= 0)
        {
            return;
        }

        try
        {
            var union = Union(_rects);
            // 只取中间 70%，避开折射边缘和边光，取到的才是“玻璃下面真实是什么颜色”
            var w = union.Width * 0.7;
            var h = union.Height * 0.7;
            // _surfaceOrigin 已经是屏幕物理像素，玻璃矩形是 DIP，只有后者需要乘缩放
            var left = _surfaceOrigin.X - _frame.ScreenRect.Left + (float)((union.X + (union.Width - w) / 2) * _pixelScale);
            var top = _surfaceOrigin.Y - _frame.ScreenRect.Top + (float)((union.Y + (union.Height - h) / 2) * _pixelScale);
            var src = new SKRect(left, top, left + (float)(w * _pixelScale), top + (float)(h * _pixelScale));

            using var surface = SKSurface.Create(new SKImageInfo(5, 5, SKColorType.Rgba8888, SKAlphaType.Premul));
            if (surface == null)
            {
                return;
            }

            surface.Canvas.DrawImage(_frame.Image, src, new SKRect(0, 0, 5, 5));
            using var snapshot = surface.Snapshot();
            using var bitmap = new SKBitmap(new SKImageInfo(5, 5, SKColorType.Rgba8888, SKAlphaType.Unpremul));
            if (!snapshot.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0))
            {
                return;
            }

            var sum = 0f;
            for (var y = 0; y < 5; y++)
            {
                for (var x = 0; x < 5; x++)
                {
                    var c = bitmap.GetPixel(x, y);
                    sum += (0.2126f * c.Red + 0.7152f * c.Green + 0.0722f * c.Blue) / 255f;
                }
            }

            _luminanceTarget = sum / 25f;
            _luminanceMeasured = true;
        }
        catch
        {
            // 取不到就沿用上一次的值
        }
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

        // 旧抓屏烘焙路径没有 DComp 交换链可等，直接落地；
        // DComp 路径只有材质会随亮度变（Adaptive Full）时才需要等新玻璃帧上屏，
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

    /// <summary>
    /// 把整块玻璃离屏画成一张位图，供后续重绘直接复用。
    /// 绘制放到线程池执行，避免折射与模糊阻塞 UI 线程；同一时刻只跑一个烘焙任务。
    /// </summary>
    private void RequestBake(float renderScale)
    {
        var w = (int)Math.Ceiling(Bounds.Width * renderScale);
        var h = (int)Math.Ceiling(Bounds.Height * renderScale);
        if (w <= 0 || h <= 0 || w > 16384 || h > 16384)
        {
            return;
        }

        if (_bakeInFlight)
        {
            return;
        }

        _statBakes++;

        // 取快照：后台线程只读这些值，不再碰 UI 线程上的字段。
        var frame = _frame;
        var rects = _rects.ToArray();
        var pixelScale = _pixelScale;
        var origin = _surfaceOrigin;
        var style = BuildStyle();
        var version = _dirtyVersion;
        var frameStartMs = _frameStartMs;

        _bakeInFlight = true;
        Task.Run(() =>
        {
            SKImage? image = null;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
                // GPU 烘焙优先：独立 WGL 上下文 + GRContext（宿主的拿不到——
                // 虚拟显示器上 ANGLE 失败、Avalonia 软件渲染）。失败原样回落 CPU。
                image = BakeWithGpu(info, renderScale, rects, frame, pixelScale, origin, style);
                if (image == null)
                {
                    using var surface = SKSurface.Create(info);
                    if (surface != null)
                    {
                        var canvas = surface.Canvas;
                        canvas.Clear(SKColors.Transparent);
                        canvas.Save();
                        canvas.Scale(renderScale);
                        _renderer.Draw(canvas, rects, frame, pixelScale, origin, style);
                        canvas.Restore();
                        image = surface.Snapshot();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[LG-DIAG] bake failed " + ex.Message);
            }
            sw.Stop();

            // 诊断用：把旧路径烘出来的整块图层导出，和 DComp 的交换链导出图同尺寸、同坐标，可逐像素比
            if (image != null && !_dumpedLegacy && Environment.GetEnvironmentVariable("LG_LEGACY_DUMP") == "1")
            {
                try
                {
                    var dir = Environment.GetEnvironmentVariable("LG_DUMP_DIR") ?? ".";
                    var path = System.IO.Path.Combine(dir, "liquidglass-legacy.png");
                    using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                    if (data != null)
                    {
                        using var fs = System.IO.File.Create(path);
                        data.SaveTo(fs);
                            _dumpedLegacy = true;
                        Diagnostics.Log($"[LG-DUMP] 旧路径图层已导出 {path}（{w}×{h}）");
                    }
                }
                catch (Exception ex)
                {
                    Diagnostics.Log("[LG-DUMP] 旧路径图层导出失败：" + ex.Message);
                }
            }

            Dispatcher.UIThread.Post(() =>
            {
                _bakeInFlight = false;
                // 烘焙结束，烘焙线程已经不再持有这些帧：把上限期间攒下的退役帧立刻收到 2。
                while (_retiredFrames.Count > 2)
                {
                    _retiredFrames[0].Dispose();
                    _retiredFrames.RemoveAt(0);
                }

                PerfDrawMs += sw.Elapsed.TotalMilliseconds;
                PerfDrawCount++;
                ReportPerf();

                // 绘制面已经卸载：这时才轮到释放渲染器和帧。
                if (_detachPending)
                {
                    _detachPending = false;
                    DisposeRendererAndFrames();
                    image?.Dispose();
                    return;
                }

                if (image == null)
                {
                    return;
                }

                // 绘制面已经卸载，这张图没有用了。
                if (VisualRoot == null)
                {
                    image.Dispose();
                    return;
                }

                // 旧的图可能还被渲染线程引用：交回租约，等渲染线程最后一笔绘制放掉才真正释放。
                RetireBaked(_baked);
                _baked = new SharedBakedImage(image);
                _bakedScale = renderScale;

                // 烘焙期间如果又有新的改动，保留脏标记，并立刻续烘最新帧——
                // 不等下一次 Render，省掉一拍合成延迟（同步优先）。
                if (_dirtyVersion == version)
                {
                    _dirty = false;
                }
                else
                {
                    _lastBakeRequestMs = Environment.TickCount;
                    RequestBake(renderScale);
                }

                // 烘焙完成到「本帧能画上新图」之间不再干等半拍：把重绘排进下一帧的
                // 渲染回调，InvalidateVisual 必然赶在该帧合成之前，不会被随机相位甩到再下一帧。
                var top = TopLevel.GetTopLevel(this);
                if (top != null)
                {
                    top.RequestAnimationFrame(_ => InvalidateVisual());
                }
                else
                {
                    InvalidateVisual();
                }

                if (frameStartMs > 0 && Environment.TickCount64 - _lastE2eLogMs > 1000)
                {
                    _lastE2eLogMs = Environment.TickCount64;
                    Diagnostics.Log($"端到端 抓屏开始→可上屏 {Environment.TickCount64 - frameStartMs}ms");
                }
            });
        });
    }

    /// <summary>
    /// 把烘焙请求丢给独立 WGL GPU 线程并同步等待结果。超时或失败返回 null，调用方回落 CPU。
    /// </summary>
    private SKImage? BakeWithGpu(SKImageInfo info, float renderScale, GlassRect[] rects,
        BackdropFrame? frame, float pixelScale, SKPointI origin, GlassStyle style)
    {
        // LG_NO_GPU=1：A/B 对照专用逃生门，强制走 CPU Legacy 烘焙
        if (string.Equals(Environment.GetEnvironmentVariable("LG_NO_GPU"), "1", StringComparison.Ordinal))
        {
            return null;
        }

        if (!_gpuTried)
        {
            _gpuTried = true;
            var engine = new GpuBakeEngine();
            if (engine.Start())
            {
                _gpuEngine = engine;
            }
        }

        var eng = _gpuEngine;
        if (eng == null)
        {
            return null;
        }

        using var done = new ManualResetEventSlim();
        SKImage? result = null;
        eng.Enqueue(new GpuBakeEngine.Request
        {
            Info = info,
            RenderScale = renderScale,
            Rects = rects,
            Frame = frame,
            PixelScale = pixelScale,
            Origin = origin,
            Style = style,
            Done = img =>
            {
                result = img;
                done.Set();
            }
        });
        return done.Wait(TimeSpan.FromMilliseconds(150)) ? result : null;
    }

    private GpuBakeEngine? _gpuEngine;
    private bool _gpuTried;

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
                    _luminanceMeasured = true;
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

    private bool TryBeginCapture()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null || _source == null || _captureInFlight)
        {
            return false;
        }

        try
        {
            // —— 物理坐标真值：控件→窗内 DIP（TranslatePoint，含岛根的 1.6 布局缩放）
            // × 窗口物理/DIP（GetWindowRect ÷ TopLevel.Bounds）。不能用 PointToScreen：
            // 它的缩放链在本机实测为 2.375，而真实合成比例是 2.4（布局 1.6 × 系统 1.5），
            // 用它算捕获矩形会让玻璃背景以屏幕原点为中心放大约 1.011 倍（Issue #1 背景偏移）。
            var p2sOrigin = this.PointToScreen(new Point(0, 0));
            var tl0 = this.TranslatePoint(new Point(0, 0), topLevel) ?? default;
            var tl64 = this.TranslatePoint(new Point(64, 64), topLevel) ?? new Point(64, 64);
            var layoutScaleX = (tl64.X - tl0.X) / 64.0;
            var layoutScaleY = (tl64.Y - tl0.Y) / 64.0;
            var winScaleX = topLevel.RenderScaling;
            var winScaleY = topLevel.RenderScaling;
            double winPhysX = p2sOrigin.X, winPhysY = p2sOrigin.Y;
            var haveWinRect = false;
            var hwnd = topLevel.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (hwnd != IntPtr.Zero && Win32.GetWindowRect(hwnd, out var wrc) &&
                topLevel.Bounds.Width > 1 && topLevel.Bounds.Height > 1)
            {
                winScaleX = (wrc.Right - wrc.Left) / topLevel.Bounds.Width;
                winScaleY = (wrc.Bottom - wrc.Top) / topLevel.Bounds.Height;
                winPhysX = wrc.Left;
                winPhysY = wrc.Top;
                haveWinRect = true;
                // 自动模式的烘焙封顶用这个值（见 CurrentRenderScale）：这才是「一个 DIP 对应
                // 多少物理像素」，TopLevel.RenderScaling 在岛窗口里返回 ≈1.0 不可用。
                if (double.IsFinite(winScaleX) && winScaleX > 0.05)
                {
                    _windowPixelScale = (float)winScaleX;
                }
            }
            if (!double.IsFinite(layoutScaleX) || layoutScaleX <= 0) layoutScaleX = 1;
            if (!double.IsFinite(layoutScaleY) || layoutScaleY <= 0) layoutScaleY = 1;

            // 控件 (0,0) 的真实物理位置与 X/Y 各自的总缩放（窗口无边框，客户区原点=窗口原点）。
            var originXd = haveWinRect ? winPhysX + tl0.X * winScaleX : p2sOrigin.X;
            var originYd = haveWinRect ? winPhysY + tl0.Y * winScaleY : p2sOrigin.Y;
            var scaleX = layoutScaleX * winScaleX;
            var scaleY = layoutScaleY * winScaleY;
            var scale = Math.Max(0.5f, (float)scaleX);
            if (!double.IsFinite(scaleX) || scaleX <= 0)
            {
                scale = (float)(topLevel.RenderScaling <= 0 ? 1 : topLevel.RenderScaling);
                scaleX = scaleY = scale;
            }
            // 变更检测用的整数原点（沿用旧语义）。
            var origin = new PixelPoint((int)Math.Round(originXd), (int)Math.Round(originYd));

            if (PerfEnabled && (DateTime.Now - _lastRulerLog).TotalSeconds >= 3)
            {
                _lastRulerLog = DateTime.Now;
                Diagnostics.Log($"[标尺] 真原点=({originXd:F1},{originYd:F1}) 真比例X={scaleX:F4} Y={scaleY:F4} " +
                                $"P2S原点=({p2sOrigin.X},{p2sOrigin.Y}) RenderScaling={topLevel.RenderScaling:F4} " +
                                $"布局比例=({layoutScaleX:F4},{layoutScaleY:F4}) 窗口比例=({winScaleX:F4},{winScaleY:F4})");
            }

            // 只抓玻璃行并集，不抓整块窗口：全窗口 BitBlt 与 DWM/输入处理抢 CPU 和显存带宽，
            // 会拖慢其它窗口的拖动响应（Issue #1 卡顿）。玻璃外的画面本就不可见——
            // 折射/亮度采样都落在玻璃行内，阴影与边光也不依赖抓屏内容。
            var hasRect = false;
            double uLeft = 0, uTop = 0, uRight = 0, uBottom = 0;
            foreach (var r in _rects)
            {
                if (!hasRect)
                {
                    uLeft = r.X;
                    uTop = r.Y;
                    uRight = r.X + r.Width;
                    uBottom = r.Y + r.Height;
                    hasRect = true;
                }
                else
                {
                    uLeft = Math.Min(uLeft, r.X);
                    uTop = Math.Min(uTop, r.Y);
                    uRight = Math.Max(uRight, r.X + r.Width);
                    uBottom = Math.Max(uBottom, r.Y + r.Height);
                }
            }

            if (!hasRect)
            {
                return false;
            }

            // 抓取边距必须盖住折射采样可能探出玻璃边缘的最远距离，否则越界像素被 Clamp 拉伸成
            // 「假反射」色带（Issue #1 Bug 5）。上游 backdrop 由合成器提供、天然无界；我们自行抓屏，
            // 用边距换同样的无界采样——着色器本身保持上游 Skia 语义（越界即 Clamp，见 GlassRenderer）。
            // 最大探出 = 折射位移（按短边收缩后）×2（色散角在角点可达 2 倍位移）+ 晃动采样偏移 3 DIP + 余量。
            var unionShort = Math.Min(uRight - uLeft, uBottom - uTop);
            var refractDip = Math.Min(_settings.ActiveRefractionAmount, unionShort * 0.5);
            // pad（抓取边距）保持保守：色散角在角点可达 2 倍位移 + 晃动采样偏移 3 + 余量 2，
            // 保证着色器采样永不越界（越界会被 Clamp 拉出「假反射」色带，Issue #1 Bug 5）。
            var reachDip = refractDip * 2.0 + 3.0 + 2.0;
            var pad = (int)Math.Ceiling(Math.Max(PaddingDip, reachDip) * scale);

            var leftPx = (int)Math.Floor(originXd + uLeft * scaleX) - pad;
            var topPx = (int)Math.Floor(originYd + uTop * scaleY) - pad;
            var rightPx = (int)Math.Ceiling(originXd + uRight * scaleX) + pad;
            var bottomPx = (int)Math.Ceiling(originYd + uBottom * scaleY) + pad;
            var width = rightPx - leftPx;
            var height = bottomPx - topPx;
            if (width <= 0 || height <= 0 || width > 8192 || height > 8192)
            {
                return false;
            }

            var screenRect = new SKRectI(leftPx, topPx, rightPx, bottomPx);

            // 有效采样区：每行玻璃外扩 reachPx（帧坐标，相对捕获原点）。着色器对背景的采样
            // 最多探出玻璃行 reachPx 远，只有这些区域的像素会影响玻璃画面；补边带的其余部分是
            // 行外的桌面（常见被最大化窗口的标题栏/文本），变化影响不到玻璃，不该触发重烘。
            // Issue（2026-12-05 希沃全天日志）：补边带里的文本每次变化都触发整块玻璃重绘。
            // 1.3.24 实测：reachPx 直接取了 pad 的公式，二者恒等，对比区==整帧，修复名存实亡。
            // 这里改用「真光学足迹」：折射位移（色散开启时角点 2 倍）+ 液面波最大振幅 7 DIP + 余量 2，
            // 与渲染器实际能采到的最远距离一致；色散关闭时比 pad 小约 10 DIP，这部分边带不参与对比。
            var opticalDip = refractDip * (_settings.ActiveChromaticAberration ? 2.0 : 1.0) + 7.0 + 2.0;
            var reachPx = (int)Math.Ceiling(opticalDip * scale);
            var sampleRegions = new List<SKRectI>(_rects.Count);
            foreach (var r in _rects)
            {
                // 帧坐标 = 控件 DIP × 真比例 + 真原点 − 捕获原点，与上面的捕获矩形同一套映射。
                var l = (int)Math.Floor(originXd + r.X * scaleX) - leftPx - reachPx;
                var t = (int)Math.Floor(originYd + r.Y * scaleY) - topPx - reachPx;
                var rr = (int)Math.Ceiling(originXd + (r.X + r.Width) * scaleX) - leftPx + reachPx;
                var bb = (int)Math.Ceiling(originYd + (r.Y + r.Height) * scaleY) - topPx + reachPx;
                sampleRegions.Add(new SKRectI(l, t, rr, bb));
            }

            // 阻塞往返放到线程池：mag 线程抓帧 + 像素拷贝 + 逐像素对比都在那边完成，UI 线程不等。
            // 对比也要搬下来：整帧逐像素扫一遍在 UI 线程上会跟重绘抢同一拍（p90 3ms 也是钱）。
            // 结果由 CompleteCapture 回 UI 线程换帧；串号作废落地晚于几何变化的旧帧。
            var source = _source;
            var serial = _captureSerial;
            var originSnap = new SKPointI(origin.X, origin.Y);
            var prevFrame = _frame;
            var hadBaked = _baked != null;
            _captureInFlight = true;
            _captureStartMs = Environment.TickCount64;
            Task.Run(() =>
            {
                BackdropFrame? frame = null;
                long capMs = 0;
                try
                {
                    var swCap = System.Diagnostics.Stopwatch.StartNew();
                    frame = source.Capture(screenRect, scale);
                    swCap.Stop();
                    capMs = swCap.ElapsedMilliseconds;
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[LG-DIAG] capture failed: " + ex.GetType().Name + " " + ex.Message);
                    Interlocked.Increment(ref _statFail);
                }

                // 逐像素比对放在这里：内容一模一样就不必换帧、不必重烘。
                var sameFrame = false;
                long diffMs = 0;
                if (frame != null && prevFrame != null && hadBaked)
                {
                    try
                    {
                        var swDiff = System.Diagnostics.Stopwatch.StartNew();
                        sameFrame = !FrameDiffers(prevFrame, frame, sampleRegions);
                        swDiff.Stop();
                        diffMs = swDiff.ElapsedMilliseconds;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("[LG-DIAG] diff failed: " + ex.GetType().Name + " " + ex.Message);
                    }
                }

                Dispatcher.UIThread.Post(() =>
                    CompleteCapture(frame, capMs, diffMs, sameFrame, serial, sampleRegions, originSnap, leftPx, topPx, scale));
            });
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine("[LG-DIAG] capture failed: " + ex.GetType().Name + " " + ex.Message);
            return false;
        }
    }

    /// <summary>抓帧落地（UI 线程）：对比换帧、刷新亮度、触发重烘与续抓。</summary>
    private void CompleteCapture(BackdropFrame? frame, long capMs, long diffMs, bool sameFrame, int serial,
        List<SKRectI> sampleRegions, SKPointI origin, int leftPx, int topPx, float scale)
    {
        _captureInFlight = false;

        // 抓屏耗时的滑动均值：一帧要 40ms 就别按 16ms 去排队，否则请求越堆越多、
        // 每一帧都在排队里变旧（占空比闸门在 tick 里用）。
        if (capMs > 0)
        {
            _captureCostEma = _captureCostEma <= 0.01f
                ? capMs
                : _captureCostEma * 0.82f + capMs * 0.18f;
            _captureCostEma = Math.Clamp(_captureCostEma, 1f, 400f);
        }

        if (frame == null)
        {
            // 抓不到（失败）不算空闲，保持全速重试
            return;
        }

        if (serial != _captureSerial)
        {
            // 几何已经变了，这帧是旧原点/旧矩形抓的，换上去必错位——直接丢弃，
            // 下一次 tick 会立刻按新几何重抓（_lastCapture 已被置 MinValue）。
            if (Environment.GetEnvironmentVariable("LG_PERF") == "1")
            {
                Diagnostics.Log($"[LG-PERF] 抓帧作废：串号 {serial}≠{_captureSerial}");
            }
            frame.Dispose();
            return;
        }

        try
        {
            // 抓屏照旧按刷新率进行，但内容没变就不必换帧、也就不必重烘焙。
            // 例外：采样原点或屏幕缩放变了（窗口平移、跨显示器），或抓取矩形变了（玻璃行并集
            // 整体平移）。原点和矩形决定背景贴在玻璃的哪个位置，此时即使像素相同也必须换帧，
            // 否则玻璃里的画面会与窗口错开。
            // 另一个例外：还没有任何烘焙结果（_baked == null）。启动首帧常常正赶上「窗口位置
            // 跳变、保持旧图」，直启烘焙被 _movedRetire 拦下；此后桌面静止，帧内容一直相同，
            // 若继续走下面的「相同就返回」，就永远烘不出第一张图，玻璃整层空白，直到桌面上
            // 恰有任何一个像素变化才突然出现（用户实测启动后要等很久才显示）。
            if (_baked != null && _frame != null && sameFrame)
            {
                var moved = _surfaceOrigin.X != origin.X
                            || _surfaceOrigin.Y != origin.Y
                            || _frame.ScreenRect.Left != leftPx
                            || _frame.ScreenRect.Top != topPx
                            || Math.Abs(_pixelScale - scale) > 0.001f;
                if (!moved)
                {
                    frame.Dispose();
                    // 抓到且相同才退避
                    _idleStreak = Math.Min(_idleStreak + 1, 20);
                    if (Environment.GetEnvironmentVariable("LG_PERF") == "1" && _idleStreak <= 3)
                    {
                        Diagnostics.Log($"[LG-PERF] 帧完全一致，对比={diffMs}ms 跳过换帧，退避 {_idleStreak}");
                    }
                    return;
                }
            }

            if (Environment.GetEnvironmentVariable("LG_PERF") == "1")
            {
                Diagnostics.Log($"[LG-PERF] 抓屏={capMs}ms 对比={diffMs}ms 换帧");
            }
            _idleStreak = 0;
            // 刚换帧说明背景在动：之后 400ms 内保持高频率抓屏（运动窗口）。
            _motionUntil = DateTime.UtcNow.AddMilliseconds(400);
            _surfaceOrigin = origin;
            _pixelScale = scale;
            if (_frame != null)
            {
                _retiredFrames.Add(_frame);
            }
            // 烘焙在跑时不能 Dispose（烘焙线程手里握着这些位图），但也不能任它无限涨：
            // 用户机器日志里 帧缓存 从 3 涨到 47，进程工作集同步从 130MB 冲到 900MB+，
            // 最后撞上宿主 1.4GiB 的看门狗被杀。这里留一个硬上限，烘焙结束时统一回收。
            var cap = _bakeInFlight ? 6 : 2;
            while (_retiredFrames.Count > cap)
            {
                _retiredFrames[0].Dispose();
                _retiredFrames.RemoveAt(0);
            }
            _frame = frame;
            _frameStartMs = _captureStartMs;

            // 换帧立即生效：亮度、脏标记（MarkDirty 内含 InvalidateVisual）。
            UpdateLuminance();
            MarkDirty();

            // 直启烘焙：不再等 InvalidateVisual 触发的下一拍 Render 才发现 bakeDue，
            // 省一整拍合成延迟（最多 ~16ms，用户实测延迟仍肉眼可辨，2026-12-05）。
            // 烘焙完成回调里已有 InvalidateVisual，会把新图送呈。
            if (!_bakeInFlight && !_movedRetire && VisualRoot != null)
            {
                _lastBakeRequestMs = Environment.TickCount;
                RequestBake(CurrentRenderScale());
            }

            // 背景在连续变化：按设定帧率的精确相位续抓，不等 16ms tick 栅格——
            // tick 对齐会把 60fps 别名到 30~45fps，运动时玻璃帧率肉眼可见地低。
            ScheduleNextCapture();
        }
        catch (Exception ex)
        {
            Console.WriteLine("[LG-DIAG] capture complete failed: " + ex.GetType().Name + " " + ex.Message);
            frame.Dispose();
        }
    }

    private bool _chainCaptureScheduled;

    /// <summary>换帧后按设定帧率的精确相位预约下一次抓屏（仅活跃期自续：帧再次相同就
    /// 在 CompleteCapture 早退，不再续链，静止退避仍由 tick 负责）。</summary>
    private void ScheduleNextCapture()
    {
        if (_chainCaptureScheduled)
        {
            return;
        }

        var rateMs = 1000.0 / Math.Clamp(_settings.CaptureFrameRate, 1, 120);
        var delay = rateMs - (DateTime.UtcNow - _lastCapture).TotalMilliseconds;
        if (delay <= 0)
        {
            if (!_captureInFlight && TryBeginCapture())
            {
                _lastCapture = DateTime.UtcNow;
                _statCaptures++;
            }
            return;
        }

        _chainCaptureScheduled = true;
        DispatcherTimer.RunOnce(() =>
        {
            _chainCaptureScheduled = false;
            if (!_captureInFlight && TryBeginCapture())
            {
                _lastCapture = DateTime.UtcNow;
                // 运动时绝大多数抓屏由这条续抓链发起，主巡检只负责「没在动」时的节流；
                // 这里不计数的话 [LG-STAT] 会把 20 次/秒报成 1 次/秒（1.3.29 的错）。
                _statCaptures++;
            }
        }, TimeSpan.FromMilliseconds(delay), DispatcherPriority.Input);
    }

    /// <summary>
    /// 比较两帧在有效采样区（每行玻璃外扩 reach，帧坐标）内是否有任何差异。
    /// 规则只有一条：逐像素完全相同才视为没变化；背景动一个像素也必须换帧重烘，
    /// 让玻璃跟住背景。
    ///
    /// 2026-12-06 之前这里是稀疏网格（按短边 48 格自适应，步长 2~16px），
    /// 只查了 6% 左右的像素：4×4 的格子里变化没落在采样点上就判成「帧相同」，
    /// 玻璃滞留旧画面（用户实测：背景逐帧变化时玻璃明显慢半拍）。
    /// 现在按 8 字节一组（两个像素）整块比，行尾剩单像素再退回三通道比；
    /// 第 4 字节是 GDI 写入的填充位，用掩码剔掉不参与比较。
    /// 实测整帧全扫 p50 1.9ms / p90 3.0ms，且已经搬到抓屏线程上跑，不占 UI 线程。
    /// 有效区之外的补边带不参与比较——那里可能是最大化窗口的文本，变了也照不进玻璃。
    /// </summary>
    private static unsafe bool FrameDiffers(BackdropFrame a, BackdropFrame b, List<SKRectI> regions)
    {
        var ia = a.Image;
        var ib = b.Image;
        if (ia.Width != ib.Width || ia.Height != ib.Height)
        {
            return true;
        }

        if (regions == null || regions.Count == 0)
        {
            return true;
        }

        using var pa = ia.PeekPixels();
        using var pb = ib.PeekPixels();
        if (pa == null || pb == null)
        {
            return true;
        }

        var baseA = (byte*)pa.GetPixels();
        var baseB = (byte*)pb.GetPixels();
        if (baseA == null || baseB == null)
        {
            return true;
        }

        // 两个像素共 8 字节：低 24 位是左像素的 BGR、第 32~55 位是右像素的 BGR，
        // 第 4 与第 8 字节（X 填充位）清零。
        const ulong PairMask = 0x00FFFFFF00FFFFFFUL;

        var w = ia.Width;
        var h = ia.Height;
        foreach (var region in regions)
        {
            var left = Math.Clamp(region.Left, 0, w);
            var top = Math.Clamp(region.Top, 0, h);
            var right = Math.Clamp(region.Right, 0, w);
            var bottom = Math.Clamp(region.Bottom, 0, h);
            if (right <= left || bottom <= top)
            {
                continue;
            }

            for (var y = top; y < bottom; y++)
            {
                var rowA = baseA + (long)y * pa.RowBytes;
                var rowB = baseB + (long)y * pb.RowBytes;
                var x = left;
                for (; x + 1 < right; x += 2)
                {
                    var va = Unsafe.ReadUnaligned<ulong>(rowA + (long)x * 4) & PairMask;
                    var vb = Unsafe.ReadUnaligned<ulong>(rowB + (long)x * 4) & PairMask;
                    if (va != vb)
                    {
                        return true;
                    }
                }

                // 行尾剩一个像素：只比 BGR 三通道。
                if (x < right)
                {
                    var pA = rowA + (long)x * 4;
                    var pB = rowB + (long)x * 4;
                    if (pA[0] != pB[0] || pA[1] != pB[1] || pA[2] != pB[2])
                    {
                        return true;
                    }
                }
            }
        }

        return false;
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
