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
    private Grid? _root;
    private LiquidGlassSurface? _surface;
    private DispatcherTimer? _attachTimer;
    private DispatcherTimer? _patchTimer;
    private bool _themeHandled;
    private bool _patchLogged;

    private readonly Dictionary<Border, (IBrush? Background, Thickness Thickness, BoxShadows Shadow)> _patched = new();

    public LiquidGlassController(GlassSettings settings, ILogger<LiquidGlassController>? logger = null)
    {
        _settings = settings;
        _logger = logger;
    }

    public void Start()
    {
        _settings.PropertyChanged += OnSettingsChanged;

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

        // [诊断] 主界面自带的整块背景如果是不透明的，会盖在玻璃层上面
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
            // 不再使用主题包：玻璃完全由插件自身绘制与设置承载（用户要求，2026-12-05）。
            // 这里只做一次性清理——把旧版可能启用过的 LiquidGlass 主题从启用列表移除、
            // 删除已安装的主题文件；不触发 LoadAllThemes，避免和启动期异步数据抢时序。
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
            case nameof(GlassSettings.BackdropMode):
            case nameof(GlassSettings.CaptureFrameRate):
                // 需要重建绘制面以切换背景来源
                Detach();
                TryAttach();
                break;
            case nameof(GlassSettings.ExcludeWindowFromCapture):
                // 无需重建：Magnification 源每帧按当前设置回读并重挂 display affinity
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

    /// <summary>
    /// 把每个主界面行的背景改成透明（写本地值，优先级高于任何主题样式），
    /// 让玻璃层完全显露出来。
    /// </summary>
    private void PatchLineBackgrounds()
    {
        if (_window == null || !_settings.ForceTransparentBackground)
        {
            return;
        }

        try
        {
            foreach (var border in _window.GetVisualDescendants().OfType<Border>())
            {
                // 2.1.x 的类名是 LineBackground，1.x 是 line-background，两个都认
                if (!border.Classes.Contains("line-background") && !border.Classes.Contains("LineBackground"))
                {
                    continue;
                }

                if (!_patched.ContainsKey(border))
                {
                    _patched[border] = (border.Background, border.BorderThickness, border.BoxShadow);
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

    private void RestoreLineBackgrounds()
    {
        foreach (var (border, original) in _patched)
        {
            try
            {
                border.Background = original.Background;
                border.BorderThickness = original.Thickness;
                border.BoxShadow = original.Shadow;
            }
            catch (Exception)
            {
                // ignored
            }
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
        Detach();
        RestoreLineBackgrounds();
        _window = null;
        _root = null;
    }
}
