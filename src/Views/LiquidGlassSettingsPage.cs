using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Controls;
using ClassIsland.LiquidGlass.Models;
using FluentAvalonia.UI.Controls;

namespace ClassIsland.LiquidGlass.Views;

/// <summary>
/// 液态玻璃设置页。排版对齐 ClassIsland 官方设置页：
/// 分组小标题用 <see cref="IconText"/>，每一项是 FluentAvalonia 的 <see cref="SettingsExpander"/>
/// （Header + Description + 右侧 Footer 控件），一个分组里有多条时用 <see cref="SettingsExpanderItem"/>。
/// 界面仍然全部用代码构建，不引入 XAML 文件。
/// </summary>
[SettingsPageInfo("classisland.liquidglass.settings", "液态玻璃", "\uEE69", "\uEE69")]
public class LiquidGlassSettingsPage : SettingsPageBase
{
    private readonly GlassSettings _settings;

    /// <summary>上一次读到的心跳值：只比较「有没有变化」，避免把陈旧的计数当成在线。</summary>
    private uint _lastReaderTick;

    private static readonly string[] PresetKeys =
    {
        GlassPresets.Transparent, GlassPresets.Surface, GlassPresets.Adaptive,
        GlassPresets.AdaptiveFull, GlassPresets.Custom
    };

    private static readonly string[] PresetLabels =
    {
        "Transparent（全透明）",
        "Surface（磨砂）",
        "Adaptive（文本自适应）",
        "Adaptive Full（文本 + 背景全自适应）",
        "自定义"
    };

    public LiquidGlassSettingsPage(GlassSettings settings)
    {
        _settings = settings;
        Rebuild();
    }

