using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using ClassIsland.LiquidGlass.Models;

namespace ClassIsland.LiquidGlass.Views;

/// <summary>
/// 液态玻璃设置页。界面完全用代码构建，避免主题插件引入额外的 XAML 依赖。
/// 材质只有预设和自定义两种来源：选了预设，下面那组参数就不参与计算。
/// </summary>
[SettingsPageInfo("classisland.liquidglass.settings", "液态玻璃")]
public class LiquidGlassSettingsPage : SettingsPageBase
{
    private readonly GlassSettings _settings;

    private static readonly string[] PresetKeys =
    {
        GlassPresets.Transparent, GlassPresets.Surface, GlassPresets.Adaptive, GlassPresets.Custom
    };

    private static readonly string[] PresetLabels =
    {
        "Transparent（全透明）", "Surface（磨砂）", "Adaptive（全透明 + 文字自适应）", "自定义"
    };

    public LiquidGlassSettingsPage(GlassSettings settings)
    {
        _settings = settings;

        var panel = new StackPanel
        {
            Spacing = 12,
            Margin = new Thickness(0, 0, 0, 24),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        panel.Children.Add(new TextBlock
        {
            Text = "液态玻璃材质",
            FontSize = 20,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        });

        panel.Children.Add(BuildHint(
            "装上这个插件后主界面就一直使用液态玻璃，没有总开关。材质用下面的预设切换；选「自定义」时，才会用你自己调的参数。"));

        var description = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.7,
            FontSize = 12
        };

        var presetBox = new ComboBox
        {
            ItemsSource = PresetLabels,
            SelectedIndex = Math.Max(0, Array.IndexOf(PresetKeys, NormalizePreset(_settings.Preset))),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var customPanel = BuildCustomPanel();

        void SyncPresetUi()
        {
            var preset = _settings.Preset;
            description.Text = GlassPresets.Describe(preset);
            customPanel.IsVisible = preset == GlassPresets.Custom;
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

        var presetPanel = new StackPanel { Spacing = 6 };
        presetPanel.Children.Add(new TextBlock { Text = "材质预设" });
        presetPanel.Children.Add(presetBox);
        presetPanel.Children.Add(description);
        panel.Children.Add(presetPanel);

        panel.Children.Add(customPanel);

        panel.Children.Add(Choice("背景来源", new[] { "auto", "live", "wallpaper", "none" },
            new[] { "自动", "实时桌面", "壁纸", "程序化色场" },
            v => _settings.BackdropMode = v, _settings.BackdropMode));

        panel.Children.Add(AddSliderRow("截取帧率", 5, 60, 1,
            v => _settings.CaptureFrameRate = (int)Math.Round(v), _settings.CaptureFrameRate));

        panel.Children.Add(Toggle("把窗口从截屏中排除", v => _settings.ExcludeWindowFromCapture = v, _settings.ExcludeWindowFromCapture));
        panel.Children.Add(Toggle("直接透明化主界面行背景", v => _settings.ForceTransparentBackground = v, _settings.ForceTransparentBackground));
        panel.Children.Add(Toggle("启动时自动启用「液态玻璃」主题", v => _settings.AutoEnableTheme = v, _settings.AutoEnableTheme));

        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            // 不横向滚动：否则 StackPanel 被测成无限宽，滑块和下拉框会一直伸到窗口外面
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = panel
        };

        SyncPresetUi();
    }

    private static string NormalizePreset(string? preset) =>
        preset?.Trim().ToLowerInvariant() is { } p && GlassPresets.IsKnown(p) ? p : GlassPresets.Custom;

    /// <summary>自定义参数组：只有预设选了「自定义」时才显示。</summary>
    private Control BuildCustomPanel()
    {
        var panel = new StackPanel { Spacing = 12 };

        panel.Children.Add(new TextBlock
        {
            Text = "自定义参数",
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 8, 0, 0)
        });

        panel.Children.Add(BuildHint(
            "折射、色散、高光都移植自 kyant0/AndroidLiquidGlass。默认那组（12 / 24 / 0 / 1.0 / 0）就是上游的 Transparent Liquid Button。"));
        panel.Children.Add(BuildHint(
            "「文字颜色自适应」只在这一组里可调：开启后玻璃背后偏亮就用黑字、偏暗就用白字。"));

        panel.Children.Add(AddSliderRow("折射高度 (dp)", 2, 32, 0.5, v => _settings.RefractionHeight = v, _settings.RefractionHeight));
        panel.Children.Add(AddSliderRow("折射位移 (dp)", 2, 64, 1, v => _settings.RefractionAmount = v, _settings.RefractionAmount));
        panel.Children.Add(AddSliderRow("模糊半径 (dp)", 0, 24, 0.5, v => _settings.BlurRadius = v, _settings.BlurRadius));
        panel.Children.Add(AddSliderRow("饱和度", 0.8, 2.5, 0.05, v => _settings.Saturation = v, _settings.Saturation));
        panel.Children.Add(AddSliderRow("表面着色不透明度", 0, 1, 0.01, v => _settings.SurfaceOpacity = v, _settings.SurfaceOpacity));
        panel.Children.Add(AddSliderRow("边光不透明度", 0, 1, 0.01, v => _settings.HighlightOpacity = v, _settings.HighlightOpacity));
        panel.Children.Add(AddSliderRow("内阴影不透明度", 0, 0.6, 0.01, v => _settings.InnerShadowOpacity = v, _settings.InnerShadowOpacity));
        panel.Children.Add(AddSliderRow("外投影模糊 (dp)", 0, 48, 1, v => _settings.ShadowRadius = v, _settings.ShadowRadius));
        panel.Children.Add(AddSliderRow("晃动强度", 0, 2, 0.05, v => _settings.WobbleStrength = v, _settings.WobbleStrength));
        panel.Children.Add(AddSliderRow("晃动频率 (Hz)", 1, 9, 0.1, v => _settings.WobbleFrequency = v, _settings.WobbleFrequency));
        panel.Children.Add(AddSliderRow("晃动阻尼", 0.05, 0.9, 0.01, v => _settings.WobbleDamping = v, _settings.WobbleDamping));
        panel.Children.Add(AddSliderRow("渲染倍率上限", 0.5, 3, 0.1, v => _settings.MaxRenderScale = v, _settings.MaxRenderScale));

        panel.Children.Add(Toggle("色散（彩虹边）", v => _settings.ChromaticAberration = v, _settings.ChromaticAberration));
        panel.Children.Add(Toggle("深度效果", v => _settings.DepthEffect = v, _settings.DepthEffect));
        panel.Children.Add(Toggle("文字颜色随背景自适应", v => _settings.AdaptiveForeground = v, _settings.AdaptiveForeground));

        return panel;
    }

