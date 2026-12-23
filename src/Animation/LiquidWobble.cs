using System;

namespace ClassIsland.LiquidGlass.Animation;

/// <summary>
/// 液态玻璃的弹性形变模拟，驱动主界面长度变化时的“晃动”。
/// <para>
/// AndroidLiquidGlass 本身只有交互反馈用的欠阻尼 spring（<c>spring(dampingRatio, stiffness)</c>），
/// 没有「尺寸变化 → 液面晃动」的逻辑，这一层是本项目补上的：
/// 玻璃的几何尺寸不直接跟随布局，而是作为二阶系统去追赶目标尺寸，
/// 于是长度变化时玻璃先「慢半拍」（被拉伸），再带着一次过冲弹回，像水面一样晃两下。
/// 同时把变化量换成沿边缘传播、向内指数衰减的液面波（着色器里的 ripple）与扫光（glint）。
/// </para>
/// </summary>
internal sealed class LiquidWobble
{
    // 玻璃当前的几何尺寸（DIP），由弹簧追赶 _targetWidth/_targetHeight
    private double _width;
    private double _height;
    private double _targetWidth;
    private double _targetHeight;
    private double _widthVelocity;
    private double _heightVelocity;

    private double _rippleAmplitude;
    private double _ripplePhase;
    private double _glintPhase;
    private double _glintAmplitude;

    private double _angleX = 1.0;
    private double _angleY;

    private bool _initialized;

    /// <summary>跟随刚度（Hz，换算成角频率）。越大越快追上布局。</summary>
    public double Stiffness { get; set; } = 2.5;

    /// <summary>阻尼比。0.4~0.6 会留下一次可见的余摆，接近 iOS 液态玻璃的手感。</summary>
    public double Damping { get; set; } = 0.6;

    /// <summary>变长时玻璃先超出目标尺寸的比例（0~1），即“撑开”的幅度。</summary>
    public double InflateGain { get; set; } = 0.0;

    /// <summary>液面波的最大振幅（DIP）。</summary>
    public double RippleAmount { get; set; } = 1.0;

    /// <summary>高光扫光强度。</summary>
    public double GlintAmount { get; set; } = 1.0;

    public double RippleFrequency { get; set; } = 0.35;

    public double RippleDecay { get; set; } = 28.0;

    public bool IsIdle =>
        Math.Abs(_width - _targetWidth) < 0.05 && Math.Abs(_height - _targetHeight) < 0.05 &&
        Math.Abs(_widthVelocity) < 0.1 && Math.Abs(_heightVelocity) < 0.1 &&
        _rippleAmplitude < 0.005 && _glintAmplitude < 0.005;

    /// <summary>玻璃当前绘制宽度（DIP），与目标尺寸之间存在相位差，这就是「晃动」。</summary>
    public double Width => Math.Max(1.0, _width);

    /// <summary>玻璃当前绘制高度（DIP）。</summary>
    public double Height => Math.Max(1.0, _height);

    public double RippleAmplitude => _rippleAmplitude;

    public double RipplePhase => _ripplePhase;

    /// <summary>液面波传播方向（单位向量）。</summary>
    public (double X, double Y) RippleDirection => (_angleX, _angleY);

    public double GlintPhase => _glintPhase;

    public double GlintAmplitude => _glintAmplitude;

    /// <summary>通知布局的新尺寸；变化量会激发出液面波与扫光。</summary>
    public void SetTarget(double width, double height, double deltaTime)
    {
        if (!_initialized)
        {
            _width = _targetWidth = width;
            _height = _targetHeight = height;
            _initialized = true;
            return;
        }

        var dx = width - _targetWidth;
        var dy = height - _targetHeight;

        // 布局级尺寸跳变：弹簧按绝对比例追赶会把整块玻璃压扁再带过冲弹回，
        // 视觉上像「瞬移半高、1 秒恢复」（Issue #1 Bug 1）。
        // 宽度这一维要的就是「被拉长」——组件突然出现时弹簧必须接住，所以阈值放宽到
        // 缩放上限（0.6~1.6）之外才吸附；高度仍然按 35% 吸附，因为增删行时岛屿会重新居中，
        // 纵向弹簧会把玻璃画到行外面去。
        if (Math.Abs(dx) > Math.Max(60.0, _targetWidth * 0.6) ||
            Math.Abs(dy) > Math.Max(20.0, _targetHeight * 0.35))
        {
            Reset(width, height);
            return;
        }

        _targetWidth = width;
        _targetHeight = height;
        if (Math.Abs(dx) < 0.01 && Math.Abs(dy) < 0.01)
        {
            return;
        }

        // 液态玻璃的「晃」：几何尺寸不跟着布局一起跳变，而是交给弹簧去追新尺寸——
        // 追的过程里先慢半拍，再带着一次过冲弹回，跟手的是水面而不是刚体。
        // InflateGain > 0 时额外把目标放大一点，作为可选的“撑开”手感。
        if (InflateGain > 0)
        {
            _targetWidth += Math.Max(0.0, dx) * InflateGain;
            _targetHeight += Math.Max(0.0, dy) * InflateGain;
        }

        var magnitude = Math.Abs(dx) + Math.Abs(dy);
        _rippleAmplitude = Math.Min(_rippleAmplitude + Math.Min(5.0, magnitude * 0.18) * RippleAmount, 7.0);
        _glintAmplitude = Math.Min(_glintAmplitude + Math.Min(1.0, magnitude / 90.0) * GlintAmount, 1.2);
        _ripplePhase = 0.0;
        _glintPhase = 0.0;

        // 液面波沿变化更大的方向传播（宽度变了就从左右推、高度变了就从上下推）
        var dirX = Math.Abs(dx) >= Math.Abs(dy) ? Math.Sign(dx) : 0.0;
        var dirY = dirX == 0.0 ? Math.Sign(dy) : 0.0;
        if (dirX == 0.0 && dirY == 0.0)
        {
            dirX = 1.0;
        }
        _angleX = dirX == 0.0 ? 0.2 : dirX;
        _angleY = dirY == 0.0 ? 0.2 : dirY;
        var len = Math.Sqrt(_angleX * _angleX + _angleY * _angleY);
        _angleX /= len;
        _angleY /= len;
    }

