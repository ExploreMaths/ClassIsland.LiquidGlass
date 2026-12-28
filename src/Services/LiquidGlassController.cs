using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.LiquidGlass.Controls;
using ClassIsland.LiquidGlass.Models;
using ClassIsland.Shared;
using Microsoft.Extensions.Logging;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>
/// 负责把 <see cref="LiquidGlassSurface"/> 挂到主界面上，并处理主题启用与背景透明化。
/// </summary>
public sealed class LiquidGlassController : IDisposable
{
    private readonly GlassSettings _settings;
    private readonly ILogger<LiquidGlassController>? _logger;

    private Window? _window;
    private ItemsControl? _items;
    private Grid? _root;
    private LiquidGlassSurface? _surface;
    private DispatcherTimer? _attachTimer;
    private DispatcherTimer? _patchTimer;
    private bool _themeHandled;
    private bool _patchLogged;

    private readonly Dictionary<Border, PatchedBorder> _patched = new();

    /// <summary>被本插件隐藏过宿主样式的行背景，记录原值以及是否由本地值提供，便于切回「原版界面」时无损还原。</summary>
    private readonly record struct PatchedBorder(
        IBrush? Background,
        Thickness Thickness,
        BoxShadows Shadow,
        bool BackgroundLocal,
        bool ThicknessLocal,
        bool ShadowLocal);

    public LiquidGlassController(GlassSettings settings, ILogger<LiquidGlassController>? logger = null)
    {
        _settings = settings;
        _logger = logger;
    }

    public void Start()
    {
        _settings.PropertyChanged += OnSettingsChanged;
        LineGlassStore.Changed -= OnLineGlassChanged;
        LineGlassStore.Changed += OnLineGlassChanged;

        TryAttach();

        _attachTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Background, (_, _) => TryAttach());
        _attachTimer.Start();

