using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using ClassIsland.Core.Models.Components;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>主界面行外观的三档模式。</summary>
public enum LineGlassMode
{
    /// <summary>使用液态玻璃：隐藏宿主行底色，由插件绘制玻璃。</summary>
    Glass = 0,

    /// <summary>使用原版界面：不绘制玻璃，保留宿主行原本的底色、描边与阴影。</summary>
    Native = 1,

    /// <summary>不显示：不绘制玻璃，并隐藏宿主行原本的所有外观样式，只保留组件内容。</summary>
    None = 2
}

/// <summary>
/// 主界面行的「外观模式」覆盖项。
///
/// 宿主的主界面行设置里没有可供插件写入的字段，行的配置对象
/// <see cref="MainWindowLineSettings"/> 也没有稳定标识，因此覆盖项保存在插件自己的
/// <c>LineGlass.json</c> 中，按行在列表中的序号索引，并记录内容指纹：
/// 序号对应的行内容一旦变化（增删组件、重排），指纹不再匹配，记录即视为失效，
/// 不会把某一行的设置错误地应用到另一行上。
/// </summary>
public static class LineGlassStore
{
    private sealed class Entry
    {
        public string Fingerprint { get; set; } = "";

        /// <summary>三档模式；旧版记录没有该字段（为 null），需按 <see cref="ShowGlass"/> 迁移。</summary>
        public LineGlassMode? Mode { get; set; }

        /// <summary>旧版二态开关字段：true=显示玻璃，false=不显示玻璃（当时宿主行底色已被隐藏，即只保留组件）。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? ShowGlass { get; set; }
    }

    private static readonly Dictionary<string, Entry> Entries = new();
    private static string? _path;
    private static bool _loaded;

    /// <summary>某一行的模式发生变化后触发（用于立即同步该行的宿主背景样式与玻璃绘制）。</summary>
    public static event Action? Changed;

    public static void Initialize(string configFolder)
    {
        if (_loaded)
        {
            return;
        }

        _path = Path.Combine(configFolder, "LineGlass.json");
        _loaded = true;
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }

            var text = File.ReadAllText(_path);
            var data = JsonSerializer.Deserialize<Dictionary<string, Entry>>(text);
            if (data == null)
            {
                return;
            }

            foreach (var pair in data)
            {
                var entry = pair.Value;
                if (entry == null)
                {
                    continue;
                }

                // 旧版只有 ShowGlass：false 时当时的实际观感是「宿主底色也被置透明，只剩组件」，归入 None。
                // 越界/损坏的枚举值同样回落到旧字段/默认值，避免该行既不画玻璃又被隐藏宿主背景而整行消失。
                if (entry.Mode is not { } mode || !Enum.IsDefined(mode))
                {
                    entry.Mode = entry.ShowGlass == false ? LineGlassMode.None : LineGlassMode.Glass;
                }
                entry.ShowGlass = null;
                Entries[pair.Key] = entry;
            }

