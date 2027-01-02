using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Controls;
using ClassIsland.LiquidGlass.Controls;
using ClassIsland.LiquidGlass.Models;
using FluentAvalonia.UI.Controls;

namespace ClassIsland.LiquidGlass.Views;

/// <summary>
/// 液态玻璃「基本」设置页（侧边栏「液态玻璃」分组下拉的子页）。
/// 排版对齐 ClassIsland 官方设置页：
/// 分组小标题用 <see cref="IconText"/>，每一项是 FluentAvalonia 的 <see cref="SettingsExpander"/>
/// （Header + Description + 右侧 Footer 控件），一个分组里有多条时用 <see cref="SettingsExpanderItem"/>。
/// 界面仍然全部用代码构建，不引入 XAML 文件。
/// </summary>
[Group("classisland.liquidglass")]
[SettingsPageInfo("classisland.liquidglass.settings", "基本", "\uE713", "\uE713")]
public class LiquidGlassSettingsPage : SettingsPageBase
{
    private readonly GlassSettings _settings;

    /// <summary>上一次读到的心跳值：只比较「有没有变化」，避免把陈旧的计数当成在线。</summary>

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

        // ── 黄色提醒：ClassIsland 开启「阻止截图」会让玻璃背景变黑 ──
        // 常驻在设置页最上面，右侧按钮直接跳到「设置 → 窗口 → 阻止截图」。
        panel.Children.Add(CaptureBlockingNotice());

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

        var thicknessRow = Row("玻璃厚度",
            "玻璃白边的粗细（基准宽度的 1～2 倍，50%～100%，默认最大 100%）。直通与非直通使用同一条白边并按同一公式渲染，像素一致。",
            "\uE7C8",
            SliderRow(50, 100, 5, v => _settings.GlassThickness = v, _settings.GlassThickness));
        panel.Children.Add(thicknessRow);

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

        // 变色过渡：只在对应自适应生效时出现。文本自适应属于 Adaptive 及以上，
        // 背景自适应只有 Adaptive Full 打开，因此两行的显隐条件不同。
        var segmentedForegroundRow = ToggleRow("分段反色",
            "开启时每个字按自身所在位置的玻璃背景明暗独立变黑或变白；关闭时整块玻璃按整体平均亮度统一取色。仅在文本自适应生效时可用。",
            "\uE8B3",
            v => _settings.SegmentedForeground = v, _settings.SegmentedForeground);
        panel.Children.Add(segmentedForegroundRow);

        var textTransitionBox = Choice(
            new[] { "instant", "smooth" },
            new[] { "立即切换", "平滑过渡" },
            v => _settings.AdaptiveTextTransition = v,
            _settings.AdaptiveTextTransition);
        var textTransitionRow = Row("文本变色",
            "背景明暗变化时文本颜色的切换方式。立即切换为判定当拍换色；平滑过渡为随亮度渐变后再换色。仅在文本自适应生效时可用。",
            "\uE929",
            textTransitionBox);
        panel.Children.Add(textTransitionRow);

        var backgroundTransitionBox = Choice(
            new[] { "instant", "smooth" },
            new[] { "立即切换", "平滑过渡" },
            v => _settings.AdaptiveBackgroundTransition = v,
            _settings.AdaptiveBackgroundTransition);
        var backgroundTransitionRow = Row("背景变色",
            "玻璃明暗随背景变化的方式。立即切换为当拍映射；平滑过渡为随亮度渐变。仅在「Adaptive Full」预设下可用。",
            "\uEA84",
            backgroundTransitionBox);
        panel.Children.Add(backgroundTransitionRow);

