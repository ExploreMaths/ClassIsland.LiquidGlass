using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core.Models.Weather;
using ClassIsland.LiquidGlass.Controls;
using ClassIsland.LiquidGlass.Models;
using ClassIsland.Shared;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>
/// Issue #11 回归探针：真实触发上游「逐小时天气预报」提醒，
/// 在遮罩阶段（1 个天气图标）与玻璃覆盖层阶段（6 个逐小时图标）逐拍运行
/// <see cref="LiquidGlassSurface.ProbeSyncAndVerifyWeatherIcons"/>，
/// 确认遮罩阶段天气图标与遮罩文本一致、不改写宿主前景（完全继承宿主画刷），
/// 覆盖层阶段天气图标在默认设置（跟随文字颜色）下随前景档位自动变色。
/// 仅在 CI 由环境变量 LG_WEATHER_HOURLY_PROBE 指向的标志文件触发，结束后还原设置与天气数据。
/// </summary>
public static class WeatherHourlyProbe
{
    private static string? _flag;
    private static DispatcherTimer? _waitTimer;
    private static DispatcherTimer? _poll;
    private static bool _started;
    private static int _ticks;
    private static int _maskTicks;
    private static int _overlayTicks;
    private static int _verifyReady;
    private static bool _sawMask;
    private static bool _sawOverlay;
    private static bool _loggedMask;
    private static bool _loggedOverlay;
    private static int _maxMaskIcons;
    private static int _maxOverlayIcons;
    private static string? _lastError;
    private static GlassSettings? _settings;
    private static string? _origMode;
    private static object? _origWeatherInfo;
    private static object? _hostSettings;
    private static bool _restored;

