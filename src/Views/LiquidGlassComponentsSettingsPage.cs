using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Models.Components;
using ClassIsland.LiquidGlass.Controls;
using ClassIsland.LiquidGlass.Services;
using ClassIsland.Shared;

namespace ClassIsland.LiquidGlass.Views;

/// <summary>
/// 侧边栏「液态玻璃」下拉里的「组件」子页（位于「基本」与「高级」之间）：
/// 按主界面行列出该行可配置的液态玻璃外观，作为行设置抽屉的便捷入口。
/// 第 1 行显示「行一」，下面一张「液态玻璃」卡片读写同一个 <see cref="LineGlassStore"/>，
/// 因此这里与主界面行设置抽屉双向同步；后续新增行级/组件级设置项时也在对应标题下追加。
/// </summary>
[Group("classisland.liquidglass")]
[SettingsPageInfo("classisland.liquidglass.components", "组件", "\uE06F", "\uE06F")]
public class LiquidGlassComponentsSettingsPage : SettingsPageBase
{
    private readonly StackPanel _panel = new();
    private readonly List<(MainWindowLineSettings Line, ComboBox Combo)> _rows = new();
    private readonly IComponentsService? _components;
    private ObservableCollection<MainWindowLineSettings>? _lines;
    private bool _syncing;
    private bool _attached;

    /// <summary>供 E2E 探针核对页内已渲染的行数与下拉框状态。</summary>
    public int ProbeLineCount => _rows.Count;

    public IReadOnlyList<string> ProbeTitles => Enumerable.Range(0, _rows.Count)
        .Select(LineTitle)
        .ToList();

    public IReadOnlyList<string> ProbeComboTexts => _rows
        .Select(r => r.Combo.SelectedItem?.ToString() ?? "")
        .ToList();

    /// <summary>供 E2E 探针模拟用户改下拉并核对与 LineGlassStore 的双向联动。</summary>
    public void ProbeSelectAt(int rowIndex, LineGlassMode mode)
    {
        if (rowIndex >= 0 && rowIndex < _rows.Count)
        {
            _rows[rowIndex].Combo.SelectedIndex = (int)mode;
        }
    }

    public LineGlassMode ProbeModeAt(int rowIndex)
    {
        return rowIndex >= 0 && rowIndex < _rows.Count
            ? (LineGlassMode)_rows[rowIndex].Combo.SelectedIndex
            : LineGlassMode.Glass;
    }

    public LiquidGlassComponentsSettingsPage()
    {
        _components = IAppHost.TryGetService<IComponentsService>();
        _panel.Classes.Add("settings-container");
        _panel.Classes.Add("animated-intro");

        Rebuild();

        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _panel
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_attached)
        {
            return;
        }

        _attached = true;
        LineGlassStore.Changed += OnGlassStoreChanged;
        if (_components != null)
        {
            _components.PropertyChanged += OnComponentsPropertyChanged;
        }

        HookLines();
        Rebuild();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_attached)
        {
            _attached = false;
            LineGlassStore.Changed -= OnGlassStoreChanged;
            if (_components != null)
            {
                _components.PropertyChanged -= OnComponentsPropertyChanged;
            }

            UnhookLines();
        }

        base.OnDetachedFromVisualTree(e);
    }

    private void OnComponentsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(IComponentsService.CurrentComponents))
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!_attached)
            {
                return;
            }

            UnhookLines();
            HookLines();
            Rebuild();
        });
    }

    private void HookLines()
    {
        UnhookLines();
        _lines = _components?.CurrentComponents?.Lines;
        if (_lines != null)
        {
            _lines.CollectionChanged += OnLinesCollectionChanged;
        }
    }

    private void UnhookLines()
    {
        if (_lines != null)
        {
            _lines.CollectionChanged -= OnLinesCollectionChanged;
            _lines = null;
        }
    }

    private void OnLinesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_attached)
            {
                Rebuild();
            }
        });
    }

    private void OnGlassStoreChanged()
    {
        RefreshSelections();
    }

    private void Rebuild()
    {
        _panel.Children.Clear();
        _rows.Clear();

        var lines = _lines ?? _components?.CurrentComponents?.Lines;
        if (lines == null || lines.Count == 0)
        {
            _panel.Children.Add(new TextBlock
            {
                Text = "暂无主界面行",
                Opacity = 0.7,
                Margin = new Thickness(0, 8, 0, 0)
            });
            return;
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var index = i;
            _panel.Children.Add(LiquidGlassSettingsPage.Group(LineTitle(index), "\uE06F"));

            var combo = new ComboBox
            {
                ItemsSource = LineGlassExpander.ModeLabels,
                Width = 200,
                VerticalAlignment = VerticalAlignment.Center,
                SelectedIndex = (int)LineGlassStore.GetMode(lines, line)
            };
            combo.SelectionChanged += (_, _) => OnComboSelectionChanged(combo, lines, line);
            _rows.Add((line, combo));

            _panel.Children.Add(LiquidGlassSettingsPage.Row(
                LineGlassExpander.HeaderText,
                LineGlassExpander.DescriptionText,
                "\uEE69",
                combo));
        }
    }

    private void OnComboSelectionChanged(ComboBox combo, ObservableCollection<MainWindowLineSettings> lines,
        MainWindowLineSettings line)
    {
        if (_syncing)
        {
            return;
        }

        var index = combo.SelectedIndex;
        if (index < 0 || index > (int)LineGlassMode.None)
        {
            return;
        }

        LineGlassStore.Set(lines, line, (LineGlassMode)index);
    }

    private void RefreshSelections()
    {
        var lines = _lines ?? _components?.CurrentComponents?.Lines;
        if (lines == null)
        {
            return;
        }

        _syncing = true;
        try
        {
            foreach (var (line, combo) in _rows)
            {
                var mode = (int)LineGlassStore.GetMode(lines, line);
                if (combo.SelectedIndex != mode)
                {
                    combo.SelectedIndex = mode;
                }
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    private static string LineTitle(int zeroBasedIndex)
    {
        return "行" + ChineseNumber(zeroBasedIndex + 1);
    }

    /// <summary>1~99 转中文数字（行一、行二……行十一），超出范围退回阿拉伯数字。</summary>
    private static string ChineseNumber(int value)
    {
        const string digits = "零一二三四五六七八九";
        if (value <= 0 || value >= 100)
        {
            return value.ToString();
        }

        if (value < 10)
        {
            return digits[value].ToString();
        }

        var tens = value / 10;
        var ones = value % 10;
        var prefix = tens == 1 ? "十" : digits[tens] + "十";
        return ones == 0 ? prefix : prefix + digits[ones];
    }
}
