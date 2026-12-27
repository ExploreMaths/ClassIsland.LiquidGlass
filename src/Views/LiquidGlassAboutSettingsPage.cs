using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Controls;
using FluentAvalonia.UI.Controls;
using ClassIsland.Shared;

namespace ClassIsland.LiquidGlass.Views;

/// <summary>
/// 液态玻璃「关于」子页：插件图标、名称与版本、项目仓库 / 反馈链接、许可证与致谢。
/// 与「基本」同挂在侧边栏「液态玻璃」分组下拉里（对齐 ExtraIsland / SystemTools 的子页方式）。
/// </summary>
[Group("classisland.liquidglass")]
[SettingsPageInfo("classisland.liquidglass.about", "关于", "\uE9E4", "\uE9E4")]
public class LiquidGlassAboutSettingsPage : SettingsPageBase
{
    private const string RepoUrl = "https://github.com/ExploreMaths/ClassIsland.LiquidGlass";
    private const string QqGroupNumber = "1141985013";
    private readonly Image _iconImage;
    private readonly string _version;

    /// <summary>供 E2E 探针确认图标已从插件目录成功加载。</summary>
    public bool ProbeHasIcon => _iconImage.Source != null;
    public string ProbeVersion => _version;

    public LiquidGlassAboutSettingsPage()
    {
        _version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "未知";
        _iconImage = new Image
        {
            Width = 56,
            Height = 56,
            Stretch = Stretch.Uniform
        };
        TryLoadIcon();

        var panel = new StackPanel();
        panel.Classes.Add("settings-container");
        panel.Classes.Add("animated-intro");

        // ── 顶部插件信息卡片（仿宿主/ExtraIsland/SystemTools 关于页的图标+名称+版本横幅）──
        var heroText = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 4
        };
        heroText.Children.Add(new TextBlock
        {
            Text = "ClassIsland.LiquidGlass",
            FontSize = 20,
            FontWeight = FontWeight.SemiBold
        });
        heroText.Children.Add(new TextBlock
        {
            Text = $"液态玻璃 · 版本 {_version} · 作者 Explore Maths",
            FontSize = 13,
            Opacity = 0.8
        });
        heroText.Children.Add(new TextBlock
        {
            Text = "为 ClassIsland 主界面加上可实时折射、带色散边光与弹簧形变的液态玻璃，支持文字随背景自适应反色与多种材质预设。",
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
            Opacity = 0.9
        });

        var heroGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        _iconImage.VerticalAlignment = VerticalAlignment.Center;
        heroGrid.Children.Add(_iconImage);
        Grid.SetColumn(heroText, 1);
        heroText.Margin = new Thickness(16, 0, 0, 0);
        heroGrid.Children.Add(heroText);

        var heroBorder = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(20, 16, 20, 16),
            Margin = new Thickness(0, 4, 0, 4),
            Child = heroGrid
        };
        heroBorder[!Border.BackgroundProperty] = new DynamicResourceExtension("CardBackgroundFillColorDefaultBrush");
        heroBorder[!Border.BorderBrushProperty] = new DynamicResourceExtension("CardStrokeColorDefaultBrush");
        panel.Children.Add(heroBorder);

        // ── 项目与反馈 ──
        panel.Children.Add(Group("项目与反馈", "\uE8A5"));
        panel.Children.Add(LinkRow("GitHub 仓库",
            RepoUrl, "打开", RepoUrl, "\uE8A5"));
        panel.Children.Add(LinkRow("使用说明与效果预览",
            "仓库 README 中的安装说明、五个材质预设与功能预览图。",
            "查看说明", RepoUrl + "#readme", "\uE897"));
        panel.Children.Add(LinkRow("最新版本与更新日志",
            "查看所有 Release 版本与对应改动。",
            "查看版本", RepoUrl + "/releases", "\uE895"));
        panel.Children.Add(LinkRow("问题反馈与功能建议",
            "遇到问题请附上「基本」页导出的诊断日志，提交到 Issues。",
            "反馈问题", RepoUrl + "/issues", "\uE8BD"));
        panel.Children.Add(QqGroupRow());

        // ── 许可与致谢 ──
        panel.Children.Add(Group("许可与致谢", "\uE8D7"));
        panel.Children.Add(LinkRow("开源许可证（Apache-2.0）",
            "本项目以 Apache License 2.0 开源。",
            "查看许可证", RepoUrl + "/blob/main/LICENSE", "\uE8D7"));
        panel.Children.Add(LinkRow("材质实现参考：AndroidLiquidGlass",
            "折射、色散、边光与投影设计的原始参考（kyant0/AndroidLiquidGlass，Apache-2.0）。",
            "查看项目", "https://github.com/kyant0/AndroidLiquidGlass", "\uE73F"));
        panel.Children.Add(LinkRow("宿主与插件框架：ClassIsland",
            "课表主界面与插件框架由 ClassIsland 项目提供。",
            "查看宿主", "https://github.com/ClassIsland/ClassIsland", "\uEC34"));

        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = panel
        };
    }

    private void TryLoadIcon()
    {
        try
        {
            var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            var iconPath = Path.Combine(dir ?? "", "icon.png");
            if (File.Exists(iconPath))
            {
                _iconImage.Source = new Bitmap(iconPath);
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"[ABOUT] 加载 icon.png 失败：{ex.Message}");
        }
    }

    private static IconText Group(string text, string glyph) => new()
    {
        Glyph = glyph,
        Text = text,
        Margin = new Thickness(0, 12, 0, 2)
    };

    /// <summary>QQ 交流群：右侧显示群号（可选中复制）+ 一键复制按钮。</summary>
    private static SettingsExpander QqGroupRow()
    {
        var number = new SelectableTextBlock
        {
            Text = QqGroupNumber,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        var copy = new Button
        {
            Content = "复制群号",
            VerticalAlignment = VerticalAlignment.Center
        };
        copy.Click += async (_, _) =>
        {
            var target = TopLevel.GetTopLevel(copy);
            if (target?.Clipboard == null)
            {
                return;
            }

            await target.Clipboard.SetTextAsync(QqGroupNumber);
            copy.Content = "已复制";
            // 1.2 秒后恢复按钮文字。
            await Task.Delay(1200);
            copy.Content = "复制群号";
        };
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        footer.Children.Add(number);
        footer.Children.Add(copy);
        return new SettingsExpander
        {
            Header = "QQ 交流群",
            Description = $"群号 {QqGroupNumber}，使用问题、Bug 反馈与建议欢迎加群交流。",
            IconSource = new FluentIconSource("\uE716"),
            Footer = footer
        };
    }

    private static SettingsExpander LinkRow(string header, string description, string buttonText, string url, string glyph)
    {
        var button = new Button
        {
            Content = buttonText,
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Click += (_, _) => OpenExternal(url);
        return new SettingsExpander
        {
            Header = header,
            Description = description,
            IconSource = new FluentIconSource(glyph),
            Footer = button
        };
    }

    private static void OpenExternal(string url)
    {
        try
        {
            var nav = IAppHost.TryGetService<IUriNavigationService>();
            if (nav != null)
            {
                nav.NavigateWrapped(new Uri(url));
                return;
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"[ABOUT] NavigateWrapped 失败，改用系统浏览器：{ex.Message}");
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"[ABOUT] 打开链接失败 {url}：{ex.Message}");
        }
    }
}
