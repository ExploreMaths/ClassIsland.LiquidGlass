using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using ClassIsland.LiquidGlass.Controls;
using ClassIsland.LiquidGlass.Models;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>
/// 仅供 CI 录屏：关闭弹簧后把主界面宽度瞬间收窄、再瞬间恢复，
/// 用于对照「弹簧关闭 = 宿主默认的直接缩短」这一行为。
/// 由环境变量 <c>LG_SPRING_DEMO=1</c> 启用，正常运行不触发。
/// </summary>
internal static class SpringDemo
{
    public static void StartIfRequested(GlassSettings settings)
    {
        // 弹簧示例录屏：等 CI 放好标志文件后再触发，避免靠固定延时猜主窗口什么时候就绪。
        var previewFlag = Environment.GetEnvironmentVariable("LG_SPRING_PREVIEW");
        if (!string.IsNullOrWhiteSpace(previewFlag))
        {
            _ = RunPreviewAsync(previewFlag);
            return;
        }

        if (Environment.GetEnvironmentVariable("LG_SPRING_DEMO") != "1")
        {
            return;
        }

        _ = RunAsync(settings);
    }

    /// <summary>
    /// 按标志文件触发一次「弹簧示例」，触发的是界面按钮调的同一个入口
    /// （<see cref="LiquidGlassSurface.TriggerSpringPreview"/>），形变全部来自真实弹簧。
    /// </summary>
    private static async Task RunPreviewAsync(string flagPath)
    {
        Diagnostics.Log("[SpringDemo] 等标志文件触发弹簧示例：" + flagPath);

        for (var i = 0; i < 900; i++)
        {
            if (File.Exists(flagPath))
            {
                break;
            }

            await Task.Delay(200);
        }

        if (!File.Exists(flagPath))
        {
            Diagnostics.Log("[SpringDemo] 等标志文件超时，放弃");
            return;
        }

        // 玻璃控件要等主界面建好才存在：CI 里标志文件可能比它早，先等它挂上。
        var surface = LiquidGlassSurface.Current;
        for (var i = 0; i < 150 && surface is null; i++)
        {
            await Task.Delay(200);
            surface = LiquidGlassSurface.Current;
        }

        if (surface is null)
        {
            Diagnostics.Log("[SpringDemo] 没有挂载的玻璃控件，示例无法执行");
            return;
        }

        // 录屏先跑一拍再触发，保证最窄那一帧落在录制窗口内。
        await Task.Delay(1500);

        Dispatcher.UIThread.Post(() =>
        {
            Diagnostics.Log("[SpringDemo] 录屏触发弹簧示例");
            surface.TriggerSpringPreview();
        });
    }

    private static async Task RunAsync(GlassSettings settings)
    {
        Diagnostics.Log("[SpringDemo] 已启用，等待主窗口就绪");

        // 等主窗口、玻璃与录屏进入稳定状态：录屏在首帧后 3 秒开始，
        // 这里再往后留一段，确保收缩动作一定落在录制窗口内。
        await Task.Delay(4000);

        // 宿主的主窗口挂在 AppBase 上，Avalonia 的桌面生命周期里不一定有 MainWindow。
        Window? window = null;
        for (var i = 0; i < 20 && window is null; i++)
        {
            window = ClassIsland.Core.AppBase.Current?.MainWindow;
            if (window is null && Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime life)
            {
                window = life.MainWindow;
            }

            if (window is null)
            {
                await Task.Delay(500);
            }
        }

        if (window is null)
        {
            Diagnostics.Log("[SpringDemo] 拿不到主窗口，放弃");
            return;
        }

        // 关闭弹簧：玻璃几何直接等于布局，不做滞后与回弹。
        settings.WobbleEnabled = false;

        var original = double.IsNaN(window.Width) ? window.ClientSize.Width : window.Width;
        if (original <= 0)
        {
            Diagnostics.Log("[SpringDemo] 主窗口宽度无效，放弃");
            return;
        }

        var shortest = Math.Max(200, Math.Round(original * 0.35));
        Diagnostics.Log($"[SpringDemo] 关闭弹簧 宽度={original:F0} 最窄={shortest:F0}");

        try
        {
            for (var round = 0; round < 8; round++)
            {
                // 阶跃变化：不经缓动，才能看出「没有弹簧」时是否立即到位。
                await SetWidthAsync(window, shortest);
                await Task.Delay(600);
                await SetWidthAsync(window, original);
                await Task.Delay(1600);
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[SpringDemo] 异常：" + ex.Message);
        }
        finally
        {
            await SetWidthAsync(window, original);
            Diagnostics.Log("[SpringDemo] 结束");
        }
    }

    /// <summary>在 UI 线程上设置窗口宽度；Avalonia 的窗口属性不允许跨线程写。</summary>
    private static Task SetWidthAsync(Window window, double width)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            window.Width = width;
            return Task.CompletedTask;
        }

        return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => window.Width = width).GetTask();
    }
}
