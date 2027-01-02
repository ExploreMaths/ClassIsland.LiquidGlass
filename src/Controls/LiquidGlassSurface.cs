using ClassIsland.LiquidGlass.Rendering.Cpu;
using ClassIsland.LiquidGlass.Rendering.Dcomp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Line = Avalonia.Controls.Shapes.Line;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.LiquidGlass.Animation;
using ClassIsland.Core.Models.Components;
using ClassIsland.LiquidGlass.Models;
using ClassIsland.LiquidGlass.Interop;
using ClassIsland.LiquidGlass.Rendering;
using ClassIsland.LiquidGlass.Services;
using SkiaSharp;

namespace ClassIsland.LiquidGlass.Controls;

/// <summary>
// 液态玻璃绘制面。插入主界面 GridRoot 的第 0 层，职责如下：
// 1. 计算主界面每一行及整块岛屿的位置（含“岛屿分离”模式）；
// 2. 将玻璃矩形与材质参数转发至 DirectComposition 分层窗口；
// 3. 主界面长度变化时，由 <see cref="LiquidWobble"/> 驱动弹簧动画。
/// </summary>
public sealed partial class LiquidGlassSurface : Control
{
    private const double PaddingDip = 18;

    /// <summary>弹簧与投影超出布局边界的余量（DIP）。该余量由交换链留白承载，避免过冲部分被裁切。</summary>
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

    // 仅限 E2E：模拟课前/课后倒计时中逐帧缩短的进度条，每 30 秒由 100% 缩至 70% 后循环，
    // 用于在 CI 中复现「倒计时期间内存增长至 1.4GiB」。
    private static readonly bool DemoShrink =
        Environment.GetEnvironmentVariable("LG_DEMO_SHRINK") == "1";

    private DateTime _shrinkStart;
    private bool geometryLoggedDemo;

    private DateTime _demoStart;

    /// <summary>弹簧示例的起始时刻；为 <see cref="DateTime.MinValue"/> 表示未在演示。</summary>
    private DateTime _springPreviewStart = DateTime.MinValue;

    /// <summary>本次示例是否已经把宽度落到最短（只落一次）。</summary>
    private bool _springPreviewCollapsed;

    /// <summary>
    /// 触发一次弹簧示例。示例不改任何弹簧参数，也不另造缓动：
    /// 先把当前宽度直接落到最短（重置弹簧的当前值），再让常规弹簧把宽度拉回目标值，
    /// 因此看到的形变完全来自真实弹簧（刚度、阻尼、强度都按设置页里的值）。
    /// </summary>
    public void TriggerSpringPreview()
    {
        _springPreviewStart = DateTime.UtcNow;
        _springPreviewCollapsed = false;
        // 仅 E2E：玻璃是 DComp 分层窗口，桌面复制与 GDI 录屏都拍不到它。
        // 让后台把示例期间的后缓冲逐帧导出，才能直接看到玻璃有没有动。
        var dumpDir = Environment.GetEnvironmentVariable("LG_SPRING_DUMP_DIR");
        if (!string.IsNullOrWhiteSpace(dumpDir))
        {
            try
            {
                Directory.CreateDirectory(dumpDir);
                Environment.SetEnvironmentVariable("LG_SPRING_FRAMES", dumpDir);
                File.Create(Path.Combine(dumpDir, "go")).Dispose();
            }
            catch
            {
                // 导出失败不影响示例本身
            }
        }
    }

    private readonly GlassStyle _style = new();


    private ItemsControl? _itemsControl;
    private DispatcherTimer? _timer;

    private List<GlassRect> _rects = new();
    private PanelRect _panel;

    // CPU 软件渲染路径（RenderPath == "cpu"）：玻璃画在窗口内部的 WriteableBitmap 上。
    private CpuGlassRenderer? _cpu;
    private WriteableBitmap? _cpuBitmap;
    private Rect _cpuDest;
    private int _cpuBitmapW;
    private int _cpuBitmapH;
    private LuminanceSample? _cpuPendingSample;
    private DateTime _cpuRetryAt = DateTime.MinValue;
    private int _cpuVersion;
    private int _lastCpuBandCount;
    private DateTime _lastCpuErrorLog = DateTime.MinValue;


    /// <summary>窗口物理比例（GetWindowRect ÷ TopLevel.Bounds）。TopLevel.RenderScaling
    /// 在岛屿窗口中返回约 1.0，以其换算会按 1.0 倍绘制玻璃，导致边框模糊。</summary>
    private float _windowPixelScale;
    // [LG-STAT] 诊断记录：每 2 秒输出一行，分别记录抓取间隔、烘焙次数与阻塞次数。
    private int _statTicks;

    // 自动前景色（对应上游 Experiments 的 Adaptive luminance glass）：
    // 周期性测量玻璃背后背景的平均亮度：亮则黑字，暗则白字，中间灰阶平滑过渡。
    private float _luminanceTarget = 0.5f;
    private float _luminanceCurrent = 0.5f;

    // 每条玻璃带独立的 128 列采样、逐字独立反色（Issue #16）：
    // 每列各自维护亮度目标/平滑值与双阈值迟滞档位；每个字符按自身所在玻璃带与水平范围取黑/白，
    // 不同行互不污染，同一行甚至同一个 TextBlock 内都能逐字左黑右白。
    private sealed class SegmentBandState
    {
        public int BandId;
        public Rect Rect;
        public double Average;
        public readonly float[] LumTarget = CreateSampleArray(0.5f);
        public readonly float[] LumCurrent = CreateSampleArray(0.5f);
        public readonly double[] Gray = CreateSampleArray(-1.0);
    }

    private SegmentBandState[] _segmentBands = Array.Empty<SegmentBandState>();
    private int _bandSampleLogCount;
    private bool _segmentColorsDirty;
    private PanelRect _glassBounds;

    private static T[] CreateSampleArray<T>(T value)
    {
        var array = new T[LuminanceSample.ColumnCount];
        Array.Fill(array, value);
        return array;
    }

    // 文字反色的同帧门控：亮度判定需要切换档位时先行挂起，待 DComp 循环将携带新参数的帧
    // Present 上屏（PresentedVersion ≥ 提交时的参数版本）后，再于同一 UI tick 内修改文字颜色，
    // 使该帧玻璃明暗与该帧文字颜色同时生效。
    private double _pendingGray = -1;
    private int _pendingAckVersion;
    private DateTime _pendingSince;

    // 主界面中有少量文本将颜色写为本地值（如「无作业日」与课表汇总），
    // 宿主切换前景色时不会一并更新，此处单独记录并校正。
    private readonly record struct OriginalBrush(IBrush? Value, bool HadLocal);

    private readonly List<(WeakReference<TextBlock> Target, OriginalBrush Original)> _patchedText = new();
    // 「压在宿主自绘底板上的文字」（天气预警徽标「低温」等）：记录钉在 TextBlock 上的局部画刷实例，
    // 用引用是否仍相等来判断局部值有没有被宿主换掉，而不是比颜色（比颜色会与上一档的继承值撞色）。
    private readonly ConditionalWeakTable<TextBlock, OwnBackdropPin> _ownBackdropPinned = new();
    // 记录插件为分段自适应写进每个 TextBlock 的本地画刷，避免每秒兜底同步时重复分配/重绘。
    private readonly ConditionalWeakTable<TextBlock, SolidColorBrush> _adaptiveTextBrushes = new();
    // 行内 Run 与课程表分割线同样记住上一次写入的画刷，颜色未变时不再重复赋值；
    // 对 Run.Foreground 重复赋值会让 TextBlock 重新测量并触发 LayoutUpdated，
    // 若与布局触发的即时同步互相喂养会形成每帧布局死循环（E2E 启动阶段曾整窗冻住）。
    private readonly ConditionalWeakTable<Run, SolidColorBrush> _adaptiveRunBrushes = new();
    private readonly ConditionalWeakTable<Line, SolidColorBrush> _adaptiveLineBrushes = new();

    // 普通多字符 TextBlock 的逐字反色状态：把文本临时拆成同色组 Run，每个 Run 的 Foreground
    // 按组内字符中心所在采样列决定；只处理原本没有 Inlines 的纯文本块，带绑定 Run 的复杂内容保持不变。
    private sealed class SplitTextState
    {
        public string Source = string.Empty;
        public string Pattern = string.Empty;
        public byte Alpha = 255;
        public bool Synthetic;
        public string LastLogged = string.Empty;
    }

    private readonly ConditionalWeakTable<TextBlock, SplitTextState> _splitTextStates = new();

    private sealed class BandIdHolder
    {
        public int Id;
    }

    private static readonly ConditionalWeakTable<object, BandIdHolder> BandIds = new();
    private static int _nextBandId;

    /// <summary>给每条玻璃带分配稳定的身份：同一 Border/容器在布局变化、增删行后仍保持同一 id。</summary>
    private static int BandIdOf(object owner)
    {
        return BandIds.GetValue(owner, _ => new BandIdHolder { Id = Interlocked.Increment(ref _nextBandId) }).Id;
    }

    private sealed class OwnBackdropPin
    {
        public OwnBackdropPin(SolidColorBrush brush) => Brush = brush;

        public SolidColorBrush Brush { get; }
    }

    // 行内 Run（「距上课还剩」「秒」「本节」「长」等带 l-instructive 说明样式的标签）的前景由样式类
    // 独立设置、覆盖 TextBlock 前景，仅改 TextBlock.Foreground 管不到，需单独记录与反色（Issue #4 第1条）。
    private readonly List<(WeakReference<Run> Target, OriginalBrush Original)> _patchedRuns = new();
    // 课程表「分割线」组件（SeparatorComponent）是 Line，描边走 TextFillColorSecondaryBrush。
    // 资源级覆盖在提醒/遮罩期间会被撤销，只靠资源会让它比文字晚几秒才换色，故和文本一样直接记录并改 Stroke。
    private readonly List<(WeakReference<Line> Target, OriginalBrush Original)> _patchedLines = new();
    private DateTime _lastTextSync;
    // 上一次文本跟色所用档位。档位变化时立即重刷，不再等待 2 秒节流（实测文字变色明显滞后于画面）。

    // 宽度变化或文本重建时会新建 TextBlock，其画刷为宿主默认值（深色主题下为白色），
    // 而兜底同步周期为 1 秒，表现为「主界面宽度变化时文本短暂显示为白色」。
    // 布局一稳定就立刻补色，不再等兜底节流。
    private bool _layoutTextDirty;
    private bool _syncingText;
    private double _appliedGray = -1;
    private object? _originalForeground;
    private object? _originalForegroundEnabled;
    private bool _foregroundSaved;

    // 全自适应（AdaptiveFull）：材质随亮度变化，此处保存平滑后的当前帧取值。
    private double _dynBrightness;
    private double _dynContrast = 1;
    private double _dynBlur = 8;
    private double _dynSaturation = 1.5;
    private bool _dynInitialized;

    // 诊断用（LG_PERF=1 时每 2 秒输出一次绘制次数与平均耗时）。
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
    // 布局 / 宿主窗口位置变化后立即补做一次几何同步，合并同一 UI 帧内的多次触发。
    private bool _immediateTickQueued;

    // 宿主用 Avalonia 合成器的 implicit Offset 动画（WrapPanelResizingAnimationAssist）平移组件行：
    // TransformToVisual 只计算布局坐标，读不到合成线程上正在播放的偏移，玻璃会瞬间跳到终点
    // 而文字仍在滑动。下面用合成器上一帧的全局矩阵（与命中测试同源）补上这段动画位移。
    private static readonly System.Reflection.MethodInfo? ServerGlobalTransformMethod =
        typeof(CompositionVisual).GetMethod("TryGetServerGlobalTransform",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    private static readonly System.Reflection.PropertyInfo? CompositionRootProperty =
        typeof(CompositionVisual).GetProperty("Root",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic);
    private static bool _compositionReflectionProbed;
    private static System.Reflection.FieldInfo? _compositionServerField;
    private static System.Reflection.PropertyInfo? _serverReadbackProperty;
    private static System.Reflection.MethodInfo? _readbackNextReadMethod;
    private double _measuredAnimationDelta;
    private bool _geometryAnimating;
    private DateTime _geometryAnimationStart;
    private DateTime _lastAnimationLog = DateTime.MinValue;

    // 内存主动回收：宿主的 MemoryWatchDog 在 1.4GiB 时终止进程（实测被终止 50 次）。
    // 在达到阈值前释放可回收的图形缓存并执行一次强制回收，以压低峰值。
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

        // 负边距将绘制面扩展至布局范围之外：弹簧与投影会溢出岛屿边界，
        // 若绘制面紧贴 GridRoot 尺寸，溢出部分将被裁切，弹簧动画即不可见。
        Margin = new Thickness(-Overscan);
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;

        RenderOptions.SetEdgeMode(this, EdgeMode.Antialias);
    }

    /// <summary>2.0 仅保留 DirectComposition 一条渲染路径，Skia 光栅化器已移除。
    /// 保留以上属性仅为兼容设置页与诊断的既有调用点。</summary>
    public bool IsSkiaAvailable => false;

    public string? ShaderError => LastCompositionError;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _itemsControl ??= FindItemsControl();
        _rootGrid = _window.FindControl<Grid>("GridRoot");
        _window.PropertyChanged += OnHostWindowPropertyChanged;
        _window.PositionChanged += OnHostWindowPositionChanged;
        if (_rootGrid != null)
        {
            _rootGrid.PropertyChanged += OnHostRootPropertyChanged;
        }
        LineGlassInjector.Attach(_window, _itemsControl);
        LineGlassProbe.StartIfRequested(_window);

        StartDcomp();

