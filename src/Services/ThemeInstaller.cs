using System;
using System.IO;
using ClassIsland.Core;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>
/// 把随插件附带的 XAML 主题包安装到用户的主题目录，并在需要时启用它。
/// 主题包只负责把主界面行背景设为透明并把圆角/间距让给玻璃层，
/// 真正的材质绘制由插件完成（纯 XAML 无法承载 RuntimeEffect）。
/// </summary>
internal static class ThemeInstaller
{
    public const string ThemeId = "classisland.liquidglass";

    private const string ThemeFolderName = "classisland.liquidglass";

    /// <summary>把插件输出目录里的 Theme 文件夹复制到 AppConfig/Themes。</summary>
    public static void Install()
    {
        try
        {
            var source = Path.Combine(AppContext.BaseDirectory, "Theme", ThemeFolderName);
            if (!Directory.Exists(source))
            {
                return;
            }

            var target = Path.Combine(CommonDirectories.AppConfigPath, "Themes", ThemeFolderName);
            Directory.CreateDirectory(target);

            foreach (var file in Directory.EnumerateFiles(source))
            {
                var dest = Path.Combine(target, Path.GetFileName(file));
                File.Copy(file, dest, overwrite: true);
            }
        }
        catch (Exception)
        {
            // 主题安装失败不影响玻璃绘制（插件自身也会把行背景设为透明）
        }
    }

    /// <summary>启用主题并重载主题样式。</summary>
    public static void Enable()
    {
        try
        {
            var service = ClassIsland.Shared.IAppHost.TryGetService<ClassIsland.Core.Abstractions.Services.IXamlThemeService>();
            if (service == null)
            {
                return;
            }

            // 先把刚复制进去的主题目录扫进 Themes，否则 LoadAllThemes 找不到它。
            service.LoadThemeSource();

            if (!service.EnabledThemes.Contains(ThemeId))
            {
                service.EnabledThemes.Add(ThemeId);
            }

            service.LoadAllThemes();
        }
        catch (Exception)
        {
            // ignored
        }
    }
}
