using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace ClassIsland.LiquidGlass.Models;

/// <summary>
/// 液态玻璃的可调参数，持久化为 PluginConfigFolder/GlassSettings.json。
/// 默认值取自 AndroidLiquidGlass 中 LiquidButton / Glass Bottom Bar 的推荐组合：
/// vibrancy + blur(2~4dp) + lens(12dp, 24dp) + 0.5dp 高光。
/// </summary>
public class GlassSettings : INotifyPropertyChanged
{
    private bool _enabled = true;
    private string _backdropMode = "auto";
    private string _backdropImagePath = "";
    private int _captureFrameRate = 60;
    private double _maxRenderScale = 1.5;
    private bool _maxRenderScaleAuto = true;
    private double _refractionHeight = 12;
    private double _refractionAmount = 24;
    private double _glassThickness = 100;

    private bool _depthEffect = false;
    private bool _chromaticAberration = false;
    // 默认采用上游 Transparent Liquid Button 的配置：不模糊、不提高饱和度、不叠加白色，
    // 玻璃中呈现原始桌面，仅在边缘产生折射。
    private double _blurRadius = 0;
    private double _saturation = 1.0;
    private double _surfaceOpacity = 0.0;
    private double _highlightOpacity = 1.0;
    private string _highlightStyle = "default";
    private double _innerShadowOpacity = 0.0;
    private double _shadowRadius = 24;
    private double _wobbleStrength = 1;
    private double _wobbleFrequency = 2.5;
    private double _wobbleDamping = 0.6;
    private bool _wobbleEnabled = true;
    private bool _excludeWindowFromCapture = true;
    private bool _forceTransparentBackground = true;
    private bool _adaptiveForeground = true;
    private bool _segmentedForeground = true;
    private string _adaptiveTextTransition = "instant";
    private string _adaptiveBackgroundTransition = "smooth";
    private string _weatherIconColorMode = "default";
    private string _logShareRoute = "auto";
    private string _preset = GlassPresets.Adaptive;
    private bool _edgeReflection = true;
    private bool _edgeChromatic = false;
    private bool _edgeRefraction = true;
    private string _renderPath = "dcomp";

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>是否启用液态玻璃绘制。</summary>
    public bool Enabled
    {
        get => _enabled;
        set => Set(ref _enabled, value);
    }

    /// <summary>仅供旧配置兼容：2.x 只使用桌面复制抓屏，不读取该字段。</summary>
    public string BackdropImagePath
    {
        get => _backdropImagePath;
        set => Set(ref _backdropImagePath, value);
    }

    /// <summary>仅供旧配置兼容：2.x 只使用桌面复制抓屏，该值不参与渲染。</summary>
    public string BackdropMode
    {
        get => _backdropMode;
        set => Set(ref _backdropMode, value);
    }

    /// <summary>
    /// 仅供旧配置兼容：2.x 的上屏节奏由合成器时钟决定，行位置巡检间隔由控件内部策略决定
    /// （自适应前景 100ms，其余 250ms），该值不参与渲染。
    /// </summary>
    public int CaptureFrameRate
    {
        get => _captureFrameRate;
        set => Set(ref _captureFrameRate, value);
    }

    /// <summary>
    /// 仅供旧配置兼容：2.x 直接在屏幕物理像素上合成，渲染倍率为 1:1，该值不参与渲染。
    /// </summary>
    public double MaxRenderScale
    {
        get => _maxRenderScale;
        set => Set(ref _maxRenderScale, value);
    }

    /// <summary>
    /// 仅供旧配置兼容：2.x 渲染倍率固定为屏幕物理像素，该开关不参与渲染。
    /// 旧配置缺少该字段时默认为开启，等同于自动升级（Issue #1 Bug 3）。
    /// </summary>
    public bool MaxRenderScaleAuto
    {
        get => _maxRenderScaleAuto;
        set => Set(ref _maxRenderScaleAuto, value);
    }

    /// <summary>折射高度（DIP）。必须小于圆角半径，否则圆角处会出现断层。</summary>
    public double RefractionHeight
    {
        get => _refractionHeight;
        set => Set(ref _refractionHeight, ClampFinite(value, 12, 0, 64));
    }

    /// <summary>折射位移量（DIP）。</summary>
    public double RefractionAmount
    {
        get => _refractionAmount;
        set => Set(ref _refractionAmount, ClampFinite(value, 24, 0, 96));
    }

    /// <summary>
    /// 玻璃白边厚度（基准边光宽度的百分比，50~100）。默认 100 即最粗；
    /// 直通与非直通共用同一条边光，按同一公式渲染，白边像素一致。
    /// </summary>
    public double GlassThickness
    {
        get => _glassThickness;
        set => Set(ref _glassThickness, ClampFinite(value, 100, 50, 100));
    }

