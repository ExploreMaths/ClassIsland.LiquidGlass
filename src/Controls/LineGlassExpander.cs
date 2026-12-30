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
/// 注入到宿主「主界面行设置」抽屉里的一张卡片：选择这一行的外观（液态玻璃 / 原版界面 / 不显示）。
///
/// 宿主抽屉的内容控件以当前被编辑的行（<see cref="MainWindowLineSettings"/>）作为
/// DataContext，因此本卡片跟随 DataContext 切换即可编辑不同的行，无需宿主提供扩展点。
/// 打开时按已保存的覆盖项回填；未设置过的行默认使用液态玻璃。
/// </summary>
public class LineGlassExpander : SettingsExpander
{
    internal const string HeaderText = "液态玻璃";
    internal const string DescriptionText = "使用液态玻璃显示玻璃效果；使用原版界面保留主界面默认外观；不显示时隐藏玻璃和主界面样式，只显示组件。";

    internal static readonly string[] ModeLabels =
    {
        "使用液态玻璃",
        "使用原版界面",
        "不显示（只显示组件）"
    };

    private readonly ItemsControl? _items;
    private readonly ComboBox _combo;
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

        Header = HeaderText;
        Description = DescriptionText;
        IconSource = new FluentIconSource("\uEE69");

        _combo = new ComboBox
        {
            ItemsSource = ModeLabels,
            Width = 200,
            VerticalAlignment = VerticalAlignment.Center
        };
        _combo.SelectionChanged += OnComboSelectionChanged;
        Footer = _combo;

        DataContextChanged += (_, _) => Reload();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        LineGlassStore.Changed += OnStoreChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        LineGlassStore.Changed -= OnStoreChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnStoreChanged()
    {
        Reload();
    }

    private void OnComboSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        var index = _combo.SelectedIndex;
        if (index < 0 || index > (int)LineGlassMode.None)
        {
            return;
        }

        LineGlassStore.Set(OwnerList(), _line, (LineGlassMode)index);
    }

    private void Reload()
    {
        _line = DataContext as MainWindowLineSettings;
        _syncing = true;
        try
        {
            _combo.SelectedIndex = (int)LineGlassStore.GetMode(OwnerList(), _line);
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>
    /// 该行所属的组件列表：优先使用主界面上的列表；若当前卡片位于设置窗口的行设置页，
    /// 则向上寻找承载同一行的列表，保证两处选择写入同一个行序号。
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