    /// <summary>演示用：直接给玻璃几何一个位移冲量（不改变布局，也不改目标尺寸）。</summary>
    public void Impulse(double dw, double dh)
    {
        if (!_initialized)
        {
            return;
        }

        _width = Math.Max(1.0, _width + dw);
        _height = Math.Max(1.0, _height + dh);
        _widthVelocity = 0;
        _heightVelocity = 0;

        var magnitude = Math.Abs(dw) + Math.Abs(dh);
        _rippleAmplitude = Math.Min(5.0, magnitude * 0.18 * RippleAmount);
        _glintAmplitude = Math.Min(1.0, magnitude / 90.0 * GlintAmount);
        _ripplePhase = 0.0;
        _glintPhase = 0.0;

        var dirX = Math.Abs(dw) >= Math.Abs(dh) ? (dw >= 0 ? 1.0 : -1.0) : 0.0;
        var dirY = dirX == 0.0 ? (dh >= 0 ? 1.0 : -1.0) : 0.0;
        _angleX = dirX == 0.0 ? 0.2 : dirX;
        _angleY = dirY == 0.0 ? 0.2 : dirY;
        var len = Math.Sqrt(_angleX * _angleX + _angleY * _angleY);
        _angleX /= len;
        _angleY /= len;
    }

    /// <summary>只把当前几何放到指定尺寸，保留目标不动，让真实弹簧把它拉回去。</summary>
    public void SetCurrent(double width, double height)
    {
        _width = Math.Max(1.0, width);
        _height = Math.Max(1.0, height);
        _widthVelocity = 0;
        _heightVelocity = 0;
        _initialized = true;
        var magnitude = Math.Abs(_targetWidth - _width) + Math.Abs(_targetHeight - _height);
        _rippleAmplitude = Math.Min(5.0, magnitude * 0.18 * RippleAmount);
        _glintAmplitude = Math.Min(1.0, magnitude / 90.0 * GlintAmount);
        _ripplePhase = 0.0;
        _glintPhase = 0.0;
        _angleX = 1.0;
        _angleY = 0.2;
        var len = Math.Sqrt(_angleX * _angleX + _angleY * _angleY);
        _angleX /= len;
        _angleY /= len;
    }

    /// <summary>推进一个时间步（半隐式欧拉，稳定）。</summary>
    public void Step(double deltaTime)
    {
        if (deltaTime <= 0 || !_initialized)
        {
            return;
        }

        var omega = 2.0 * Math.PI * Stiffness;
        var k = omega * omega;
        var c = 2.0 * Damping * omega;

        _widthVelocity += (k * (_targetWidth - _width) - c * _widthVelocity) * deltaTime;
        _heightVelocity += (k * (_targetHeight - _height) - c * _heightVelocity) * deltaTime;
        _width += _widthVelocity * deltaTime;
        _height += _heightVelocity * deltaTime;

        // 液面波：振幅指数衰减，相位匀速前进
        _rippleAmplitude *= Math.Exp(-deltaTime / 0.22);
        _ripplePhase += deltaTime * 9.0;
        _glintPhase += deltaTime * 6.0;
        _glintAmplitude *= Math.Exp(-deltaTime / 0.35);

        if (_rippleAmplitude < 0.002)
        {
            _rippleAmplitude = 0.0;
        }
        if (_glintAmplitude < 0.005)
        {
            _glintAmplitude = 0.0;
        }
    }

    /// <summary>直接重置（首帧、窗口重建、切换主题时用）。</summary>
    public void Reset(double width, double height)
    {
        _width = _targetWidth = width;
        _height = _targetHeight = height;
        _widthVelocity = 0;
        _heightVelocity = 0;
        _rippleAmplitude = 0;
        _glintAmplitude = 0;
        _initialized = true;
    }
}