        panel.Children.Add(Row("天气图标颜色",
            "调整课表天气图标与逐小时天气预报图标的配色。默认跟随所在文字颜色：玻璃深色背景自动变白、浅色背景自动变黑（下雨图标保留蓝色，深色背景下保持同色相并提亮），遮罩内跟随遮罩文字对比色；自适应文字关闭时保持宿主原配色。也可设为「与文字反色」或固定纯白/纯黑。",
            "\uE753",
            Choice(new[] { "default", "invert", "white", "black" },
                new[] { "跟随文字颜色（默认）", "与文字反色", "始终纯白", "始终纯黑" },
                v => _settings.WeatherIconColorMode = v, _settings.WeatherIconColorMode)));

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
            customSection.IsVisible = _settings.IsCustomPreset || _settings.Preset == GlassPresets.Custom;
            var lens = _settings.IsLensPreset;
            edgeRefractionRow.IsVisible = lens;
            edgeReflectionRow.IsVisible = lens && _settings.EdgeRefraction;
            edgeChromaticRow.IsVisible = lens && _settings.EdgeRefraction;
            segmentedForegroundRow.IsVisible = _settings.ActiveAdaptiveForeground;
            textTransitionRow.IsVisible = _settings.ActiveAdaptiveForeground;
            backgroundTransitionRow.IsVisible = _settings.ActiveAdaptiveBackground;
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
            if (e.PropertyName is nameof(GlassSettings.EdgeReflection) or nameof(GlassSettings.EdgeRefraction)
                or nameof(GlassSettings.AdaptiveForeground))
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

