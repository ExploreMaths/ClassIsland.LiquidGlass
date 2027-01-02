using System;

namespace ClassIsland.LiquidGlass.Animation;

/// <summary>
/// 液态玻璃的弹性形变模拟，驱动主界面长度变化时的弹簧形变。
/// <para>
/// AndroidLiquidGlass 仅提供交互反馈用的欠阻尼 spring（<c>spring(dampingRatio, stiffness)</c>），
/// 不含「尺寸变化 → 液面晃动」逻辑，该层为本项目补充：
/// 玻璃几何尺寸不直接跟随布局，而作为二阶系统逼近目标尺寸，
/// 因此长度变化时玻璃先滞后（被拉伸），随后带一次过冲回弹，形成液面式摆动。
/// 同时将变化量转换为沿边缘传播、向内侧指数衰减的液面波（着色器中的 ripple）与扫光（glint）。
/// </para>
/// </summary>
internal sealed class LiquidWobble
{
    // 玻璃当前几何尺寸（DIP），由弹簧逼近 _targetWidth/_targetHeight。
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

    /// <summary>跟随刚度（Hz，换算为角频率）。数值越大，逼近布局尺寸越快。</summary>
    public double Stiffness { get; set; } = 2.5;

    /// <summary>阻尼比。0.4~0.6 会保留一次可见余摆，接近 iOS 液态玻璃的观感。</summary>
    public double Damping { get; set; } = 0.6;

    /// <summary>变长时玻璃超出目标尺寸的比例（0~1），即「撑开」幅度。</summary>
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

    /// <summary>玻璃当前绘制宽度（DIP）。与目标尺寸之间存在相位差，即产生弹簧形变。</summary>
    public double Width => Math.Max(1.0, double.IsFinite(_width) ? _width : 1.0);

    /// <summary>玻璃当前绘制高度（DIP）。</summary>
    public double Height => Math.Max(1.0, double.IsFinite(_height) ? _height : 1.0);

    public double RippleAmplitude => _rippleAmplitude;

    public double RipplePhase => _ripplePhase;

    /// <summary>液面波传播方向（单位向量）。</summary>
    public (double X, double Y) RippleDirection => (_angleX, _angleY);

    public double GlintPhase => _glintPhase;

    public double GlintAmplitude => _glintAmplitude;

    /// <summary>接收布局的新尺寸；变化量将激发液面波与扫光。</summary>
    public void SetTarget(double width, double height, double deltaTime)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height))
        {
            return;
        }

        if (!_initialized)
        {
            _width = _targetWidth = width;
            _height = _targetHeight = height;
            _initialized = true;
            return;
        }

        var dx = width - _targetWidth;
        var dy = height - _targetHeight;

        // 布局级尺寸跳变：弹簧按绝对比例逼近会使整块玻璃先压扁再带过冲弹回，
        // 视觉上表现为「瞬移半高、约 1 秒恢复」（Issue #1 Bug 1）。
        // 宽度方向需保留「被拉长」效果——组件突然出现时弹簧必须承接，故阈值放宽至
        // 缩放上限（0.6~1.6）之外才吸附；高度方向仍按 35% 吸附，因为增删行时岛屿会重新居中，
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

        // 液态玻璃的弹簧形变：几何尺寸不随布局跳变，而交由弹簧逼近新尺寸——
        // 逼近过程中先滞后，随后带一次过冲回弹，呈现液面特性而非刚体。
        // InflateGain > 0 时额外放大目标尺寸，作为可选的「撑开」效果。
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

        // 液面波沿变化量更大的方向传播（宽度变化时沿左右，高度变化时沿上下）。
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
        if (!_initialized || !double.IsFinite(dw) || !double.IsFinite(dh))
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

    /// <summary>
    /// 演示用：只把「当前几何」压到指定尺寸并清零速度，目标尺寸保持不变。
    /// 与 <see cref="Reset"/> 的区别在于不动目标值——Reset 会把目标一起改写，
    /// 下一次 SetTarget 看到的就是一个超过吸附阈值的巨大差值，直接吸附回布局宽度，
    /// 弹簧一步都走不出来（表现为「点了示例没有任何反应」）。
    /// </summary>
    public void SetCurrent(double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height))
        {
            return;
        }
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
        if (!double.IsFinite(deltaTime) || deltaTime <= 0 || !_initialized)
        {
            return;
        }

        var stiffness = double.IsFinite(Stiffness) ? Math.Clamp(Stiffness, 0.5, 12.0) : 2.5;
        var damping = double.IsFinite(Damping) ? Math.Clamp(Damping, 0.05, 2.0) : 0.6;
        var omega = 2.0 * Math.PI * stiffness;
        var k = omega * omega;
        var c = 2.0 * damping * omega;

        // 子步积分：定时器一拍可能有 16~60ms，而 2.5Hz 弹簧的角频率 ω≈15.7，
        // 用 60ms 直接积分会让半隐式欧拉一步就把形变走完（示例只闪一帧），
        // 表现成「点了示例没有任何反应」。按 ≤4ms 切子步后，回弹时长由弹簧本身决定。
        const double maxStep = 1.0 / 240.0;
        var remaining = deltaTime;
        while (remaining > 0)
        {
            var h = Math.Min(maxStep, remaining);
            remaining -= h;
            _widthVelocity += (k * (_targetWidth - _width) - c * _widthVelocity) * h;
            _heightVelocity += (k * (_targetHeight - _height) - c * _heightVelocity) * h;
            _width += _widthVelocity * h;
            _height += _heightVelocity * h;
        }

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

    /// <summary>直接重置（用于首帧、窗口重建与主题切换）。</summary>
    public void Reset(double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height))
        {
            width = double.IsFinite(_targetWidth) ? _targetWidth : 1.0;
            height = double.IsFinite(_targetHeight) ? _targetHeight : 1.0;
        }
        _width = _targetWidth = width;
        _height = _targetHeight = height;
        _widthVelocity = 0;
        _heightVelocity = 0;
        _rippleAmplitude = 0;
        _glintAmplitude = 0;
        _initialized = true;
    }
}
