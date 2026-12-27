using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Controls;
using ClassIsland.LiquidGlass.Models;

namespace ClassIsland.LiquidGlass.Views;

/// <summary>
/// 液态玻璃「高级」子页（侧边栏「液态玻璃」分组下拉的子页，位于「基本」与「关于」之间）。
/// 放渲染路径选择（上方一张 GPU 合成 / CPU 软件渲染的对比表）与诊断日志相关入口。
/// 排版、控件辅助方法与「基本」页一致，直接复用 <see cref="LiquidGlassSettingsPage"/> 的静态工厂。
/// </summary>
[Group("classisland.liquidglass")]
[SettingsPageInfo("classisland.liquidglass.advanced", "高级", "\uE90F", "\uE90F")]
public class LiquidGlassAdvancedSettingsPage : SettingsPageBase
{
    private readonly GlassSettings _settings;

    public LiquidGlassAdvancedSettingsPage(GlassSettings settings)
    {
        _settings = settings;

        var panel = new StackPanel();
        panel.Classes.Add("settings-container");
        panel.Classes.Add("animated-intro");

        // ── 渲染路径 ────────────────────────────────────────────
        panel.Children.Add(LiquidGlassSettingsPage.Group("渲染路径", "\uE7F4"));
        panel.Children.Add(RenderPathCompareTable());

        var renderPathBox = LiquidGlassSettingsPage.Choice(
            new[] { "dcomp", "cpu" },
            new[] { "GPU 合成（默认）", "CPU 软件渲染" },
            v => _settings.RenderPath = v,
            _settings.RenderPath);
        panel.Children.Add(LiquidGlassSettingsPage.Row("渲染路径",
            "GPU 合成：DirectComposition 独立分层窗口，性能最好，但系统截屏/录屏拍不到玻璃。" +
            "CPU 软件渲染：玻璃直接画在主界面窗口里，能被截屏和录屏拍到，CPU 占用更高。切换后即时生效。",
            "\uE929",
            renderPathBox));

        // ── 日志 ────────────────────────────────────────────────
        panel.Children.Add(LiquidGlassSettingsPage.Group("日志", "\uE74F"));
        panel.Children.Add(LiquidGlassSettingsPage.Row("诊断日志",
            "记录窗口排除、抓取失败与背景变化。显示异常时请附上此文件。",
            "\uE74F",
            LiquidGlassSettingsPage.LogButton()));
        panel.Children.Add(LiquidGlassSettingsPage.Row("把日志传到云端",
            "选择日期范围上传，返回短链接，凭链接可在任意设备下载。上传后文件对持有链接者可见。",
            "\uE898",
            LiquidGlassSettingsPage.ShareLogButton(_settings)));

        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = panel
        };
    }

    /// <summary>
    /// 渲染路径对比表：三列（对比项 / GPU 合成 / CPU 软件渲染），表头浅底加粗，
    /// 单元格之间用卡片描边色分隔，整体一张圆角卡片。
    /// </summary>
    private static Control RenderPathCompareTable()
    {
        var rows = new (string Label, string Gpu, string Cpu)[]
        {
            ("合成方式",
                "DirectComposition 独立分层窗口，由 GPU 合成上屏",
                "Magnification API 抓屏后由 CPU 逐像素合成，直接画在主界面窗口内"),
            ("CPU 占用",
                "显卡合成，几乎不占 CPU",
                "较高：逐帧 CPU 计算，实测每帧约 10–16 ms（约 1200dp 宽）"),
            ("截屏 / 录屏",
                "玻璃被排除在捕获之外，截屏、录屏里只显示玻璃背后的内容",
                "玻璃随主界面一起被截屏、录屏拍到，适合截图分享、录屏与直播"),
            ("画面效果",
                "完整的 DirectComposition 着色器",
                "按同一套着色器逻辑逐项移植，观感基本一致"),
            ("流畅度",
                "与显示器刷新节拍对齐，帧率最稳",
                "受 CPU 负载影响，高负载时可能掉帧"),
            ("推荐场景",
                "日常使用（默认）",
                "需要把玻璃效果展示给别人看时"),
        };

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,*")
        };
        for (var i = 0; i <= rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        }

        void AddCell(int r, int c, string text, bool header)
        {
            var body = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                LineHeight = 20,
                FontWeight = header || c == 0 ? FontWeight.SemiBold : FontWeight.Normal,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (!header && c > 0)
            {
                body.Opacity = 0.92;
            }

            var cell = new Border
            {
                Child = body,
                Padding = new Thickness(12, 8, 12, 8),
                // 只画内部的分隔线：最后一列不画右边，最后一行不画底边，外框交给外层 Border。
                BorderThickness = new Thickness(0, 0, c < 2 ? 1 : 0, r < rows.Length ? 1 : 0)
            };
            cell[!Border.BorderBrushProperty] = new DynamicResourceExtension("CardStrokeColorDefaultBrush");
            if (header)
            {
                cell[!Border.BackgroundProperty] = new DynamicResourceExtension("SubtleFillColorSecondaryBrush");
            }

            Grid.SetRow(cell, r);
            Grid.SetColumn(cell, c);
            grid.Children.Add(cell);
        }

        AddCell(0, 0, "对比项", true);
        AddCell(0, 1, "GPU 合成（DComp）", true);
        AddCell(0, 2, "CPU 软件渲染", true);
        for (var i = 0; i < rows.Length; i++)
        {
            AddCell(i + 1, 0, rows[i].Label, false);
            AddCell(i + 1, 1, rows[i].Gpu, false);
            AddCell(i + 1, 2, rows[i].Cpu, false);
        }

        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Margin = new Thickness(0, 4, 0, 8),
            Child = grid
        };
        border[!Border.BackgroundProperty] = new DynamicResourceExtension("CardBackgroundFillColorDefaultBrush");
        border[!Border.BorderBrushProperty] = new DynamicResourceExtension("CardStrokeColorDefaultBrush");
        return border;
    }
}