    /// <summary>按当前设置重建页面内容，恢复默认值后用它刷新全部控件。</summary>
    private void Rebuild()
    {
        // 边距与间距交由宿主的 settings-container 样式统一处理，避免覆盖其内边距。
        var panel = new StackPanel();
        panel.Classes.Add("settings-container");
        panel.Classes.Add("animated-intro");

        // ── 材质 ────────────────────────────────────────────────
        panel.Children.Add(Group("材质", "\uEA2F"));

        var presetBox = new ComboBox
        {
            ItemsSource = PresetLabels,
            SelectedIndex = Math.Max(0, Array.IndexOf(PresetKeys, NormalizePreset(_settings.Preset))),
            Width = 280,
            VerticalAlignment = VerticalAlignment.Center
        };

        var presetRow = Row("材质预设", GlassPresets.Describe(_settings.Preset), "\uE929", presetBox);
        panel.Children.Add(presetRow);

        // 透镜类预设（Transparent / Adaptive）专属：折射为总开关；折射开启后显示
        // 「边缘反射」（深度分量依附于折射位移）与「边缘彩色」（色散采样折射位移）。
        var edgeRefractionRow = ToggleRow("边缘折射",
            "玻璃边缘的光线弯折（背景在边缘向内偏移）。关闭后边缘完全直通。仅 Transparent / Adaptive 预设生效。",
            "\uF4D1",
            v => _settings.EdgeRefraction = v, _settings.EdgeRefraction);
        var edgeReflectionRow = ToggleRow("边缘反射",
            "在折射上叠加向心深度分量（凸起厚度感、高光聚集）。仅在「边缘折射」开启时生效。",
            "\uEA84",
            v => _settings.EdgeReflection = v, _settings.EdgeReflection);
        var edgeChromaticRow = ToggleRow("边缘彩色",
            "在边缘折射上叠加色散彩虹纹。仅在「边缘折射」开启时生效。",
            "\uE51E",
            v => _settings.EdgeChromatic = v, _settings.EdgeChromatic);
        panel.Children.Add(edgeRefractionRow);
        panel.Children.Add(edgeReflectionRow);
        panel.Children.Add(edgeChromaticRow);

        var customSection = BuildCustomSection();
        panel.Children.Add(customSection);

        // ── 弹簧 ────────────────────────────────────────────────
        panel.Children.Add(Group("弹簧", "\uE099"));

        var springToggleRow = ToggleRow("弹簧",
            "行宽变化时玻璃沿宽度方向形变并回弹，形成液面波动。关闭后玻璃宽度即时贴合布局，不产生形变与余摆。",
            "\uE099",
            v => _settings.WobbleEnabled = v, _settings.WobbleEnabled);

        var springExampleRow = Row("触发弹簧示例",
            "把主界面收窄到最窄，再展开回当前宽度，用于观察形变与回弹。",
            "\uEDB9",
            SpringPreviewButton());
        springExampleRow.IsVisible = _settings.WobbleEnabled;

        _settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(GlassSettings.WobbleEnabled))
            {
                springExampleRow.IsVisible = _settings.WobbleEnabled;
            }
        };

        panel.Children.Add(springToggleRow);
        panel.Children.Add(springExampleRow);

        void SyncPresetUi()
        {
            presetRow.Description = GlassPresets.Describe(_settings.Preset);
            customSection.IsVisible = _settings.Preset == GlassPresets.Custom;
            var lens = _settings.IsLensPreset;
            edgeRefractionRow.IsVisible = lens;
            edgeReflectionRow.IsVisible = lens && _settings.EdgeRefraction;
            edgeChromaticRow.IsVisible = lens && _settings.EdgeRefraction;
        }

        presetBox.SelectionChanged += (_, _) =>
        {
            var index = presetBox.SelectedIndex;
            if (index < 0 || index >= PresetKeys.Length)
            {
                return;
            }

            _settings.Preset = PresetKeys[index];
            SyncPresetUi();
        };

        // 「边缘折射/反射」开关变化时联动「边缘彩色」的可见性（预设变化由上方 SelectionChanged 处理）。
        _settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(GlassSettings.EdgeReflection) or nameof(GlassSettings.EdgeRefraction))
            {
                SyncPresetUi();
            }
        };

        // ── 背景 ────────────────────────────────────────────────
        // 2.x 只有一条背景来源（桌面复制），且抓取节拍由内部策略决定，
        // 该分组已没有可调项，故整体移除，不留空标题。

        // 2.x 只有一条背景来源：桌面复制（Desktop Duplication）。旧的 wallpaper / none / auto
        // 分支属于 1.x 的放大镜抓屏路径，随该路径一并移除，因此不再提供该选项。

        // 「巡检频率」不再提供：2.x 的巡检间隔由内部策略决定（自适应前景 100ms，其余 250ms），
        // 画面本身随合成器节拍上屏，该值改不动任何可见行为。

        // ── 行为 ────────────────────────────────────────────────
        panel.Children.Add(Group("行为", "\uEC34"));

        // 「截屏时排除本窗口」不再提供：2.x 用桌面复制抓屏，玻璃窗口与宿主窗口必须始终排除出捕获，
        // 否则桌面复制会把玻璃自身抓回去，形成层层反馈的糊图。该开关在 2.x 无法生效，故移除。

        panel.Children.Add(ToggleRow("透明化主界面行背景",
            "由插件直接清除主界面行的底色，无需依赖主题包即可呈现玻璃效果。",
            "\uF37D",
            v => _settings.ForceTransparentBackground = v, _settings.ForceTransparentBackground));

        panel.Children.Add(Row("诊断日志",
            "记录窗口排除的校验结果、抓取失败原因与背景变化量。实时桌面显示异常时，请附上该文件以便定位。",
            "\uE74F",
            LogButton()));

        // ── 渲染路径 ────────────────────────────────────────────

        // 注入入口只在开关打开时出现：载荷与注入脚本随插件分发在 dwm 子目录里。
        var injectRow = Row("注入合成器载荷",
            "把插件 dwm 子目录里的载荷注入 dwm.exe，点击后会请求一次 UAC 授权。" +
            "载荷按符号配置定位挂钩点，缺少配置时日志会写「读不到 PreRender 的 RVA」；" +
            "若 dwm 受 PPL 保护，打开进程会被拒绝（err=5）。过程见 %TEMP%\\dwm-spike.log。",
            "\uE105", InjectPayloadButton());
        injectRow.IsVisible = _settings.DwmComposite;
        panel.Children.Add(injectRow);

        // 登录自动注入：一次授权换长期免手动，覆盖重启与注销。
        var autoInjectRow = Row("随登录自动注入",
            "注册一个登录时以最高权限运行的计划任务，由它再次注入载荷。适合经常重启或注销的场景；" +
            "dwm 自行崩溃重启不会触发，那种情况仍需点一次「注入」。",
            "\uE161", Toggle(enable =>
            {
                _settings.AutoInjectPayload = enable;
                SetAutoInject(enable);
            }, _settings.AutoInjectPayload));
        autoInjectRow.IsVisible = _settings.DwmComposite;
        panel.Children.Add(autoInjectRow);

        panel.Children.Add(ToggleRow("由 dwm 合成器绘制（实验）",
            "开启后不再由插件自己合成玻璃，改为把行矩形与材质参数交给注入 dwm.exe 的载荷，" +
            "在窗口合成阶段直接画进画面。需要先注入载荷；载荷连续三秒没有心跳时自动回退到插件自绘。" +
            "注意：载荷只能在整帧合成完成之后作画，因此主界面自己的文字与图标会被玻璃磨砂掉，" +
            "这一条是绘制顺序决定的，无法通过参数修正；要求文字清晰请使用插件自绘路径。",
            "\uEC34",
            v =>
            {
                _settings.DwmComposite = v;
                injectRow.IsVisible = v;
                autoInjectRow.IsVisible = v;
            }, _settings.DwmComposite));

        // 载荷心跳：开关打开却看不到玻璃时，这一行能区分「载荷没跑」与「载荷在跑但画错了」。
        var dwmStatus = new TextBlock { FontSize = 12 };
        var dwmStatusRow = Row("合成器载荷状态", "载荷每帧递增一次帧计数；连续两次取到不同的非零值即视为在线。",
            "\uE7F4", dwmStatus);
        panel.Children.Add(dwmStatusRow);

        DispatcherTimer? statusTimer = null;
        statusTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) => RefreshDwmStatus());
        void RefreshDwmStatus()
        {
            if (!_settings.DwmComposite)
            {
                dwmStatusRow.IsVisible = false;
                statusTimer?.Stop();
                return;
            }

            dwmStatusRow.IsVisible = true;
            statusTimer?.Start();
            var tick = ClassIsland.LiquidGlass.Services.DwmParamsWriter.ReadReaderTick();
            var online = tick != 0 && tick != _lastReaderTick;
            _lastReaderTick = tick;
            dwmStatus.Text = online ? "在线" : "离线（载荷未注入或已退出）";
            dwmStatus.Foreground = online ? Brushes.ForestGreen : Brushes.IndianRed;
        }

        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = panel
        };

        RefreshDwmStatus();

        SyncPresetUi();
    }

    private static string NormalizePreset(string? preset)
    {
        var p = preset?.Trim().ToLowerInvariant();
        if (p is "adaptive-full" or "adaptive_full")
        {
            p = GlassPresets.AdaptiveFull;
        }

        return p != null && GlassPresets.IsKnown(p) ? p : GlassPresets.Custom;
    }

    /// <summary>自定义材质参数：一整组卡片，只有预设选「自定义」时出现。</summary>
    private Control BuildCustomSection()
    {
        var expander = new SettingsExpander
        {
            Header = "自定义材质",
            Description = "以下参数仅在预设为「自定义」时参与渲染计算。",
            IconSource = new FluentIconSource("\uEC4A"),
            IsExpanded = true,
            IsVisible = false,
            Margin = new Thickness(0, 4, 0, 0)
        };

        expander.Items.Add(Item("折射高度", "边缘向内弯折区域的宽度（dp），取值应小于行的圆角半径。",
            SliderRow(2, 32, 0.5, v => _settings.RefractionHeight = v, _settings.RefractionHeight)));
        expander.Items.Add(Item("折射位移", "边缘处的横向位移量（dp），数值越大弯折越明显。",
            SliderRow(2, 64, 1, v => _settings.RefractionAmount = v, _settings.RefractionAmount)));
        expander.Items.Add(Item("模糊半径", "背景模糊半径（dp）。取值为 0 时完全透明，数值越大越接近磨砂。",
            SliderRow(0, 24, 0.5, v => _settings.BlurRadius = v, _settings.BlurRadius)));
        expander.Items.Add(Item("饱和度", "背景饱和度，上游 vibrancy 实现取值为 1.5。",
            SliderRow(0.8, 2.5, 0.05, v => _settings.Saturation = v, _settings.Saturation)));
        expander.Items.Add(Item("表面着色", "在玻璃层内叠加一层白色，用于提升文字可读性。",
            SliderRow(0, 1, 0.01, v => _settings.SurfaceOpacity = v, _settings.SurfaceOpacity)));
        expander.Items.Add(Item("边光样式", "对应上游 HighlightStyle：方向边光为 45° 对称高光，环境光沿边缘均匀发亮，纯色边光不带光照。",
            Choice(new[] { "default", "ambient", "plain" }, new[] { "方向边光", "环境光", "纯色边光" },
                v => _settings.HighlightStyle = v, _settings.HighlightStyle)));
        expander.Items.Add(Item("边光强度", "沿 45° 方向的高光强度，等同上游 Highlight.alpha，1 为上游默认值。",
            SliderRow(0, 1, 0.01, v => _settings.HighlightOpacity = v, _settings.HighlightOpacity)));
        expander.Items.Add(Item("内阴影不透明度", "玻璃内侧暗边的强度，用于强化磨砂质感。",
            SliderRow(0, 0.6, 0.01, v => _settings.InnerShadowOpacity = v, _settings.InnerShadowOpacity)));
        expander.Items.Add(Item("外投影模糊", "玻璃下方投影的模糊半径（dp），取值为 0 时不绘制投影。",
            SliderRow(0, 48, 1, v => _settings.ShadowRadius = v, _settings.ShadowRadius)));
        expander.Items.Add(Item("晃动强度", "行宽变化时液面波的幅度。",
            SliderRow(0, 2, 0.05, v => _settings.WobbleStrength = v, _settings.WobbleStrength)));
        expander.Items.Add(Item("晃动频率", "弹簧刚度（Hz）。",
            SliderRow(1, 9, 0.1, v => _settings.WobbleFrequency = v, _settings.WobbleFrequency)));
        expander.Items.Add(Item("晃动阻尼", "阻尼比。取值 0.4~0.6 时可保留一次可见的余摆。",
            SliderRow(0.05, 0.9, 0.01, v => _settings.WobbleDamping = v, _settings.WobbleDamping)));
        // 渲染倍率两项属于 1.x 的烘焙路径：旧实现先把玻璃烘成位图再按倍率缩放，
        // 2.x 直接在屏幕物理像素上合成，倍率恒为 1:1，没有可调空间，故移除。

        expander.Items.Add(Item("色散（彩虹边）", "启用 7 次采样色散，四角强度最高，沿坐标轴方向为零。",
            Toggle(v => _settings.ChromaticAberration = v, _settings.ChromaticAberration)));
        expander.Items.Add(Item("深度效果", "在折射中叠加向心分量，使玻璃呈现更明显的厚度感。",
            Toggle(v => _settings.DepthEffect = v, _settings.DepthEffect)));
        expander.Items.Add(Item("文字颜色随背景自适应", "背景偏亮时使用黑色文字，偏暗时使用白色文字。接近黑色时直接取纯白，不经过灰色中间态。",
            Toggle(v => _settings.AdaptiveForeground = v, _settings.AdaptiveForeground)));

        expander.Items.Add(Item("恢复默认设置", "将以上参数全部恢复为初始值，预设保持不变。",
            RestoreDefaultsButton()));

        return expander;
    }

    /// <summary>
    /// 注册或移除登录自动注入的计划任务。脚本自带提权逻辑，这里直接用 runas 启动，
    /// 避免脚本再重启一次；用户取消 UAC 时保持原状，具体原因见 %TEMP%\dwm-auto-inject.log。
    /// </summary>
    private static void SetAutoInject(bool enable)
    {
        var dir = Path.GetDirectoryName(typeof(LiquidGlassSettingsPage).Assembly.Location);
        if (string.IsNullOrEmpty(dir)) return;

        var script = Path.Combine(dir, "dwm", "auto-inject.ps1");
        var dll = Path.Combine(dir, "dwm", "dwm_pass.dll");
        if (!File.Exists(script)) return;

        var arguments = enable
            ? $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Dll \"{dll}\""
            : $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Remove";

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas"
            });
        }
        catch (Exception)
        {
            // 取消 UAC 或找不到 PowerShell 时静默返回。
        }
    }

    /// <summary>注入载荷的按钮。</summary>
    private static Button InjectPayloadButton()
    {
        var button = new Button
        {
            Content = "注入",
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Click += (_, _) => InjectPayload();
        return button;
    }

    /// <summary>
    /// 把 dwm 子目录里的载荷注入 dwm.exe。注入脚本自带提权逻辑，这里用 runas 直接以管理员启动，
    /// 避免脚本再重启一次；用户取消 UAC 时静默返回，原因见 %TEMP%\dwm-spike.log。
    /// </summary>
    private static void InjectPayload()
    {
        var dir = Path.GetDirectoryName(typeof(LiquidGlassSettingsPage).Assembly.Location);
        if (string.IsNullOrEmpty(dir)) return;

        var dll = Path.Combine(dir, "dwm", "dwm_pass.dll");
        var script = Path.Combine(dir, "dwm", "dwm-spike.ps1");
        if (!File.Exists(dll) || !File.Exists(script)) return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Target \"{dll}\" -Keep",
                UseShellExecute = true,
                Verb = "runas"
            });
        }
        catch (Exception)
        {
            // 取消 UAC 或找不到 PowerShell 时无需处理，日志里有更具体的原因。
        }
    }

    /// <summary>弹簧示例按钮：点击后收窄主界面再展开，观察回弹。</summary>
    private Button SpringPreviewButton()
    {
        var button = new Button
        {
            Content = "触发示例",
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Click += (_, _) => _ = RunSpringPreviewAsync();
        return button;
    }

    /// <summary>
    /// 把宿主主窗口宽度收窄到最窄再展开回原值。玻璃宽度逐帧跟随窗口，
    /// 因此窗口宽度的变化会直接驱动弹簧形变，无需额外触发渲染侧动画。
    /// </summary>
    private async Task RunSpringPreviewAsync()
    {
        // 主窗口优先取宿主 AppBase 上的实例；桌面生命周期里的 MainWindow 不一定被赋值。
        Window? window = ClassIsland.Core.AppBase.Current?.MainWindow;
        if (window is null && Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
        {
            window = lifetime.MainWindow;
        }

        if (window is null)
        {
            return;
        }

        var original = double.IsNaN(window.Width) ? window.ClientSize.Width : window.Width;
        if (original <= 0)
        {
            return;
        }

        // 最窄取当前宽度的 35%，且不小于 200：过窄会让行内容换行，反而不是「收窄」。
        var shortest = Math.Max(200, Math.Round(original * 0.35));

        try
        {
            await AnimateWidthAsync(window, original, shortest, 10, 10);
            await Task.Delay(80);
            await AnimateWidthAsync(window, shortest, original, 14, 12);
        }
        finally
        {
            window.Width = original;
        }
    }

    /// <summary>按缓出曲线把窗口宽度从 <paramref name="from"/> 夹到 <paramref name="to"/>。</summary>
    private static async Task AnimateWidthAsync(Window window, double from, double to, int steps, int stepMs)
    {
        for (var i = 1; i <= steps; i++)
        {
            var t = (double)i / steps;
            var eased = 1 - (1 - t) * (1 - t);
            window.Width = from + (to - from) * eased;
            await Task.Delay(stepMs);
        }
    }

    private Button RestoreDefaultsButton()
    {
        var button = new Button
        {
            Content = "恢复默认",
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Click += (_, _) => _ = ConfirmRestoreAsync();
        return button;
    }

    private async Task ConfirmRestoreAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            Title = "恢复默认设置",
            Content = "确认将自定义材质参数恢复为默认值吗？",
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };

        var result = await dialog.ShowAsync(topLevel);
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        RestoreDefaults();
    }

    /// <summary>把自定义材质参数写回默认值，并重建界面让所有控件同步。</summary>
    private void RestoreDefaults()
    {
        var defaults = new GlassSettings();
        _settings.RefractionHeight = defaults.RefractionHeight;
        _settings.RefractionAmount = defaults.RefractionAmount;
        _settings.BlurRadius = defaults.BlurRadius;
        _settings.Saturation = defaults.Saturation;
        _settings.SurfaceOpacity = defaults.SurfaceOpacity;
        _settings.HighlightOpacity = defaults.HighlightOpacity;
        _settings.InnerShadowOpacity = defaults.InnerShadowOpacity;
        _settings.ShadowRadius = defaults.ShadowRadius;
        _settings.WobbleEnabled = defaults.WobbleEnabled;
        _settings.WobbleStrength = defaults.WobbleStrength;
        _settings.WobbleFrequency = defaults.WobbleFrequency;
        _settings.WobbleDamping = defaults.WobbleDamping;
        _settings.ChromaticAberration = defaults.ChromaticAberration;
        _settings.DepthEffect = defaults.DepthEffect;
        _settings.AdaptiveForeground = defaults.AdaptiveForeground;

        Rebuild();
    }

    private static SettingsExpanderItem Item(string header, string description, Control footer) => new()
    {
        Content = header,
        Description = description,
        Footer = footer
    };

    /// <summary>官方设置页里的分组小标题（图标 + 文字）。</summary>
    private static IconText Group(string text, string glyph) => new()
    {
        Glyph = glyph,
        Text = text,
        Margin = new Thickness(0, 12, 0, 2)
    };

    /// <summary>一张设置卡片：标题 + 说明 + 右侧控件。</summary>
    private static SettingsExpander Row(string header, string description, string glyph, Control footer) => new()
    {
        Header = header,
        Description = description,
        IconSource = new FluentIconSource(glyph),
        Footer = footer
    };

    private static SettingsExpander ToggleRow(string header, string description, string glyph,
        Action<bool> set, bool value) =>
        Row(header, description, glyph, Toggle(set, value));

    private static ToggleSwitch Toggle(Action<bool> set, bool value)
    {
        var toggle = new ToggleSwitch
        {
            IsChecked = value,
            OnContent = "",
            OffContent = "",
            VerticalAlignment = VerticalAlignment.Center
        };
        toggle.PropertyChanged += (_, e) =>
        {
            if (e.Property == ToggleSwitch.IsCheckedProperty)
            {
                set(toggle.IsChecked == true);
            }
        };
        return toggle;
    }

    /// <summary>打开诊断日志所在位置，并在资源管理器中选中文件。</summary>
    private static Button LogButton()
    {
        var button = new Button
        {
            Content = "查看日志",
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Click += (_, _) => OpenLog();
        return button;
    }

    private static void OpenLog()
    {
        try
        {
            var path = Diagnostics.LogPath;
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            Diagnostics.Log("已从设置页打开日志");

            if (!File.Exists(path))
            {
                File.WriteAllText(path, "（尚无记录，运行一段时间后重新查看）" + Environment.NewLine);
            }

            if (OperatingSystem.IsWindows())
            {
                // 选中文件而不是仅打开目录，用户可以直接复制。
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                {
                    UseShellExecute = true
                });
            }
            else
            {
                Process.Start(new ProcessStartInfo(Path.GetDirectoryName(path)!)
                {
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("打开日志失败：" + ex.Message);
        }
    }

    private static ComboBox Choice(string[] keys, string[] labels, Action<string> set, string value)
    {
        var combo = new ComboBox
        {
            ItemsSource = labels,
            SelectedIndex = Math.Max(0, Array.IndexOf(keys, value ?? "")),
            Width = 200,
            VerticalAlignment = VerticalAlignment.Center
        };
        combo.SelectionChanged += (_, _) =>
        {
            var index = combo.SelectedIndex;
            if (index >= 0 && index < keys.Length)
            {
                set(keys[index]);
            }
        };
        return combo;
    }

    /// <summary>滑块与右侧数值，宽度固定为官方紧凑尺寸。</summary>
    private static Control SliderRow(double min, double max, double step, Action<double> set, double value)
    {
        var valueText = new TextBlock
        {
            Text = value.ToString("0.##"),
            Width = 38,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.7
        };

        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            Value = value,
            Width = 200,
            TickFrequency = step,
            IsSnapToTickEnabled = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        slider.PropertyChanged += (_, args) =>
        {
            if (args.Property != Avalonia.Controls.Primitives.RangeBase.ValueProperty)
            {
                return;
            }
            valueText.Text = slider.Value.ToString("0.##");
            set(slider.Value);
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(slider);
        row.Children.Add(valueText);
        return row;
    }
}
