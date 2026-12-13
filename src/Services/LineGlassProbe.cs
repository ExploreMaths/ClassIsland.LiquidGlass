using System;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>
/// E2E 探针：把「主界面行设置」抽屉打开，供 CI 截图核对注入结果。
///
/// 只在环境变量 <c>LG_LINE_UI_PROBE</c> 指向一个标志文件时启用。CI 在该文件出现后才
/// 触发探针，避免编辑模式提前打开、影响前面的抓屏与点击穿透检查。
/// 进入编辑模式走宿主的 Uri 导航（classisland://app/edit），打开抽屉则直接执行
/// 行设置按钮上绑定的命令，两者都不依赖坐标点击。
/// </summary>
public static class LineGlassProbe
{
    private static Window? _window;
    private static string? _flag;

    public static void StartIfRequested(Window window)
    {
        var flag = Environment.GetEnvironmentVariable("LG_LINE_UI_PROBE");
        if (string.IsNullOrWhiteSpace(flag) || _flag != null)
        {
            return;
        }

        _window = window;
        _flag = flag;
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background,
            (_, _) => Poll());
        timer.Start();
        Diagnostics.Log($"[LineGlass] 探针已就绪，等待标志文件 {flag}");
    }

    private static void Poll()
    {
        try
        {
            if (_flag == null || !File.Exists(_flag))
            {
                return;
            }

            File.Delete(_flag);
        }
        catch (Exception)
        {
            return;
        }

        EnterEditMode();
    }

    private static void EnterEditMode()
    {
        try
        {
            IAppHost.GetService<IUriNavigationService>().Navigate(new Uri("classisland://app/edit"));
            Diagnostics.Log("[LineGlass] 探针：已请求进入编辑模式");

            // 首次进入编辑模式会启动引导教程，它会在整个窗口上盖一层压暗遮罩，
            // 抽屉里的文字会被压到几乎看不见，截图无法核对。这里直接把教程停掉。
            DispatcherTimer.RunOnce(() => StopTutorial("进入编辑模式后"), TimeSpan.FromMilliseconds(1500));
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"[LineGlass] 探针：进入编辑模式失败：{ex.Message}");
            return;
        }

        // 编辑模式切换后容器与按钮要等一帧才会实例化，延后几次再找行设置按钮。
        var attempts = 0;
        DispatcherTimer? timer = null;
        timer = new DispatcherTimer(TimeSpan.FromMilliseconds(700), DispatcherPriority.Background, (_, _) =>
        {
            StopTutorial("打开抽屉前");

            if (OpenDrawer())
            {
                timer?.Stop();
                return;
            }

            if (++attempts <= 8)
            {
                return;
            }

            timer?.Stop();
            Diagnostics.Log("[LineGlass] 探针：未找到行设置按钮");
        });
        timer.Start();
    }

    private static void StopTutorial(string when)
    {
        try
        {
            var tutorial = IAppHost.GetService<ITutorialService>();
            if (!tutorial.IsTutorialRunning)
            {
                return;
            }

            tutorial.StopTutorial();
            Diagnostics.Log($"[LineGlass] 探针：{when}已停止引导教程（其压暗遮罩会盖住抽屉）");
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"[LineGlass] 探针：停止教程失败：{ex.Message}");
        }
    }

    private static bool OpenDrawer()
    {
        var window = _window;
        if (window == null)
        {
            return false;
        }

        Button? button = null;
        foreach (var candidate in window.GetVisualDescendants().OfType<Button>())
        {
            if (candidate.Name == "ButtonMainWindowLineSettings")
            {
                button = candidate;
                break;
            }
        }

        if (button == null)
        {
            return false;
        }

        try
        {
            if (button.Command != null)
            {
                button.Command.Execute(button.CommandParameter);
            }
            else
            {
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }

            Diagnostics.Log("[LineGlass] 探针：已打开主界面行设置");
            return true;
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"[LineGlass] 探针：打开行设置失败：{ex.Message}");
            return true;
        }
    }
}
