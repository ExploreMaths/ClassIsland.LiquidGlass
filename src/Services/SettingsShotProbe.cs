using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
            var page = FindPage();
            if (page == null)
            {
                Diagnostics.Log("[Shot] 没有在可视树里找到设置页");
                return;
            }

            var scroll = page.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            var body = (scroll?.Content as Control) ?? page;
            var size = body.Bounds.Size;
            Diagnostics.Log($"[Shot] 设置页控件 {size.Width:F0}×{size.Height:F0}，滚动内容高度 {(scroll?.Extent.Height ?? 0):F0}");

            // 滚动视图里内容往往是「按视口宽度、自然高度」排好的，Bounds 就是整页尺寸。
            var width = size.Width > 200 ? size.Width : 880;
            var height = size.Height > 200 ? size.Height : (scroll?.Extent.Height ?? 0);
            if (height < 200)
            {
                Diagnostics.Log("[Shot] 页面高度异常，放弃渲染");
                return;
            }

            const double scale = 2.0;
            var bitmap = new RenderTargetBitmap(
                new PixelSize((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale)),
                new Vector(96 * scale, 96 * scale));
            using (bitmap)
            {
                // 用离屏副本承载同一棵子树不可行（模板依赖窗口），直接渲染可视树里的内容控件。
                bitmap.Render(body);
                var dir = Path.GetDirectoryName(_output);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                bitmap.Save(_output);
            }

            Diagnostics.Log($"[Shot] 设置页已渲染 {width:F0}×{height:F0} → {_output}");
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[Shot] 渲染失败：" + ex.GetType().Name + " " + ex.Message);
        }
    }

    private static LiquidGlassSettingsPage? FindPage()
    {
        var lifetime = Application.Current?.ApplicationLifetime as
            Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
        if (lifetime == null)
        {
            return null;
        }

        foreach (var window in lifetime.Windows)
        {
            var hit = window.GetVisualDescendants().OfType<LiquidGlassSettingsPage>().FirstOrDefault();
            if (hit != null)
            {
                return hit;
            }
        }

        return null;
    }
}
