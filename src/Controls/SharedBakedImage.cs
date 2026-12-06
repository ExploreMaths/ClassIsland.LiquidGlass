using System;
using System.Threading;
using SkiaSharp;

namespace ClassIsland.LiquidGlass.Controls;

/// <summary>
/// 烘焙图的引用计数外壳。
///
/// 为什么需要：烘焙图由 UI 线程产出并替换，但真正用它的是合成器的渲染线程——
/// <see cref="BakedGlassDrawOperation.Render"/> 里把 SKImage 交给 Skia 画。旧实现在替换时
/// 直接 Dispose，渲染线程手上还压着引用，于是 DrawImage 在已释放的位图上取像素，
/// 触发 sk_canvas_draw_image_rect 越界读，整个进程闪退（2026-12-03 实机事件 1000/1026）。
///
/// 规则：外壳创建时自带 1 个持有者引用（烘焙结果的所有者）；渲染线程每次画之前取一次租约，
/// 绘制操作 Dispose 时归还。引用数归零时才真正 Dispose 底下的 SKImage。
/// </summary>
internal sealed class SharedBakedImage
{
    private SKImage? _image;
    private int _refs = 1;

    public SharedBakedImage(SKImage image)
    {
        _image = image;
    }

    public int Width => _image?.Width ?? 0;

    public int Height => _image?.Height ?? 0;

    /// <summary>
    /// 取一份租约。返回 false 表示这张图已经彻底释放，调用方必须放弃绘制。
    /// 先把引用数加上再读图：只要加成功，Release 就不可能把引用数减到 0，指针一定还有效。
    /// </summary>
    public bool TryAcquire(out SKImage? image)
    {
        image = null;
        if (Interlocked.Increment(ref _refs) <= 1)
        {
            // 已经走过一次归零释放，加回一份并放弃。
            Interlocked.Decrement(ref _refs);
            return false;
        }

        image = Volatile.Read(ref _image);
        return image != null;
    }

    /// <summary>归还一份引用；最后一份归还时才释放底下的位图。</summary>
    public void Release()
    {
        if (Interlocked.Decrement(ref _refs) == 0)
        {
            Interlocked.Exchange(ref _image, null)?.Dispose();
        }
    }
}
