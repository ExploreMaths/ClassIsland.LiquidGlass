using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.LiquidGlass.Models;
using ClassIsland.LiquidGlass.Views;
using ClassIsland.Shared;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>
/// E2E 探针：把「液态玻璃」设置页整页离屏渲染成一张 PNG，供挑选图标时对照。
///
/// 只截当前可见区域不够用：自定义材质一栏展开后整页有一千多像素高，
/// 靠滚动截图会切段且难对齐。这里直接新建一个设置页实例，量出整页高度后
/// 用 <see cref="RenderTargetBitmap"/> 一次性渲染，并按 2 倍缩放保存。
///
/// 由环境变量 <c>LG_SETTINGS_SHOT</c> 指向标志文件启用，仅 CI 使用；
/// <c>LG_SETTINGS_SHOT_OUT</c> 指定输出路径。
/// </summary>
public static class SettingsShotProbe
{
    private static string? _flag;
    private static string? _output;
    private static bool _started;

    public static void StartIfRequested()
    {
        var flag = Environment.GetEnvironmentVariable("LG_SETTINGS_SHOT");
        if (string.IsNullOrWhiteSpace(flag) || _flag != null)
        {
            return;
        }

        _flag = flag;
        _output = Environment.GetEnvironmentVariable("LG_SETTINGS_SHOT_OUT") ?? "settings-page.png";
        Diagnostics.Log($"[Shot] 已就绪，等待标志文件 {flag}");
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => Poll());
        timer.Start();
    }

    private static void Poll()
    {
        if (_started || _flag == null || !File.Exists(_flag))
        {
            return;
        }

        _started = true;
        try
        {
            IAppHost.GetService<IUriNavigationService>()
                .Navigate(new Uri("classisland://app/settings/classisland.liquidglass.settings"));
            Diagnostics.Log("[Shot] 已导航到液态玻璃设置页");
            DispatcherTimer.RunOnce(Render, TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[Shot] 导航失败：" + ex.GetType().Name + " " + ex.Message);
        }
    }

    private static void Render()
    {
        try
        {
            var settings = IAppHost.GetService<GlassSettings>();
            var page = new LiquidGlassSettingsPage(settings);
            Control body = page;
            if (page.Content is ScrollViewer scroll)
            {
                if (scroll.Content is Control inner)
                {
                    scroll.Content = null;
                    body = inner;
                }
            }

            var host = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#1F1F1F")),
                Padding = new Thickness(24),
                Child = body
            };

            const double width = 900;
            host.Measure(new Size(width, double.PositiveInfinity));
            var height = host.DesiredSize.Height;
            host.Arrange(new Rect(0, 0, width, height));

            const double scale = 2.0;
            var bitmap = new RenderTargetBitmap(
                new PixelSize((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale)),
                new Vector(96 * scale, 96 * scale));
            bitmap.Render(host);

            var dir = Path.GetDirectoryName(_output);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            bitmap.Save(_output);
            Diagnostics.Log($"[Shot] 设置页已渲染 {width:F0}×{height:F0} → {_output}");
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[Shot] 渲染失败：" + ex.GetType().Name + " " + ex.Message);
        }
    }
}