        _lastTick = DateTime.UtcNow;
        // 优先级必须为 Input 而非 Render：挂载于 Render 的定时器会被宿主的每帧重绘
        //（时钟、进度条、文本）阻塞；实测设定 17ms 时实际 70~90ms 才执行一次，抓取仅 11~17 次/秒，
        // 这是「背景明显滞后、出现拖影」的根因。改为 Input 后 tick 41~47 次/秒、抓取 30~43 次/秒。
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Input, OnTick);
        _timer.Start();

        // 设置页改了预设或参数时，几何没变也要重新烘焙一次
        _settings.PropertyChanged += OnSettingsChanged;

        // 布局（宽度、行内容、模板重建）变化时置标记，下一 tick 立即补色。
        LayoutUpdated += OnLayoutUpdatedText;

        if (Environment.GetEnvironmentVariable("LG_DUMP_TEXT") == "1")
        {
            DispatcherTimer.RunOnce(DumpText, TimeSpan.FromSeconds(3));
        }

        Current = this;
        SettingsProbe.StartIfRequested();
        WeatherHourlyProbe.StartIfRequested();
        StartComponentProbeIfRequested();
    }

    /// <summary>诊断用：输出主窗口中每条文字的颜色、透明度与可用状态。</summary>
    private void DumpText()
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top == null)
            {
                Diagnostics.Log("[TEXT] 导出失败：无窗口");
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
                Diagnostics.Log($"[TEXT] \"{tb.Text!.Trim()}\" 色={fg} 透明度={tb.Opacity:0.00} 启用={tb.IsEnabled}");
            }

            Diagnostics.Log($"[TEXT] 导出完成 n={count}");
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[TEXT] 导出异常 " + ex.Message);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _window.PropertyChanged -= OnHostWindowPropertyChanged;
        _window.PositionChanged -= OnHostWindowPositionChanged;
        if (_rootGrid != null)
        {
            _rootGrid.PropertyChanged -= OnHostRootPropertyChanged;
        }
        _settings.PropertyChanged -= OnSettingsChanged;
        if (ReferenceEquals(Current, this))
        {
            Current = null;
        }
        _backdrop?.Dispose();
        _backdrop = null;
        _cpu?.Dispose();
        _cpu = null;
        _cpuBitmap = null;
        _backdropTried = false;
        _timer?.Stop();
        _timer = null;
        RestoreForeground();
        RestorePatchedText();
        RestorePatchedWeatherIcons();

        base.OnDetachedFromVisualTree(e);
    }

    private void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GlassSettings.RenderPath))
        {
            SwitchRenderPath();
        }

        if (e.PropertyName == nameof(GlassSettings.SegmentedForeground))
        {
            ResetSegmentForegroundLevels();
            _layoutTextDirty = true;
            _lastTextSync = DateTime.MinValue;
            if (!_settings.SegmentedForeground)
            {
                RestoreAllSplitTextBlocks();
            }
            Diagnostics.Log($"[FG] 分段反色={(_settings.SegmentedForeground ? "开启" : "关闭")}");
        }

        MarkDirty();
    }

    /// <summary>切换渲染路径（dcomp ↔ cpu）：拆掉旧路径的资源，按新路径重新初始化。</summary>
    private void SwitchRenderPath()
    {
        _backdrop?.Dispose();
        _backdrop = null;
        _cpu?.Dispose();
        _cpu = null;
        _cpuBitmap = null;
        _cpuBitmapW = 0;
        _cpuBitmapH = 0;
        _cpuPendingSample = null;
        _cpuVersion = 0;
        _lastCpuBandCount = 0;
        _cpuRetryAt = DateTime.MinValue;
        _backdropTried = false;
        _rects = new List<GlassRect>();
        LastCompositionError = null;
        Diagnostics.Log($"[INIT] 渲染路径切换为 {(_settings.IsCpuRenderPath ? "cpu" : "dcomp")}");
        StartDcomp();
        InvalidateVisual();
    }

    /// <summary>标记玻璃需要重画并递增版本号（DComp 下几何与参数变化会直接转发至帧循环，此处仅保持一致）。</summary>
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
            // 定时器在 UI 线程上跑：任何未捕获异常都会变成未处理异常导致进程终止。
            // 捕获后限频记录。玻璃可短暂停止刷新，但不得导致进程终止。
            if ((DateTime.UtcNow - _lastTickErrorLog).TotalSeconds > 5)
            {
                _lastTickErrorLog = DateTime.UtcNow;
                Diagnostics.Log($"[ERR] OnTick {ex.GetType().Name} {ex.Message}");
            }
        }
    }

    /// <summary>
    /// 内存主动回收：工作集超过 1.1GiB 时清理图形缓存并强制 GC；以一次数十毫秒的代价，
    /// 避免被宿主的 1.4GiB 内存监控终止（现场曾一天被终止 50 次）。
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
            // 回收失败不得导致进程退出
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

        Diagnostics.Log($"[MEM] 超限回收 {before}MB→{after}MB");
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

        var cpuPath = _settings.IsCpuRenderPath;

        if (IsInEditMode())
        {
            if (_rects.Count > 0)
            {
                _rects = new List<GlassRect>();
                InvalidateVisual();
            }
            // 编辑模式同样收起独立玻璃窗口：原先只清 _rects 不隐藏窗口，玻璃会残留在编辑器后方。
            _backdrop?.Hide();
            ClearCpuFrame();
            _geometryAnimating = false;
            return;
        }

        if (cpuPath)
        {
            // CPU 渲染器初始化失败（如 Magnification 暂不可用）时每 3 秒重试一次。
            if (_cpu == null)
            {
                if (now >= _cpuRetryAt)
                {
                    StartCpu();
                }

                if (_cpu == null)
                {
                    _geometryAnimating = false;
                    SetTickInterval(false, idle: true);
                    return;
                }
            }
        }
        else
        {
            // 无 backdrop 时不绘制玻璃，失败原因记录于 LastCompositionError，并在设置页显示。
            if (_backdrop == null)
            {
                _geometryAnimating = false;
                SetTickInterval(false, idle: true);
                return;
            }

            if (_backdrop.HasStopped)
            {
                Diagnostics.Log("[DRAW] 帧循环停止：捕获排除未生效");
                _backdrop.Dispose();
                _backdrop = null;
                _geometryAnimating = false;
                SetTickInterval(false, idle: true);
                return;
            }
        }

        if (!IsHostVisible())
        {
            if (_rects.Count > 0)
            {
                _rects = new List<GlassRect>();
                InvalidateVisual();
            }
            _backdrop?.Hide();
            ClearCpuFrame();
            _geometryAnimating = false;
            SetTickInterval(false, idle: true);
            return;
        }

        // CPU 路径：上一拍渲染时采到的亮度采样在本拍开头生效（对应 DComp 的 Luminance 回调）。
        if (cpuPath && _cpuPendingSample != null)
        {
            ApplyLuminanceSample(_cpuPendingSample);
            _cpuPendingSample = null;
            StepAdaptiveForeground(0);
        }

        var rects = MeasureRects();
        var geometryAnimating = _measuredAnimationDelta > 0.35;
        if (geometryAnimating != _geometryAnimating)
        {
            _geometryAnimating = geometryAnimating;
            if (geometryAnimating)
            {
                _geometryAnimationStart = DateTime.UtcNow;
            }

            if ((DateTime.UtcNow - _lastAnimationLog).TotalSeconds > 1)
            {
                _lastAnimationLog = DateTime.UtcNow;
                Diagnostics.Log($"[ANIM] 宿主合成动画{(geometryAnimating ? "开始" : "结束")} 偏差={_measuredAnimationDelta:F1}");
            }
        }
        if (rects.Count == 0)
        {
            _geometryAnimating = false;
            // 无任何可见行：收起玻璃，但保留低频巡检，待行重新出现后恢复。
            if (_rects.Count > 0)
            {
                _rects = rects;
                _backdrop?.Hide();
                ClearCpuFrame();
                Diagnostics.Log("[DRAW] 无可见行，隐藏玻璃");
            }

            SetTickInterval(false, idle: true);
            return;
        }

        // 自适应预设的模糊与饱和度均来源于亮度，必须主动把亮度送入 StepAdaptive*，
        // 否则 _dynBlur 始终保持初值。
        if (_backdrop != null)
        {
            _backdrop.SettingsAdaptive = _settings.ActiveAdaptiveBackground || _settings.ActiveAdaptiveForeground;
        }

        SyncNotificationForeground();
        StepForegroundFreeze();
        if (_settings.ActiveAdaptiveBackground || _settings.ActiveAdaptiveForeground)
        {
            StepAdaptiveForeground(dt);
            StepAdaptiveBackground(dt);
        }

        // 弹簧与预设无关：五个预设共用同一实现，仅在长度（X）方向跟随。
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
                Diagnostics.Log($"[DEMO] 收缩压测 基准={panelDemo.Width:0}×{panelDemo.Height:0}");
            }

            rects = shrunk;
        }

        _rects = rects;
        if (rects.Count > 0)
        {
            _glassBounds = Union(rects);
        }

        var ver = cpuPath ? ForwardToCpu(rects) : ForwardToBackdrop(rects);
        if (ver > 0)
        {
            _submittedParamVersion = ver;
        }
        // 新参数已提交：将版本号记录到挂起的文字反色请求，待其上屏后生效。
        if (_pendingGray >= 0 && _pendingAckVersion <= 0 && ver > 0)
        {
            _pendingAckVersion = ver;
        }

        ApplyPendingForegroundIfPresented();
        SyncTextForeground();

        // 存在挂起的文字反色时，需逐帧等待 Present 回执，不可退回 250ms 巡检周期；
        // 弹簧未停止前同样保持 16ms，否则单步跨越数十毫秒，动画将被抽成数个台阶。
        // 宿主合成器 Offset 动画播放期间也必须高频跟随，否则玻璃停留在旧位置直到巡检才发现已错开。
        var springing = !_wobble.IsIdle;
        var animating = springing || _geometryAnimating;
        SetTickInterval(animating, idle: _pendingGray < 0 && !animating);
    }

    /// <summary>
    /// 按当前「巡检频率」重新计算定时器间隔，供设置页改值时调用。
    /// 旧实现改该值会重建整个玻璃窗口，拖动滑块时玻璃会闪一下白；此处只改间隔。
    /// </summary>
    public void ApplyFrameRate()
    {
        SetTickInterval(animating: !_wobble.IsIdle, idle: _pendingGray < 0 && _wobble.IsIdle);
    }

    /// <summary>动画期间按 60fps 执行，其余时间按「抓取帧率」巡检，避免空转。</summary>
    private void SetTickInterval(bool animating, bool idle = false)
    {
        if (_timer == null)
        {
            return;
        }

        // 存在挂起的文字反色时按 8ms 执行，以缩短等待 Present 回执的窗口。
        // idle：无可见行时的低频巡检，仅用于等待行重新出现。
        var cpuPath = _settings != null && _settings.IsCpuRenderPath;
        var want = _pendingGray >= 0
            ? 8.0
            // CPU 路径没有独立合成器：每一拍 tick 就是新的一帧，必须按抓取帧率持续驱动，
            // 否则玻璃会停在提交时的旧画面。隐藏/无行时降为 60ms 巡检等待恢复。
            : cpuPath
                ? (idle && _rects.Count == 0 ? 60.0 : 1000.0 / Math.Clamp(_settings!.CaptureFrameRate, 1, 120))
                : idle
                // 自适应前景需在背景变暗或变亮后尽快切换档位：空闲巡检不可延长至 250ms，
                // 否则采样点稀疏，倒计时结束后文字要等两三拍才反色。
                ? (_settings.ActiveAdaptiveForeground ? 60.0 : 250.0)
                : animating
                    ? 16.0
                    : 1000.0 / Math.Clamp(_settings.CaptureFrameRate, 1, 120);
        if (Math.Abs(_timer.Interval.TotalMilliseconds - want) > 1)
        {
            _timer.Interval = TimeSpan.FromMilliseconds(want);
        }
    }

    private Grid? _rootGrid;

    /// <summary>
    /// 主界面是否真正对用户可见。ClassIsland 的「隐藏主界面 / 上课自动隐藏 / 隐藏规则」
    /// 不是隐藏原生窗口，而是把 GridRoot 的 IsVisible 置为 false（原生窗口仍在桌面透明驻留）；
    /// 原生 Window.Hide、最小化、窗口不透明度归 0 同样要求玻璃渲染层一并收起。
    /// </summary>
    private bool IsHostVisible()
    {
        try
        {
            if (!_window.IsVisible || !IsEffectivelyVisible)
            {
                return false;
            }

            _rootGrid ??= _window.FindControl<Grid>("GridRoot");
            if (_rootGrid != null && !_rootGrid.IsVisible)
            {
                return false;
            }

            if (_itemsControl != null && !_itemsControl.IsEffectivelyVisible)
            {
                return false;
            }

            if (_window.Opacity < 0.01)
            {
                return false;
            }

            var hwnd = _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (hwnd != IntPtr.Zero && (!Win32.IsWindowVisible(hwnd) || Win32.IsIconic(hwnd)))
            {
                return false;
            }

            return true;
        }
        catch
        {
            return true;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty)
        {
            SyncBackdropVisibilityNow();
        }
    }

    private void OnHostWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == OpacityProperty)
        {
            SyncBackdropVisibilityNow();
        }
    }

    private void OnHostRootPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty)
        {
            SyncBackdropVisibilityNow();
        }
    }

    /// <summary>显隐属性变化当拍立即同步玻璃窗口，不等下一次 60~250ms 的空闲巡检。</summary>
    private void SyncBackdropVisibilityNow()
    {
        if (_settings.IsCpuRenderPath)
        {
            if (!IsHostVisible())
            {
                _rects = new List<GlassRect>();
                ClearCpuFrame();
            }
            return;
        }

        if (_backdrop == null)
        {
            return;
        }

        if (!IsHostVisible())
        {
            _rects = new List<GlassRect>();
            _backdrop.Hide();
        }
        // 恢复可见不在这里立即 ShowWindow：由下一拍 MeasureRects 提交最新几何后，
        // 帧循环画完并 Present 新帧再显示窗口，避免闪出隐藏前的旧帧。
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

    private static void EnsureCompositionReflection()
    {
        if (_compositionReflectionProbed)
        {
            return;
        }

        _compositionReflectionProbed = true;
        try
        {
            var assembly = typeof(CompositionVisual).Assembly;
            var targetType = assembly.GetType("Avalonia.Rendering.Composition.CompositionTarget");
            var serverType = assembly.GetType("Avalonia.Rendering.Composition.Server.ServerCompositionTarget");
            var indicesType = assembly.GetType("Avalonia.Rendering.Composition.Server.ReadbackIndices");
            _compositionServerField = targetType?.GetField("<Server>k__BackingField",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            _serverReadbackProperty = serverType?.GetProperty("Readback",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic);
            _readbackNextReadMethod = indicesType?.GetMethod("NextRead",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic);
        }
        catch
        {
            // 内部结构变化时保持为 null，退回布局坐标。
        }
    }

    /// <summary>
    /// 刷新合成器读回快照（等同命中测试前的 NextRead）。Avalonia 只在命中测试时才推进
    /// ReadIndex，不主动刷新的话无鼠标输入时读到的永远是未初始化/过期的一帧。
    /// </summary>
    private static void RefreshCompositionReadbackSnapshot(Visual visual)
    {
        EnsureCompositionReflection();
        if (_compositionServerField == null || _serverReadbackProperty == null ||
            _readbackNextReadMethod == null || CompositionRootProperty == null)
        {
            return;
        }

        try
        {
            var compositionVisual = ElementComposition.GetElementVisual(visual);
            var root = compositionVisual == null ? null : CompositionRootProperty.GetValue(compositionVisual);
            var server = root == null ? null : _compositionServerField.GetValue(root);
            var readback = server == null ? null : _serverReadbackProperty.GetValue(server);
            if (readback != null)
            {
                _readbackNextReadMethod.Invoke(readback, null);
            }
        }
        catch
        {
            // 读回刷新失败时仍用上一次快照或退回布局坐标。
        }
    }

    /// <summary>
    /// 读取合成器上一帧算出的视觉全局矩阵（Avalonia 命中测试同源）。
    /// 该矩阵包含合成线程上正在播放的 implicit Offset 动画，布局 TransformToVisual 读不到。
    /// 通过反射调用 internal 方法，版本不匹配时返回 null，由调用方退回布局坐标。
    /// </summary>
    private static Matrix? TryReadServerGlobalMatrix(Visual visual)
    {
        if (ServerGlobalTransformMethod == null)
        {
            return null;
        }

        try
        {
            var compositionVisual = ElementComposition.GetElementVisual(visual);
            if (compositionVisual == null)
            {
                return null;
            }

            if (ServerGlobalTransformMethod.Invoke(compositionVisual, null) is Matrix matrix)
            {
                return matrix;
            }
        }
        catch
        {
            // 合成器尚未出帧或内部 API 不可用：退回布局坐标。
        }

        return null;
    }

    /// <summary>
    /// 将布局矩形修正到「合成器当前实际渲染位置」。ClassIsland 的
    /// WrapPanelResizingAnimationAssist 会给行/组件的 composition Offset 加 300ms 隐式动画，
    /// 这期间 TransformToVisual 已经是动画终点，直接画玻璃会与仍在滑动的文字错开。
    /// 这里用合成矩阵相对布局矩阵的差量（P = 布局⁻¹ × 合成）把布局矩形平移到动画当前位置；
    /// 同时累计最大偏差，驱动高频跟随直到动画结束。
    /// </summary>
    private Rect ApplyCompositedAnimation(Visual visual, Rect layoutRect, Visual? reference,
        Matrix? referenceServer, ref double maxDelta)
    {
        if (reference == null || referenceServer == null)
        {
            return layoutRect;
        }

        var visualServer = TryReadServerGlobalMatrix(visual);
        if (visualServer == null)
        {
            return layoutRect;
        }

        // 布局：视觉本地 → 参照物；合成：视觉本地 → 同一参照物。
        var layoutMatrix = visual.TransformToVisual(reference);
        var refToSurface = reference.TransformToVisual(this);
        if (layoutMatrix == null || refToSurface == null ||
            !layoutMatrix.Value.TryInvert(out var layoutInverse) ||
            !referenceServer.Value.TryInvert(out var referenceServerInverse))
        {
            return layoutRect;
        }

        var serverInReference = visualServer.Value * referenceServerInverse;
        // 点按行向量变换：布局点 → 本地 → 合成参照系，即 inv(布局) × 合成。
        var compositedDelta = layoutInverse * serverInReference;

        var localRect = new Rect(0, 0, visual.Bounds.Width, visual.Bounds.Height);
        var layoutInReference = localRect.TransformToAABB(layoutMatrix.Value);
        var animatedInReference = layoutInReference.TransformToAABB(compositedDelta);
        var animated = animatedInReference.TransformToAABB(refToSurface.Value);

        if (!double.IsFinite(animated.X) || !double.IsFinite(animated.Y) ||
            !double.IsFinite(animated.Width) || !double.IsFinite(animated.Height))
        {
            return layoutRect;
        }

        var dx = Math.Abs(animated.X - layoutRect.X);
        var dy = Math.Abs(animated.Y - layoutRect.Y);
        var dw = Math.Abs(animated.Width - layoutRect.Width);
        var dh = Math.Abs(animated.Height - layoutRect.Height);
        var delta = Math.Max(Math.Max(dx, dy), Math.Max(dw, dh));
        // 异常巨大偏移说明矩阵读取有误（例如窗口切换过程中读到了另一目标的旧帧），不用它。
        if (delta > 4096)
        {
            return layoutRect;
        }

        if (delta > maxDelta)
        {
            maxDelta = delta;
        }

        return animated;
    }

    /// <summary>将 ItemsControl 中每个已实现的容器换算为本控件坐标（指定 onlyContainer 时只算该行，供探针核对单行玻璃带）。</summary>
    private List<GlassRect> MeasureRects(Control? onlyContainer = null)
    {
        _measuredAnimationDelta = 0;
        var list = new List<GlassRect>();
        var items = _itemsControl;
        if (items == null || !items.IsEffectivelyVisible)
        {
            return list;
        }

        // 先让合成器读回最新完成帧，后面的矩阵读取都基于同一帧快照。
        RefreshCompositionReadbackSnapshot(this);

        var radius = ReadAppSetting<double>("RadiusX", 8);

        // 合成器读回异常（窗口被遮挡后不再出帧等）时，最多跟随 5 秒就退回布局坐标，
        // 否则会一直用过期矩阵把玻璃钉在旧位置并维持 16ms 空转。
        var trackCompositedAnimation = !_geometryAnimating ||
            (DateTime.UtcNow - _geometryAnimationStart).TotalSeconds < 5.0;

        // 合成器矩阵的参照物：优先取不会被行/组件隐式动画平移的窗口/根节点。
        Visual? reference = null;
        Matrix? referenceServer = null;
        if (trackCompositedAnimation)
        {
            foreach (var candidate in new Visual?[] { _window, _rootGrid, _itemsControl, TopLevel.GetTopLevel(this) })
            {
                if (candidate == null || candidate.TransformToVisual(this) == null)
                {
                    continue;
                }

                var server = TryReadServerGlobalMatrix(candidate);
                if (server != null)
                {
                    reference = candidate;
                    referenceServer = server;
                    break;
                }
            }
        }

        var dumpGeom = Environment.GetEnvironmentVariable("LG_DUMP_GEOM") == "1";
        foreach (var container in items.GetRealizedContainers())
        {
            if (onlyContainer != null && !ReferenceEquals(container, onlyContainer))
            {
                continue;
            }

            if (!container.IsEffectivelyVisible || container.Bounds.Width < 1 || container.Bounds.Height < 1)
            {
                continue;
            }

            if (dumpGeom)
            {
                var cm = container.TransformToVisual(this);
                var cr = new Rect(0, 0, container.Bounds.Width, container.Bounds.Height)
                    .TransformToAABB(cm ?? default);
                Diagnostics.Log($"[GEOM] 行 {container.GetType().Name} 局部=({container.Bounds.X:F1},{container.Bounds.Y:F1}) {container.Bounds.Width:F1}×{container.Bounds.Height:F1} 控件内=({cr.X:F1},{cr.Y:F1}) {cr.Width:F1}×{cr.Height:F1}");
            }

            var matrix = container.TransformToVisual(this);
            if (matrix == null)
            {
                continue;
            }

            // 「主界面行设置」里的液态玻璃有三档：只有「使用液态玻璃」的行产生玻璃，
            // 「使用原版界面」与「不显示」都不产生玻璃，与任何透明度设置无关。
            var lineSettings = container.DataContext as MainWindowLineSettings;
            if (LineGlassStore.GetMode(items, lineSettings) != LineGlassMode.Glass)
            {
                continue;
            }

            // 实际可见的是容器内的 .line-background 边框（宽度可能小于整行容器），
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
                    Diagnostics.Log($"[GEOM] 底边框 ({border.Bounds.X:F1},{border.Bounds.Y:F1}) {border.Bounds.Width:F1}×{border.Bounds.Height:F1} 控件内=({br.X:F1},{br.Y:F1}) {br.Width:F1}×{br.Height:F1} 透明度={RowOpacity(border):0.00} 背景={border.Background}");
                }
                if (!border.IsEffectivelyVisible || border.Bounds.Width < 8 || border.Bounds.Height < 4)
                {
                    continue;
                }

                // 这一行有没有玻璃完全由行设置里的外观模式决定，透明度只影响玻璃的 alpha。
                // 旧实现按「沿祖先链累乘的不透明度」判定岛屿是否存在，宿主悬停淡出
                // （整行 Opacity=0.05）会把行从岛屿集合里抹掉，并集宽度阶跃，弹簧随之收缩回弹。

                // 玻璃是否存在只由行设置里的外观模式决定，不再看该行的「背景不透明度」：
                // 岛屿的半透明底色已由本插件置空，玻璃若再乘一次 0.5，只会和背后没折射过的
                // 桌面混叠，把折射、色散全冲淡。
                // 行的「不透明度」设置与宿主悬停淡出仍作用于玻璃的 alpha（否则会出现
                // 「文字已经淡出、玻璃还是实心」），但它们不参与「有没有玻璃」的判定。
                // 直接使用沿祖先链累乘得到的实际不透明度：它已经包含行设置不透明度与宿主悬停淡出
                // （悬停时宿主把整行 Opacity 改为 0.05）。不要再除一次行设置值，否则 Opacity=0.05 的行
                // 悬停时玻璃 alpha 会被放大成 1（文字已淡出、玻璃仍实心），非悬停时行设置也会被完全抵消。
                var opacityChain = RowOpacity(border.GetVisualParent() ?? border);
                var alpha = Math.Clamp(opacityChain, 0.0, 1.0);

                var borderMatrix = border.TransformToVisual(this);
                if (borderMatrix == null)
                {
                    continue;
                }

                // border.Bounds 为相对父容器的坐标，borderMatrix 为「边框自身坐标系 → 本控件」的变换，
                // 直接相乘会重复计算父容器偏移，导致玻璃整体右移。
                var shape = new Rect(0, 0, border.Bounds.Width, border.Bounds.Height)
                    .TransformToAABB(borderMatrix.Value);
                // 组件行/整行正在播放合成器 Offset 动画时，布局矩阵已是动画终点；
                // 用上一帧合成矩阵把玻璃带修正到文字当前实际所在位置。
                shape = ApplyCompositedAnimation(border, shape, reference, referenceServer,
                    ref _measuredAnimationDelta);
                var bg = border.Background;
                var bgTxt = bg switch
                {
                    Avalonia.Media.ISolidColorBrush sb => sb.Color.ToString(),
                    null => "null",
                    _ => bg.ToString()
                };
                shapes.Add(new GlassRect(shape.X, shape.Y, shape.Width, shape.Height, radius, alpha, BandIdOf(border)));
            }

            if (shapes.Count > 0)
            {
                list.AddRange(shapes);
                continue;
            }

            // 该行确实带有行底色边框，但边框为透明（主题中无可见岛屿）：原版界面本就没有底色，
            // 这里不能退回容器矩形，否则会凭空给空行糊一块玻璃。
            if (anyLineBorder)
            {
                continue;
            }

            var rect = new Rect(0, 0, container.Bounds.Width, container.Bounds.Height)
                .TransformToAABB(matrix.Value);
            rect = ApplyCompositedAnimation(container, rect, reference, referenceServer,
                ref _measuredAnimationDelta);
            list.Add(new GlassRect(rect.X, rect.Y, rect.Width, rect.Height, radius, BandId: BandIdOf(container)));
        }

        // 合并整岛时仅剔除完全不透明的行（Opacity=0）：其余行的淡出只影响 alpha，
        // 不得影响并集几何，否则悬停淡出会让岛屿集合增删、玻璃宽度跳变。
        var visible = list.FindAll(r => r.Opacity > 0.0);
        _anyIslandRowVisible = visible.Count > 0;
        if (visible.Count == 0)
        {
            return new List<GlassRect>();
        }

        // 每一行独立成块：不再把多行并成一条整岛。
        // 并集几何会横跨不同亮度的背景（例如深色导航条与下方浅色内容），
        // 单块玻璃只能取一个亮度判定文字颜色，必然出现「深底黑字」或「文字随行淡入淡出反复翻色」。
        return visible;
    }

    /// <summary>
    /// 该行的实际不透明度：沿祖先链累乘至窗口本身（含玻璃控件自身与主窗口的 Opacity）。
    /// 主界面在鼠标悬浮时会整体或逐行淡出；玻璃为独立分层窗口，若不参与累乘，将出现「文字已淡出、玻璃仍不透明」。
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
            $"[GEOM] 玻璃 ({Bounds.X:F0},{Bounds.Y:F0}) {Bounds.Width:F0}×{Bounds.Height:F0} " +
            $"父={parentBounds.Width:F0}×{parentBounds.Height:F0} 行={builder.ToString().TrimEnd('；')}");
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
    /// 仅在长度（X）方向跟随：主界面变长或变短时，玻璃先滞后一帧，再带一次过冲回弹；
    /// 组件突然出现时即表现为「被拉长」。高度方向不参与弹簧——增删行时岛屿会在窗口内
    /// 重新居中，整块纵向缩放会将玻璃绘制到行外（Issue #1 Bug 1 的「瞬移半高」）。
    /// </para>
    /// </summary>
    private List<GlassRect> StepSpring(List<GlassRect> rects, DateTime now, double dt)
    {
        _wobble.Stiffness = Math.Clamp(_settings.WobbleFrequency, 0.5, 12);
        _wobble.Damping = Math.Clamp(_settings.WobbleDamping, 0.05, 1.5);

        var panel = Union(rects);

        // 弹簧示例：演示对象就是弹簧本身，因此与弹簧开关无关。
        // 关闭弹簧时若直接返回，「弹簧示例」按钮点了就完全没有反应（用户反馈的原样）。
        var previewing = false;
        if (_springPreviewStart != DateTime.MinValue)
        {
            var elapsed = (now - _springPreviewStart).TotalSeconds;
            if (!_springPreviewCollapsed)
            {
                _springPreviewCollapsed = true;
                previewing = true;
                var shortWidth = Math.Max(80, panel.Width * 0.55);
                // 先把目标拉齐到布局宽度，再把「当前几何」压到最短：
                // 目标不动，接下来的形变就是真实弹簧拉回去（含它自己的过冲与阻尼）。
                _wobble.Reset(panel.Width, panel.Height);
                _wobble.SetCurrent(shortWidth, panel.Height);
                Diagnostics.Log($"[SPRING] 示例 {panel.Width:0}→{shortWidth:0}");
            }
            else if (elapsed > 2.0)
            {
                _springPreviewStart = DateTime.MinValue;
                _springPreviewCollapsed = false;
            }
            else
            {
                previewing = true;
            }
        }

        // 弹簧关闭时完全走宿主默认行为：玻璃几何直接等于布局矩形，不做任何形变、
        // 滞后或液面波，等同 ClassIsland 自身「宽度直接改变」的效果。
        if (!_settings.WobbleEnabled && !previewing)
        {
            _wobble.Reset(panel.Width, panel.Height);
            _panel = panel;
            return rects;
        }

        if (DemoWobble)
        {
            // 仅供录制与压测：将面板目标宽度阶跃拉动，复现「行内多出或少了一个组件」。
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

        // 示例只作用于玻璃：主界面文字与组件保持原位，不参与拉伸。
        var scaled = ApplySpringWidth(rects, panel, previewing, out _);
        return scaled;
    }

    private List<GlassRect> ApplySpringWidth(List<GlassRect> rects, PanelRect panel, bool forceSpring, out double factorApplied)
    {
        factorApplied = 1.0;
        // 示例期间即便弹簧是关闭的、强度被拖到 0，也要按标准强度演示一次。
        var strength = _settings.WobbleEnabled || forceSpring ? Math.Clamp(_settings.WobbleStrength, 0, 3) : 0;
        if (strength <= 0.001 && forceSpring)
        {
            strength = 1.0;
        }
        if (strength <= 0.001 || panel.Width <= 0)
        {
            return rects;
        }

        var factor = (panel.Width + (_wobble.Width - panel.Width) * strength) / panel.Width;
        // 只限制「变宽」：玻璃超出布局宽度的部分会被交换链留白裁掉，所以过冲最多到 margin 用满为止。
        // 收窄方向不会越出窗口，不该受留白限制——旧代码把下限也收到 1-margin，
        // 结果示例里想缩到 55% 的玻璃只能缩到 77%（560 宽的主界面）。
        if (Environment.GetEnvironmentVariable("LG_SPRING_TRACE") == "1")
        {
            Diagnostics.Log($"[SPRING] w={_wobble.Width:F1} panel={panel.Width:F1} k={strength:F2} f={factor:F3}");
        }
        var headroom = SpringMarginDip * 2.0 / panel.Width;
        factor = Math.Clamp(factor, 0.5, Math.Min(1.6, 1.0 + headroom));
        if (Math.Abs(factor - 1) < 0.0005)
        {
            return rects;
        }

        factorApplied = factor;

        // 以面板中心为锚点缩放：岛屿在窗口中居中，变长时左右同时扩展，视觉上方符合「被拉开」。
        var centerX = panel.X + panel.Width / 2;
        var result = new List<GlassRect>(rects.Count);
        foreach (var r in rects)
        {
            var w = r.Width * factor;
            var cx = centerX + (r.X + r.Width / 2 - centerX) * factor;
            result.Add(new GlassRect(cx - w / 2, r.Y, w, r.Height,
                Math.Min(r.Radius, Math.Min(w, r.Height) / 2), r.Opacity, r.BandId));
        }

        return result;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        // DComp 路径：玻璃由独立分层窗口绘制，此处保持全透明。
        // CPU 路径：把软件合成的玻璃位图（预乘 BGRA）一次性画进本控件（像素对齐）。
        if (_settings != null && _settings.IsCpuRenderPath && _cpuBitmap != null && _cpuDest.Width > 0)
        {
            using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None }))
            {
                context.DrawImage(_cpuBitmap, _cpuDest);
            }
        }
    }

    /// <summary>
    /// 提醒是否正在播放。提醒主机的具体类型（ClassIsland.Services.NotificationHostService）中
    /// IsNotificationsPlaying 为 public，接口上为 internal，故以反射读取；任一步失败均视为无提醒。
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
                // 以实现类型调用 GetService 始终返回 null。此前即因此导致 _notificationHost 恒为空、
                // 属性缓存却被填充，之后每次 GetValue(null) 抛出 TargetException 并被吞掉，
                // IsNotificationsPlaying 恒为 false，提醒期间文本仍按自适应刷色。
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

                    Diagnostics.Log($"[NOTIFY] svc={serviceType?.Name ?? "未找到"} 已找到={svc != null} 已注册={registered}");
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
    /// <summary>当前是否存在可见岛行（Opacity&gt;0）。全屏提醒时为 false，倒计时期间为 true。</summary>
    private bool _anyIslandRowVisible = true;
    private long _lastNotifProbe;

    /// <summary>提醒开始时刻。冻结仅在波纹动画期间生效，见 <see cref="ForegroundFrozen"/>。</summary>
    private DateTime _notificationStartedAt = DateTime.MinValue;

    /// <summary>
    /// 主题色遮罩（波纹）铺开期间冻结文字取色：该时段一律还原为宿主原生画刷，不写入任何颜色。
    /// <para>
    /// 遮罩铺开时宿主会将 <c>GridContentRoot</c> 的 Opacity 压至 0，画面仅剩遮罩自身文字，
    /// 其颜色为 <c>TextOnAccentFillColorPrimaryBrush</c>（主题色上的对比色，浅色主题下为白色），
    /// 本身即为正确取值。遮罩收拢过程中，遮罩文字与岛屿上的行同时可见，
    /// 此时「整岛统一颜色」必然导致其中一方错误：遮罩文字应为白色，岛屿行应随背景自适应。
    /// 因此此处既不修改遮罩内文字，也不在遮罩期间修改岛屿行文字，颜色各自独立设置。
    /// </para>
    /// </summary>
    private bool ForegroundFrozen => false;

    /// <summary>主题色遮罩当前是否铺开（波纹/整岛刷色）。铺开期间文字一律使用宿主原生画刷。</summary>
    private bool _maskOpen;

    /// <summary>
    /// 遮罩开合仅执行一件事：铺开时还原此前写入的文字颜色（含宿主的前景色设置），
    /// 收回时清掉档位缓存，让自适应在下一帧重新判定。
    /// <para>
    /// 不可按「主题色上的对比色」对整岛统一刷色：遮罩收拢时遮罩文字与岛屿行同时可见，
    /// 统一刷黑会使遮罩上的白字变黑（深蓝底上不可辨），统一刷白会使亮壁纸上的行变白（不可见）。
    /// </para>
    /// </summary>
    private void SetMaskOpen(bool open)
    {
        if (open == _maskOpen) return;
        _maskOpen = open;

        // 岛屿行始终按背景自适应（含波纹期间），仅跳过遮罩自身文字。
        // 此前此处将颜色还原为宿主原生画刷，深色壁纸下等同于强制黑字，实测中暗底波纹期间整行变黑。
        // 当前开合仅记录日志：档位与已写入的文字颜色均不修改，遮罩收回后仍为自适应档位。
        // 开合时各强制刷新一次，让新出现的覆盖层/遮罩文字立即完成配色。
        _lastTextSync = DateTime.MinValue;
        _lastTextSyncGray = -1;
        Diagnostics.Log(open
            ? "[MASK] 铺开"
            : "[MASK] 收回");
    }

    private long _lastMaskProbe;
    /// <summary>上一次观察到 SlantedMaskControl.IsOpened 为 true 的时刻，用于覆盖收拢动画窗口。</summary>
    private long _maskLastOpenedAt;
    private bool _maskActive;
    private int _maskLogged;

    /// <summary>
    /// 整岛是否确实被刷为主题色（波纹/提醒的斜切遮罩正在铺开或收拢）。
    /// 仅此期间清空窗口级前景色资源覆盖，文字着色本身不再按遮罩切换对比色。
    /// 准备上课 120 秒倒计时、下课倒计时等仅为普通玻璃行加一根进度条，不在此列。
    /// </summary>
    private bool AccentMaskActive()
    {
        var now = Environment.TickCount64;
        if (now - _lastMaskProbe < 80) return _maskActive;
        _lastMaskProbe = now;

        var active = false;
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top != null)
            {
                foreach (var v in top.GetVisualDescendants())
                {
                    if (v.GetType().Name != "SlantedMaskControl") continue;
                    if (v is not Control c || !c.IsVisible || c.Bounds.Height < 8) continue;
                    // 判据 = IsOpened，或「刚刚才关掉」：覆盖遮罩收拢动画的过渡窗口。
                    // 模板里的 SlantedMaskControl 是常驻控件，不能只看「可见且高度足够」，
                    // 那样会永久判定遮罩铺开，窗口级资源覆盖整体失效。
                    var op = v.GetType().GetProperty("IsOpened")?.GetValue(v);
                    if (op is true)
                    {
                        _maskLastOpenedAt = now;
                    }
                    else if (now - _maskLastOpenedAt > 700)
                    {
                        continue;
                    }

                    active = true;
                    break;
                }
            }
        }
        catch
        {
            active = false;
        }

        if (active != _maskActive && _maskLogged++ < 40)
        {
            Diagnostics.Log($"[MASK] {(active ? "铺开" : "收回")}");
        }

        _maskActive = active;
        return active;
    }

    /// <summary>
    /// 波纹提醒期间将宿主前景色还原为原生值，结束后重新交由背景亮度自适应。
    /// （Issue #1 Bug 2：波纹特效将整个主界面刷成主题色，文字应使用宿主主题自身的对比色；
    /// 若自适应仍按玻璃背后的壁纸亮度强制黑/白，浅色主题下黑字将不可辨。
    /// 旧做法仅在 UpdateLuminance 中冻结亮度目标，提醒前已强制的颜色不会还原。）
    /// </summary>
    private void SyncNotificationForeground()
    {
        // 每 tick（16ms）反射一次 IsNotificationsPlaying 开销过高，100ms 一次即可。
        var probeAt = Environment.TickCount64;
        if (probeAt - _lastNotifProbe < 100)
        {
            return;
        }

        _lastNotifProbe = probeAt;
        var playing = IsNotificationPlaying();
        if (playing == _notificationPlaying)
        {
            // 遮罩铺开与收回均在此切换状态：铺开时文字还原为宿主原生画刷，收回时重新交由自适应。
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
            // 遮罩铺开即交由宿主原生画刷（遮罩上的文字由其自身对比色绘制），
            // 没收遮罩就继续按玻璃背后的背景亮度自适应。
            SetMaskOpen(AccentMaskActive());
            _appliedGray = -1;
            ResetSegmentForegroundLevels();
            Diagnostics.Log(AccentMaskActive()
                ? "[NOTIFY] 开始：遮罩"
                : "[NOTIFY] 开始：无遮罩");
        }
        else
        {
            // 提醒结束：遮罩已收回，重新测量背景亮度并按需写回自适应前景色。
            SetMaskOpen(AccentMaskActive());
            _appliedGray = -1;
            ResetSegmentForegroundLevels();
            _freezeLifted = false;
            Diagnostics.Log("[NOTIFY] 结束");
        }
    }

    /// <summary>
    /// 冻结窗口已过但提醒仍在播放（长时间倒计时即属此类）时，重新接入自适应前景色：
    /// 先作废亮度缓存以强制重新测量，再放开文本刷新节流，使首帧即写入正确文字颜色。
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
        Diagnostics.Log("[NOTIFY] 冻结窗口结束");
    }

    private bool _freezeLifted = true;

    /// <summary>
    /// 按本帧采样的背景亮度切换文字前景色：画面变了就同帧换色，不做时间窗平滑。
    /// 亮度平滑值只用于 Adaptive Full 的材质参数（模糊、饱和度），不参与文字取色。
    /// </summary>
    private void StepAdaptiveForeground(double dt)
    {
        if (!_settings.ActiveAdaptiveForeground || ForegroundFrozen)
        {
            return;
        }

        // 仅限 E2E：合成亮度阶跃（0.08↔0.95，1.5s 切换一次），用于确定性验证「文字反色同帧」。
        if (Environment.GetEnvironmentVariable("LG_FAKE_LUM_SWING") == "1" && _backdrop != null)
        {
            var fake = (Environment.TickCount64 / 1500) % 2 == 0 ? 0.08f : 0.95f;
            _luminanceTarget = fake;
            foreach (var band in _segmentBands)
            {
                Array.Fill(band.LumTarget, fake);
            }
        }

        // 分区赋值的边界：插件只对「岛行文本」负责，提醒自己的文字一律不碰。
        //   遮罩正文（波纹）  → 宿主 TextOnAccentFillColorPrimaryBrush
        //   提醒 overlay 正文 → 宿主 TextFillColorPrimaryBrush（下课提醒 10~20s 就是这一段）
        //   岛行文本          → 本插件按背景亮度自适应
        // 提醒播放期间宿主把 GridContentRoot 的 Opacity 置 0，岛行根本不可见，
        // 因此这段时间插件不写任何颜色；尤其不能写 CustomForegroundColor ——
        // 它整体替换 TextFillColor*，会把下课 overlay 的「本节…长…/下节课是…」一起染黑
        // （Issue #2 Bug 1：课间波纹结束后文本一直是黑色）。
        // 仅当「提醒播放且岛行不可见」才整体跳过：此时画面只剩提醒 overlay 正文，
        // 写入颜色会把 overlay 染黑（Issue #2 Bug 1）。
        // 上课/下课倒计时同样计入 IsNotificationsPlaying，但岛行仍然可见、必须随背景反色；
        // 2.1.47 把这段时间也一并跳过，导致倒计时期间不反色、结束后要数秒才恢复（Issue #3 第2条）。
        if ((_notificationPlaying || AccentMaskActive()) && !_anyIslandRowVisible)
        {
            if (_foregroundSaved)
            {
                // 把此前写入的全局前景色还给宿主，overlay 正文即回到主题自身的颜色。
                RestoreForeground();
            }

            _appliedGray = -1;
            ResetSegmentForegroundLevels();
            _pendingGray = -1;
            _pendingAckVersion = 0;
            return;
        }

        // 平滑值仅用于材质（Adaptive Full 的 brightness/contrast/blur）；文字取色使用本帧原始采样，
        // 且不再经时间窗确认，采样当拍即写入前景色。
        var before = _luminanceCurrent;
        var factor = (float)Math.Min(1.0, dt / 0.3);
        _luminanceCurrent += (_luminanceTarget - _luminanceCurrent) * factor;
        if (Environment.GetEnvironmentVariable("LG_DIAG") == "1" &&
            Math.Abs(_luminanceTarget - before) > 0.05)
        {
            Diagnostics.Log($"[LUM] 目标={_luminanceTarget:F3} 平滑={_luminanceCurrent:F3}");
        }

        foreach (var band in _segmentBands)
        {
            for (var i = 0; i < LuminanceSample.ColumnCount; i++)
            {
                band.LumCurrent[i] += (band.LumTarget[i] - band.LumCurrent[i]) * factor;
            }
        }

        // 文本颜色取哪个亮度由设置决定：instant 用本帧原始采样（当拍切换），
        // smooth 用 0.3 秒平滑值（跨过阈值带后才换色，观感更缓和）。
        var lum = _settings.TextTransitionSmooth ? _luminanceCurrent : _luminanceTarget;

        // 仅取两档：暗 → 纯白，亮 → 纯黑，不经过中间灰阶。
        // 阈值带迟滞：当前为白字时，需明显变亮才转为黑字；当前为黑字时，需明显变暗才转为白字。
        const float ToWhite = 0.42f;
        const float ToBlack = 0.60f;

        // 首次判定直接按暗阈值二分，避免启动瞬间先显示白字再转为黑字。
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

        // 每条玻璃带的 128 列各自做同样的双阈值迟滞：每个字符按自身所在带与水平范围取色，可逐字独立黑/白。
        // 关闭「分段反色」时跳过列档位更新，整块玻璃只使用上面的整体档位。
        var segmentChanged = false;
        if (_settings.SegmentedForeground && _segmentBands.Length > 0)
        {
            foreach (var band in _segmentBands)
            {
                for (var i = 0; i < LuminanceSample.ColumnCount; i++)
                {
                    var segLum = _settings.TextTransitionSmooth
                        ? band.LumCurrent[i]
                        : band.LumTarget[i];
                    var segWasWhite = band.Gray[i] >= 0 ? band.Gray[i] >= 0.5 : segLum <= ToWhite;
                    var segLevel = segWasWhite
                        ? (segLum >= ToBlack ? 0.0 : 1.0)
                        : (segLum <= ToWhite ? 1.0 : 0.0);
                    if (Math.Abs(segLevel - band.Gray[i]) >= 0.001)
                    {
                        band.Gray[i] = segLevel;
                        segmentChanged = true;
                    }
                }
            }

            if (segmentChanged)
            {
                _segmentColorsDirty = true;
                var black = 0;
                var white = 0;
                var flips = 0;
                var firstFlip = -1;
                for (var b = 0; b < _segmentBands.Length; b++)
                {
                    var gray = _segmentBands[b].Gray;
                    for (var i = 0; i < gray.Length; i++)
                    {
                        if (gray[i] >= 0.5) white++; else black++;
                        if (i > 0 && (gray[i] >= 0.5) != (gray[i - 1] >= 0.5))
                        {
                            if (firstFlip < 0) firstFlip = b * LuminanceSample.ColumnCount + i;
                            flips++;
                        }
                    }
                }

                var firstBand = _segmentBands[0];
                var lastBand = _segmentBands[^1];
                var bandPrefix = _segmentBands.Length == 1 ? string.Empty : $"带={_segmentBands.Length} ";
                Diagnostics.Log($"[FG] 分段 {bandPrefix}列={LuminanceSample.ColumnCount} 黑={black} 白={white} 翻转={flips} 首翻={firstFlip} " +
                                $"左={(firstBand.Gray[0] >= 0.5 ? "白" : "黑")} 右={(lastBand.Gray[^1] >= 0.5 ? "白" : "黑")}");
            }
        }

        var globalChanged = Math.Abs(level - _appliedGray) >= 0.001;
        if (!globalChanged && !segmentChanged)
        {
            // 已经是对的档位：撤销没落地的挂起
            _pendingGray = -1;
            _pendingAckVersion = 0;
            return;
        }

        // 画面变了就同帧换色：不再要求「连续两拍命中」或「持续 110ms」，
        // 也不等携带新参数的玻璃帧上屏——那一等就是文字比画面慢一帧的另一半原因。
        // 防抖只靠上面那对带迟滞的阈值（白→黑 0.60、黑→白 0.42），
        // 边缘抖动不会来回翻色，但真正的明暗反转当拍就到。
        if (globalChanged)
        {
            ApplyForegroundLevel(level);
        }
        else
        {
            SyncTextForeground();
        }
    }

    /// <summary>接收渲染器的一帧亮度采样：更新总体亮度目标与每条玻璃带 128 个水平采样列的亮度目标。</summary>
    private void ApplyLuminanceSample(LuminanceSample sample)
    {
        _luminanceTarget = (float)sample.Average;
        var scale = _windowPixelScale > 0.05f ? _windowPixelScale : 1f;
        var margin = (int)Math.Ceiling(SpringMarginDip * scale);
        SegmentBandState[] states;

        if (sample.Bands.Length > 0)
        {
            var old = _segmentBands;
            var oldById = new Dictionary<int, SegmentBandState>();
            for (var i = 0; i < old.Length; i++)
            {
                if (old[i].BandId != 0 && !oldById.ContainsKey(old[i].BandId))
                {
                    oldById[old[i].BandId] = old[i];
                }
            }

            states = new SegmentBandState[sample.Bands.Length];
            for (var b = 0; b < sample.Bands.Length; b++)
            {
                var src = sample.Bands[b];
                if (src.Columns.Length != LuminanceSample.ColumnCount)
                {
                    return;
                }

                var rect = new Rect(
                    (src.X - margin) / scale,
                    (src.Y - margin) / scale,
                    src.Width / scale,
                    src.Height / scale);
                SegmentBandState? previous = null;
                if (src.BandId != 0)
                {
                    oldById.TryGetValue(src.BandId, out previous);
                }
                else if (old.Length == sample.Bands.Length && old[b].BandId == 0)
                {
                    // 兼容没有身份的老调用方（如探针/测试）：仅在同为无身份的旧样本间沿用。
                    previous = old[b];
                }

                var state = previous ?? new SegmentBandState();
                state.BandId = src.BandId;
                state.Rect = rect;
                state.Average = src.Average;
                for (var i = 0; i < LuminanceSample.ColumnCount; i++)
                {
                    state.LumTarget[i] = (float)Math.Clamp(src.Columns[i], 0.0, 1.0);
                }

                if (previous == null)
                {
                    Array.Copy(state.LumTarget, state.LumCurrent, LuminanceSample.ColumnCount);
                }

                states[b] = state;
            }
        }
        else
        {
            if (sample.Columns.Length != LuminanceSample.ColumnCount || _glassBounds.Width < 1 || _glassBounds.Height < 1)
            {
                return;
            }

            var old = _segmentBands;
            var previous = old.Length == 1 && old[0].BandId == -1 ? old[0] : null;
            var state = previous ?? new SegmentBandState();
            state.BandId = -1;
            state.Rect = new Rect(_glassBounds.X, _glassBounds.Y, _glassBounds.Width, _glassBounds.Height);
            state.Average = sample.Average;
            for (var i = 0; i < LuminanceSample.ColumnCount; i++)
            {
                state.LumTarget[i] = (float)Math.Clamp(sample.Columns[i], 0.0, 1.0);
            }

            if (previous == null)
            {
                Array.Copy(state.LumTarget, state.LumCurrent, LuminanceSample.ColumnCount);
            }

            states = new[] { state };
        }

        _segmentBands = states;
        if (Environment.GetEnvironmentVariable("LG_DIAG") == "1" && _bandSampleLogCount++ < 16)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var state in states)
            {
                sb.Append($"({state.Rect.X:F0},{state.Rect.Y:F0}) {state.Rect.Width:F0}×{state.Rect.Height:F0}；");
            }
            Diagnostics.Log($"[LUM] 带样本 {states.Length} 个 {sb.ToString().TrimEnd('；')}");
        }
    }

    /// <summary>清空水平采样列档位，使下一次采样重新按当前背景判定每列（逐字）黑白。</summary>
    private void ResetSegmentForegroundLevels()
    {
        foreach (var band in _segmentBands)
        {
            Array.Fill(band.Gray, -1.0);
        }

        _segmentColorsDirty = true;
    }

    /// <summary>将文字切换至指定档位（写入宿主前景色并记录档位，由 SyncTextForeground 重刷）。</summary>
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
            // 先直接刷新可见文本（快路径，不等待宿主重绑样式），再写入宿主设置：
            // 宿主的 CustomForegroundColor 整体替换 TextFillColor*Brush 资源，
            // 天气图标（PathIcon）、课表分隔线（Border 背景）、「距上课还剩…秒」等
            // 非 TextBlock 元素只有通过该资源才会一并反色，仅刷新 TextBlock 会遗漏这些元素。
            // 遮罩内文字使用 TextOnAccentFillColorPrimaryBrush，不在此资源范围内，不受影响。
            SyncTextForeground();

            // 不再写宿主的 CustomForegroundColor：
            // 那是全局资源替换，一次写入要让整个应用重解析 DynamicResource，
            // 表现为「文字比玻璃晚 200ms 才变色」且「换色时玻璃消失再重绘」。
            // 改为只在本窗口覆盖同名画刷：作用域限于岛屿窗口，图标、分隔线仍能跟随，
            // 但不产生全局重绘，也不必等设置落盘。
            ApplyWindowForegroundResources(level);
        }
        catch
        {
            // 宿主设置不可用时忽略，不影响玻璃渲染
        }
    }

    /// <summary>
    /// 挂起的文字反色：待携带新参数的玻璃帧确实上屏后再落地。
    /// 超时 50ms（约 3 帧）兜底：帧循环阻塞时不得使文字长期保持不变。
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
            Diagnostics.Log($"[FG] 挂起 {waited:F0}ms 档位={(_pendingGray >= 0.5 ? "白" : "黑")} 版本={_pendingAckVersion} 上屏={_backdrop.PresentedVersion}");
        }

        ApplyForegroundLevel(_pendingGray);
    }

    /// <summary>
    /// 使主界面中颜色写死的文本跟随当前前景色，仅处理灰阶颜色。
    /// 彩色文字（倒计时绿字、标签白字）保持原样。
    /// </summary>
    /// <summary>布局变化（宽度变化、文本重建）时，下一 tick 必须重扫文本并补色。</summary>
    private void OnLayoutUpdatedText(object? sender, EventArgs e)
    {
        if (_syncingText)
        {
            return;
        }

        _layoutTextDirty = true;
        // 文本/组件布局一旦变化，宿主文字与新宽度已经立即生效；玻璃若等到下一次
        // 250ms 巡检才测量，就会在中间一段时间与文字错位。这里立即补做一拍几何同步。
        RequestImmediateTick();
    }

    /// <summary>宿主窗口被移动（拖动、贴边、分辨率/位置重排）时立即同步玻璃位置。</summary>
    private void OnHostWindowPositionChanged(object? sender, PixelPointEventArgs e)
    {
        RequestImmediateTick();
    }

    /// <summary>
    /// 合并同一 UI 帧内的布局/窗口位置变化，在下一帧渲染前补做一次 OnTick。
    /// 不能直接同步调用：LayoutUpdated 发生在宿主布局过程中，此时测量会再次触发布局。
    /// </summary>
    private void RequestImmediateTick()
    {
        if (_immediateTickQueued || _timer == null)
        {
            return;
        }

        _immediateTickQueued = true;
        // 不能用 Normal：Normal 高于 Render，若 OnTick 里的文字同步又碰巧引发一次布局，
        // LayoutUpdated→Normal→OnTick 会持续抢在渲染前执行，整窗画面被饿死（E2E 启动截图冻结）。
        // Default 在布局/渲染之后执行，既能尽快补上几何同步，又不会挡住渲染。
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _immediateTickQueued = false;
            if (_timer == null)
            {
                return;
            }

            OnTick(this, EventArgs.Empty);
        }, Avalonia.Threading.DispatcherPriority.Default);
    }

    /// <summary>
    /// ClassIsland 的次级文字样式（Layers.axaml）：l-instructive 用 TextFillColorSecondaryBrush（alpha 197），
    /// l-secondary 用 TextFillColorInformativeSecondaryBrush（alpha 218）。反色只替换 RGB，alpha 保持宿主原值，
    /// 这样原本浅灰的次级标签在深色背景下是偏灰白，原本纯白的主文字仍是纯白。
    /// </summary>
    private static bool IsSecondaryText(TextBlock tb)
    {
        var classes = tb.Classes;
        return classes.Contains("l-instructive") || classes.Contains("l-secondary")
            || classes.Contains("l3") || classes.Contains("l2");
    }

    /// <summary>本窗口内被插件覆盖的前景色资源；值为原 alpha，撤销时按原键移除。</summary>
    private static readonly (string Key, double Alpha)[] ForegroundResourceKeys =
    {
        ("TextFillColorPrimaryBrush", 1.00),
        ("TextFillColorSecondaryBrush", 0.78),
        ("TextFillColorTertiaryBrush", 0.55),
        ("TextFillColorDisabledBrush", 0.40)
    };

    private bool _windowForegroundApplied;

    /// <summary>
    /// 在岛屿窗口的资源字典里覆盖 TextFillColor* 画刷。
    /// 只影响本窗口（资源查找先窗口后应用），因此既能让 PathIcon、课表分隔线等
    /// 非 TextBlock 元素一并反色，又不会触发全局资源重解析导致整窗重绘。
    /// </summary>
    private void ApplyWindowForegroundResources(double level)
    {
        // 作用域必须限于岛行容器子树，不能写顶层窗口：
        // 波纹铺开/收拢的约一秒内，遮罩文字与岛行文字同屏可见，
        // 顶层覆盖会把遮罩/overlay 里引用 TextFillColor* 的文字一并染成岛行的自适应色。
        // 岛行容器之外（SlantedMaskControl、提醒 overlay）因此完全不受影响。
        var scope = (StyledElement?)_itemsControl ?? TopLevel.GetTopLevel(this) as StyledElement;
        if (scope == null || _notificationPlaying || AccentMaskActive())
        {
            // 提醒/遮罩期间干脆不做资源覆盖：岛行的直接刷文本仍在工作，
            // 资源级覆盖只是为 PathIcon/分隔线服务，这一秒让位于正确性。
            ClearWindowForegroundResources();
            return;
        }

        var c = level >= 0.5 ? Avalonia.Media.Colors.White : Avalonia.Media.Colors.Black;
        foreach (var (key, alpha) in ForegroundResourceKeys)
        {
            scope.Resources[key] = new SolidColorBrush(
                Avalonia.Media.Color.FromArgb((byte)Math.Round(alpha * 255), c.R, c.G, c.B));
        }

        // 继承型前景：天气图标（LucideIcon/FluentIcon 等 FontIcon）不引用 TextFillColor* 资源，
        // 靠 TextElement.Foreground 沿可视树继承取色，仅覆盖资源字典对它们无效（浅色背景发白的根因）。
        // 设在岛行容器：雨天 :rainy 样式在 ContentPresenter 上把 TextElement.Foreground 覆盖为
        // RainyColorBrush，比容器更近、优先级更高，图标自动变蓝，无需也无法在此处干预。
        if (scope is Control scopeControl)
        {
            TextElement.SetForeground(scopeControl, new SolidColorBrush(c));
        }

        _windowForegroundApplied = true;
    }

    /// <summary>撤销窗口级画刷覆盖，回到宿主自己的主题颜色。</summary>
    private void ClearWindowForegroundResources()
    {
        if (!_windowForegroundApplied)
        {
            return;
        }

        _windowForegroundApplied = false;
        // 资源覆盖撤销后下一拍立即跑一次 SyncTextForeground，让直接描边的分隔线/文本同帧补色。
        _layoutTextDirty = true;
        var scope = (StyledElement?)_itemsControl ?? TopLevel.GetTopLevel(this) as StyledElement;
        if (scope == null)
        {
            return;
        }

        foreach (var (key, _) in ForegroundResourceKeys)
        {
            scope.Resources.Remove(key);
        }

        // 一并撤销继承型前景覆盖，天气图标等回到宿主自身主题颜色。
        scope.ClearValue(TextElement.ForegroundProperty);
    }

    /// <summary>把指定文字块钉到当前分段的目标色；已由插件写成同色同 alpha 的本地画刷时跳过。</summary>
    private bool ApplyAdaptiveTextBrush(TextBlock tb, Color color, byte alpha)
    {
        var want = Color.FromArgb(alpha, color.R, color.G, color.B);
        if (_adaptiveTextBrushes.TryGetValue(tb, out var existing) &&
            ReferenceEquals(tb.Foreground, existing) &&
            existing.Color == want)
        {
            return false;
        }

        RememberText(tb, new OriginalBrush(tb.Foreground, tb.IsSet(TextBlock.ForegroundProperty)));
        var brush = new SolidColorBrush(want);
        _adaptiveTextBrushes.Remove(tb);
        _adaptiveTextBrushes.Add(tb, brush);
        tb.Foreground = brush;
        return true;
    }

    /// <summary>按可视元素中心位置取所在水平采样列的当前档位；未就绪时回退到整体档位。</summary>
    private double ResolveForegroundLevel(Visual visual)
    {
        if (!_settings.SegmentedForeground)
        {
            return _appliedGray;
        }

        var center = visual.TranslatePoint(new Point(visual.Bounds.Width * 0.5, visual.Bounds.Height * 0.5), this);
        if (center == null)
        {
            return _appliedGray;
        }

        return ResolveForegroundLevelAtPoint(center.Value);
    }

    private double ResolveForegroundLevelAtPoint(Point surfacePoint)
    {
        if (!_settings.SegmentedForeground)
        {
            return _appliedGray;
        }

        var band = FindSegmentBand(surfacePoint);
        if (band == null)
        {
            return _appliedGray;
        }

        var index = ColumnIndexForBand(band.Rect, surfacePoint.X);
        if (index >= 0 && band.Gray[index] >= 0)
        {
            return band.Gray[index];
        }

        return _appliedGray;
    }

    /// <summary>按字符在玻璃上的水平覆盖范围取各列档位平均（多数列亮则黑字），避免单个像素/线稿噪点让一个字孤立翻色。</summary>
    private double ResolveForegroundLevelAtSpan(double leftX, double rightX, double surfaceY)
    {
        if (!_settings.SegmentedForeground)
        {
            return _appliedGray;
        }

        if (rightX < leftX)
        {
            (leftX, rightX) = (rightX, leftX);
        }

        var band = FindSegmentBand(new Point((leftX + rightX) * 0.5, surfaceY));
        if (band == null)
        {
            return _appliedGray;
        }

        var i0 = ColumnIndexForBand(band.Rect, leftX);
        var i1 = ColumnIndexForBand(band.Rect, rightX);
        if (i0 < 0 || i1 < 0)
        {
            return _appliedGray;
        }

        double sum = 0;
        var count = 0;
        for (var i = i0; i <= i1; i++)
        {
            if (band.Gray[i] >= 0)
            {
                sum += band.Gray[i];
                count++;
            }
        }

        if (count == 0)
        {
            return _appliedGray;
        }

        return sum / count >= 0.5 ? 1.0 : 0.0;
    }

    private SegmentBandState? FindSegmentBand(Point surfacePoint)
    {
        var bands = _segmentBands;
        if (bands.Length == 0)
        {
            return null;
        }

        if (bands.Length == 1)
        {
            return bands[0];
        }

        SegmentBandState? best = null;
        var bestScore = double.PositiveInfinity;
        foreach (var band in bands)
        {
            var r = band.Rect;
            if (r.Width <= 0.01 || r.Height <= 0.01)
            {
                continue;
            }

            var dx = surfacePoint.X < r.X ? r.X - surfacePoint.X
                : surfacePoint.X > r.Right ? surfacePoint.X - r.Right : 0.0;
            var dy = surfacePoint.Y < r.Y ? r.Y - surfacePoint.Y
                : surfacePoint.Y > r.Bottom ? surfacePoint.Y - r.Bottom : 0.0;
            var score = dy * dy * 4.0 + dx * dx;
            if (score < bestScore - 1e-6 ||
                (Math.Abs(score - bestScore) <= 1e-6 && best != null &&
                 r.Width * r.Height < best.Rect.Width * best.Rect.Height))
            {
                bestScore = score;
                best = band;
            }
        }

        return best;
    }

    /// <summary>
    /// 计算横向位置落在所属玻璃带的哪个水平采样列。渲染器按玻璃带完整宽度均分 128 列，
    /// 因此这里直接按该带自身矩形归一化，不再使用并集宽度或裁掉左右 15% 采样盲区。
    /// </summary>
    private static int ColumnIndexForBand(Rect band, double surfaceX)
    {
        if (band.Width <= 0.01)
        {
            return -1;
        }

        var normalized = (surfaceX - band.X) / band.Width;
        if (normalized <= 0)
        {
            return 0;
        }

        if (normalized >= 0.9999)
        {
            return LuminanceSample.ColumnCount - 1;
        }

        return Math.Clamp((int)(normalized * LuminanceSample.ColumnCount), 0, LuminanceSample.ColumnCount - 1);
    }

    /// <summary>
    /// 宿主重新给已经逐字拆分的 TextBlock 赋 Text 时，Avalonia 会同步清空合成 Inlines。
    /// 若赋的新文本与旧文本相同（例如定时刷新问候语、学习时长等重复写入同一字符串），
    /// Text 值从 null 变回同一字符串，单看“文本是否变化”察觉不到 Inlines 已被清空；
    /// 必须同时检查合成状态与 Inlines 是否还在，否则后续同步会误以为拆分仍有效而跳过重建，
    /// 文本退回宿主单一前景色（左白右黑背景上右侧文字整段变黑）。
    /// </summary>
    private static void RefreshSplitStateFromHost(TextBlock tb, SplitTextState state)
    {
        var hostText = tb.Text;
        if (!string.IsNullOrEmpty(hostText) && hostText != state.Source)
        {
            state.Source = hostText;
            state.Synthetic = false;
            state.Pattern = string.Empty;
            state.LastLogged = string.Empty;
            return;
        }

        if (state.Synthetic && (tb.Inlines == null || tb.Inlines.Count == 0))
        {
            state.Synthetic = false;
            state.Pattern = string.Empty;
            state.LastLogged = string.Empty;
            // 宿主把 Text 置空（null/空串）会同时清掉合成 Inlines：此时必须把 Source 也置空，
            // 否则后续 SyncSplitTextBlock 会拿旧 Source 重建 Inlines，把已经清空的文本「复活」。
            state.Source = hostText ?? string.Empty;
        }
    }

    /// <summary>取已有的逐字拆分状态；若宿主更新了 Text 导致 TextBlock 自动清空合成 Inlines，则同步回纯文本状态。</summary>
    private SplitTextState? GetExistingSplitState(TextBlock tb)
    {
        if (!_settings.SegmentedForeground || !_splitTextStates.TryGetValue(tb, out var state))
        {
            return null;
        }

        RefreshSplitStateFromHost(tb, state);
        return state;
    }

    /// <summary>若该 TextBlock 处于逐字拆分状态，撤销合成 Inlines 并回到宿主原始文本（用于宿主前景变透明/彩色/遮罩等跳过路径）。</summary>
    private void RestoreSplitStateIfAny(TextBlock tb)
    {
        if (_splitTextStates.TryGetValue(tb, out var state))
        {
            RefreshSplitStateFromHost(tb, state);
            RestoreSplitTextBlock(tb, state);
        }
    }

    /// <summary>
    /// 为普通纯文本 TextBlock（没有宿主 Inlines、至少 2 个字符）创建逐字拆分状态。
    /// 单字符 TextBlock 本身就能按自身中心精确取列，无需拆分；宿主自带 Inlines/绑定 Run 的复杂内容不碰，
    /// 继续走原有 SyncInlineRuns 逻辑，避免破坏倒计时等绑定更新。
    /// </summary>
    private SplitTextState? TryCreateSplitState(TextBlock tb)
    {
        if (!_settings.SegmentedForeground)
        {
            return null;
        }

        if (_splitTextStates.TryGetValue(tb, out var existing))
        {
            return existing;
        }

        if (tb.Inlines != null && tb.Inlines.Count > 0)
        {
            return null;
        }

        var text = tb.Text;
        if (string.IsNullOrEmpty(text) || text.Length <= 1)
        {
            return null;
        }

        var state = new SplitTextState { Source = text };
        _splitTextStates.Add(tb, state);
        return state;
    }

    /// <summary>
    /// 按每个字符（字素簇）中心所在采样列的当前档位，把 TextBlock 拆成连续的「同色组」Run。
    /// 只有档位模式或 alpha 变化时才重建 Inlines；稳定时每秒兜底仅做一次轻量命中扫描。
    /// </summary>
    private void SyncSplitTextBlock(TextBlock tb, SplitTextState state, byte alpha)
    {
        RefreshSplitStateFromHost(tb, state);
        var text = string.IsNullOrEmpty(tb.Text) ? state.Source : tb.Text!;
        if (string.IsNullOrEmpty(text) || text.Length <= 1)
        {
            RestoreSplitTextBlock(tb, state);
            return;
        }

        var origin = tb.TranslatePoint(new Point(0, 0), this);
        if (origin == null)
        {
            return;
        }

        var layout = tb.TextLayout;
        var paddingLeft = tb.Padding.Left;
        var paddingTop = tb.Padding.Top;
        var entries = new List<(int Start, int Length, bool White)>();
        var pattern = new StringBuilder();
        var idx = 0;
        while (idx < text.Length)
        {
            var len = StringInfo.GetNextTextElementLength(text, idx);
            if (len <= 0)
            {
                len = 1;
            }

            if (idx + len > text.Length)
            {
                len = text.Length - idx;
            }

            double leftLocalX = 0;
            double rightLocalX = 0;
            double centerLocalY = 0;
            var gotRect = false;
            if (layout != null)
            {
                foreach (var rect in layout.HitTestTextRange(idx, len))
                {
                    if (rect.Width > 0.01 || rect.Height > 0.01)
                    {
                        leftLocalX = rect.X;
                        rightLocalX = rect.X + Math.Max(rect.Width, 0.01);
                        centerLocalY = rect.Y + rect.Height * 0.5;
                        gotRect = true;
                        break;
                    }
                }
            }

            if (!gotRect)
            {
                var layoutWidth = layout?.Width ?? tb.Bounds.Width;
                var centerLocalX = layoutWidth * ((idx + len * 0.5) / text.Length);
                var halfWidth = layoutWidth * (len / (double)Math.Max(1, text.Length)) * 0.5;
                leftLocalX = centerLocalX - halfWidth;
                rightLocalX = centerLocalX + halfWidth;
                centerLocalY = tb.Bounds.Height * 0.5;
            }

            var surfaceLeft = origin.Value.X + paddingLeft + leftLocalX;
            var surfaceRight = origin.Value.X + paddingLeft + rightLocalX;
            var surfaceY = origin.Value.Y + paddingTop + centerLocalY;
            var white = ResolveForegroundLevelAtSpan(surfaceLeft, surfaceRight, surfaceY) >= 0.5;
            entries.Add((idx, len, white));
            pattern.Append(white ? '1' : '0');
            idx += len;
        }

        var patternKey = pattern.ToString();
        if (state.Synthetic && state.Pattern == patternKey && state.Alpha == alpha)
        {
            return;
        }

        if (!state.Synthetic)
        {
            // 普通纯文本 TextBlock 切到 Inlines 时由 InlineCollection 内部调用 ClearTextInternal：
            // 它用 SetCurrentValue(TextProperty, null) 置空当前值，不破坏宿主写在 Text 上的绑定。
            // 这次 Add 会先把原 Text 自动转成一个 Run，随后 Clear 掉，只保留我们重建的逐字组。
            tb.Inlines.Add(new Run(string.Empty));
            tb.Inlines.Clear();
            state.Synthetic = true;
        }
        else
        {
            tb.Inlines.Clear();
        }

        var i = 0;
        while (i < entries.Count)
        {
            var white = entries[i].White;
            var start = entries[i].Start;
            var end = entries[i].Start + entries[i].Length;
            i++;
            while (i < entries.Count && entries[i].White == white)
            {
                end = entries[i].Start + entries[i].Length;
                i++;
            }

            var color = white ? Colors.White : Colors.Black;
            var runText = text.Substring(start, end - start);
            tb.Inlines.Add(new Run(runText)
            {
                Foreground = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B))
            });
        }

        state.Pattern = patternKey;
        state.Alpha = alpha;

        var hasBlack = false;
        var hasWhite = false;
        foreach (var entry in entries)
        {
            if (entry.White) hasWhite = true; else hasBlack = true;
        }

        if (hasBlack && hasWhite)
        {
            var logKey = $"{text}:{patternKey}:{alpha}";
            if (state.LastLogged != logKey)
            {
                state.LastLogged = logKey;
                var preview = text.Length > 24 ? text[..24] + "…" : text;
                preview = preview.Replace("\r", " ").Replace("\n", " ");
                var levels = new StringBuilder(entries.Count);
                foreach (var entry in entries)
                {
                    levels.Append(entry.White ? '白' : '黑');
                }

                Diagnostics.Log($"[FG] 逐字 \"{preview}\" 档位={levels}");
            }
        }
    }

    /// <summary>撤销逐字拆分，恢复原始 Text（用 SetCurrentValue 保留绑定）并回到普通文本块。</summary>
    private void RestoreSplitTextBlock(TextBlock tb, SplitTextState state)
    {
        // 先与宿主当前 Text/Inlines 对齐：若宿主已经清空合成 Inlines 并赋了新文本，
        // 这里不能再把旧 Source 写回去覆盖宿主的新内容。
        RefreshSplitStateFromHost(tb, state);
        if (state.Synthetic)
        {
            tb.Inlines.Clear();
            if (!string.IsNullOrEmpty(state.Source))
            {
                tb.SetCurrentValue(TextBlock.TextProperty, state.Source);
            }

            state.Synthetic = false;
        }

        _splitTextStates.Remove(tb);
    }

    /// <summary>撤销全部逐字拆分（关闭分段反色或自适应关闭时），恢复宿主原始单文本。</summary>
    private void RestoreAllSplitTextBlocks()
    {
        var splitEntries = new List<KeyValuePair<TextBlock, SplitTextState>>();
        foreach (var entry in _splitTextStates)
        {
            splitEntries.Add(entry);
        }

        foreach (var entry in splitEntries)
        {
            RestoreSplitTextBlock(entry.Key, entry.Value);
        }
    }


    // ================= 天气图标颜色模式（Issue #11） =================

    private sealed class WeatherIconPatch
    {
        public required WeakReference<Control> Target { get; init; }
        public required IBrush? OriginalProp { get; set; }
        public required bool PropHadLocal { get; set; }
        public required IBrush? OriginalText { get; set; }
        public required bool TextHadLocal { get; set; }
        public required IBrush? Applied { get; set; }
    }

    private readonly List<WeatherIconPatch> _patchedWeatherIcons = new();
    private static readonly Dictionary<Type, System.Reflection.PropertyInfo?> WeatherFgPropCache = new();
    private string _lastWeatherIconSyncKey = "";
    private int _probeLastWeatherIconFound;
    private string _probeLastWeatherMode = "default";

    /// <summary>最近一次同步发现的天气图标控件数量（供 E2E 探针读取）。</summary>
    public int ProbeLastWeatherIconFound => _probeLastWeatherIconFound;
    public string ProbeLastWeatherMode => _probeLastWeatherMode;

    private static System.Reflection.PropertyInfo? GetWeatherForegroundProperty(Type type)
    {
        if (WeatherFgPropCache.TryGetValue(type, out var cached)) return cached;
        System.Reflection.PropertyInfo? prop = null;
        try
        {
            var p = type.GetProperty("Foreground");
            if (p != null && p.CanRead && p.CanWrite && typeof(IBrush).IsAssignableFrom(p.PropertyType))
            {
                prop = p;
            }
        }
        catch { }
        WeatherFgPropCache[type] = prop;
        return prop;
    }

    private static Color ResolveWeatherIconColor(string mode, double level)
    {
        bool wantWhite = level >= 0.5;
        return mode switch
        {
            "follow" => wantWhite ? Colors.White : Colors.Black,
            "invert" => wantWhite ? Colors.Black : Colors.White,
            "white" => Colors.White,
            "black" => Colors.Black,
            _ => wantWhite ? Colors.White : Colors.Black
        };
    }

    private static readonly IBrush WeatherWhiteBrush = new SolidColorBrush(Colors.White);
    private static readonly IBrush WeatherBlackBrush = new SolidColorBrush(Colors.Black);
    // 雨天天气图标的语义蓝：浅色背景沿用上游浅色主题的 Blue（#0000FF）；
    // 深色背景提亮时保留更多绿色分量（#4D7DFF），避免 R=G 的提亮蓝在暗底上偏紫，
    // 也避免 DeepSkyBlue 那样偏青导致观感差异过大。
    private static readonly Color WeatherRainyLightColor = Color.FromRgb(0, 0, 255);
    private static readonly Color WeatherRainyDarkColor = Color.FromRgb(77, 125, 255);
    private static readonly IBrush WeatherRainyLightBrush = new SolidColorBrush(WeatherRainyLightColor);
    private static readonly IBrush WeatherRainyDarkBrush = new SolidColorBrush(WeatherRainyDarkColor);

    private static IBrush GetWeatherBrushForColor(Color color)
    {
        if (color == Colors.White) return WeatherWhiteBrush;
        if (color == Colors.Black) return WeatherBlackBrush;
        if (color == WeatherRainyDarkColor) return WeatherRainyDarkBrush;
        if (color == WeatherRainyLightColor) return WeatherRainyLightBrush;
        return new SolidColorBrush(color);
    }

    private static void SetWeatherControlBrush(Control ctrl, System.Reflection.PropertyInfo prop, IBrush brush)
    {
        prop.SetValue(ctrl, brush);
        TextElement.SetForeground(ctrl, brush);
    }

    /// <summary>
    /// 判断控件是否属于宿主允许着色（AllowColor=true）的雨天天气图标。
    /// 这类图标（如下雨时的逐小时预报图标）保持语义蓝色，不跟随文字压成黑白。
    /// </summary>
    private static bool IsRainyWeatherIcon(Control ctrl)
    {
        for (var p = ctrl.GetVisualParent(); p != null; p = p.GetVisualParent())
        {
            if (p is not Control pc || pc.GetType().Name != "WeatherPackIconControl") continue;
            try
            {
                var allowProp = pc.GetType().GetProperty("AllowColor");
                if (allowProp?.GetValue(pc) is bool allow && !allow)
                {
                    return false;
                }

                var name = pc.GetType().GetProperty("WeatherName")?.GetValue(pc) as string;
                return !string.IsNullOrEmpty(name) && (name.Contains('雨') || name == "飑");
            }
            catch
            {
                return false;
            }
        }
        return false;
    }

    /// <summary>
    /// 单个天气图标控件的目标色：跟随岛行/覆盖层的自适应前景档位。
    /// 遮罩内的天气图标与遮罩文本一样完全交由宿主按主题色前景绘制，插件不写入任何颜色，
    /// 由 <see cref="SyncWeatherIconForeground"/> 在调用本方法前直接跳过。
    /// 默认模式下雨天图标保留语义蓝（浅底普通蓝、深底更亮的深色模式蓝）；其余图标与文字同色。
    /// </summary>
    private Color ResolveWeatherIconColorForControl(string mode, Control ctrl)
    {
        var tier = ResolveForegroundLevel(ctrl);
        if (mode == "default" && IsRainyWeatherIcon(ctrl))
        {
            return tier >= 0.5 ? WeatherRainyDarkColor : WeatherRainyLightColor;
        }
        return ResolveWeatherIconColor(mode == "default" ? "follow" : mode, tier);
    }

    private void SyncWeatherIconForeground()
    {
        var mode = _settings.WeatherIconColorMode;
        var fixedMode = mode is "white" or "black";

        // 自适应文字关闭且选择了默认/跟随/反色时，没有可跟随的档位，保持宿主原配色；
        // 固定纯白/纯黑属于显式覆盖，自适应文字关闭时仍应生效。
        if (!fixedMode && !_settings.ActiveAdaptiveForeground)
        {
            if (_patchedWeatherIcons.Count > 0)
            {
                RestorePatchedWeatherIcons();
                Diagnostics.Log("[WEATHER-ICON] 自适应文字关闭，已恢复宿主原配色");
            }
            _probeLastWeatherMode = mode;
            return;
        }

        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;

        var containers = top.GetVisualDescendants().OfType<Control>()
            .Where(c => c.GetType().Name == "WeatherPackIconControl")
            .ToList();
        var icons = CollectWeatherIconControls(containers);

        int changed = 0;
        int checkedIcons = 0;
        Color? firstColor = null;
        foreach (var ctrl in icons)
        {
            var prop = GetWeatherForegroundProperty(ctrl.GetType());
            if (prop == null) continue;

            var inMask = IsInsideAccentMask(ctrl);
            if (inMask)
            {
                // 遮罩上的天气图标与遮罩文本一致：完全保持宿主主题前景，不随插件模式/亮度改写。
                // 若之前被旧逻辑写过本地前景，这里清除覆盖，让图标重新继承遮罩的 TextElement.Foreground。
                ClearWeatherIconOverrideIfPatched(ctrl, prop);
                checkedIcons++;
                continue;
            }

            // 固定色不需要等待亮度采样；跟随/反色模式在尚未拿到档位时跳过。
            if (!fixedMode && _appliedGray < 0) continue;

            var color = ResolveWeatherIconColorForControl(mode, ctrl);
            firstColor ??= color;
            checkedIcons++;
            var cur = prop.GetValue(ctrl) as IBrush;

            var entry = _patchedWeatherIcons.FirstOrDefault(e =>
                e.Target.TryGetTarget(out var t) && ReferenceEquals(t, ctrl));
            if (entry == null)
            {
                var propAp = FindForegroundPropertyField(ctrl.GetType(), prop.Name)?.GetValue(null) as AvaloniaProperty;
                entry = new WeatherIconPatch
                {
                    Target = new WeakReference<Control>(ctrl),
                    OriginalProp = cur,
                    PropHadLocal = propAp != null && ctrl.IsSet(propAp),
                    OriginalText = TextElement.GetForeground(ctrl),
                    TextHadLocal = ctrl.IsSet(TextElement.ForegroundProperty),
                    Applied = null
                };
                _patchedWeatherIcons.Add(entry);
            }
            else if (entry.Applied != null)
            {
                // 宿主在补丁期间改写了图标前景（例如切换本地画刷或继承色）：更新还原基准及其来源标志。
                if (!ReferenceEquals(cur, entry.Applied))
                {
                    var propAp = FindForegroundPropertyField(ctrl.GetType(), prop.Name)?.GetValue(null) as AvaloniaProperty;
                    entry.OriginalProp = cur;
                    entry.PropHadLocal = propAp != null && ctrl.IsSet(propAp);
                }

                var curText = TextElement.GetForeground(ctrl);
                if (!ReferenceEquals(curText, entry.Applied))
                {
                    entry.OriginalText = curText;
                    entry.TextHadLocal = ctrl.IsSet(TextElement.ForegroundProperty);
                }
            }

            var brush = GetWeatherBrushForColor(color);
            if (cur is ISolidColorBrush sb && sb.Color == color && ReferenceEquals(cur, entry.Applied))
            {
                continue;
            }

            SetWeatherControlBrush(ctrl, prop, brush);
            entry.Applied = brush;
            changed++;
        }

        if (_patchedWeatherIcons.Count > 160)
        {
            _patchedWeatherIcons.RemoveAll(e => !e.Target.TryGetTarget(out _));
        }

        _probeLastWeatherIconFound = checkedIcons;
        _probeLastWeatherMode = mode;
        var cc = firstColor ?? Colors.Transparent;
        string key = $"{mode}|{cc}|{_appliedGray:0.0}|{icons.Count}";
        if (key != _lastWeatherIconSyncKey)
        {
            _lastWeatherIconSyncKey = key;
            Diagnostics.Log($"[WEATHER-ICON] 模式={mode} 目标色=#{cc.R:X2}{cc.G:X2}{cc.B:X2} 图标控件={checkedIcons} 本次改写={changed} 容器={containers.Count}");
        }
    }

    private void ClearWeatherIconOverrideIfPatched(Control ctrl, System.Reflection.PropertyInfo? prop)
    {
        for (var i = _patchedWeatherIcons.Count - 1; i >= 0; i--)
        {
            if (!_patchedWeatherIcons[i].Target.TryGetTarget(out var t) || !ReferenceEquals(t, ctrl)) continue;
            try
            {
                ClearWeatherIconOverride(ctrl, prop);
            }
            catch { }
            _patchedWeatherIcons.RemoveAt(i);
        }
    }

    private static System.Reflection.FieldInfo? FindForegroundPropertyField(Type type, string propertyName)
    {
        for (var t = type; t != null; t = t.BaseType)
        {
            var field = t.GetField(propertyName + "Property",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            if (field?.GetValue(null) is AvaloniaProperty)
            {
                return field;
            }
        }
        return null;
    }

    private static void ClearWeatherIconOverride(Control ctrl, System.Reflection.PropertyInfo? prop)
    {
        if (prop != null)
        {
            var field = FindForegroundPropertyField(ctrl.GetType(), prop.Name);
            if (field?.GetValue(null) is AvaloniaProperty ap)
            {
                ctrl.ClearValue(ap);
            }
        }
        ctrl.ClearValue(TextElement.ForegroundProperty);
    }

    private bool IsWeatherIconPatched(Control ctrl)
    {
        foreach (var entry in _patchedWeatherIcons)
        {
            if (entry.Target.TryGetTarget(out var t) && ReferenceEquals(t, ctrl)) return true;
        }
        return false;
    }

    private static List<Control> CollectWeatherIconControls(List<Control> containers)
    {
        var list = new List<Control>();
        foreach (var container in containers)
        {
            // WeatherPackIconControl 自身也是 TemplatedControl（Foreground 与 TextElement.Foreground
            // 同一继承属性）。只染可见子图标会让容器自身的 Foreground 仍停在宿主主题色（例如白），
            // 在左白右黑分屏下与子图标/整体档位不一致；一并纳入补丁，保证容器与子图标同色。
            list.Add(container);
            foreach (var d in container.GetVisualDescendants())
            {
                if (d is Control c)
                {
                    list.Add(c);
                }
            }
        }
        return list.Distinct().ToList();
    }

    private void RestorePatchedWeatherIcons()
    {
        foreach (var entry in _patchedWeatherIcons)
        {
            if (!entry.Target.TryGetTarget(out var ctrl)) continue;
            try
            {
                var prop = GetWeatherForegroundProperty(ctrl.GetType());
                if (prop != null)
                {
                    var propAp = FindForegroundPropertyField(ctrl.GetType(), prop.Name)?.GetValue(null) as AvaloniaProperty;
                    if (entry.PropHadLocal && entry.OriginalProp != null)
                    {
                        prop.SetValue(ctrl, entry.OriginalProp);
                    }
                    else if (propAp != null)
                    {
                        ctrl.ClearValue(propAp);
                    }
                    else
                    {
                        prop.SetValue(ctrl, entry.OriginalProp ?? TextElement.GetForeground(ctrl));
                    }
                }

                if (entry.TextHadLocal && entry.OriginalText != null)
                {
                    TextElement.SetForeground(ctrl, entry.OriginalText);
                }
                else
                {
                    ctrl.ClearValue(TextElement.ForegroundProperty);
                }
            }
            catch { }
        }
        _patchedWeatherIcons.Clear();
    }

    public void SyncWeatherIconsProbeNow() => SyncWeatherIconForeground();

    /// <summary>E2E 探针：立即在当前可视树上跑一次天气图标颜色同步并校验所有找到图标颜色已到位。</summary>
    public string? ProbeSyncAndVerifyWeatherIcons()
    {
        SyncWeatherIconForeground();
        string mode = _settings.WeatherIconColorMode;
        var fixedMode = mode is "white" or "black";
        if (!fixedMode && !_settings.ActiveAdaptiveForeground) return null;
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return "无窗口";
        var containers = top.GetVisualDescendants().OfType<Control>()
            .Where(c => c.GetType().Name == "WeatherPackIconControl").ToList();
        var icons = CollectWeatherIconControls(containers);
        int checkedCount = 0;
        foreach (var ctrl in icons)
        {
            var prop = GetWeatherForegroundProperty(ctrl.GetType());
            if (prop == null) continue;
            if (IsInsideAccentMask(ctrl))
            {
                // 遮罩内天气图标应完全由宿主绘制；只确认插件没有留下任何本地前景覆盖。
                if (IsWeatherIconPatched(ctrl))
                    return $"遮罩内天气图标仍被插件着色：{ctrl.GetType().Name}";
                checkedCount++;
                continue;
            }
            if (!fixedMode && _appliedGray < 0) continue;
            var expected = ResolveWeatherIconColorForControl(mode, ctrl);
            if (prop.GetValue(ctrl) is ISolidColorBrush sb)
            {
                checkedCount++;
                if (sb.Color != expected)
                    return $"图标 {ctrl.GetType().Name} 颜色为 #{sb.Color.R:X2}{sb.Color.G:X2}{sb.Color.B:X2}，期望 #{expected.R:X2}{expected.G:X2}{expected.B:X2}";
            }
        }
        _probeLastWeatherIconFound = checkedCount;
        return null;
    }

    /// <summary>
    /// E2E 探针（确定性、不依赖实时天气数据）：用真实 Avalonia 控件验证四种模式在亮/暗档位下的
    /// 目标色计算、LocalValue 覆盖父容器 TextElement.Foreground 继承色、以及恢复原画刷。
    /// </summary>
    /// <summary>
    /// E2E 自检：模拟宿主给已逐字拆分的 TextBlock 重复写入相同 Text（Avalonia 会清空合成 Inlines），
    /// 确认拆分状态能识别 Inlines 已被清空并回退为待重建的纯文本状态（避免整段文字退回单一颜色）。
    /// </summary>
    public static string? ProbeSplitStateResetSelfTest()
    {
        const string sample = "学习是最美的姿态 💃";
        var tb = new TextBlock { Text = sample };
        var state = new SplitTextState
        {
            Source = sample,
            Synthetic = true,
            Pattern = "0000011111",
            Alpha = 255,
            LastLogged = "logged"
        };

        tb.Inlines!.Add(new Run("临时"));
        if (tb.Inlines.Count == 0)
        {
            return "自检失败：未能建立合成 Inlines";
        }

        tb.Text = sample;
        if (tb.Inlines.Count != 0)
        {
            return "自检失败：Avalonia 未按预期清空合成 Inlines";
        }

        RefreshSplitStateFromHost(tb, state);
        if (state.Synthetic)
        {
            return "自检失败：宿主清空 Inlines 后仍被标记为合成拆分";
        }

        if (state.Pattern.Length != 0 || state.LastLogged.Length != 0)
        {
            return "自检失败：宿主清空 Inlines 后未重置拆分缓存";
        }

        if (state.Source != tb.Text)
        {
            return "自检失败：宿主文本未同步回拆分状态";
        }

        return null;
    }

    public static string? ProbeWeatherIconPipelineSelfTest()
    {
        var parent = new StackPanel();
        TextElement.SetForeground(parent, new SolidColorBrush(Colors.Crimson));
        var child = new TextBlock { Text = "w", Foreground = new SolidColorBrush(Colors.Gray) };
        parent.Children.Add(child);
        var prop = GetWeatherForegroundProperty(child.GetType());
        if (prop == null) return "TextBlock.Foreground 属性不可用";

        var orig = (IBrush?)prop.GetValue(child);
        try
        {
            foreach (string mode in new[] { "default", "invert", "white", "black" })
            {
                foreach (double level in new[] { 0.9, 0.1 })
                {
                    var target = ResolveWeatherIconColor(mode, level);
                    var brush = new SolidColorBrush(target);
                    SetWeatherControlBrush(child, prop, brush);
                    var got = (prop.GetValue(child) as ISolidColorBrush)?.Color;
                    if (got != target)
                        return $"自检失败：mode={mode} level={level} 得 {got} 期望 {target}";
                    if (child.Foreground is not ISolidColorBrush fb || fb.Color != target)
                        return $"自检失败：TextElement 前景未同步 mode={mode}";
                }
            }

            SetWeatherControlBrush(child, prop, orig!);
            if (!ReferenceEquals(prop.GetValue(child), orig))
                return "恢复原画刷失败（引用不一致）";

            // 遮罩内天气图标回归（2.1.71.0 用户反馈）：
            // 遮罩上的天气图标与遮罩文本一致，插件完全不写入颜色；旧覆盖必须清除并恢复继承。
            var maskRoot = new Border { Name = "OverlayMask" };
            var maskPanel = new StackPanel();
            var maskContent = new Border { Name = "OverlayMaskContent" };
            var maskInner = new StackPanel();
            var maskIcon = new TextBlock { Text = "w" };
            maskInner.Children.Add(maskIcon);
            maskContent.Child = maskInner;
            maskPanel.Children.Add(maskContent);
            maskRoot.Child = maskPanel;
            if (!IsInsideAccentMask(maskIcon))
                return "自检失败：未识别遮罩内天气图标";
            if (IsInsideAccentMask(child))
                return "自检失败：遮罩外控件被误判为遮罩内";

            var maskIconProp = GetWeatherForegroundProperty(maskIcon.GetType());
            if (maskIconProp == null) return "自检失败：遮罩图标前景属性不可用";
            var maskIconField = FindForegroundPropertyField(maskIcon.GetType(), maskIconProp.Name);
            if (maskIconField?.GetValue(null) is not AvaloniaProperty maskIconAp)
                return "自检失败：遮罩图标前景 AvaloniaProperty 不可用";
            SetWeatherControlBrush(maskIcon, maskIconProp, new SolidColorBrush(Colors.White));
            ClearWeatherIconOverride(maskIcon, maskIconProp);
            if (maskIcon.IsSet(maskIconAp))
                return "自检失败：遮罩内天气图标的本地前景覆盖未清除";
            if (maskIcon.IsSet(TextElement.ForegroundProperty))
                return "自检失败：遮罩内天气图标的 TextElement 前景未恢复继承";
            return null;
        }
        finally
        {
            SetWeatherControlBrush(child, prop, orig!);
        }
    }

    private void SyncTextForeground()
    {
        SyncWeatherIconForeground();
        if (!_settings.ActiveAdaptiveForeground)
        {
            RestorePatchedText();
            return;
        }

        if (ForegroundFrozen)
        {
            return;
        }

        if (!_settings.SegmentedForeground)
        {
            RestoreAllSplitTextBlocks();
        }

        if (_appliedGray < 0)
        {
            return;
        }

        var now = DateTime.UtcNow;
        // 档位切换（黑↔白）必须立即跟随：此前统一 2 秒节流，背景明暗突变时
        // 玻璃画面当帧已切换，文字需等至下一次节流点，最多滞后 2 秒。
        // 布局变化（宽度变化、文本重建）同样需要立即补色一次：新建 TextBlock 携带宿主默认画刷，
        // 若等待 1 秒兜底，将出现「宽度变化时文本短暂显示为白色」。
        var grayChanged = Math.Abs(_appliedGray - _lastTextSyncGray) > 0.001;
        var segmentDirty = _settings.SegmentedForeground && _segmentColorsDirty;
        _segmentColorsDirty = false;
        var colorChanged = grayChanged || segmentDirty;
        var layoutDirty = _layoutTextDirty;
        _layoutTextDirty = false;
        if (!colorChanged && !layoutDirty && (now - _lastTextSync).TotalSeconds < 1)
        {
            return;
        }

        _lastTextSync = now;
        _lastTextSyncGray = _appliedGray;

        if (grayChanged)
        {
            Diagnostics.Log($"[FG] 档位 {_appliedGray:0.000}");
        }

        var top = TopLevel.GetTopLevel(this);
        if (top == null)
        {
            return;
        }

        // 玻璃上的文字（岛行、提醒覆盖层）一律按玻璃背后的背景亮度自适应取色。
        // 遮罩内的文字由宿主按 TextOnAccentFillColorPrimaryBrush 绘制，插件完全跳过；
        // 遮罩铺开期间岛行已被宿主隐藏（GridContentRoot 不透明度 0），遮罩收拢时露出的
        // 覆盖层与岛行都画在玻璃上，不存在「压在主题色上」需要切对比色的情形（Issue #5）。
        var repainted = 0;
        _syncingText = true;
        try
        {
            foreach (var tb in top.GetVisualDescendants().OfType<TextBlock>())
            {
                // 遮罩（波纹）里的字用自己的对比色，不参与背景自适应
                if (IsInsideAccentMask(tb))
                {
                    RestoreSplitStateIfAny(tb);
                    continue;
                }

                // 已进入逐字拆分的 TextBlock 单独处理：合成 Inlines 不能被普通的行内 Run 同步改回单色。
                var splitState = GetExistingSplitState(tb);

                // 按文字块水平位置取对应采样列档位：同一行玻璃左亮右暗时，左侧黑字、右侧白字。
                var blockLevel = ResolveForegroundLevel(tb);
                var wantWhite = blockLevel >= 0.5;
                var target = wantWhite ? Colors.White : Colors.Black;
                var targetLum = wantWhite ? 1.0 : 0.0;

                // 提醒覆盖层（下课/课前倒计时）的文字由插件统一接管：
                // 覆盖层底下没有彩色色块，全部是单色文字，但带说明样式的标签
                // （「下节课是：」用的 l-instructive、任课老师名用的 l-secondary）前景由宿主样式
                // 里的 DynamicResource 提供，颜色偏蓝属彩色、又被「彩色底」判定挡掉，结果要等波纹结束、
                // 宿主资源写回后才变（Issue #5 第 2.2 条）。这里对覆盖层放宽彩色保护直接压到目标色。
                if (IsInsideNotificationOverlay(tb))
                {
                    splitState ??= TryCreateSplitState(tb);
                    if (splitState != null)
                    {
                        if (tb.Foreground is ISolidColorBrush overlayBrush && overlayBrush.Color.A != 0)
                        {
                            var splitOverlayAlpha = IsSecondaryText(tb) && overlayBrush.Color.A < 250
                                ? overlayBrush.Color.A
                                : (byte)255;
                            SyncSplitTextBlock(tb, splitState, splitOverlayAlpha);
                        }
                        else
                        {
                            // 宿主把遮罩文字改成透明/非纯色时，撤销旧合成 Inlines，让宿主自己的前景生效。
                            RestoreSplitTextBlock(tb, splitState);
                        }

                        continue;
                    }

                    SyncInlineRuns(tb, target, targetLum);
                    if (tb.Foreground is ISolidColorBrush ob && ob.Color.A != 0)
                    {
                        // 次级标签（「下节课是：」「本节」等）沿用宿主原本的次级 alpha，
                        // 深色背景下保持偏灰的层次，不拉成和主文字一样的纯白。
                        var overlayAlpha = IsSecondaryText(tb) && ob.Color.A < 250 ? ob.Color.A : (byte)255;
                        // 必须落成本地画刷：窗口级资源覆盖的是另一段的整体档位色，
                        // 若这里仅因当前颜色刚好相同而跳过，资源覆盖会把文字染成邻段颜色。
                        if (ApplyAdaptiveTextBrush(tb, target, overlayAlpha))
                        {
                            repainted++;
                        }
                    }

                    continue;
                }

                // 先处理行内 Run：带说明样式的标签（距上课还剩/秒/本节/长）前景独立于 TextBlock，
                // 即使 TextBlock 本身已接近目标色被跳过，这些 Run 也要单独反色。
                if (splitState == null)
                {
                    SyncInlineRuns(tb, target, targetLum);
                }

                if (tb.Foreground is not ISolidColorBrush brush)
                {
                    RestoreSplitStateIfAny(tb);
                    LogTextSkip(tb, "非纯色画刷");
                    continue;
                }

                var c = brush.Color;
                if (c.A == 0)
                {
                    // 透明前景：撤销逐字拆分，否则合成 Run 上的旧不透明颜色仍会显示出来。
                    RestoreSplitStateIfAny(tb);
                    continue;
                }

                // 有彩色倾向的保持不动
                var max = Math.Max(c.R, Math.Max(c.G, c.B));
                var min = Math.Min(c.R, Math.Min(c.G, c.B));
                if (max - min > 24)
                {
                    RestoreSplitStateIfAny(tb);
                    continue;
                }

                // 容差不可放大：0.35 会将 CI 的次级文字（约 0.65 灰）判定为「已足够白」而不修改，
                // 深色壁纸下该行将持续为深灰压深灰（实测「距离中考还有 554天」一行不可见）。
                // 只要不是纯黑/纯白，就按档位压到端点，保证可读。
                var lum = (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

                // 捕获「闪白」：档位要求黑字而该文本为白色，说明其刚被宿主重建、
                // 已还原为默认画刷，至本帧才补回，中间数帧在视觉上即表现为闪白。
                // 仅记录来源，不改变行为；该问题无法稳定复现，依赖此日志捕获现场。
                if (!wantWhite && lum > 0.85 && c.A >= 200)
                {
                    LogWhiteFlash(tb);
                }

                // 次级标签保留宿主原本的次级 alpha，深色背景下为偏灰的白，不拉成纯白。
                var textAlpha = IsSecondaryText(tb) && c.A < 250 ? c.A : (byte)255;

                // 彩色胶囊上的白字不可跟随背景亮度：「明天」「生信语体化道英数」等绘制于
                // 自身色块之上，色块颜色与玻璃外部明暗无关。强制改为黑字将形成
                // 「黑字压蓝绿胶囊」（实测截图），因此祖先链存在饱和背景色时直接跳过。
                if (HasChromaticSurface(tb))
                {
                    RestoreSplitStateIfAny(tb);
                    LogTextSkip(tb, "彩色底");
                    continue;
                }

                // 文字压在「同一容器内排在它前面的自绘底板」上（天气预警徽标「低温」：BorderFull 的
                // Grid 底层是一块铺满两列的 Border，Background=ControlFillColorDefaultBrush，浅色主题下
                // 约 80% 不透明的白；文字是它的兄弟节点，祖先链查不到）。底板不随壁纸明暗变化，
                // 按底板自身的明暗固定文字颜色（浅底黑字、深底白字），不跟玻璃背景档位反色。
                // 必须落成局部 Foreground：ApplyWindowForegroundResources 会往岛行容器覆盖
                // TextFillColor* 资源并设置继承的 TextElement.Foreground，没有局部值的文字会被
                // 一并染成当前档位色（白字压浅色徽标）。
                if (TryGetSiblingBackdrop(tb, out var backdropColor))
                {
                    RestoreSplitStateIfAny(tb);
                    var backdropLum = (0.2126 * backdropColor.R + 0.7152 * backdropColor.G + 0.0722 * backdropColor.B) / 255.0;
                    var ownColor = backdropLum < 0.5 ? Colors.White : Colors.Black;

                    // 不能用「当前 Foreground 是否已等于 ownColor」来判断是否已钉好：
                    // SyncTextForeground 在 ApplyWindowForegroundResources 之前跑，刚切到白档的那一拍
                    // tb.Foreground 读到的仍是上一档（黑档）继承来的黑，与要钉的黑撞色，会被误判为已就绪
                    // 而跳过；紧接着资源覆盖把继承值改成白，文字就被染白（94cd580 E2E 实测低温徽标仍为白字）。
                    // 改为记住我们亲手写进去的那只画刷实例：值被宿主换掉或继承值生效后引用不再相等，立即重钉。
                    var hasPin = _ownBackdropPinned.TryGetValue(tb, out var pin);
                    if (hasPin && pin!.Brush.Color == ownColor)
                    {
                        if (!ReferenceEquals(tb.Foreground, pin.Brush))
                        {
                            tb.Foreground = pin.Brush;
                        }
                    }
                    else
                    {
                        var pinBrush = new SolidColorBrush(ownColor);
                        if (hasPin)
                        {
                            _ownBackdropPinned.Remove(tb);
                        }

                        _ownBackdropPinned.Add(tb, new OwnBackdropPin(pinBrush));
                        // 低温这类徽标文字本来没有局部 Foreground，还原时清掉局部值即可回到继承链。
                        RememberText(tb, new OriginalBrush(tb.Foreground, tb.IsSet(TextBlock.ForegroundProperty)));
                        tb.Foreground = pinBrush;
                        LogTextSkip(tb, ownColor == Colors.Black ? "自有底块→黑字" : "自有底块→白字");
                    }

                    continue;
                }

                splitState ??= TryCreateSplitState(tb);
                if (splitState != null)
                {
                    SyncSplitTextBlock(tb, splitState, textAlpha);
                    continue;
                }

                if (ApplyAdaptiveTextBrush(tb, target, textAlpha))
                {
                    repainted++;
                }
            }
        }
        finally
        {
            _syncingText = false;
        }

        // 课程表「分割线」（SeparatorComponent 内的 Line）和文字一样按所在分段档位直接改 Stroke。
        // 只处理岛行容器内、非遮罩内、灰阶描边的 Line；彩色描边（进度条等）保持原样。
        var lines = _itemsControl?.GetVisualDescendants().OfType<Line>();
        if (lines != null)
        {
            foreach (var line in lines)
            {
                if (IsInsideAccentMask(line))
                {
                    continue;
                }

                if (line.Stroke is not ISolidColorBrush lineBrush)
                {
                    continue;
                }

                var lc = lineBrush.Color;
                if (lc.A == 0)
                {
                    continue;
                }

                var lmax = Math.Max(lc.R, Math.Max(lc.G, lc.B));
                var lmin = Math.Min(lc.R, Math.Min(lc.G, lc.B));
                if (lmax - lmin > 24)
                {
                    continue;
                }

                var lineTarget = ResolveForegroundLevel(line) >= 0.5 ? Colors.White : Colors.Black;
                var lineWant = Color.FromArgb(lc.A, lineTarget.R, lineTarget.G, lineTarget.B);
                if (_adaptiveLineBrushes.TryGetValue(line, out var existingLineBrush) &&
                    ReferenceEquals(line.Stroke, existingLineBrush) &&
                    existingLineBrush.Color == lineWant)
                {
                    continue;
                }

                // 即使当前描边已经是目标色也要落成本地画刷：提醒/遮罩期间资源覆盖会被撤销，
                // 若仍依赖 TextFillColorSecondaryBrush，撤销瞬间会退回宿主色，等覆盖恢复才又变回来。
                RememberLine(line, new OriginalBrush(line.Stroke, line.IsSet(Avalonia.Controls.Shapes.Shape.StrokeProperty)));
                // 保留原画刷的 alpha（次级前景约 0.78），只把颜色压到当前档位。
                var lineBrushNew = new SolidColorBrush(lineWant);
                _adaptiveLineBrushes.Remove(line);
                _adaptiveLineBrushes.Add(line, lineBrushNew);
                line.Stroke = lineBrushNew;
            }
        }

        if (layoutDirty && !colorChanged && repainted > 0)
        {
            Diagnostics.Log($"[TEXT] 布局补色 n={repainted}");
        }
    }

    private DateTime _lastWhiteFlashLog;

    /// <summary>档位要求黑字却遇到白字时记录一条（限频 500ms），用于定位「宽度变化时闪白」的具体文本。</summary>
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

        Diagnostics.Log($"[TEXT] 白字异常 \"{tb.Text}\" 类={string.Join(">", tb.Classes)}");
    }

    /// <summary>
    /// 文本是否位于提醒覆盖层（模板里的 <c>Grid#GridOverlay</c>）之内。
    /// 该层承载课前倒计时与下课提醒正文，底下是玻璃本身而非彩色色块，
    /// 因此可以跳过「彩色底」等保护直接按目标色压色。
    /// 必须沿完整祖先链查找：下课提醒正文在 <c>ClassNotificationProviderControl</c>
    /// 内还有 ListBox 模板多层包裹，限定深度会漏判。
    /// </summary>
    private static bool IsInsideNotificationOverlay(Visual? node)
    {
        for (; node != null; node = node.GetVisualParent())
        {
            if (node is StyledElement se && se.Name == "GridOverlay")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 文本是否绘制于主题色遮罩内（波纹的斜切遮罩 / 遮罩根 Border 之内）。
    /// 这些文字的颜色由宿主按 <c>TextOnAccentFillColorPrimaryBrush</c> 决定，插件不得修改。
    /// 必须沿完整祖先链查找：下课提醒的大标题（课间名）被 <c>ClassNotificationProviderControl</c>
    /// 内的 ListBox 模板多层包裹，旧实现限定 14 层会漏判，标题被当普通文字刷成黑色压蓝底（Issue #5）。
    /// </summary>
    private static bool IsInsideAccentMask(Visual? node)
    {
        for (; node != null; node = node.GetVisualParent())
        {
            if (node.GetType().Name == "SlantedMaskControl") return true;
            if (node is StyledElement se && se.Name is "OverlayMask" or "OverlayMaskShadowRoot" or "OverlayMaskContent") return true;
        }

        return false;
    }

    /// <summary>
    /// 文本是否位于「自行绘制的彩色表面」上（胶囊、标签、高亮块）。
    /// 此类色块不随窗外明暗变化，其上的文字同样不应被自适应前景色改写。
    /// 仅检查最近 12 层祖先，避免一直追溯至窗口根，将整屏壁纸误判为背景色。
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

    /// <summary>节点自身绘制的纯色底板画刷（Border/Panel/TemplatedControl/ContentPresenter 的 Background，Shape 的 Fill）。</summary>
    private static ISolidColorBrush? GetOwnSurfaceBrush(Visual node)
    {
        IBrush? background = node switch
        {
            Border border => border.Background,
            Panel panel => panel.Background,
            TemplatedControl templated => templated.Background,
            Avalonia.Controls.Presenters.ContentPresenter presenter => presenter.Background,
            Avalonia.Controls.Shapes.Shape shape => shape.Fill,
            _ => null
        };
        return background as ISolidColorBrush;
    }

    /// <summary>
    /// 取文字「同一容器内排在它前面的自绘底板」的颜色（文字压在宿主自己画的底板/徽标上）。
    /// 天气预警徽标（「低温」）就是这种结构：BorderFull 里的 Grid 底层是一块铺满两列的 Border
    /// （Background=ControlFillColorDefaultBrush，浅色主题下约 80% 不透明的白），文字是它的
    /// 兄弟节点而不是子节点，祖先链查不到；这块底色不随壁纸明暗变化，上面的文字颜色
    /// 也只能按底板自身明暗来定，不能跟玻璃背景反色。
    /// 只向上看 3 层容器内的兄弟，避免一路爬到主窗口模板把整条岛屿的底板当成文字底块。
    /// 底板有效不透明度不足 0.5 的不算（例如降水预警 15% 着色，文字实际仍压在玻璃上）。
    /// </summary>
    private static bool TryGetSiblingBackdrop(TextBlock tb, out Color surfaceColor)
    {
        surfaceColor = default;
        var found = false;
        Visual? node = tb;
        for (var depth = 0; depth < 3 && node != null; depth++)
        {
            var parent = node.GetVisualParent();
            if (parent is Panel panel)
            {
                foreach (var child in panel.GetVisualChildren())
                {
                    if (ReferenceEquals(child, node))
                    {
                        break; // 只看 z 序在文字之前（先画）的兄弟
                    }

                    if (!child.IsVisible || child.Bounds.Width < 1 || child.Bounds.Height < 1)
                    {
                        continue;
                    }

                    var brush = GetOwnSurfaceBrush(child);
                    if (brush == null || brush.Color.A == 0)
                    {
                        continue;
                    }

                    // 底板自身（及其容器）的有效不透明度。
                    var opacity = 1.0;
                    var v = (Visual?)child;
                    for (var i = 0; i < 8 && v != null && !ReferenceEquals(v, node); i++, v = v.GetVisualParent())
                    {
                        opacity *= v.Opacity;
                    }

                    if (opacity * (brush.Color.A / 255.0) < 0.5)
                    {
                        continue;
                    }

                    var center = tb.TranslatePoint(new Point(tb.Bounds.Width / 2, tb.Bounds.Height / 2), child);
                    if (center == null)
                    {
                        continue;
                    }

                    if (new Rect(0, 0, child.Bounds.Width, child.Bounds.Height).Contains(center.Value))
                    {
                        // 多个底板叠着时取最靠近文字（最后画）的那块。
                        surfaceColor = brush.Color;
                        found = true;
                    }
                }
            }

            node = parent;
        }

        return found;
    }

    private readonly HashSet<string> _textSkipLogged = new();

    /// <summary>诊断用：记录未跟色的文本块及其原因（同一文本仅记录一次）。</summary>
    private void LogTextSkip(TextBlock tb, string reason)
    {
        if (Environment.GetEnvironmentVariable("LG_DIAG") != "1" || _textSkipLogged.Count >= 60) return;
        var text = tb.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        if (text.Length > 16) text = text[..16];
        if (_textSkipLogged.Add(reason + "|" + text))
        {
            Diagnostics.Log($"[TEXT] 跳过 {reason} \"{text}\"");
        }
    }

    private void RememberText(TextBlock tb, OriginalBrush original)
    {
        // 宿主每次重建岛屿内容都会替换一批 TextBlock：若不清理失效引用，列表将只增不减，
        // 并连带将每个旧 TextBlock 的原画刷（强引用）长期保留在内存中。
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

    /// <summary>将 TextBlock 内带独立前景的行内 Run（说明性标签）按档位反色；彩色 Run 保持不动。</summary>
    private void SyncInlineRuns(TextBlock tb, Color adaptiveTarget, double adaptiveLum)
    {
        if (tb.Inlines == null || tb.Inlines.Count == 0)
        {
            return;
        }

        foreach (var run in tb.Inlines.OfType<Run>())
        {
            if (run.Foreground is not ISolidColorBrush brush)
            {
                continue;
            }

            var c = brush.Color;
            if (c.A == 0)
            {
                continue;
            }

            // 彩色 Run（强调/链接）保持原色
            var max = Math.Max(c.R, Math.Max(c.G, c.B));
            var min = Math.Min(c.R, Math.Min(c.G, c.B));
            if (max - min > 24)
            {
                continue;
            }

            var lum = (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
            // 行内标签 Run（l-instructive/l-secondary）原本是半透明次级前景；反色时保留宿主原 alpha，
            // 否则深色背景下「本节」等会被硬改成纯白，和主文字一样亮。
            var runAlpha = c.A < 250 ? c.A : (byte)255;
            var runWant = Color.FromArgb(runAlpha, adaptiveTarget.R, adaptiveTarget.G, adaptiveTarget.B);
            // 自己写入的画刷仍是同一个且目标色未变：跳过，重复赋 Run.Foreground 会触发 TextBlock 重新布局。
            if (_adaptiveRunBrushes.TryGetValue(run, out var existingRunBrush) &&
                ReferenceEquals(run.Foreground, existingRunBrush) &&
                existingRunBrush.Color == runWant)
            {
                continue;
            }

            // 与 TextBlock 同理：始终落成本地画刷，避免全局资源按整体档位覆盖分段结果。
            RememberRun(run, new OriginalBrush(run.Foreground, run.IsSet(TextElement.ForegroundProperty)));
            var runBrush = new SolidColorBrush(runWant);
            _adaptiveRunBrushes.Remove(run);
            _adaptiveRunBrushes.Add(run, runBrush);
            run.Foreground = runBrush;
        }
    }

    private void RememberRun(Run run, OriginalBrush original)
    {
        if (_patchedRuns.Count > 128)
        {
            _patchedRuns.RemoveAll(e => !e.Target.TryGetTarget(out _));
        }

        foreach (var entry in _patchedRuns)
        {
            if (entry.Target.TryGetTarget(out var r) && ReferenceEquals(r, run))
            {
                return;
            }
        }

        _patchedRuns.Add((new WeakReference<Run>(run), original));
    }

    private void RememberLine(Line line, OriginalBrush original)
    {
        if (_patchedLines.Count > 32)
        {
            _patchedLines.RemoveAll(e => !e.Target.TryGetTarget(out _));
        }

        foreach (var entry in _patchedLines)
        {
            if (entry.Target.TryGetTarget(out var l) && ReferenceEquals(l, line))
            {
                return;
            }
        }

        _patchedLines.Add((new WeakReference<Line>(line), original));
    }

    /// <summary>关闭自适应时将修改过的文字颜色还原。</summary>
    private void RestorePatchedText()
    {
        _appliedGray = -1;
        ResetSegmentForegroundLevels();

        // 逐字拆分修改过 TextBlock.Inlines 的，先恢复原始单文本（保留 Text 绑定）再还原字色。
        RestoreAllSplitTextBlocks();

        if (_patchedText.Count == 0 && _patchedRuns.Count == 0 && _patchedLines.Count == 0)
        {
            return;
        }

        foreach (var (target, original) in _patchedText)
        {
            if (target.TryGetTarget(out var tb))
            {
                _ownBackdropPinned.Remove(tb);
                if (original.HadLocal && original.Value != null)
                {
                    // 原先有局部值：把宿主原本写在本地的那只画刷放回去。
                    tb.Foreground = original.Value;
                }
                else
                {
                    // 原先是继承取色（没有局部值）：清掉局部值，回到宿主默认的继承链。
                    // 不能把当时读到的继承画刷再写成本地值，否则宿主后续切换主题/资源色时这里不会跟随。
                    tb.ClearValue(TextBlock.ForegroundProperty);
                }
            }
        }

        _patchedText.Clear();

        foreach (var (target, original) in _patchedRuns)
        {
            if (target.TryGetTarget(out var run))
            {
                if (original.HadLocal && original.Value != null)
                {
                    run.Foreground = original.Value;
                }
                else
                {
                    run.ClearValue(TextElement.ForegroundProperty);
                }
            }
        }

        _patchedRuns.Clear();

        foreach (var (target, original) in _patchedLines)
        {
            if (target.TryGetTarget(out var line))
            {
                if (original.HadLocal && original.Value != null)
                {
                    line.Stroke = original.Value;
                }
                else
                {
                    line.ClearValue(Avalonia.Controls.Shapes.Shape.StrokeProperty);
                }
            }
        }

        _patchedLines.Clear();
    }

    private DateTime _lastAdaptiveLog;
    private double _lastAdaptiveLevel = -1;

    private DateTime _lastUiCallbackErrorLog;

    /// <summary>UI 线程回调内的异常不得逃逸（会变成宿主未处理异常并被安全模式重启），限频记录。</summary>
    private void LogUiCallbackError(string where, Exception ex)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastUiCallbackErrorLog).TotalSeconds < 5)
        {
            return;
        }

        _lastUiCallbackErrorLog = now;
        Diagnostics.Log($"[ERR] {where} {ex.GetType().Name} {ex.Message}");
    }

    /// <summary>前景色判定发生变化时记录一条，便于定位「背景很暗但文字未反白」。</summary>
    private void LogAdaptive(double level)
    {
        var now = DateTime.UtcNow;
        if (level == _lastAdaptiveLevel && (now - _lastAdaptiveLog).TotalSeconds < 5)
        {
            return;
        }

        _lastAdaptiveLog = now;
        _lastAdaptiveLevel = level;
        Diagnostics.Log($"[FG] 亮度={_luminanceCurrent:0.000} 档位={level:0.00}");
    }

    /// <summary>
    /// 全自适应：亮度先映射为上游的 <c>l = sign(x)·x²</c> 曲线（x = 2·luminance − 1），
    /// 再分别计算 brightness / contrast：背景越亮，表面越白（brightness 0.1→0.5、contrast 1→0）；
    /// 背景越暗，表面越暗（brightness 0.1→−0.2）。saturation 固定为 1.5。
    /// 模糊不参与该映射，固定取 Surface 预设的半径。
    /// 仅在量化结果确实变化时置脏并重新烘焙，避免每帧无谓消耗 GPU。
    /// </summary>
    private void StepAdaptiveBackground(double dt)
    {
        if (!_settings.ActiveAdaptiveBackground)
        {
            _dynInitialized = false;
            return;
        }

        // 材质映射的输入亮度封顶：主界面是一条约 110 像素高的窄带，
        // 只要背后压着一个白色窗口，整条玻璃的平均亮度就会顶到 1，
        // 此时上游公式给出 brightness 0.5 / contrast 0，输出恒为纯白，
        // 整条玻璃糊成一片，与上游大尺寸卡片在同一张壁纸上的表现差异极大。
        // 上游以整块玻璃取平均，实际很难到达 1，因此这里把映射输入封顶到 0.85：
        // 常规浅色背景（约 0.6~0.8）不受影响，纯白窗口背后保留可辨认的材质。
        // 材质映射的输入亮度同样由设置决定：instant 用原始采样，smooth 用 0.3 秒平滑值。
        var lum = Math.Clamp(
            _settings.BackgroundTransitionSmooth ? _luminanceCurrent : _luminanceTarget, 0f, 0.85f);
        var x = lum * 2f - 1f;
        var l = MathF.Sign(x) * x * x;

        var targetBrightness = l > 0f ? Lerp(0.1f, 0.5f, l) : Lerp(0.1f, -0.2f, -l);
        var targetContrast = l > 0f ? Lerp(1f, 0f, l) : 1f;
        // 模糊与 Surface 预设保持一致：上游那段示例会把模糊从 8dp 拉到 16dp，
        // 落到 150% 缩放的窄条上相当于 sigma 约 38px，画面糊成一片散光，与 Surface 完全不像。
        // 这里固定取 Surface 的半径，亮度只影响颜色映射。
        var targetBlur = GlassPresets.SurfaceValues.BlurRadius;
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

        // 亮度本身已在 StepAdaptiveForeground 中完成 0.3s 平滑，此处仅做量化限流。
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


    // DirectComposition 路径：玻璃绘制于独立的分层窗口，
    // 本控件只负责量矩形与转发参数，不再烘焙、不再回读。
    private BackdropWindow? _backdrop;
    private bool _backdropTried;

    /// <summary>最近一次 DComp 启动失败的原因；设置页将显示该信息，避免误认为正在运行 2.0。</summary>
    public static string? LastCompositionError { get; private set; }

    /// <summary>当前挂载的玻璃控件（E2E 设置探针使用）。</summary>
    public static LiquidGlassSurface? Current { get; private set; }

    /// <summary>最近一次成功提交给帧循环的参数版本号（E2E 设置探针据此判断设置是否到达渲染端）。</summary>
    public int SubmittedParamVersion => _submittedParamVersion;

    /// <summary>当前巡检定时器间隔（毫秒），E2E 设置探针据此验证「巡检频率」实时生效。</summary>
    public double ProbeTickIntervalMs => _timer?.Interval.TotalMilliseconds ?? 0;

    /// <summary>玻璃当前是否有可见行在绘制，E2E 设置探针据此验证启用开关。</summary>
    public bool ProbeGlassActive => (_backdrop != null || _cpu != null) && _rects.Count > 0;

    /// <summary>玻璃窗口是否已建立（不要求当前有可见行）。</summary>
    public bool ProbeBackdropAttached => _backdrop != null || _cpu != null;

    /// <summary>玻璃窗口在 Win32 中当前是否真实可见（E2E 验证隐藏主界面时不残留）。</summary>
    public bool ProbeBackdropWindowVisible => _backdrop != null
        ? _backdrop.ProbeWindowVisible
        : (_cpuBitmap != null && _rects.Count > 0);

    /// <summary>已提交给帧循环并画入渲染缓冲的玻璃带数（E2E 核对单行隐藏后渲染端同步去掉该行带）。</summary>
    public int ProbeBackdropBandCount => _backdrop != null ? _backdrop.ProbeBandCount : _lastCpuBandCount;

    /// <summary>主界面行列表当前已实现的行容器。</summary>
    public List<Control> ProbeRowContainers =>
        _itemsControl?.GetRealizedContainers().ToList() ?? new List<Control>();

    /// <summary>按生产 MeasureRects 过滤规则计算指定行会产生的玻璃带数（隐藏行应为 0）。</summary>
    public int ProbeRowMeasuredBands(Control container) =>
        MeasureRects(container).Count(r => r.Width >= 2 && r.Height >= 2);

    /// <summary>按生产 ForwardToBackdrop 过滤条件预期的全部可见行玻璃带总数。</summary>
    public int ProbeExpectedTotalBands => MeasureRects().Count(r => r.Width >= 2 && r.Height >= 2);

    /// <summary>设置对象，E2E 设置探针直接改写它来模拟用户操作。</summary>
    public GlassSettings Settings => _settings;

    /// <summary>弹簧当前刚度（取自「晃动频率」），E2E 设置探针据此确认该值已进入动画。</summary>
    public double ProbeWobbleStiffness => _wobble.Stiffness;

    /// <summary>弹簧当前阻尼比（取自「晃动阻尼」）。</summary>
    public double ProbeWobbleDamping => _wobble.Damping;

    private int _submittedParamVersion;

    /// <summary>是否启用 DirectComposition。2.0 默认开启；设置页关闭或环境变量指定时方可不启用。</summary>
    private void StartDcomp()
    {
        if (_backdropTried)
        {
            return;
        }

        _backdropTried = true;

        if (_settings.IsCpuRenderPath)
        {
            StartCpu();
            return;
        }

        StartBackdrop();
    }

    /// <summary>
    /// 创建 CPU 软件渲染器（Magnification 抓屏 + 进程内着色器移植）。
    /// </summary>
    private void StartCpu()
    {
        if (_cpu != null)
        {
            return;
        }

        try
        {
            var renderer = new CpuGlassRenderer(_window);
            if (renderer.IsReady)
            {
                _cpu = renderer;
                LastCompositionError = null;
                Diagnostics.Log("[INIT] 玻璃已启用（CPU 渲染路径）");
            }
            else
            {
                LastCompositionError = renderer.Error ?? "CPU 渲染器初始化失败";
                Diagnostics.Log("[ERR] CPU 渲染路径初始化失败 " + LastCompositionError);
                renderer.Dispose();
                _cpuRetryAt = DateTime.UtcNow.AddSeconds(3);
            }
        }
        catch (Exception ex)
        {
            LastCompositionError = ex.GetType().Name + " " + ex.Message;
            Diagnostics.Log("[ERR] CPU 初始化异常 " + LastCompositionError);
            _cpuRetryAt = DateTime.UtcNow.AddSeconds(3);
        }
    }

    /// <summary>
    /// 创建 DirectComposition 玻璃窗口。
    /// </summary>
    private void StartBackdrop()
    {
        if (_backdrop != null)
        {
            return;
        }

        try
        {
            var hwnd = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (BackdropWindow.TryStart(hwnd, out var window, out var error) && window != null)
            {
                _backdrop = window;
                // DComp 路径不读取 _frame（该字段属旧抓屏烘焙路径），亮度必须取自交换链的
                // 8×8 降采样回读；否则自适应前景与背景将始终停留在 0.5，文字不会反色。
                _backdrop.Luminance += sample =>
                {
                    // 采样一到就立即在 UI 线程做一次反色判断，不再等下一个 tick。
                    // dt=0 表示不推进材质/背景的指数平滑（_luminanceCurrent 原地不动），
                    // 只用刚到的采样即时换文字色；阈值数值不动。
                    // 投递到 UI 线程的回调必须自行兜住异常：UI 线程上逃逸的异常会终止宿主进程。
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        try
                        {
                            ApplyLuminanceSample(sample);
                            StepAdaptiveForeground(0);
                        }
                        catch (Exception ex)
                        {
                            LogUiCallbackError("Luminance", ex);
                        }
                    });
                };
                // 上屏回执到达后即将挂起的文字反色投递回 UI 线程，不再等待下一个 16ms tick。
                _backdrop.Presented += v =>
                {
                    if (_pendingGray >= 0 && _pendingAckVersion > 0 && v >= _pendingAckVersion)
                    {
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            try
                            {
                                ApplyPendingForegroundIfPresented();
                            }
                            catch (Exception ex)
                            {
                                LogUiCallbackError("Presented", ex);
                            }
                        });
                    }
                };
                LastCompositionError = null;
                Diagnostics.Log("[INIT] 玻璃已启用");
            }
            else
            {
                LastCompositionError = error;
                Diagnostics.Log("[ERR] 启动失败 " + error);
            }
        }
        catch (Exception ex)
        {
            // 典型情形：cipx 中缺少 Vortice.*.dll，JIT 执行至此才抛出 FileNotFoundException。
            // 必须捕获并处理，否则控件挂载流程将中断，玻璃完全不显示。
            LastCompositionError = ex.GetType().Name + " " + ex.Message;
            Diagnostics.Log("[ERR] 初始化异常 " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>玻璃窗口句柄，遮挡判定需要从它沿 Z 序向上枚举。</summary>
    private IntPtr GetGlassHwnd()
    {
        try
        {
            return TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// 将当前玻璃矩形与材质参数提交至 DComp 窗口。坐标为物理像素，
    /// 换算方法与 TryBeginCapture 完全一致（TranslatePoint × GetWindowRect/Bounds）；
    /// 不可使用 PointToScreen，其缩放链在岛屿窗口上不正确。
    /// </summary>
    private int ForwardToBackdrop(List<GlassRect> rects)
    {
        try
        {
            if (!TryBuildFrame(rects, out var pxI, out var bands, out var bstyle, out var hostPx))
            {
                return 0;
            }

            return _backdrop!.Update(pxI, bands, bstyle, hostPx);
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[ERR] 转发参数 " + ex.Message);
        }

        return 0;
    }

    /// <summary>
    /// CPU 路径：把同一份玻璃带 + 参数交给软件渲染器，拿到位图后画进控件自身。
    /// 返回递增的版本号（> 0 表示已提交）。
    /// </summary>
    private int ForwardToCpu(List<GlassRect> rects)
    {
        try
        {
            if (_cpu == null)
            {
                return 0;
            }

            if (!TryBuildFrame(rects, out var pxI, out var bands, out var bstyle, out _))
            {
                return 0;
            }

            if (!_cpu.Render(pxI.X, pxI.Y, pxI.Width, pxI.Height, bands.ToArray(), bstyle, out var luminance))
            {
                return 0;
            }

            UpdateCpuBitmap(_cpu.Pixels, pxI.Width, pxI.Height);
            if (luminance != null)
            {
                _cpuPendingSample = luminance;
            }

            _lastCpuBandCount = bands.Count;
            InvalidateVisual();
            return ++_cpuVersion;
        }
        catch (Exception ex)
        {
            if ((DateTime.UtcNow - _lastCpuErrorLog).TotalSeconds > 5)
            {
                _lastCpuErrorLog = DateTime.UtcNow;
                Diagnostics.Log("[ERR] CPU 渲染 " + ex.GetType().Name + " " + ex.Message);
            }
        }

        return 0;
    }

    /// <summary>把软件渲染出的预乘 BGRA 位图拷进 WriteableBitmap（尺寸不变时复用同一张）。</summary>
    private void UpdateCpuBitmap(byte[] pixels, int width, int height)
    {
        if (width <= 0 || height <= 0 || pixels.Length < width * height * 4)
        {
            return;
        }

        if (_cpuBitmap == null || _cpuBitmapW != width || _cpuBitmapH != height)
        {
            _cpuBitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96),
                Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
            _cpuBitmapW = width;
            _cpuBitmapH = height;
        }

        using (var fb = _cpuBitmap.Lock())
        {
            var rowBytes = width * 4;
            for (var y = 0; y < height; y++)
            {
                System.Runtime.InteropServices.Marshal.Copy(pixels, y * rowBytes,
                    IntPtr.Add(fb.Address, y * fb.RowBytes), rowBytes);
            }
        }

        // 位图左上角对应控件局部坐标 (-margin/scale, -margin/scale)（与 DComp 的窗口外扩一致）。
        var scale = _windowPixelScale > 0.05f ? _windowPixelScale : 1f;
        var margin = (int)Math.Ceiling(SpringMarginDip * scale);
        _cpuDest = new Rect(-margin / scale, -margin / scale, width / scale, height / scale);
    }

    /// <summary>收起 CPU 玻璃画面（不可见/编辑模式/无可见行时）。</summary>
    private void ClearCpuFrame()
    {
        _cpuPendingSample = null;
        _lastCpuBandCount = 0;
        if (_cpuBitmap == null)
        {
            return;
        }

        _cpuBitmap = null;
        _cpuBitmapW = 0;
        _cpuBitmapH = 0;
        InvalidateVisual();
    }

    /// <summary>
    /// 组装一帧玻璃的像素矩形、玻璃带与材质参数（DComp 与 CPU 两条路径共用）。
    /// </summary>
    private bool TryBuildFrame(List<GlassRect> rects, out System.Drawing.Rectangle pxI,
        out List<GlassLayer> bands, out BackdropStyle bstyle, out System.Drawing.Rectangle hostPx)
    {
        pxI = default;
        bands = new List<GlassLayer>();
        bstyle = default;
        hostPx = default;
        if (!TryGetScreenRect(out var px, out hostPx))
        {
            return false;
        }

        var scale = _windowPixelScale > 0.05f ? _windowPixelScale : 1f;
        var style = BuildStyle();
        // 弹簧会将玻璃拉出布局边界（过冲）至多一两成，投影本应露出形状之外。
        // 交换链与窗口按 32 DIP 外扩，多余区域清为全透明，否则过冲部分将被裁切。
        var margin = (int)Math.Ceiling(SpringMarginDip * scale);
        pxI = new System.Drawing.Rectangle(
            (int)Math.Round(px.X) - margin, (int)Math.Round(px.Y) - margin,
            (int)Math.Round(px.Width) + margin * 2, (int)Math.Round(px.Height) + margin * 2);

        // 控件本身大于玻璃带：上游为玻璃预留 32 DIP 的投影边距，
        // 实际需绘制的仅为每条玻璃带（rects 坐标为控件局部坐标，单位 DIP）。
        // 仅供 E2E 诊断：将行透明度强制为指定值，以便从 50% 混叠中分离「折射后的画面」。
        var forceAlpha = float.TryParse(Environment.GetEnvironmentVariable("LG_FORCE_ALPHA"), out var fa)
            ? Math.Clamp(fa, 0f, 1f)
            : (float?)null;
        foreach (var r in rects)
        {
            if (r.Width < 2 || r.Height < 2) continue;
            // 玻璃带坐标随窗口外扩相同数值，以保持与控件本地的相对位置。
            bands.Add(new GlassLayer(
                new System.Drawing.Rectangle(
                    (int)Math.Round(r.X * scale) + margin, (int)Math.Round(r.Y * scale) + margin,
                    (int)Math.Round(r.Width * scale), (int)Math.Round(r.Height * scale)),
                r.Radius * scale,
                forceAlpha ?? r.Opacity,
                r.BandId));
        }

        if (bands.Count == 0) return false;

        if (Environment.GetEnvironmentVariable("LG_DUMP_GEOM") == "1")
        {
            var sb = new System.Text.StringBuilder();
            foreach (var b in bands) sb.Append($"({b.Rect.X},{b.Rect.Y}) {b.Rect.Width}×{b.Rect.Height} α={b.Opacity:0.00}；");
            Diagnostics.Log($"[GEOM] 控件={Bounds.Width:F0}×{Bounds.Height:F0} 像素={pxI.X},{pxI.Y} {pxI.Width}×{pxI.Height} 带={sb.ToString().TrimEnd('；')}");
        }

        bstyle = new BackdropStyle(
            CornerRadius: rects[0].Radius * scale,
            RefractionHeight: style.RefractionHeight * scale,
            StrokeThicknessScale: style.StrokeThicknessScale,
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
            HighlightStyle: style.HighlightStyle);
        return true;
    }

    private bool TryGetScreenRect(out Avalonia.Rect rect, out System.Drawing.Rectangle hostPx)
    {
        rect = default;
        hostPx = default;
        var top = TopLevel.GetTopLevel(this);
        var hwnd = top?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (top == null || hwnd == IntPtr.Zero || !Win32.GetWindowRect(hwnd, out var wrc))
        {
            return false;
        }

        hostPx = new System.Drawing.Rectangle(wrc.Left, wrc.Top, wrc.Right - wrc.Left, wrc.Bottom - wrc.Top);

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
            Diagnostics.Log($"[GEOM] 窗口={wrc.Left},{wrc.Top} {wrc.Right - wrc.Left}×{wrc.Bottom - wrc.Top} top={top.Bounds.Width:F1}×{top.Bounds.Height:F1} 原点=({tl0.X:F1},{tl0.Y:F1}) scale=({winX:F2},{winY:F2})");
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
        // 预设优先：选择 transparent / surface / adaptive 时，用户填写的数值不参与计算。
        _style.RefractionHeight = _settings.ActiveRefractionHeight;
        _style.RefractionAmount = _settings.ActiveRefractionAmount;
        _style.StrokeThicknessScale = _settings.ActiveStrokeThicknessScale;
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
        _style.RippleAmplitude = _wobble.RippleAmplitude *
                                 (_settings.WobbleEnabled ? Math.Clamp(_settings.WobbleStrength, 0, 3) : 0);
        _style.RipplePhase = _wobble.RipplePhase;
        _style.RippleFrequency = _wobble.RippleFrequency;
        _style.RippleDecay = _wobble.RippleDecay;
        _style.RippleDirectionX = _wobble.RippleDirection.X;
        _style.RippleDirectionY = _wobble.RippleDirection.Y;
        _style.GlintPhase = _wobble.GlintPhase;
        _style.GlintAmount = _wobble.GlintAmplitude *
                             (_settings.WobbleEnabled ? Math.Clamp(_settings.WobbleStrength, 0, 3) : 0);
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

    /// <summary>插件卸载时还原宿主的文字颜色设置，避免修改用户配置。</summary>
    private void RestoreForeground()
    {
        if (!_foregroundSaved)
        {
            return;
        }

        _foregroundSaved = false;
        ClearWindowForegroundResources();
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
