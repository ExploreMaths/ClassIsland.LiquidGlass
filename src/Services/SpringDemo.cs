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
        // 等主窗口、玻璃与录屏进入稳定状态：录屏在首帧后 3 秒开始，
        // 这里再往后留一段，确保收缩动作一定落在录制窗口内。
        await Task.Delay(6000);

        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime)
        {
            return;
        }

        var window = lifetime.MainWindow;
        if (window is null)
        {
            return;
        }

        // 关闭弹簧：玻璃几何直接等于布局，不做滞后与回弹。
        settings.WobbleEnabled = false;

        var original = double.IsNaN(window.Width) ? window.ClientSize.Width : window.Width;
        if (original <= 0)
        {
            return;
        }

        var shortest = Math.Max(200, Math.Round(original * 0.35));
        Diagnostics.Log($"[SpringDemo] 关闭弹簧 宽度={original:F0} 最窄={shortest:F0}");

        try
        {
            for (var round = 0; round < 4; round++)
            {
                // 阶跃变化：不经缓动，才能看出「没有弹簧」时是否立即到位。
                window.Width = shortest;
                await Task.Delay(600);
                window.Width = original;
                await Task.Delay(1600);
            }
        }
        finally
        {
            window.Width = original;
            Diagnostics.Log("[SpringDemo] 结束");
        }
    }
}
