using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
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

    /// <summary>
    /// Avalonia 按控件的实际类型查找 ControlTheme，派生类默认拿不到基类的主题，
    /// 结果就是控件在抽屉里“占位但不绘制”（零高度）。这里固定沿用 SettingsExpander 的主题。
    /// </summary>
    protected override Type StyleKeyOverride => typeof(SettingsExpander);

    public LineGlassExpander(ItemsControl? items)
    {
        _items = items;

        Header = "液态玻璃";
        Description = "该行是否显示玻璃。只有显示与不显示两种状态，与任何透明度设置无关。";
        IconSource = new FluentIconSource("\uEE69");

        // 不设 OnContent/OffContent：沿用宿主 StylesBase.axaml 给所有 ToggleSwitch 的「开 / 关」文本。
        _toggle = new ToggleSwitch
        {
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
        LineGlassStore.Set(OwnerList(), _line, show);
    }

    private void Reload()
    {
        _line = DataContext as MainWindowLineSettings;
        _syncing = true;
        try
        {
            _toggle.IsChecked = LineGlassStore.ShouldShowGlass(OwnerList(), _line);
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>
    /// 该行所属的组件列表：优先使用主界面上的列表；若当前卡片位于设置窗口的行设置页，
    /// 则向上寻找承载同一行的列表，保证两处开关写入同一个行序号。
    /// </summary>
    private ItemsControl? OwnerList()
    {
        if (LineGlassStore.Contains(_items, _line))
        {
            return _items;
        }

        foreach (var ancestor in this.GetVisualAncestors().OfType<ItemsControl>())
        {
            if (LineGlassStore.Contains(ancestor, _line))
            {
                return ancestor;
            }
        }

        return _items;
    }
}