    private static Control BuildHint(string text) => new TextBlock
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        Opacity = 0.7,
        FontSize = 12
    };

    private static Control Toggle(string title, Action<bool> set, bool value)
    {
        var check = new CheckBox
        {
            Content = title,
            IsChecked = value
        };
        check.IsCheckedChanged += (_, _) => set(check.IsChecked == true);
        return check;
    }

    private static Control Choice(string title, string[] keys, string[] labels, Action<string> set, string value)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = title });
        var combo = new ComboBox
        {
            ItemsSource = labels,
            SelectedIndex = Math.Max(0, Array.IndexOf(keys, value ?? ""))
        };
        combo.SelectionChanged += (_, _) =>
        {
            var index = combo.SelectedIndex;
            if (index >= 0 && index < keys.Length)
            {
                set(keys[index]);
            }
        };
        panel.Children.Add(combo);
        return panel;
    }

    private static Control AddSliderRow(string title, double min, double max, double step,
        Action<double> set, double value)
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var label = new TextBlock { Text = title };
        var valueText = new TextBlock
        {
            Text = value.ToString("0.##"),
            Opacity = 0.7,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        Grid.SetColumn(valueText, 1);
        header.Children.Add(label);
        header.Children.Add(valueText);

        var slider = new Avalonia.Controls.Slider
        {
            Minimum = min,
            Maximum = max,
            Value = value,
            TickFrequency = step,
            IsSnapToTickEnabled = false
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

        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(header);
        panel.Children.Add(slider);
        return panel;
    }
}