        _patchTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Background, (_, _) => PatchLineBackgrounds());
        _patchTimer.Start();
    }

    private void TryAttach()
    {
        if (_window == null)
        {
            var candidate = AppBase.Current?.MainWindow;
            if (candidate == null)
            {
                return;
            }

            _window = candidate;
            _window.Closed += (_, _) => Dispose();
            _items ??= FindItemsControl(_window);
            _logger?.LogInformation("[LiquidGlass] 已绑定主窗口");
        }

        if (_surface != null)
        {
            _attachTimer?.Stop();
            return;
        }

        if (!_settings.Enabled)
        {
            return;
        }

        _root ??= _window.FindControl<Grid>("GridRoot");
        if (_root == null)
        {
            return; // 主界面尚未完成模板实例化
        }

        _surface = new LiquidGlassSurface(_settings, _window);
        _root.Children.Insert(0, _surface);

        // [诊断] 主界面自带的整块背景若不透明，将覆盖在玻璃层之上。
        try
        {
            _root.Background = Brushes.Transparent;
            var rlb = _window.FindControl<Border>("ResourceLoaderBorder");
            if (rlb != null)
            {
                rlb.Background = Brushes.Transparent;
                Console.WriteLine("[LG-DIAG] cleared ResourceLoaderBorder");
            }
            _window.Background = Brushes.Transparent;
        }
        catch (Exception ex)
        {
            Console.WriteLine("[LG-DIAG] bg clear failed " + ex.Message);
        }
        _attachTimer?.Stop();

        if (!_themeHandled)
        {
            _themeHandled = true;
            // 不再使用主题包：玻璃完全由插件自身绘制与设置承载（按需求，2026-12-05）。
            // 此处仅执行一次性清理：将旧版可能启用过的 LiquidGlass 主题从启用列表移除、
            // 删除已安装的主题文件；不触发 LoadAllThemes，避免与启动期异步数据竞争时序。
            ThemeInstaller.Uninstall();
        }

        PatchLineBackgrounds();
    }

    private void Detach()
    {
        if (_surface == null)
        {
            return;
        }
        try
        {
            _root?.Children.Remove(_surface);
        }
        catch (Exception)
        {
            // ignored
        }
        _surface = null;
    }

    private void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(GlassSettings.Enabled):
                if (_settings.Enabled)
                {
                    TryAttach();
                    _attachTimer?.Start();
                }
                else
                {
                    Detach();
                    RestoreLineBackgrounds();
                }
                break;
            case nameof(GlassSettings.CaptureFrameRate):
                // 仅供旧配置兼容：巡检间隔由控件内部策略决定，该值不参与渲染。
                break;
            case nameof(GlassSettings.ExcludeWindowFromCapture):
                // 2.x 恒排除本进程窗口（桌面复制抓屏必需），该值不参与渲染。
                break;
            case nameof(GlassSettings.ForceTransparentBackground):
                if (_settings.ForceTransparentBackground)
                {
                    PatchLineBackgrounds();
                }
                else
                {
                    RestoreLineBackgrounds();
                }
                break;
        }
    }

    private void OnLineGlassChanged()
    {
        PatchLineBackgrounds();
    }

    private static ItemsControl? FindItemsControl(Window window)
    {
        var byName = window.FindControl<ItemsControl>("RootMainWindowLinesItemsControl");
        if (byName != null)
        {
            return byName;
        }

        foreach (var visual in window.GetVisualDescendants())
        {
            if (visual is ItemsControl { Name: "RootMainWindowLinesItemsControl" } items)
            {
                return items;
            }
        }

        return null;
    }

    /// <summary>
    /// 按每行的外观模式处理宿主行背景（写本地值，优先级高于任何主题样式）：
    /// 「使用液态玻璃」与「不显示」隐藏宿主行底色/描边/阴影（前者由插件画玻璃，后者只留组件）；
    /// 「使用原版界面」则还原宿主原本的背景、描边与阴影，且不画玻璃。
    /// </summary>
    private void PatchLineBackgrounds()
    {
        if (_window == null || !_settings.ForceTransparentBackground)
        {
            return;
        }

        _items ??= FindItemsControl(_window);
        try
        {
            foreach (var border in _window.GetVisualDescendants().OfType<Border>())
            {
                // 2.1.x 中类名为 LineBackground，1.x 中为 line-background，两者均需识别。
                if (!border.Classes.Contains("line-background") && !border.Classes.Contains("LineBackground"))
                {
                    continue;
                }

                if (LineGlassStore.GetModeAt(border, _items) == LineGlassMode.Native)
                {
                    RestoreBorder(border);
                    continue;
                }

                if (!_patched.ContainsKey(border))
                {
                    _patched[border] = new PatchedBorder(
                        border.Background,
                        border.BorderThickness,
                        border.BoxShadow,
                        border.IsSet(Border.BackgroundProperty),
                        border.IsSet(Border.BorderThicknessProperty),
                        border.IsSet(Border.BoxShadowProperty));
                }

                border.Background = Brushes.Transparent;
                border.BorderThickness = new Thickness(0);
                border.BoxShadow = default;
            }

            // 清理已经被销毁的行的记录
            foreach (var border in _patched.Keys.Where(b => b.GetVisualParent() == null).ToList())
            {
                _patched.Remove(border);
            }

            if (Environment.GetEnvironmentVariable("LG_DIAG") == "1" && _patched.Count > 0 && !_patchLogged)
            {
                _patchLogged = true;
                Console.WriteLine($"[LG-DIAG] patched {_patched.Count} line backgrounds");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("[LG-DIAG] patch failed " + ex);
        }
    }

    private void RestoreBorder(Border border)
    {
        if (!_patched.Remove(border, out var original))
        {
            return;
        }

        try
        {
            if (original.BackgroundLocal)
            {
                border.Background = original.Background;
            }
            else
            {
                border.ClearValue(Border.BackgroundProperty);
            }

            if (original.ThicknessLocal)
            {
                border.BorderThickness = original.Thickness;
            }
            else
            {
                border.ClearValue(Border.BorderThicknessProperty);
            }

            if (original.ShadowLocal)
            {
                border.BoxShadow = original.Shadow;
            }
            else
            {
                border.ClearValue(Border.BoxShadowProperty);
            }
        }
        catch (Exception)
        {
            // ignored
        }
    }

    private void RestoreLineBackgrounds()
    {
        foreach (var border in _patched.Keys.ToList())
        {
            RestoreBorder(border);
        }
        _patched.Clear();
    }

    public void Dispose()
    {
        _attachTimer?.Stop();
        _attachTimer = null;
        _patchTimer?.Stop();
        _patchTimer = null;
        _settings.PropertyChanged -= OnSettingsChanged;
        LineGlassStore.Changed -= OnLineGlassChanged;
        Detach();
        RestoreLineBackgrounds();
        _window = null;
        _items = null;
        _root = null;
    }
}
