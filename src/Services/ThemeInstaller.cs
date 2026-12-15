using System;
using System.IO;
using ClassIsland.Core;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>
/// 旧版曾随插件分发 XAML 主题包（把主界面行背景设为透明）。现已不再需要：
/// 玻璃效果完全由插件自身绘制与设置承载（行背景由插件直接清透明）。
/// 本类只负责一次性清理历史安装：从启用列表移除旧主题、删除已安装文件，
/// 不触发 LoadAllThemes，避免和启动期异步数据（如天气）抢时序。
/// </summary>
internal static class ThemeInstaller
{
    public const string ThemeId = "classisland.liquidglass";

    /// <summary>把旧版可能启用过的 LiquidGlass 主题移出启用列表，并删除安装目录。</summary>
    public static void Uninstall()
    {
        try
        {
            var service = ClassIsland.Shared.IAppHost.TryGetService<ClassIsland.Core.Abstractions.Services.IXamlThemeService>();
            if (service != null && service.EnabledThemes.Contains(ThemeId))
            {
                service.EnabledThemes.Remove(ThemeId);
                Diagnostics.Log("[INIT] 移除旧主题，下次启动生效");
            }
        }
        catch (Exception)
        {
            // ignored
        }

        try
        {
            var dir = Path.Combine(CommonDirectories.AppConfigPath, "Themes", ThemeId);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
                Diagnostics.Log($"[INIT] 删除旧主题 {dir}");
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"[INIT] 删除旧主题失败 {ex.GetType().Name} {ex.Message}");
        }
    }
}