    public bool DepthEffect
    {
        get => _depthEffect;
        set => Set(ref _depthEffect, value);
    }

    /// <summary>是否启用色散（彩虹边）。</summary>
    public bool ChromaticAberration
    {
        get => _chromaticAberration;
        set => Set(ref _chromaticAberration, value);
    }

    /// <summary>模糊半径（DIP）。</summary>
    public double BlurRadius
    {
        get => _blurRadius;
        set => Set(ref _blurRadius, ClampFinite(value, 0, 0, 64));
    }

    /// <summary>饱和度增益，对应上游 vibrancy() 的 1.5。</summary>
    public double Saturation
    {
        get => _saturation;
        set => Set(ref _saturation, ClampFinite(value, 1, 0, 4));
    }

    /// <summary>表面着色（提高可读性）的白色不透明度。</summary>
    public double SurfaceOpacity
    {
        get => _surfaceOpacity;
        set => Set(ref _surfaceOpacity, ClampFinite(value, 0, 0, 1));
    }

    /// <summary>
    /// 边光强度，语义等同上游 Highlight.alpha：1 为上游默认值。
    /// 上游高光着色器中的 color 不透明度会被 copy(alpha = 1f) 覆盖，实际起作用的是图层整体 alpha，
    /// 因此此处不再额外乘以 0.5。
    /// </summary>
    public double HighlightOpacity
    {
        get => _highlightOpacity;
        set => Set(ref _highlightOpacity, ClampFinite(value, 1, 0, 2));
    }

    /// <summary>
    /// 边光样式，对应上游 HighlightStyle：default = Default（45° 方向边光），
    /// ambient = Ambient（沿边缘均匀的环境光），plain = Plain（纯色描边）。
    /// </summary>
    public string HighlightStyle
    {
        get => _highlightStyle;
        set => Set(ref _highlightStyle, NormalizeHighlightStyle(value));
    }

    /// <summary>当前生效的边光样式（预设不区分样式，直接取用户选择）。</summary>
    public string ActiveHighlightStyle => _highlightStyle;

    private static string NormalizeHighlightStyle(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "ambient" => "ambient",
        "plain" => "plain",
        _ => "default"
    };

    /// <summary>内阴影不透明度。</summary>
    public double InnerShadowOpacity
    {
        get => _innerShadowOpacity;
        set => Set(ref _innerShadowOpacity, ClampFinite(value, 0, 0, 1));
    }

    /// <summary>外阴影模糊半径（DIP）。</summary>
    public double ShadowRadius
    {
        get => _shadowRadius;
        set => Set(ref _shadowRadius, ClampFinite(value, 24, 0, 96));
    }

    /// <summary>是否启用弹簧：行宽变化时玻璃形变并回弹。关闭后玻璃宽度即时贴合布局，不再形变。</summary>
    public bool WobbleEnabled
    {
        get => _wobbleEnabled;
        set => Set(ref _wobbleEnabled, value);
    }

    /// <summary>晃动强度倍率。</summary>
    public double WobbleStrength
    {
        get => _wobbleStrength;
        set => Set(ref _wobbleStrength, ClampFinite(value, 1, 0, 3));
    }

    /// <summary>晃动频率（Hz）。</summary>
    public double WobbleFrequency
    {
        get => _wobbleFrequency;
        set => Set(ref _wobbleFrequency, ClampFinite(value, 2.5, 0.5, 12));
    }

    /// <summary>晃动阻尼比。</summary>
    public double WobbleDamping
    {
        get => _wobbleDamping;
        set => Set(ref _wobbleDamping, ClampFinite(value, 0.6, 0.05, 2));
    }

    /// <summary>仅供旧配置兼容：2.x 使用桌面复制抓屏，本进程窗口必须始终排除出捕获，
    /// 否则玻璃会被自身抓回形成层层反馈，因此该开关不再参与渲染。</summary>
    public bool ExcludeWindowFromCapture
    {
        get => _excludeWindowFromCapture;
        set => Set(ref _excludeWindowFromCapture, value);
    }

    /// <summary>
    /// 渲染路径：dcomp = DirectComposition 分层窗口（默认，GPU 合成）；
    /// cpu = 进程内 CPU 软件渲染（玻璃画在窗口内部，可被系统截图/录屏拍到）。
    /// </summary>
    public string RenderPath
    {
        get => _renderPath;
        set => Set(ref _renderPath, NormalizeRenderPath(value));
    }