        // 诊断日志（查看 / 上传）与渲染路径选择已移到「高级」子页。

        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = panel
        };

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
    /// 触发一次弹簧示例。宿主窗口宽度由宿主自己接管，插件写进去会被立刻夺回（实测点了没有任何反应），
    /// 因此示例不再改窗口，而是交给玻璃控件在几何层做「收窄后回弹」，与真实换行时的形变同源。
    /// </summary>
    private Task RunSpringPreviewAsync()
    {
        var surface = LiquidGlassSurface.Current;
        if (surface is null)
        {
            Diagnostics.Log("[SPRING] 无玻璃控件");
            return Task.CompletedTask;
        }

        Diagnostics.Log("[SPRING] 设置页触发");
        surface.TriggerSpringPreview();
        return Task.CompletedTask;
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
        _settings.GlassThickness = defaults.GlassThickness;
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
        _settings.SegmentedForeground = defaults.SegmentedForeground;

        Rebuild();
    }

    private static SettingsExpanderItem Item(string header, string description, Control footer) => new()
    {
        Content = header,
        Description = description,
        Footer = footer
    };

    private Border? _captureNotice;
    private TextBlock? _captureNoticeIcon;
    private Button? _captureNoticeJump;
    private INotifyPropertyChanged? _captureSettingSource;

    // 提醒块文案固定不动：一行说明开启时的影响，换行说明关闭时的影响。
    private const string CaptureNoticeOnText =
        "开启「阻止截图」时：液态玻璃背景会变黑，想看到正常的玻璃效果请先关闭「阻止截图」。";

    private const string CaptureNoticeOffText =
        "关闭「阻止截图」时：液态玻璃背景显示正常；使用本插件后，玻璃和主界面永远不会出现在截屏、录屏中。";

    /// <summary>
    /// 设置页顶部的「阻止截图」提醒块：背景色、图标与右侧跳转按钮仍随开关状态变化，
    /// 但说明文字固定展示「开启时 / 关闭时」两行，不随开关切换文字。
    /// </summary>
    private Control CaptureBlockingNotice()
    {
        var icon = GlyphIcon("\uE7BA");
        icon.FontSize = 18;
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 2, 10, 0);
        _captureNoticeIcon = icon;

        var onText = new TextBlock
        {
            Text = CaptureNoticeOnText,
            TextWrapping = TextWrapping.Wrap
        };
        var offText = new TextBlock
        {
            Text = CaptureNoticeOffText,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.78,
            Margin = new Thickness(0, 2, 0, 0)
        };
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(onText);
        text.Children.Add(offText);
        Grid.SetColumn(text, 1);

        var jump = new Button
        {
            Content = "前往关闭",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0)
        };
        _captureNoticeJump = jump;
        Grid.SetColumn(jump, 2);
        jump.Click += (_, _) => OpenCaptureBlockingSetting();

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto")
        };
        grid.Children.Add(icon);
        grid.Children.Add(text);
        grid.Children.Add(jump);

        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 10),
            Child = grid
        };
        _captureNotice = border;
        RefreshCaptureNotice();
        WatchCaptureBlockingSetting();
        return border;
    }

    /// <summary>按宿主的「阻止截图」开关刷新提醒块外观：开=黄色警告，关=正常状态；文案保持固定不变。</summary>
    private void RefreshCaptureNotice()
    {
        var blocked = ReadCaptureBlockingSetting();
        if (_captureNotice != null)
        {
            _captureNotice[!Border.BackgroundProperty] = new DynamicResourceExtension(
                blocked ? "SystemFillColorCautionBackgroundBrush" : "SystemFillColorSuccessBackgroundBrush");
        }
        if (_captureNoticeIcon != null) _captureNoticeIcon.Text = blocked ? "\uE7BA" : "\uE73E";
        if (_captureNoticeJump != null) _captureNoticeJump.IsVisible = blocked;
    }

    /// <summary>读取宿主设置对象（ClassIsland.Services.SettingsService.Settings），读不到返回 null。</summary>
    private static object? TryGetHostSettings()
    {
        try
        {
            var host = IAppHost.Host;
            if (host == null) return null;
            var serviceType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a =>
                {
                    try { return a.GetType("ClassIsland.Services.SettingsService"); }
                    catch { return null; }
                })
                .FirstOrDefault(t => t != null);
            if (serviceType == null) return null;
            var service = host.Services?.GetService(serviceType);
            return serviceType.GetProperty("Settings")?.GetValue(service);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>宿主设置里的 IsWindowCaptureBlockingEnabled；读不到时按开启处理（保持警告，不误报正常）。</summary>
    private static bool ReadCaptureBlockingSetting()
    {
        try
        {
            var settings = TryGetHostSettings();
            var value = settings?.GetType().GetProperty("IsWindowCaptureBlockingEnabled")?.GetValue(settings);
            if (value is bool b) return b;
        }
        catch
        {
        }
        return true;
    }

    /// <summary>订阅宿主设置变化，用户在「设置 → 窗口」切换「阻止截图」后提醒块即时更新。</summary>
    private void WatchCaptureBlockingSetting()
    {
        if (_captureSettingSource != null) return;
        if (TryGetHostSettings() is INotifyPropertyChanged settings)
        {
            _captureSettingSource = settings;
            settings.PropertyChanged += OnCaptureBlockingSettingChanged;
        }
    }

    private void OnCaptureBlockingSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName) && e.PropertyName != "IsWindowCaptureBlockingEnabled") return;
        Dispatcher.UIThread.Post(RefreshCaptureNotice);
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_captureSettingSource != null)
        {
            _captureSettingSource.PropertyChanged -= OnCaptureBlockingSettingChanged;
            _captureSettingSource = null;
        }
    }

    /// <summary>跳到 ClassIsland 设置里的「阻止截图」开关（设置 → 窗口）。</summary>
    private static void OpenCaptureBlockingSetting()
    {
        try
        {
            IAppHost.GetService<IUriNavigationService>().Navigate(new Uri("classisland://app/settings/window"));
        }
        catch
        {
            // 导航服务不可用（预览/测试环境）时忽略，不影响设置页其它功能。
        }
    }

    /// <summary>官方设置页里的分组小标题（图标 + 文字）。</summary>
    internal static IconText Group(string text, string glyph) => new()
    {
        Glyph = glyph,
        Text = text,
        Margin = new Thickness(0, 12, 0, 2)
    };

    /// <summary>一张设置卡片：标题 + 说明 + 右侧控件。</summary>
    internal static SettingsExpander Row(string header, string description, string glyph, Control footer) => new()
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
    internal static Button LogButton()
    {
        var button = new Button
        {
            Content = "查看日志",
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Click += (_, _) => OpenLog();
        return button;
    }

    /// <summary>「上传日志」按钮。</summary>
    internal static Button ShareLogButton(GlassSettings settings)
    {
        var button = new Button
        {
            Content = "上传日志",
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Click += (_, _) => ShowLogUpload(settings, button);
        return button;
    }

    /// <summary>
    /// 上传弹窗：先选日期范围（最多三天）与是否带上宿主日志，再点上传；
    /// 完成后内容换成「日志已上传」、链接与确定按钮。
    /// </summary>
    internal static void ShowLogUpload(GlassSettings settings, Control anchor)
    {
        var days = ClassIsland.LiquidGlass.Diagnostics.AvailableDays().ToList();
        if (days.Count == 0)
        {
            ShowTip(anchor, "还没有日志文件。使用一段时间后再上传。");
            return;
        }

        var panel = new StackPanel { Spacing = 12, Margin = new Thickness(20) };

        var fromBox = new ComboBox
        {
            Width = 140,
            ItemsSource = days.Select(d => d.ToString("yyyy-MM-dd")).ToList(),
            // 默认只传今天：最新一天。
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var toBox = new ComboBox
        {
            Width = 140,
            ItemsSource = days.Select(d => d.ToString("yyyy-MM-dd")).ToList(),
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var hint = new TextBlock
        {
            Text = "",
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.Gray,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center
        };

        var rangePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        rangePanel.Children.Add(new TextBlock { Text = "从", VerticalAlignment = VerticalAlignment.Center });
        rangePanel.Children.Add(fromBox);
        rangePanel.Children.Add(new TextBlock { Text = "到", VerticalAlignment = VerticalAlignment.Center });
        rangePanel.Children.Add(toBox);
        panel.Children.Add(rangePanel);

        var hostCheck = new CheckBox
        {
            Content = "同时上传 ClassIsland 日志",
            // 默认带上：宿主日志里的异常栈往往才是问题现场，用户不必自己判断要不要勾。
            IsChecked = true,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        panel.Children.Add(hostCheck);

        // 上传路线：自动依次尝试各匿名通道，或固定某条；选择写入设置，下次打开保留上次。
        var routeKeys = new[] { "auto", "filebin", "qu.ax", "gofile" };
        var routeBox = new ComboBox
        {
            Width = 160,
            ItemsSource = new[] { "自动（依次尝试）", "filebin.net", "qu.ax", "gofile.io" },
            SelectedIndex = Math.Max(0, Array.IndexOf(routeKeys, settings.LogShareRoute)),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        routeBox.SelectionChanged += (_, _) =>
        {
            if (routeBox.SelectedIndex >= 0)
            {
                settings.LogShareRoute = routeKeys[routeBox.SelectedIndex];
            }
        };
        var routePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        routePanel.Children.Add(new TextBlock { Text = "上传路线", VerticalAlignment = VerticalAlignment.Center });
        routePanel.Children.Add(routeBox);
        panel.Children.Add(routePanel);

        panel.Children.Add(hint);

        // 与完成态「确定」同款：通栏、文字居中。
        var upload = new Button
        {
            Content = "上传",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        panel.Children.Add(upload);

        // 校验：日期顺序反过来时提示起始晚于结束并禁用上传；
        // 天数按区间内「实际有日志的天数」计（13、16 两天即便隔着 14、15 也只算 2 天），
        // 超过 3 天禁用上传，由用户自己缩小范围，不再自动改动其选择。
        void Validate()
        {
            if (fromBox.SelectedIndex < 0 || toBox.SelectedIndex < 0)
            {
                return;
            }

            var from = days[fromBox.SelectedIndex];
            var to = days[toBox.SelectedIndex];
            if (from > to)
            {
                hint.Text = "起始日期不能晚于结束日期。";
                upload.IsEnabled = false;
                return;
            }

            var count = days.Count(d => d >= from && d <= to);
            if (count > 3)
            {
                hint.Text = "最多上传 3 天的日志，请缩小日期范围。";
                upload.IsEnabled = false;
                return;
            }

            hint.Text = $"共 {count} 天。";
            upload.IsEnabled = true;
        }

        fromBox.SelectionChanged += (_, _) => Validate();
        toBox.SelectionChanged += (_, _) => Validate();
        Validate();

        var window = new Window
        {
            Title = "上传诊断日志",
            Content = panel,
            // 宽高都跟着内容走：完成态的短链接有多长，窗口就多宽。
            // 不限制最大宽度，避免长链接把「复制」按钮挤出去。
            SizeToContent = SizeToContent.WidthAndHeight,
            MinWidth = 300,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        upload.Click += async (_, _) =>
        {
            upload.IsEnabled = false;
            upload.Content = "正在上传…";
            // 上传期间保留「共 X 天」的范围提示，只在失败/完成时才改写。

            var from = days[fromBox.SelectedIndex];
            var to = days[toBox.SelectedIndex];
            var zip = ClassIsland.LiquidGlass.Services.LogUploader.BuildZip(
                from, to, hostCheck.IsChecked == true);
            var result = await ClassIsland.LiquidGlass.Services.LogUploader.UploadAsync(zip, settings.LogShareRoute).ConfigureAwait(true);

            if (!result.Ok || string.IsNullOrEmpty(result.Url))
            {
                Diagnostics.Log("[LOG] 上传失败 " + result.Error);
                hint.Text = "上传失败：" + result.Error;
                upload.IsEnabled = true;
                upload.Content = "上传";
                return;
            }

            Diagnostics.Log("[LOG] 已上传 " + result.Url);

            // 换成完成态：一句结果 + 大号链接 + 确定。
            panel.Children.Clear();
            panel.Children.Add(new TextBlock
            {
                Text = "日志已上传",
                FontSize = 16,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            var urlText = new SelectableTextBlock
            {
                Text = result.Url,
                // 等宽字体，短码里的 O/0、l/1 一眼可分。
                FontFamily = new FontFamily("Cascadia Code, Consolas, Cascadia Mono, DejaVu Sans Mono, monospace"),
                // 18px：短链接（26 字符）在 360 宽弹窗里正好一行，不折行。
                FontSize = 18,
                FontWeight = FontWeight.Bold,
                TextWrapping = TextWrapping.NoWrap,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var copy = new Button
            {
                // 正方形图标按钮：复制用 Copy 字形，已复制用对勾（1 秒后恢复），悬停有文字提示。
                Content = GlyphIcon("\uE8C8"),
                Width = 34,
                Height = 34,
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTip.SetTip(copy, "复制");
            copy.Click += async (_, _) =>
            {
                var target = TopLevel.GetTopLevel(copy);
                if (target?.Clipboard == null)
                {
                    return;
                }

                await target.Clipboard.SetTextAsync(result.Url);
                copy.Content = GlyphIcon("\uE73E");
                ToolTip.SetTip(copy, "已复制");

                // 一秒后恢复复制图标。
                await Task.Delay(1000);
                copy.Content = GlyphIcon("\uE8C8");
                ToolTip.SetTip(copy, "复制");
            };

            var urlRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            urlRow.Children.Add(urlText);
            urlRow.Children.Add(copy);
            panel.Children.Add(urlRow);

            var done = new Button
            {
                Content = "确定",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center
            };
            done.Click += (_, _) => window.Close();
            panel.Children.Add(done);
        };

        var owner = TopLevel.GetTopLevel(anchor) as Window;
        if (owner != null)
        {
            _ = window.ShowDialog(owner);
        }
        else
        {
            window.Show();
        }
    }

    /// <summary>
    /// 字形图标（复制 E8C8、对勾 E73E、警告 E7BA）。字体不写死，绑定宿主的 SymbolThemeFontFamily
    /// 主题资源（Segoe Fluent Icons，缺字体时按资源里的回退链退到 Segoe MDL2 Assets），和 ClassIsland 自身图标同一套。
    /// 之前手写 "Segoe Fluent Icons" 时，缺该字体的机器上 U+E8C8 会回退成别的字体里的「30 FPS」。
    /// </summary>
    internal static TextBlock GlyphIcon(string glyph)
    {
        var icon = new TextBlock
        {
            Text = glyph,
            FontSize = 15,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        icon[!TextBlock.FontFamilyProperty] = new DynamicResourceExtension("SymbolThemeFontFamily");
        return icon;
    }

    /// <summary>没有对话框可用时的兜底提示。</summary>
    private static void ShowTip(Control anchor, string message)
    {
        try
        {
            var window = TopLevel.GetTopLevel(anchor) as Window;
            if (window == null) return;
            var tip = new Window
            {
                Title = "提示",
                Content = new TextBlock { Text = message, Margin = new Thickness(20), TextWrapping = TextWrapping.Wrap },
                Width = 320,
                SizeToContent = SizeToContent.Height
            };
            _ = tip.ShowDialog(window);
        }
        catch
        {
            // 提示失败不影响主流程。
        }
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

            Diagnostics.Log("[LOG] 打开日志目录");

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
            Diagnostics.Log("[LOG] 打开失败 " + ex.Message);
        }
    }

    internal static ComboBox Choice(string[] keys, string[] labels, Action<string> set, string value)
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
