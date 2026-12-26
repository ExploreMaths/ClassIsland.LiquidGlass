using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using ClassIsland.LiquidGlass.Models;
using ClassIsland.LiquidGlass.Services;

namespace ClassIsland.LiquidGlass.Views;

/// <summary>
/// 选择 DWM 合成器路径时弹出的「注入支持检测」窗口。
/// 逐项展示检测结果：核心项全部通过才允许点击「启用 DWM 路径」，否则保持原路径不变。
/// </summary>
public class DwmInjectionCheckWindow : Window
{
    private readonly GlassSettings _settings;
    private readonly StackPanel _itemsPanel;
    private readonly Border _summaryBox;
    private readonly TextBlock _summaryTitle;
    private readonly TextBlock _summaryDetail;
    private readonly Button _retryBtn;
    private readonly Button _cancelBtn;
    private readonly Button _enableBtn;
    private readonly Dictionary<string, RowVisuals> _rowVisuals = new();
    private CancellationTokenSource? _cts;
    private bool _closed;

    public bool ConfirmedEnable { get; private set; }
    public bool IsCheckComplete { get; private set; }
    public DwmInjectionReport? LastReport { get; private set; }
    public bool EnableButtonEnabled => _enableBtn.IsEnabled;
    public bool EnableButtonVisible => _enableBtn.IsEffectivelyVisible;
    internal GlassSettings ProbeSettings => _settings;

    private sealed class RowVisuals
    {
        public required Border Pill { get; init; }
        public required TextBlock StatusIcon { get; init; }
        public required TextBlock Detail { get; init; }
    }

