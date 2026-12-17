using System;
using System.IO;
using System.Threading.Tasks;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>
/// 仅供 CI：等标志文件出现后走一次宿主正常的退出流程（与托盘菜单「退出应用」调用的
/// <see cref="ClassIsland.Core.AppBase.Stop"/> 相同），用来验证载荷路径下退出时能清掉玻璃。
/// 由环境变量 <c>LG_EXIT_FLAG</c> 指定标志文件，正常运行不启用。
/// </summary>
internal static class ExitProbe
{
    public static void StartIfRequested()
    {
        var flagPath = Environment.GetEnvironmentVariable("LG_EXIT_FLAG");
        if (string.IsNullOrWhiteSpace(flagPath))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 1800 && !File.Exists(flagPath); i++)
            {
                await Task.Delay(200);
            }

            if (!File.Exists(flagPath))
            {
                Diagnostics.Log("[EXIT] 等标志超时");
                return;
            }

            Diagnostics.Log("[EXIT] 收到标志，走正常退出流程");
            ClassIsland.Core.AppBase.Current?.Stop();
        });
    }
}
