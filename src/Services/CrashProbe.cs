using System;
using System.Threading;
using System.Threading.Tasks;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>
/// 宿主进程异常与退出的兜底记录。插件运行在宿主进程内，宿主来不及留下自身日志就被重启时
/// （Issue #5 第 1 条：主界面全部消失、只剩玻璃、约 10 秒后重启），这里的记录是唯一的现场。
/// 只需注册一次，进程结束即失效。
/// </summary>
internal static class CrashProbe
{
    private static int _installed;
    private static int _excCount;
    private static string? _excLast;
    private static Timer? _excTimer;

    /// <summary>注册未处理异常、首次机会异常聚合与进程退出记录。</summary>
    public static void Install()
    {
        if (Interlocked.Exchange(ref _installed, 1) != 0)
        {
            return;
        }

        try
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                var text = e.ExceptionObject?.ToString() ?? "(无异常对象)";
                if (text.Length > 4000)
                {
                    text = text[..4000] + "…";
                }

                Diagnostics.Log($"[CRASH] 未处理异常 终止进程={e.IsTerminating}\n{text}");
            };

            // 首次机会异常只做计数与记最近一条：若某个循环在不停抛异常，它会把句柄/内存吃光；
            // 逐条写盘反而拖垮现场，聚合后每 2 秒写一行，足以看出是否在循环抛。
            AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
            {
                Interlocked.Increment(ref _excCount);
                try
                {
                    Volatile.Write(ref _excLast, e.Exception.GetType().Name + ": " + e.Exception.Message);
                }
                catch
                {
                    // 记录异常信息失败不能影响宿主。
                }
            };

            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                Diagnostics.Log("[EXIT] 进程退出");
            };

            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                Diagnostics.Log("[ERR] 未观察的任务异常 " + e.Exception.GetBaseException().Message);
            };

            _excTimer = new Timer(_ => FlushExceptions(), null, 2000, 2000);
        }
        catch
        {
            // 诊断注册失败不得影响插件加载。
        }
    }

    private static void FlushExceptions()
    {
        var count = Interlocked.Exchange(ref _excCount, 0);
        if (count == 0)
        {
            return;
        }

        var last = Volatile.Read(ref _excLast) ?? "?";
        Diagnostics.Log($"[EXC] 2s内首次异常 {count} 次 最新={last}");
    }
}
