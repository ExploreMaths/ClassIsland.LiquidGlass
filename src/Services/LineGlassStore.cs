using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Avalonia.Controls;
using ClassIsland.Core.Models.Components;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>
/// 主界面行的「是否显示玻璃」覆盖项。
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
        public bool ShowGlass { get; set; }
    }

    private static readonly Dictionary<string, Entry> Entries = new();
    private static string? _path;
    private static bool _loaded;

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
                Entries[pair.Key] = pair.Value;
            }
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

    private static int IndexOf(ItemsControl? items, MainWindowLineSettings line)
    {
        if (items?.ItemsSource is IEnumerable<MainWindowLineSettings> source)
        {
            var i = 0;
            foreach (var item in source)
            {
                if (ReferenceEquals(item, line))
                {
                    return i;
                }

                i++;
            }
        }

        if (items == null)
        {
            return -1;
        }

        // 未绑定 ItemsSource 时退回容器集合本身。
        var index = 0;
        foreach (var item in items.Items)
        {
            if (ReferenceEquals(item, line))
            {
                return index;
            }

            index++;
        }

        return -1;
    }

    /// <summary>指定控件列表是否包含该行，用于在多个界面中定位同一行对应的列表。</summary>
    public static bool Contains(ItemsControl? items, MainWindowLineSettings? line)
    {
        return items != null && line != null && IndexOf(items, line) >= 0;
    }

    /// <summary>
    /// 该行是否显示玻璃。开关只有显示与不显示两种状态，与任何透明度设置无关：
    /// 未记录过的行默认显示。指纹不匹配（行内容已变）时同样回落到默认值。
    /// </summary>
    public static bool ShouldShowGlass(ItemsControl? items, MainWindowLineSettings? line)
    {
        if (line == null)
        {
            return true;
        }

        var index = IndexOf(items, line);
        if (index < 0 || !Entries.TryGetValue(index.ToString(), out var entry))
        {
            return true;
        }

        return entry.Fingerprint == Fingerprint(line) ? entry.ShowGlass : true;
    }

    public static void Set(ItemsControl? items, MainWindowLineSettings? line, bool showGlass)
    {
        if (line == null)
        {
            return;
        }

        var index = IndexOf(items, line);
        if (index < 0)
        {
            return;
        }

        Entries[index.ToString()] = new Entry
        {
            Fingerprint = Fingerprint(line),
            ShowGlass = showGlass
        };
        Save();
        Diagnostics.Log($"[LineGlass] 第 {index + 1} 行：{(showGlass ? "显示玻璃" : "不显示玻璃")}");
    }
}
