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
        var handle = window?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;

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
                    ? new ScreenBackdropSource(handle, settings.ExcludeWindowFromCapture)
                    : new ProceduralBackdropSource();
            default:
                if (OperatingSystem.IsWindows())
                {
                    return new ScreenBackdropSource(handle, settings.ExcludeWindowFromCapture);
                }
                return new WallpaperBackdropSource();
        }
    }
}