    public static void StartIfRequested()
    {
        var flag = Environment.GetEnvironmentVariable("LG_WEATHER_HOURLY_PROBE");
        if (string.IsNullOrWhiteSpace(flag) || _flag != null)
        {
            return;
        }

        _flag = flag;
        Diagnostics.Log($"[WeatherHourlyProbe] 已就绪，等待标志文件 {flag}");
        _waitTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => WaitFlag());
        _waitTimer.Start();
    }

    private static void WaitFlag()
    {
        if (_flag == null || _started || !File.Exists(_flag))
        {
            return;
        }

        _started = true;
        _waitTimer?.Stop();
        _waitTimer = null;

        try
        {
            Trigger();
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"[WeatherHourlyProbe] FAIL 触发逐小时预报失败：{ex.GetType().Name}: {ex.Message}");
            Restore();
        }
    }

    private static void Trigger()
    {
        var surface = LiquidGlassSurface.Current;
        if (surface == null)
        {
            Diagnostics.Log("[WeatherHourlyProbe] FAIL 玻璃控件不存在");
            return;
        }

        _settings = surface.Settings;
        _origMode = _settings.WeatherIconColorMode;
        _settings.WeatherIconColorMode = "default";

        if (!_settings.ActiveAdaptiveForeground)
        {
            Diagnostics.Log("[WeatherHourlyProbe] FAIL 当前预设未开启自适应文字，无法验证默认跟随行为");
            Restore();
            return;
        }

        // 构造固定的逐小时天气数据并写回宿主设置，确保不依赖网络天气刷新。
        _hostSettings = FindHostSettings();
        if (_hostSettings == null)
        {
            Diagnostics.Log("[WeatherHourlyProbe] FAIL 未取得宿主设置服务");
            Restore();
            return;
        }

        var infoProp = _hostSettings.GetType().GetProperty("LastWeatherInfo");
        if (infoProp == null)
        {
            Diagnostics.Log("[WeatherHourlyProbe] FAIL 宿主设置缺少 LastWeatherInfo");
            Restore();
            return;
        }

        _origWeatherInfo = infoProp.GetValue(_hostSettings);
        var info = new WeatherInfo
        {
            UpdateTimeUnix = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ForecastHourly = new ForecastHourly
            {
                // 3=阵雨、7=小雨、9=大雨、19=冻雨、0=晴、301=雨：同时覆盖雨天蓝色与普通图标的跟随变色。
                Weather = new StatusValueBase<List<int>> { Value = new List<int> { 3, 7, 9, 19, 0, 301 } },
                Temperature = new StatusValueBase<List<int>> { Value = new List<int> { 23, 24, 22, 21, 20, 19 } }
            },
            ForecastDaily = new ForecastDaily
            {
                Weather = new StatusValueBase<List<RangedValue>>
                {
                    Value = Enumerable.Range(0, 3)
                        .Select(_ => new RangedValue { From = "3", To = "3" })
                        .ToList()
                }
            }
        };
        infoProp.SetValue(_hostSettings, info);

        var provider = FindWeatherProvider();
        if (provider == null)
        {
            Diagnostics.Log("[WeatherHourlyProbe] FAIL 未找到 WeatherNotificationProvider 宿主服务");
            Restore();
            return;
        }

        var method = provider.GetType().GetMethod("ShowWeatherForecastHourlyCore",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (method == null)
        {
            Diagnostics.Log("[WeatherHourlyProbe] FAIL 未找到 ShowWeatherForecastHourlyCore");
            Restore();
            return;
        }

        Diagnostics.Log("[WeatherHourlyProbe] 触发逐小时天气预报：模式=default");
        method.Invoke(provider, null);

        _poll = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Poll(surface));
        _poll.Start();
    }

    private static void Poll(LiquidGlassSurface surface)
    {
        try
        {
            _ticks++;

            // 留出提醒宿主切换遮罩→覆盖层的建立时间；最多等待 45 秒（遮罩 5s + 覆盖层 15s）。
            var top = TopLevel.GetTopLevel(surface);
            if (top == null)
            {
                _lastError = "无窗口";
            }
            else
            {
                var containers = top.GetVisualDescendants().OfType<Control>()
                    .Where(c => c.GetType().Name == "WeatherPackIconControl" && c.IsEffectivelyVisible)
                    .ToList();

                int maskIcons = 0;
                int overlayIcons = 0;
                foreach (var c in containers)
                {
                    if (HasAncestorNamed(c, "OverlayMask", "OverlayMaskContent", "OverlayMaskShadowRoot", "SlantedMaskControl"))
                        maskIcons++;
                    else if (HasAncestorNamed(c, "GridOverlay"))
                        overlayIcons++;
                }

                _maxMaskIcons = Math.Max(_maxMaskIcons, maskIcons);
                _maxOverlayIcons = Math.Max(_maxOverlayIcons, overlayIcons);

                if (maskIcons > 0)
                {
                    if (!_loggedMask)
                    {
                        _loggedMask = true;
                        Diagnostics.Log($"[WeatherHourlyProbe] 遮罩可见，天气图标 {maskIcons} 个（保持宿主继承色）");
                    }
                    _sawMask = true;
                    _maskTicks++;
                }

                if (overlayIcons >= 6)
                {
                    if (!_loggedOverlay)
                    {
                        _loggedOverlay = true;
                        Diagnostics.Log($"[WeatherHourlyProbe] 覆盖层可见，逐小时天气图标 {overlayIcons} 个");
                    }
                    _sawOverlay = true;
                    _overlayTicks++;
                }

                if (_sawMask || _sawOverlay)
                {
                    var err = surface.ProbeSyncAndVerifyWeatherIcons();
                    if (err != null)
                    {
                        _lastError = err;
                        Diagnostics.Log($"[WeatherHourlyProbe] FAIL 第 {_ticks} 拍校验失败（遮罩图标={maskIcons}，逐小时图标={overlayIcons}）：{err}");
                        Finish(false, surface);
                        return;
                    }

                    // 逐小时覆盖层图标是本次回归的重点，出现后连续两拍校验通过才算成功。
                    if (_sawOverlay)
                    {
                        _verifyReady++;
                        if (_verifyReady >= 2)
                        {
                            Finish(true, surface);
                            return;
                        }
                    }
                }
            }

            if (_ticks > 180)
            {
                Diagnostics.Log(
                    $"[WeatherHourlyProbe] FAIL 超时：看到遮罩图标={_sawMask}（最多 {_maxMaskIcons} 个，{_maskTicks} 拍），" +
                    $"看到逐小时图标={_sawOverlay}（最多 {_maxOverlayIcons} 个，{_overlayTicks} 拍），最后错误={_lastError ?? "无"}");
                Finish(false, surface);
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"[WeatherHourlyProbe] FAIL 轮询异常：{ex.GetType().Name}: {ex.Message}");
            Finish(false, surface);
        }
    }

    private static void Finish(bool passed, LiquidGlassSurface surface)
    {
        _poll?.Stop();
        _poll = null;
        if (passed)
        {
            Diagnostics.Log(
                $"[WeatherHourlyProbe] PASS 逐小时天气预报天气图标（遮罩内不改色，覆盖层随文字颜色变色）：" +
                $"遮罩阶段 {_maskTicks} 拍（{_maxMaskIcons} 个图标）、覆盖层阶段 {_overlayTicks} 拍（{_maxOverlayIcons} 个图标），" +
                $"模式={surface.ProbeLastWeatherMode}，最后校验图标数={surface.ProbeLastWeatherIconFound}");
        }
        Restore();
    }

    private static void Restore()
    {
        if (_restored)
        {
            return;
        }
        _restored = true;

        try
        {
            if (_settings != null && _origMode != null)
            {
                _settings.WeatherIconColorMode = _origMode;
                LiquidGlassSurface.Current?.SyncWeatherIconsProbeNow();
            }
        }
        catch { }

        try
        {
            if (_hostSettings != null)
            {
                var prop = _hostSettings.GetType().GetProperty("LastWeatherInfo");
                prop?.SetValue(_hostSettings, _origWeatherInfo);
            }
        }
        catch { }
    }

    private static bool HasAncestorNamed(Control control, params string[] names)
    {
        for (var p = control.GetVisualParent(); p != null; p = p.GetVisualParent())
        {
            if (p is Control pc && names.Contains(pc.Name))
            {
                return true;
            }
        }
        return false;
    }

    private static object? FindHostSettings()
    {
        try
        {
            var host = IAppHost.Host;
            var services = host?.Services;
            if (services == null) return null;
            var serviceType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a =>
                {
                    try { return a.GetType("ClassIsland.Services.SettingsService"); }
                    catch { return null; }
                })
                .FirstOrDefault(t => t != null);
            if (serviceType == null) return null;
            var service = services.GetService(serviceType);
            return serviceType.GetProperty("Settings")?.GetValue(service);
        }
        catch
        {
            return null;
        }
    }

    private static object? FindWeatherProvider()
    {
        try
        {
            var services = IAppHost.Host?.Services;
            if (services == null) return null;
            var hostedType = Type.GetType("Microsoft.Extensions.Hosting.IHostedService, Microsoft.Extensions.Hosting.Abstractions");
            if (hostedType == null) return null;
            var enumType = typeof(IEnumerable<>).MakeGenericType(hostedType);
            if (services.GetService(enumType) is not IEnumerable list) return null;
            foreach (var item in list)
            {
                if (item != null && item.GetType().Name == "WeatherNotificationProvider")
                {
                    return item;
                }
            }
        }
        catch { }
        return null;
    }
}
