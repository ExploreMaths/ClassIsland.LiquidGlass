using System.Drawing;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace ClassIsland.LiquidGlass.Rendering.Dcomp;

/// <summary>
/// DXGI Desktop Duplication 抓屏源。
/// <para>
/// 与旧路径（Magnification API）的区别：拿到的是一张屏幕大小的 GPU 纹理，
/// 不经过 CPU，可以直接在着色器里采样。代价是必须先解决「抓到自己」的问题——
/// 玻璃窗口用 <c>WDA_EXCLUDEFROMCAPTURE</c> 排除后，DD 里该区域是「背后的真实内容」而不是黑块
/// （tools/dcomp-probe 在真实 GPU 与 WARP 上都验证过）。
/// </para>
/// <para>
/// 踩坑记录：<c>AcquireNextFrame</c> 拿到的纹理必须在拷贝完成**之后**才能 <c>ReleaseFrame</c>，
/// 提前释放会导致后续读到整屏零帧。
/// </para>
/// </summary>
internal sealed class DesktopDuplicationCapture : IDisposable
{
    private readonly IDXGIFactory2 _factory;
    private IDXGIOutputDuplication? _duplication;
    private int _accessLostCount;

    private DesktopDuplicationCapture(ID3D11Device device, ID3D11DeviceContext context,
        IDXGIFactory2 factory, IDXGIOutputDuplication duplication, Rectangle outputRect)
    {
        Device = device;
        Context = context;
        _factory = factory;
        _duplication = duplication;
        OutputRect = outputRect;
    }

    public ID3D11Device Device { get; }

    public ID3D11DeviceContext Context { get; }

    /// <summary>被抓输出的桌面矩形（多显示器时是那一块，不是并集）。</summary>
    public Rectangle OutputRect { get; private set; }

    public static bool TryCreate(out DesktopDuplicationCapture? capture, out string error)
    {
        capture = null;
        error = string.Empty;

        ID3D11Device device;
        ID3D11DeviceContext context;
        var result = D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_0 }, out device, out context);
        if (result.Failure)
        {
            // runner 上是 Microsoft Basic Render Driver，硬件档拿不到时退回 WARP
            // （WARP 上 DComp 与 DD 都能跑，只是慢，CI 验证用得上）。
            result = D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_0 }, out device, out context);
            if (result.Failure)
            {
                error = "D3D11CreateDevice 失败：" + result;
                return false;
            }
        }

        try
        {
            var factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);

            // 不写死 adapter0/output0：多显示器时取覆盖虚拟桌面左上角、面积最大的那个输出。
            IDXGIOutputDuplication? best = null;
            var bestArea = -1;
            var bestRect = Rectangle.Empty;

            for (uint a = 0; a < 8; a++)
            {
                if (factory.EnumAdapters1(a, out var adapter).Failure || adapter == null) break;
                using (adapter)
                {
                    for (uint o = 0; o < 8; o++)
                    {
                        if (adapter.EnumOutputs(o, out var output).Failure || output == null) break;
                        using (output)
                        {
                            var r = output.Description.DesktopCoordinates;
                            var rect = new Rectangle((int)r.Left, (int)r.Top,
                                (int)(r.Right - r.Left), (int)(r.Bottom - r.Top));
                            if (rect.Width * rect.Height <= bestArea) continue;
                            try
                            {
                                using var output1 = output.QueryInterface<IDXGIOutput1>();
                                var dup = output1.DuplicateOutput(device);
                                best?.Dispose();
                                best = dup;
                                bestArea = rect.Width * rect.Height;
                                bestRect = rect;
                            }
                            catch
                            {
                                // 这个输出不支持 DD（虚拟输出常见），换下一个
                            }
                        }
                    }
                }
            }

            if (best == null)
            {
                error = "所有输出都不支持 Desktop Duplication";
                context.Dispose();
                device.Dispose();
                factory.Dispose();
                return false;
            }

            capture = new DesktopDuplicationCapture(device, context, factory, best, bestRect);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            context.Dispose();
            device.Dispose();
            return false;
        }
    }

    /// <summary>
    /// 取一帧。返回的纹理在 <see cref="Release"/> 之前有效，期间可以建 SRV 采样。
    /// </summary>
    /// <summary>桌面复制是否可用（不可用时帧循环应额外让出 CPU）。</summary>
    public bool Available => _duplication != null;

    /// <summary>外部（帧循环）触发的重建入口：锁屏/UAC/改分辨率掉线后由它拉回来。</summary>
    public void Rebuild() => Recreate();

    public bool TryAcquire(out ID3D11Texture2D? texture, out OutduplFrameInfo info, int timeoutMs = 0)
    {
        texture = null;
        info = default;
        if (_duplication == null)
        {
            // 重建失败后曾经直接返回、再也不尝试，桌面复制就永久死了。
            // 现在每隔 1 秒试一次，锁屏结束/分辨率改回来之后能自己恢复。
            if ((DateTime.UtcNow - _lastRebuildAttempt).TotalSeconds >= 1)
            {
                _lastRebuildAttempt = DateTime.UtcNow;
                Recreate();
            }

            if (_duplication == null) return false;
        }

        try
        {
            var result = _duplication.AcquireNextFrame((uint)Math.Max(0, timeoutMs), out info, out var resource);
            if (result.Failure || resource == null)
            {
                // WAIT_TIMEOUT 是常态（桌面没变化），不是错误
                return false;
            }

            texture = resource.QueryInterface<ID3D11Texture2D>();
            resource.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            // DXGI_ERROR_ACCESS_LOST：分辨率/会话切换，重建 duplication
            if (ex.Message.Contains("887A0001", StringComparison.OrdinalIgnoreCase) || _accessLostCount == 0)
            {
                _accessLostCount++;
                Recreate();
            }

            return false;
        }
    }

    /// <summary>必须与 <see cref="TryAcquire"/> 成对调用，且在用完纹理之后。</summary>
    public void Release()
    {
        try { _duplication?.ReleaseFrame(); } catch { }
    }

    private DateTime _lastRebuildAttempt;

    private void Recreate()
    {
        try
        {
            _duplication?.Dispose();
            _duplication = null;
            if (_factory.EnumAdapters1(0, out var adapter).Failure || adapter == null) return;
            using (adapter)
            {
                if (adapter.EnumOutputs(0, out var output).Failure || output == null) return;
                using (output)
                {
                    using var output1 = output.QueryInterface<IDXGIOutput1>();
                    _duplication = output1.DuplicateOutput(Device);
                    var r = output.Description.DesktopCoordinates;
                    OutputRect = new Rectangle((int)r.Left, (int)r.Top,
                        (int)(r.Right - r.Left), (int)(r.Bottom - r.Top));
                }
            }
        }
        catch
        {
            // 重建失败就留空，下一帧继续尝试
        }
    }

    public void Dispose()
    {
        _duplication?.Dispose();
        _factory.Dispose();
        Context.Dispose();
        Device.Dispose();
    }
}