    public DwmInjectionCheckWindow(GlassSettings settings)
    {
        _settings = settings;
        Title = "检测 DWM 注入支持";
        Width = 640;
        MinWidth = 640;
        SizeToContent = SizeToContent.Height;
        MinHeight = 480;
        MaxHeight = 880;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var itemsPanel = new StackPanel { Spacing = 8 };
        _itemsPanel = itemsPanel;

        _summaryTitle = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        _summaryDetail = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        };
        _summaryBox = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10),
            Margin = new Thickness(0, 6, 0, 14),
            Background = new SolidColorBrush(Color.Parse("#EEF3FA")),
            Child = new StackPanel
            {
                Children = { _summaryTitle, _summaryDetail }
            }
        };
        _summaryTitle.Foreground = new SolidColorBrush(Color.Parse("#1E4E79"));
        _summaryDetail.Foreground = new SolidColorBrush(Color.Parse("#1E4E79"));

        _retryBtn = new Button
        {
            Content = "重新检测",
            MinWidth = 96,
            Height = 34,
            Background = Brushes.White,
            Foreground = new SolidColorBrush(Color.Parse("#1F2937")),
            BorderBrush = new SolidColorBrush(Color.Parse("#D1D5DB")),
            BorderThickness = new Thickness(1)
        };
        _retryBtn.Click += (_, _) => _ = RunChecksAsync();

        _cancelBtn = new Button
        {
            Content = "取消",
            MinWidth = 88,
            Height = 34,
            Margin = new Thickness(10, 0, 0, 0),
            Background = Brushes.White,
            Foreground = new SolidColorBrush(Color.Parse("#1F2937")),
            BorderBrush = new SolidColorBrush(Color.Parse("#D1D5DB")),
            BorderThickness = new Thickness(1)
        };
        _cancelBtn.Click += (_, _) => Close();

        _enableBtn = new Button
        {
            Content = "启用 DWM 路径",
            MinWidth = 132,
            Height = 34,
            Margin = new Thickness(10, 0, 0, 0),
            IsEnabled = false,
            BorderThickness = new Thickness(1)
        };
        // FluentAvalonia 的 :disabled 模板会把禁用按钮背景/文字刷成透明，导致「启用」按钮看不见。
        // 用自有简单模板渲染按钮边框、背景与文字，保证不支持注入时按钮仍清晰可见（仅不可点）。
        _enableBtn.Template = new FuncControlTemplate<Button>((btn, _) =>
        {
            var root = new Border
            {
                CornerRadius = new CornerRadius(4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Child = new ContentPresenter
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            root.Bind(Border.BackgroundProperty, btn.GetObservable(Button.BackgroundProperty));
            root.Bind(Border.BorderBrushProperty, btn.GetObservable(Button.BorderBrushProperty));
            root.Bind(Border.BorderThicknessProperty, btn.GetObservable(Button.BorderThicknessProperty));
            if (root.Child is ContentPresenter cp)
            {
                cp.Bind(ContentPresenter.ContentProperty, btn.GetObservable(Button.ContentProperty));
            }
            return root;
        });
        _enableBtn.Click += (_, _) =>
        {
            if (LastReport != null && LastReport.CoreSupported && !LastReport.IsRunning)
            {
                ConfirmedEnable = true;
                Close();
            }
        };

        var bottomBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { _retryBtn, _cancelBtn, _enableBtn }
        };

        var scroll = new ScrollViewer
        {
            Content = itemsPanel,
            MaxHeight = 470,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };

        var subtitle = new TextBlock
        {
            Text = "切换到 DWM 合成器路径会把玻璃载荷注入到系统桌面合成器 dwm.exe。下面逐项检查本机是否满足注入条件，全部必需项通过后才能启用；不会写入或注入任何代码。",
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.Parse("#4B5563")),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 14)
        };

        var rootPanel = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = "DWM 注入支持检测", FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = new SolidColorBrush(Color.Parse("#111827")) },
                subtitle,
                scroll,
                _summaryBox,
                bottomBar
            }
        };
        var root = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#F5F6F8")),
            Padding = new Thickness(22, 20, 22, 20),
            Child = rootPanel
        };
        Content = root;

        Closed += (_, _) =>
        {
            _closed = true;
            _cts?.Cancel();
        };

        foreach (var item in CreateSkeletonItems())
        {
            _itemsPanel.Children.Add(BuildRow(item));
        }
    }

    private static List<DwmCheckItem> CreateSkeletonItems() => new()
    {
        new("os", "系统版本与会话"),
        new("files", "载荷与脚本文件"),
        new("dwm", "桌面窗口管理器进程（dwm.exe）"),
        new("admin", "管理员授权令牌"),
        new("open", "打开 dwm.exe 与内存操作权限"),
        new("base", "kernel32.dll 模块基址一致性"),
        new("hookcfg", "DWM 挂钩符号配置")
    };

    private Control BuildRow(DwmCheckItem item)
    {
        var statusIcon = new TextBlock
        {
            FontSize = 22,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        // 字体不写死，绑定宿主的 SymbolThemeFontFamily 资源，与设置页其它图标同一套。
        statusIcon[!TextBlock.FontFamilyProperty] = new DynamicResourceExtension("SymbolThemeFontFamily");
        // 只要图标本身，不加圆形底色和边框；透明容器仅承载悬停提示。
        var pill = new Border
        {
            Width = 26,
            Height = 26,
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
            Child = statusIcon
        };

        var detail = new TextBlock
        {
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#4B5563")),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        };
        var textStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = item.Title, FontSize = 14, FontWeight = FontWeight.Medium, Foreground = new SolidColorBrush(Color.Parse("#111827")) },
                detail
            }
        };

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*")
        };
        Grid.SetColumn(pill, 0);
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(pill);
        grid.Children.Add(textStack);

        var rowBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 9),
            BorderBrush = new SolidColorBrush(Color.Parse("#E5E7EB")),
            BorderThickness = new Thickness(1),
            Background = Brushes.White,
            Child = grid
        };
        _rowVisuals[item.Key] = new RowVisuals { Pill = pill, StatusIcon = statusIcon, Detail = detail };
        ApplyRowVisual(item, _rowVisuals[item.Key]);
        return rowBorder;
    }

    private static void ApplyRowVisual(DwmCheckItem item, RowVisuals v)
    {
        string label;
        string glyph;
        string fg;
        switch (item.Status)
        {
            case DwmCheckStatus.Pass:
                label = "通过"; glyph = "\uE73E"; fg = "#1B8A3A";
                break;
            case DwmCheckStatus.Fail:
                label = "未通过"; glyph = "\uE711"; fg = "#C62828";
                break;
            case DwmCheckStatus.Warn:
                label = "注意"; glyph = "\uE7BA"; fg = "#B26A00";
                break;
            case DwmCheckStatus.Running:
                label = "检测中"; glyph = "\uE72C"; fg = "#1557A0";
                break;
            case DwmCheckStatus.Skipped:
                label = "跳过"; glyph = "\uE946"; fg = "#6B7280";
                break;
            default:
                label = "等待"; glyph = "\uE946"; fg = "#8A939E";
                break;
        }

        v.StatusIcon.Text = glyph;
        v.StatusIcon.Foreground = new SolidColorBrush(Color.Parse(fg));
        ToolTip.SetTip(v.Pill, label);
        AutomationProperties.SetName(v.StatusIcon, label);
        v.Detail.Text = item.Detail;
    }

    private void ApplyReport(DwmInjectionReport report)
    {
        foreach (var item in report.Items)
        {
            if (_rowVisuals.TryGetValue(item.Key, out var v))
            {
                ApplyRowVisual(item, v);
            }
        }

        _summaryTitle.Text = report.SummaryTitle;
        _summaryDetail.Text = report.SummaryDetail;
        string bannerBg, bannerFg;
        if (report.IsRunning)
        {
            bannerBg = "#EEF3FA"; bannerFg = "#1E4E79";
        }
        else if (!report.CoreSupported)
        {
            bannerBg = "#FDECEA"; bannerFg = "#B3261E";
        }
        else if (!report.HookConfigReady)
        {
            bannerBg = "#FFF6DE"; bannerFg = "#8A5A00";
        }
        else
        {
            bannerBg = "#E9F5EE"; bannerFg = "#1D6B3C";
        }
        _summaryBox.Background = new SolidColorBrush(Color.Parse(bannerBg));
        _summaryTitle.Foreground = new SolidColorBrush(Color.Parse(bannerFg));
        _summaryDetail.Foreground = new SolidColorBrush(Color.Parse(bannerFg));

        var canEnable = !report.IsRunning && report.CoreSupported;
        _enableBtn.IsEnabled = canEnable;
        _enableBtn.Background = new SolidColorBrush(Color.Parse(canEnable ? "#0067C0" : "#E4E8F0"));
        _enableBtn.BorderBrush = new SolidColorBrush(Color.Parse(canEnable ? "#0067C0" : "#B8C2D1"));
        _enableBtn.Foreground = new SolidColorBrush(Color.Parse(canEnable ? "#FFFFFF" : "#4B5563"));
        _enableBtn.Opacity = 1.0;
        ToolTip.SetTip(_enableBtn, report.IsRunning
            ? "正在检测…"
            : canEnable
                ? "检测通过，点击启用 DWM 合成器路径"
                : "存在未通过的必需项，当前环境不支持直接注入，无法启用");
        _retryBtn.IsVisible = !report.IsRunning;
        _retryBtn.IsEnabled = !report.IsRunning;
        IsCheckComplete = !report.IsRunning;
    }

    public async Task RunChecksAsync()
    {
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;

        var report = new DwmInjectionReport();
        foreach (var item in CreateSkeletonItems())
        {
            report.Items.Add(item);
        }
        LastReport = report;
        IsCheckComplete = false;
        ApplyReport(report);

        var progress = new Progress<DwmCheckItem>(updated =>
        {
            var target = report.Items.Find(i => i.Key == updated.Key);
            if (target != null)
            {
                target.Status = updated.Status;
                target.Detail = updated.Detail;
            }
            ApplyReport(report);
        });

        try
        {
            await DwmInjectionChecker.RunAsync(progress, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Window closed or a new run superseded this one; ignore quietly.
        }

        if (!ReferenceEquals(_cts, cts))
        {
            return;
        }

        report.IsRunning = false;
        ApplyReport(report);
        Diagnostics.Log($"[DwmCheck] 检测完成：CoreSupported={report.CoreSupported}, HookConfig={report.HookConfigReady}");
    }

    /// <summary>弹出窗口并自动开始检测；返回用户是否确认启用 DWM 路径。</summary>
    public async Task<bool> OpenForSelectionAsync(Window? owner)
    {
        var closedTcs = new TaskCompletionSource<bool>();
        Closed += (_, _) => closedTcs.TrySetResult(true);

        if (owner != null)
        {
            _ = ShowDialog(owner);
        }
        else
        {
            Show();
        }

        await RunChecksAsync();

        if (!_closed)
        {
            await closedTcs.Task;
        }

        return ConfirmedEnable;
    }

    // ---- E2E probe helpers ----
    public void ConfirmForProbe()
    {
        if (EnableButtonEnabled)
        {
            ConfirmedEnable = true;
            Close();
        }
    }

    public void CloseForProbe()
    {
        Close();
    }
}
