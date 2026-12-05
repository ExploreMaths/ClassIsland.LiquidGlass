using System;
using Avalonia.Controls;
using ClassIsland.LiquidGlass.Models;

namespace ClassIsland.LiquidGlass.Backdrop;

/// <summary>
/// 按设置与平台能力挑选背景来源：
/// 实时桌面 → 壁纸 → 程序化色场，逐级降级。
/// </summary>
internal static class BackdropSourceFactory
{
    public static IBackdropSource Create(GlassSettings settings, Window? window)
    {
        var mode = (settings.BackdropMode ?? "auto").Trim().ToLowerInvariant();

        switch (mode)
        {
            case "none":
                return new ProceduralBackdropSource();
            case "wallpaper":
                return new WallpaperBackdropSource();
            case "file":
                return new WallpaperBackdropSource(settings.BackdropImagePath);
            case "live":
                return OperatingSystem.IsWindows()
                    ? new MagnificationBackdropSource(window)
                    : new ProceduralBackdropSource();
            default:
                if (OperatingSystem.IsWindows())
                {
                    // Magnification API 按窗口过滤，岛对系统截图可见、对抓屏不可见，
                    // 不需要 SetWindowDisplayAffinity，也没有 BitBlt 回退（按需求明确移除）。
                    return new MagnificationBackdropSource(window);
                }
                return new WallpaperBackdropSource();
        }
    }
}
