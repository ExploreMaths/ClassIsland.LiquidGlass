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
using ClassIsland.LiquidGlass.Controls;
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

        panel.Children.Add(Row("把日志传到云端",
            "把最近三份日志打包上传到公网临时文件站，得到一个链接（也可扫码）。" +
            "链接在任何网络下都能打开：学校那台电脑能上网，家里的手机就能拿到。" +
            "注意：上传后文件对持有链接的人可见，日志里含窗口标题等环境信息。",
            "\uE898",
            ShareLogButton()));

        panel.Children.Add(Row("GitHub 令牌（可选）",
            "填了就改用私有 Gist 上传（令牌需 gist 权限），链接最稳定、没有广告跳转。" +
            "留空则使用公开临时文件站。令牌只保存在本机配置里。",
            "\uE72E",
            GithubTokenBox()));

        // ── 渲染路径 ────────────────────────────────────────────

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
            Diagnostics.Log("[SpringDemo] 没有挂载的玻璃控件，示例无法执行");
            return Task.CompletedTask;
        }

        Diagnostics.Log("[SpringDemo] 设置页触发示例");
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

    /// <summary>「上传并生成链接」按钮。</summary>
    private Button ShareLogButton()
    {
        var button = new Button
        {
            Content = "上传并生成链接",
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Click += async (_, _) => await ShowLogUploadAsync(button);
        return button;
    }

    /// <summary>GitHub 令牌输入框，写回设置，立即落盘。</summary>
    private Control GithubTokenBox()
    {
        var box = new TextBox
        {
            PasswordChar = '\u25CF',
            Width = 240,
            VerticalAlignment = VerticalAlignment.Center,
            Watermark = "ghp_… 可留空",
            Text = _settings.GithubToken
        };
        box.LostFocus += (_, _) => _settings.GithubToken = box.Text ?? "";
        return box;
    }

    /// <summary>
    /// 上传日志：先打开一个占位窗口，上传完成后把链接、二维码与来源通道写进去。
    /// 全部通道失败时，窗口里给出每个通道的错误，并提供局域网兜底。
    /// </summary>
    private async Task ShowLogUploadAsync(Control anchor)
    {
        var panel = new StackPanel { Spacing = 12, Margin = new Thickness(20) };
        var status = new TextBlock
        {
            Text = "正在打包并上传…",
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap
        };
        panel.Children.Add(status);

        var window = new Window
        {
            Title = "上传诊断日志",
            Content = panel,
            Width = 360,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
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

        var zip = ClassIsland.LiquidGlass.Services.LogUploader.BuildZip();
        var text = ClassIsland.LiquidGlass.Services.LogUploader.BuildText();
        var result = await ClassIsland.LiquidGlass.Services.LogUploader.UploadAsync(
            _settings.GithubToken, zip, text).ConfigureAwait(true);

        // 窗口可能在等待期间被关掉。
        try
        {
            if (!window.IsVisible)
            {
                return;
            }
        }
        catch
        {
            return;
        }

        if (!result.Ok || string.IsNullOrEmpty(result.Url))
        {
            Diagnostics.Log("日志上传失败：" + result.Error);
            status.Text = "上传失败，可能这个网络把临时文件站挡住了。\n" + result.Error;
            var retry = new Button { Content = "改成局域网直连（手机同网络）" };
            retry.Click += (_, _) => StartLanShare(panel, zip);
            panel.Children.Add(retry);
            return;
        }

        Diagnostics.Log($"日志已上传到 {result.Channel}：{result.Url}");
        status.Text = $"已上传（{result.Channel}）。链接在任何网络下都能打开：";
        panel.Children.Add(new SelectableTextBlock
        {
            Text = result.Url,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        });

        try
        {
            using var generator = new QRCoder.QRCodeGenerator();
            using var data = generator.CreateQrCode(result.Url, QRCoder.QRCodeGenerator.ECCLevel.M);
            var png = new QRCoder.PngByteQRCode(data).GetGraphic(8);
            using var stream = new MemoryStream(png);
            panel.Children.Add(new Image
            {
                Source = new Avalonia.Media.Imaging.Bitmap(stream),
                Width = 240,
                Height = 240,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center
            });
        }
        catch (Exception ex)
        {
            Diagnostics.Log("生成二维码失败：" + ex.Message);
        }

        var copy = new Button { Content = "复制链接" };
        copy.Click += async (_, _) =>
        {
            try
            {
                var top = TopLevel.GetTopLevel(anchor);
                if (top?.Clipboard != null)
                {
                    await top.Clipboard.SetTextAsync(result.Url);
                    copy.Content = "已复制";
                }
            }
            catch
            {
                // 剪贴板被占用时忽略。
            }
        };
        panel.Children.Add(copy);
    }

    /// <summary>公网全挂了时的兜底：本机开只读网页，手机同网络扫码下载。</summary>
    private static void StartLanShare(StackPanel panel, byte[] zip)
    {
        ClassIsland.LiquidGlass.Services.LogShare? share = null;
        try
        {
            share = ClassIsland.LiquidGlass.Services.LogShare.Start(zip);
        }
        catch (Exception ex)
        {
            Diagnostics.Log("启动局域网分享失败：" + ex.Message);
            panel.Children.Add(new TextBlock { Text = "局域网服务也起不来：" + ex.Message, TextWrapping = TextWrapping.Wrap });
            return;
        }

        Diagnostics.Log($"已开启局域网分享：{share.Url}");
        panel.Children.Add(new TextBlock
        {
            Text = "手机与这台电脑连同一个网络后扫码下载：",
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new SelectableTextBlock { Text = share.Url, FontSize = 13, TextWrapping = TextWrapping.Wrap });
        try
        {
            using var generator = new QRCoder.QRCodeGenerator();
            using var data = generator.CreateQrCode(share.Url, QRCoder.QRCodeGenerator.ECCLevel.M);
            var png = new QRCoder.PngByteQRCode(data).GetGraphic(8);
            using var stream = new MemoryStream(png);
            panel.Children.Add(new Image
            {
                Source = new Avalonia.Media.Imaging.Bitmap(stream),
                Width = 220,
                Height = 220,
                Stretch = Stretch.Uniform
            });
        }
        catch
        {
            // 二维码失败时链接仍然可用。
        }

        // 服务随窗口关闭而停止。
        if (TopLevel.GetTopLevel(panel) is Window window)
        {
            window.Closed += (_, _) => share.Dispose();
        }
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