    /// <summary>当前是否使用 CPU 软件渲染路径。</summary>
    [JsonIgnore]
    public bool IsCpuRenderPath => string.Equals(_renderPath, "cpu", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeRenderPath(string? value) =>
        string.Equals(value?.Trim(), "cpu", StringComparison.OrdinalIgnoreCase) ? "cpu" : "dcomp";

    /// <summary>是否由插件直接把主界面行背景设为透明（不依赖主题包）。</summary>
    public bool ForceTransparentBackground
    {
        get => _forceTransparentBackground;
        set => Set(ref _forceTransparentBackground, value);
    }

    /// <summary>
    /// 材质预设：transparent / surface / adaptive / adaptivefull / custom。
    /// 非 custom 时，下列材质参数均不参与计算，改用 <see cref="GlassPresets"/> 中的固定值。
    /// </summary>
    public string Preset
    {
        get => _preset;
        set => Set(ref _preset, NormalizePreset(value));
    }

    private static string NormalizePreset(string? value)
    {
        var p = value?.Trim().ToLowerInvariant();
        return p switch
        {
            GlassPresets.Transparent => GlassPresets.Transparent,
            GlassPresets.Surface => GlassPresets.Surface,
            GlassPresets.Adaptive => GlassPresets.Adaptive,
            GlassPresets.AdaptiveFull or "adaptive-full" or "adaptive_full" => GlassPresets.AdaptiveFull,
            GlassPresets.Custom => GlassPresets.Custom,
            _ => GlassPresets.Custom
        };
    }

    /// <summary>当前生效的预设；自定义时为 null。</summary>
    [JsonIgnore]
    public GlassPresetValues? ActivePreset => GlassPresets.Active(_preset);

    /// <summary>是否为透镜类预设（Transparent / Adaptive）：该两类预设的边缘效果由
    /// 「开启边缘反射」「边缘彩色」两个开关接管，而非预设内的固定值。</summary>
    [JsonIgnore]
    public bool IsLensPreset
    {
        get
        {
            var p = _preset?.Trim().ToLowerInvariant();
            return p is GlassPresets.Transparent or GlassPresets.Adaptive;
        }
    }

    /// <summary>透镜系预设的边缘反射（向心深度分量）。仅 Transparent / Adaptive 生效。</summary>
    public bool EdgeReflection
    {
        get => _edgeReflection;
        set => Set(ref _edgeReflection, value);
    }

    /// <summary>边缘的彩色色散。仅在边缘折射或反射任一开启时生效。</summary>
    public bool EdgeChromatic
    {
        get => _edgeChromatic;
        set => Set(ref _edgeChromatic, value);
    }

    /// <summary>透镜系预设的边缘折射（光线弯折）。仅 Transparent / Adaptive 生效。</summary>
    public bool EdgeRefraction
    {
        get => _edgeRefraction;
        set => Set(ref _edgeRefraction, value);
    }

    /// <summary>是否使用自定义参数。</summary>
    [JsonIgnore]
    public bool IsCustomPreset => ActivePreset == null;

    // 下列 Active* 属性为渲染实际读取的值：优先取预设，否则回落到用户自定义字段。
    // 下列 Active* 属性为渲染实际读取的值：优先取预设，否则回落到用户自定义字段。
    // 透镜类预设（Transparent / Adaptive）下，「边缘折射」「边缘反射」分别独立控制基础折射与向心反射分量（按需求分别控制，2026-12-05）。
    [JsonIgnore]
    public double ActiveRefractionHeight =>
        IsLensPreset && !_edgeRefraction ? 0 : (ActivePreset?.RefractionHeight ?? _refractionHeight);
    [JsonIgnore]
    public double ActiveRefractionAmount =>
        IsLensPreset && !_edgeRefraction ? 0 : (ActivePreset?.RefractionAmount ?? _refractionAmount);
    /// <summary>玻璃白边粗细倍率：50% 为基准宽度 1×，100% 为 2×，直通与非直通共用。</summary>
    [JsonIgnore]
    public double ActiveStrokeThicknessScale =>
        ClampFinite(_glassThickness, 100, 50, 100) / 50.0;
    [JsonIgnore]
    public double ActiveBlurRadius => ActivePreset?.BlurRadius ?? _blurRadius;
    [JsonIgnore]
    public double ActiveSaturation => ActivePreset?.Saturation ?? _saturation;
    [JsonIgnore]
    public double ActiveSurfaceOpacity => ActivePreset?.SurfaceOpacity ?? _surfaceOpacity;
    [JsonIgnore]
    public double ActiveHighlightOpacity => ActivePreset?.HighlightOpacity ?? _highlightOpacity;
    [JsonIgnore]
    public double ActiveInnerShadowOpacity => ActivePreset?.InnerShadowOpacity ?? _innerShadowOpacity;
    [JsonIgnore]
    public double ActiveShadowRadius => ActivePreset?.ShadowRadius ?? _shadowRadius;
    [JsonIgnore]
    public bool ActiveDepthEffect =>
        IsLensPreset ? (_edgeRefraction && _edgeReflection) : (ActivePreset?.DepthEffect ?? _depthEffect);
    [JsonIgnore]
    public bool ActiveChromaticAberration =>
        IsLensPreset
            ? (_edgeRefraction && _edgeChromatic)
            : (ActivePreset?.ChromaticAberration ?? _chromaticAberration);
    [JsonIgnore]
    public bool ActiveAdaptiveForeground => ActivePreset?.AdaptiveForeground ?? _adaptiveForeground;

    /// <summary>材质本身是否也随亮度自适应（只有「全自适应」预设会打开）。</summary>
    [JsonIgnore]
    public bool ActiveAdaptiveBackground => ActivePreset?.AdaptiveBackground ?? false;

    /// <summary>
    /// 文字颜色随背景亮度自动切换（对应上游 Experiments 的 Adaptive luminance glass）：
    /// 玻璃背后偏亮就用黑字，偏暗就用白字，约 1 秒过渡。只改前景色，不动玻璃材质。
    /// </summary>
    public bool AdaptiveForeground
    {
        get => _adaptiveForeground;
        set => Set(ref _adaptiveForeground, value);
    }

    /// <summary>
    /// 分段反色：开启时每个字按自身中心所在水平采样列的背景明暗独立取黑/白；
    /// 关闭时整块玻璃统一按整体平均亮度取色（关闭后不再拆分 TextBlock 的 Inlines）。
    /// 仅在文本自适应生效（Adaptive 及以上预设，或自定义预设开启文字自适应）时参与渲染。
    /// </summary>
    public bool SegmentedForeground
    {
        get => _segmentedForeground;
        set => Set(ref _segmentedForeground, value);
    }

    /// <summary>
    /// 文本变色的过渡方式。instant 表示判定当拍切换，smooth 表示随 0.3 秒平滑亮度过渡。
    /// 仅在文本自适应生效（Adaptive 及以上预设）时参与渲染。
    /// </summary>
    public string AdaptiveTextTransition
    {
        get => _adaptiveTextTransition;
        set => Set(ref _adaptiveTextTransition, NormalizeTransition(value));
    }

    /// <summary>
    /// 背景变色的过渡方式。instant 表示当拍映射材质，smooth 表示随 0.3 秒平滑亮度过渡。
    /// 仅在背景自适应生效（Adaptive Full）时参与渲染。
    /// </summary>
    public string AdaptiveBackgroundTransition
    {
        get => _adaptiveBackgroundTransition;
        set => Set(ref _adaptiveBackgroundTransition, NormalizeTransition(value));
    }

    /// <summary>
    /// 天气图标颜色模式（Issue #11）：default=跟随所在文字颜色（自适应文字开启时随玻璃明暗变白/黑，
    /// 雨天图标保持蓝色并在深色背景下以同色相提亮；遮罩内跟随遮罩文字对比色；自适应文字关闭时保持宿主配色）；
    /// invert=与文字反色；white/black=固定纯白/纯黑。旧配置里的 follow 归一化为 default。
    /// 作用于所有天气图标（主界面与逐小时天气预报弹窗的 WeatherPackIconControl），不影响其他组件。
    /// </summary>
    public string WeatherIconColorMode
    {
        get => _weatherIconColorMode;
        set => Set(ref _weatherIconColorMode, NormalizeWeatherIconMode(value));
    }

    /// <summary>
    /// 日志上传路线：auto 按网络可达性依次尝试各匿名通道，
    /// 或固定为 filebin、qu.ax、gofile 之一。上传弹窗每次打开保留上次选择。
    /// </summary>
    public string LogShareRoute
    {
        get => _logShareRoute;
        set => Set(ref _logShareRoute, NormalizeLogRoute(value));
    }

    /// <summary>文本是否跟随平滑亮度；false 表示当拍切换。</summary>
    [JsonIgnore]
    public bool TextTransitionSmooth => _adaptiveTextTransition == "smooth";
    /// <summary>背景是否跟随平滑亮度；false 表示当拍映射。</summary>
    [JsonIgnore]
    public bool BackgroundTransitionSmooth => _adaptiveBackgroundTransition == "smooth";

    private static string NormalizeTransition(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "instant";
        return string.Equals(value.Trim(), "instant", StringComparison.OrdinalIgnoreCase) ? "instant" : "smooth";
    }

    private static string NormalizeWeatherIconMode(string? value)
    {
        var v = value?.Trim().ToLowerInvariant();
        return v is "invert" or "white" or "black" ? v : "default";
    }

    private static string NormalizeLogRoute(string? value)
    {
        var v = value?.Trim().ToLowerInvariant();
        return v is "filebin" or "qu.ax" or "gofile" ? v : "auto";
    }

    private static double ClampFinite(double value, double fallback, double min, double max)
    {
        if (!double.IsFinite(value))
        {
            value = fallback;
        }
        return Math.Clamp(value, min, max);
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value))
        {
            return;
        }
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
