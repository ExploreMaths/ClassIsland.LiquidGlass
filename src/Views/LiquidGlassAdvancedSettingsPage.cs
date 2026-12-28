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
            "默认 DComp 更流畅；Magnification API 可被截屏、录屏拍到，但更吃 CPU。切换后即时生效。",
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
    /// 渲染路径对比表：左列为对比项，Magnification API / DComp 两列用对勾、叉或简短数值表示，
    /// 表头浅底加粗，单元格之间用卡片描边色分隔，整体一张圆角卡片。
    /// </summary>
    private static Control RenderPathCompareTable()
    {
        // 单元格 "✓"/"✗" 渲染为彩色图标，其余按简短文本（数值/占位）居中显示。
        var rows = new (string Label, string Api, string Dcomp)[]
        {
            ("CPU", "✓", "✗"),
            ("GPU", "✗", "✓"),
            ("截屏 / 录屏可见", "✓", "✗"),
            ("独立分层窗口", "✗", "✓"),
            ("刷新节拍对齐", "✗", "✓"),
            ("高负载不掉帧", "✗", "✓"),
            ("背景延迟（60Hz）", "≈27–50 ms", "17–33 ms"),
            ("每帧耗时（1200dp 宽）", "10–16 ms", "—"),
        };

        var okBrush = new SolidColorBrush(Color.Parse("#0F7B0F"));
        var failBrush = new SolidColorBrush(Color.Parse("#C42B1C"));

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,*") };
        for (var i = 0; i <= rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        }

        void AddCell(int r, int c, string text, bool header)
        {
            Control body;
            if (!header && c > 0 && text is "✓" or "✗")
            {
                var icon = LiquidGlassSettingsPage.GlyphIcon(text == "✓" ? "\uE73E" : "\uE711");
                icon.FontSize = 13;
                icon.Foreground = text == "✓" ? okBrush : failBrush;
                body = icon;
            }
            else
            {
                body = new TextBlock
                {
                    Text = text,
                    TextWrapping = TextWrapping.NoWrap,
                    FontSize = 13,
                    LineHeight = 20,
                    FontWeight = header || c == 0 ? FontWeight.SemiBold : FontWeight.Normal,
                    HorizontalAlignment = c > 0 ? HorizontalAlignment.Center : HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center
                };
                if (!header && c > 0)
                {
                    ((TextBlock)body).Opacity = 0.92;
                }
            }

            var cell = new Border
            {
                Child = body,
                Padding = new Thickness(12, 7, 12, 7),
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

        // 左上角表头留空，列头为先 Magnification API、后 DComp。
        AddCell(0, 0, "", true);
        AddCell(0, 1, "Magnification API", true);
        AddCell(0, 2, "DComp", true);
        for (var i = 0; i < rows.Length; i++)
        {
            AddCell(i + 1, 0, rows[i].Label, false);
            AddCell(i + 1, 1, rows[i].Api, false);
            AddCell(i + 1, 2, rows[i].Dcomp, false);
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
