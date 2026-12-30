using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core.Models.Components;
using ClassIsland.LiquidGlass.Controls;
using FluentAvalonia.UI.Controls;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>
/// 把「液态玻璃」外观选择项注入宿主的行设置容器。
///
/// 宿主没有为该区域提供插件扩展点，且两个界面各自持有一份内容实例：主界面的行设置抽屉
/// 只在编辑模式下实例化，设置窗口「组件」页的「行设置」标签页是另一份。因此这里对所有
/// 已打开的窗口低频扫描可视树，凡是 DataContext 为 <see cref="MainWindowLineSettings"/>
/// 且内容区为 <c>settings-container</c> 的面板，都在「不透明度」卡片之后插入本卡片。
/// 每个容器只插入一次；卡片跟随 DataContext 切换，可在同一份实例上编辑不同的行。
/// </summary>
public static class LineGlassInjector
{
    private static Window? _window;
    private static ItemsControl? _items;
    private static DispatcherTimer? _timer;

    /// <summary>已注入的容器，按窗口记录；容器脱离可视树后条目随即丢弃。</summary>
    private static readonly Dictionary<Window, StackPanel> Injected = new();

    public static void Attach(Window window, ItemsControl? items)
    {
        _items = items ?? _items;
        _window = window;

        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(700), DispatcherPriority.Background,
            (_, _) => Scan());
        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }
    }

    private static void Scan()
    {
        try
        {
            foreach (var window in HostWindows())
            {
                ScanWindow(window);
            }
        }
        catch (Exception ex)
        {
            // 扫描失败不停止计时器：宿主切换页面时可视树会短暂处于不完整状态。
            Diagnostics.Log($"[LineGlass] 注入行设置失败：{ex.Message}");
        }
    }

    /// <summary>主界面窗口与所有已打开的桌面窗口（设置窗口等）。</summary>
    private static IEnumerable<Window> HostWindows()
    {
        if (_window != null)
        {
            yield return _window;
        }

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            foreach (var window in desktop.Windows)
            {
                if (!ReferenceEquals(window, _window))
                {
                    yield return window;
                }
            }
        }
    }

    private static void ScanWindow(Window window)
    {
        if (Injected.TryGetValue(window, out var known))
        {
            if (known.GetVisualRoot() != null && known.Children.OfType<LineGlassExpander>().Any())
            {
                return;
            }

            Injected.Remove(window);
        }

        foreach (var viewer in window.GetVisualDescendants().OfType<ScrollViewer>())
        {
            if (viewer.DataContext is not MainWindowLineSettings)
            {
                continue;
            }

            if (viewer.Content is not StackPanel panel || !panel.Classes.Contains("settings-container"))
            {
                continue;
            }

            if (!panel.Children.OfType<LineGlassExpander>().Any())
            {
                panel.Children.Insert(InsertIndex(panel), new LineGlassExpander(_items));
                Diagnostics.Log("[LineGlass] 已向行设置注入「液态玻璃」选项");
            }

            Injected[window] = panel;
            return;
        }
    }

    /// <summary>插在「不透明度」卡片之后；找不到时退到分组标题之后。</summary>
    private static int InsertIndex(StackPanel panel)
    {
        for (var i = 0; i < panel.Children.Count; i++)
        {
            if (panel.Children[i] is SettingsExpander { Header: string header } && header == "不透明度")
            {
                return i + 1;
            }
        }

        return Math.Min(2, panel.Children.Count);
    }
}
