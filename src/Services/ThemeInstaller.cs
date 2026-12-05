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
                Diagnostics.Log("已移除旧版 LiquidGlass 主题（玻璃改由插件自身承载，下次启动生效）");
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
                Diagnostics.Log($"已删除旧主题文件：{dir}");
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"旧主题文件删除失败（不影响使用）：{ex.GetType().Name} {ex.Message}");
        }
    }
}