            Save();
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"[LineGlass] 读取行覆盖项失败：{ex.Message}");
        }
    }

    private static void Save()
    {
        if (string.IsNullOrEmpty(_path))
        {
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(_path, JsonSerializer.Serialize(Entries,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"[LineGlass] 保存行覆盖项失败：{ex.Message}");
        }
    }

    /// <summary>行的内容指纹：组件 id 序列与是否主要行。用于发现序号错位。</summary>
    private static string Fingerprint(MainWindowLineSettings line)
    {
        var ids = line.Children.Select(c => c.Id ?? "");
        return (line.IsMainLine ? "M|" : "L|") + string.Join(",", ids);
    }

    private static IEnumerable<MainWindowLineSettings>? SourceOf(ItemsControl? items)
    {
        if (items == null)
        {
            return null;
        }

        if (items.ItemsSource is IEnumerable<MainWindowLineSettings> source)
        {
            return source;
        }

        // 未绑定 ItemsSource 时退回容器集合本身。
        return items.Items.OfType<MainWindowLineSettings>();
    }

    private static int IndexOf(IEnumerable<MainWindowLineSettings>? source, MainWindowLineSettings line)
    {
        if (source == null)
        {
            return -1;
        }

        var index = 0;
        foreach (var item in source)
        {
            if (ReferenceEquals(item, line))
            {
                return index;
            }

            index++;
        }

        return -1;
    }

    private static int IndexOf(ItemsControl? items, MainWindowLineSettings line)
    {
        return IndexOf(SourceOf(items), line);
    }

    /// <summary>指定控件列表是否包含该行，用于在多个界面中定位同一行对应的列表。</summary>
    public static bool Contains(ItemsControl? items, MainWindowLineSettings? line)
    {
        return items != null && line != null && IndexOf(items, line) >= 0;
    }

    /// <summary>
    /// 该行的外观模式。未记录过的行默认使用液态玻璃；指纹不匹配（行内容已变）时同样回落到默认值。
    /// 与任何透明度设置无关。
    /// </summary>
    public static LineGlassMode GetMode(ItemsControl? items, MainWindowLineSettings? line)
    {
        return GetMode(SourceOf(items), line);
    }

    /// <summary>按行集合查询外观模式（供不持有 ItemsControl 的设置页使用）。</summary>
    public static LineGlassMode GetMode(IEnumerable<MainWindowLineSettings>? lines, MainWindowLineSettings? line)
    {
        if (line == null)
        {
            return LineGlassMode.Glass;
        }

        var index = IndexOf(lines, line);
        if (index < 0 || !Entries.TryGetValue(index.ToString(), out var entry) || entry == null)
        {
            return LineGlassMode.Glass;
        }

        if (entry.Fingerprint != Fingerprint(line))
        {
            return LineGlassMode.Glass;
        }

        var mode = entry.Mode ?? (entry.ShowGlass == false ? LineGlassMode.None : LineGlassMode.Glass);
        return Enum.IsDefined(mode) ? mode : LineGlassMode.Glass;
    }

    /// <summary>从可视树节点（行内任意控件）向上找到所属行与所属列表，再查询其模式。</summary>
    public static LineGlassMode GetModeAt(Visual? visual, ItemsControl? fallbackItems = null)
    {
        if (visual == null)
        {
            return LineGlassMode.Glass;
        }

        MainWindowLineSettings? line = null;
        ItemsControl? items = null;
        for (Visual? current = visual; current != null; current = current.GetVisualParent())
        {
            if (line == null && current is StyledElement { DataContext: MainWindowLineSettings settings })
            {
                line = settings;
            }

            if (current is ItemsControl control && line != null && Contains(control, line))
            {
                items = control;
                break;
            }
        }

        // 某些模板层级下父链上的 ItemsControl 尚未绑定，退回到调用方提供的行列表。
        items ??= fallbackItems;
        return GetMode(items, line);
    }

    public static void Set(ItemsControl? items, MainWindowLineSettings? line, LineGlassMode mode)
    {
        Set(SourceOf(items), line, mode);
    }

    /// <summary>按行集合写入外观模式（供不持有 ItemsControl 的设置页使用）。</summary>
    public static void Set(IEnumerable<MainWindowLineSettings>? lines, MainWindowLineSettings? line, LineGlassMode mode)
    {
        if (line == null)
        {
            return;
        }

        var index = IndexOf(lines, line);
        if (index < 0)
        {
            return;
        }

        Entries[index.ToString()] = new Entry
        {
            Fingerprint = Fingerprint(line),
            Mode = mode
        };
        Save();
        Diagnostics.Log($"[LineGlass] 第 {index + 1} 行：{DisplayName(mode)}");
        Changed?.Invoke();
    }

    public static string DisplayName(LineGlassMode mode) => mode switch
    {
        LineGlassMode.Native => "使用原版界面",
        LineGlassMode.None => "不显示（只显示组件）",
        _ => "使用液态玻璃"
    };
}
