using System;
using SkiaSharp;

namespace ClassIsland.LiquidGlass.Backdrop;

/// <summary>
/// 背景来源：把窗口后面的内容变成一张 SKImage，供折射着色器采样。
/// </summary>
internal interface IBackdropSource : IDisposable
{
    string Name { get; }

    /// <summary>是否提供实时（会随桌面变化）的背景。</summary>
    bool IsLive { get; }

    /// <summary>
    /// 抓取指定屏幕物理像素矩形。<paramref name="screenRect"/> 已经包含折射所需的额外边距。
    /// </summary>
    BackdropFrame? Capture(SKRectI screenRect, float renderScaling);
}
