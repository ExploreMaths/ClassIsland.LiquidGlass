using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core.Models.Components;
using ClassIsland.LiquidGlass.Controls;
using FluentAvalonia.UI.Controls;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>
/// 把「液态玻璃」开关注入宿主的「主界面行设置」抽屉。
///
/// 宿主没有为该抽屉提供插件扩展点，抽屉的内容又是一份可复用的资源实例，
/// 因此改为在编辑模式下低频扫描主界面可视树：找到 DataContext 为
/// <see cref="MainWindowLineSettings"/> 的抽屉容器后，把卡片插到
/// 「不透明度」卡片之后。卡片只插入一次，之后跟随 DataContext 切换不同的行。
/// </summary>
public static class LineGlassInjector
{
    private static Window? _window;
    private static ItemsControl? _items;
    private static DispatcherTimer? _timer;
    private static bool _injected;
    private static int _ticks;

    public static void Attach(Window window, ItemsControl? items)
    {
        _items = items ?? _items;
        if (ReferenceEquals(_window, window) && _timer != null)
        {
            return;
        }

        _window = window;
        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => Scan());
        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }
    }

    private static void Scan()
    {
        var window = _window;
        if (window == null)
        {
            return;
        }

        if (_injected)
        {
            _timer?.Stop();
            return;
        }

        try
        {
            // 抽屉只在编辑模式下存在：编辑模式时每次扫描，其他时候降为每 4 秒一次。
            // 这里只用它省开销，不作为注入的必要条件——编辑模式是伪类，
            // 名字一旦上游改动，仍会由低频扫描兜底并入。
            if (!window.Classes.Contains(":edit-mode") && ++_ticks % 10 != 0)
            {
                return;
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

                if (panel.Children.OfType<LineGlassExpander>().Any())
                {
                    continue;
                }

                panel.Children.Insert(InsertIndex(panel), new LineGlassExpander(_items));
                _injected = true;
                Diagnostics.Log("[LineGlass] 已向主界面行设置注入「液态玻璃」开关");
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"[LineGlass] 注入行设置失败：{ex.Message}");
            _timer?.Stop();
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
