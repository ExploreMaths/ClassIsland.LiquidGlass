using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using ClassIsland.Core.Controls;
using ClassIsland.Core.Models.Components;
using ClassIsland.LiquidGlass.Services;
using FluentAvalonia.UI.Controls;

namespace ClassIsland.LiquidGlass.Controls;

/// <summary>
/// 注入到宿主「主界面行设置」抽屉里的一张卡片：这一行是否显示液态玻璃。
///
/// 宿主抽屉的内容控件以当前被编辑的行（<see cref="MainWindowLineSettings"/>）作为
/// DataContext，因此本卡片跟随 DataContext 切换即可编辑不同的行，无需宿主提供扩展点。
/// 打开时按已保存的覆盖项回填；未设置过的行按该行背景是否可见推测初始状态。
/// </summary>
public class LineGlassExpander : SettingsExpander
{
    private readonly ItemsControl? _items;
    private readonly ToggleSwitch _toggle;
    private MainWindowLineSettings? _line;
    private bool _syncing;

    public LineGlassExpander(ItemsControl? items)
    {
        _items = items;

        Header = "液态玻璃";
        Description = "关闭后该行不显示玻璃；开启后强制显示，与本行的背景不透明度无关。";
        IconSource = new FluentIconSource("\uE7F4");

        _toggle = new ToggleSwitch
        {
            OnContent = "",
            OffContent = "",
            VerticalAlignment = VerticalAlignment.Center
        };
        _toggle.PropertyChanged += OnTogglePropertyChanged;
        Footer = _toggle;

        DataContextChanged += (_, _) => Reload();
    }

    private void OnTogglePropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != ToggleSwitch.IsCheckedProperty || _syncing)
        {
            return;
        }

        var show = _toggle.IsChecked == true;
        LineGlassStore.Set(_items, _line, show);
    }

    private void Reload()
    {
        _line = DataContext as MainWindowLineSettings;
        _syncing = true;
        try
        {
            var over = LineGlassStore.OverrideFor(_items, _line);
            _toggle.IsChecked = over ?? GuessFromLine(_line);
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>没有覆盖项时，按该行的背景是否可见推测开关位置，避免和实际观感相反。</summary>
    private static bool GuessFromLine(MainWindowLineSettings? line)
    {
        if (line == null)
        {
            return true;
        }

        return !line.IsCustomBackgroundOpacityEnabled || line.BackgroundOpacity > 0.01;
    }
}
