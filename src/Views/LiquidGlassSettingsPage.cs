using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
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
[SettingsPageInfo("classisland.liquidglass.settings", "液态玻璃")]
public class LiquidGlassSettingsPage : SettingsPageBase
{
    private readonly GlassSettings _settings;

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

        var panel = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(0, 0, 12, 24)
        };
        panel.Classes.Add("settings-container");
        panel.Classes.Add("animated-intro");

        // ── 材质 ────────────────────────────────────────────────
        panel.Children.Add(Group("材质", "\uE790"));

        var presetBox = new ComboBox
        {
            ItemsSource = PresetLabels,
            SelectedIndex = Math.Max(0, Array.IndexOf(PresetKeys, NormalizePreset(_settings.Preset))),
            Width = 280,
            VerticalAlignment = VerticalAlignment.Center
        };

        var presetRow = Row("材质预设", GlassPresets.Describe(_settings.Preset), "\uE790", presetBox);
        panel.Children.Add(presetRow);

        var customSection = BuildCustomSection();
        panel.Children.Add(customSection);

        void SyncPresetUi()
        {
            presetRow.Description = GlassPresets.Describe(_settings.Preset);
            customSection.IsVisible = _settings.Preset == GlassPresets.Custom;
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

        // ── 背景 ────────────────────────────────────────────────
        panel.Children.Add(Group("背景", "\uE771"));

        panel.Children.Add(Row("背景来源",
            "玻璃下面显示什么。自动 = 桌面能抓到就用桌面，抓不到就用壁纸。",
            "\uE771",
            Choice(new[] { "auto", "live", "wallpaper", "none" },
                new[] { "自动", "实时桌面", "壁纸", "程序化色场" },
                v => _settings.BackdropMode = v, _settings.BackdropMode)));

        panel.Children.Add(Row("截取帧率",
            "桌面背景的抓取频率（帧/秒）。静态壁纸不需要高帧率。",
            "\uE9D9",
            SliderRow(5, 60, 1, v => _settings.CaptureFrameRate = (int)Math.Round(v), _settings.CaptureFrameRate)));

        // ── 行为 ────────────────────────────────────────────────
        panel.Children.Add(Group("行为", "\uE713"));

        panel.Children.Add(ToggleRow("把窗口从截屏中排除",
            "避免把自己截进背景里，形成无限套娃。",
            "\uE8B3",
            v => _settings.ExcludeWindowFromCapture = v, _settings.ExcludeWindowFromCapture));

        panel.Children.Add(ToggleRow("直接透明化主界面行背景",
            "插件自己把行底色清空，不依赖主题包也能透出玻璃。",
            "\uE790",
            v => _settings.ForceTransparentBackground = v, _settings.ForceTransparentBackground));

        panel.Children.Add(ToggleRow("启动时自动启用「液态玻璃」主题",
            "开机会自动选中随插件附带的主题包。",
            "\uE945",
            v => _settings.AutoEnableTheme = v, _settings.AutoEnableTheme));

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
            Description = "下面这些只在「自定义」预设下参与计算。",
            IconSource = new FluentIconSource("\uE790"),
            IsExpanded = true,
            IsVisible = false,
            Margin = new Thickness(0, 4, 0, 0)
        };

        expander.Items.Add(Item("折射高度", "边缘向内弯折的带宽（dp），必须小于行圆角半径。",
            SliderRow(2, 32, 0.5, v => _settings.RefractionHeight = v, _settings.RefractionHeight)));
        expander.Items.Add(Item("折射位移", "边缘的横向位移量（dp），越大弯折越明显。",
            SliderRow(2, 64, 1, v => _settings.RefractionAmount = v, _settings.RefractionAmount)));
        expander.Items.Add(Item("模糊半径", "0 就是全透明；越大越接近磨砂。",
            SliderRow(0, 24, 0.5, v => _settings.BlurRadius = v, _settings.BlurRadius)));
        expander.Items.Add(Item("饱和度", "上游 vibrancy 用的是 1.5。",
            SliderRow(0.8, 2.5, 0.05, v => _settings.Saturation = v, _settings.Saturation)));
        expander.Items.Add(Item("表面着色", "给玻璃里面盖一层白，提高文字可读性。",
            SliderRow(0, 1, 0.01, v => _settings.SurfaceOpacity = v, _settings.SurfaceOpacity)));
        expander.Items.Add(Item("边光不透明度", "45° 方向的一圈高光。",
            SliderRow(0, 1, 0.01, v => _settings.HighlightOpacity = v, _settings.HighlightOpacity)));
        expander.Items.Add(Item("内阴影不透明度", "玻璃内侧一圈暗边，磨砂质感会用到。",
            SliderRow(0, 0.6, 0.01, v => _settings.InnerShadowOpacity = v, _settings.InnerShadowOpacity)));
        expander.Items.Add(Item("外投影模糊", "玻璃下方的投影大小（dp），0 为不画。",
            SliderRow(0, 48, 1, v => _settings.ShadowRadius = v, _settings.ShadowRadius)));
        expander.Items.Add(Item("晃动强度", "行宽变化时液面波的幅度。",
            SliderRow(0, 2, 0.05, v => _settings.WobbleStrength = v, _settings.WobbleStrength)));
        expander.Items.Add(Item("晃动频率", "弹簧刚度（Hz）。",
            SliderRow(1, 9, 0.1, v => _settings.WobbleFrequency = v, _settings.WobbleFrequency)));
        expander.Items.Add(Item("晃动阻尼", "0.4~0.6 会留一次可见的余摆。",
            SliderRow(0.05, 0.9, 0.01, v => _settings.WobbleDamping = v, _settings.WobbleDamping)));
        expander.Items.Add(Item("渲染倍率上限", "玻璃层的分辨率上限，调低可以省 CPU。",
            SliderRow(0.5, 3, 0.1, v => _settings.MaxRenderScale = v, _settings.MaxRenderScale)));

        expander.Items.Add(Item("色散（彩虹边）", "7 次采样，四角最强、沿轴为零。",
            Toggle(v => _settings.ChromaticAberration = v, _settings.ChromaticAberration)));
        expander.Items.Add(Item("深度效果", "折射叠加向心分量，玻璃看起来更厚。",
            Toggle(v => _settings.DepthEffect = v, _settings.DepthEffect)));
        expander.Items.Add(Item("文字颜色随背景自适应", "玻璃背后偏亮用黑字、偏暗用白字，约 1 秒过渡。",
            Toggle(v => _settings.AdaptiveForeground = v, _settings.AdaptiveForeground)));

        return expander;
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

    /// <summary>滑块 + 右侧数值，宽度固定成官方那种紧凑尺寸。</summary>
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
