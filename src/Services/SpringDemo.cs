using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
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
        if (Environment.GetEnvironmentVariable("LG_SPRING_DEMO") != "1")
        {
            return;
        }

        _ = RunAsync(settings);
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
