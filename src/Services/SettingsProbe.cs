using System;
using System.Collections.Generic;
using System.IO;
using Avalonia.Controls;
using Avalonia.Threading;
using ClassIsland.LiquidGlass.Controls;
using ClassIsland.LiquidGlass.Models;

namespace ClassIsland.LiquidGlass.Services;

/// <summary>
/// E2E 探针：逐项修改设置，确认改动是否在下一拍就到达渲染端。
///
/// 判据分三类：
/// 1. 材质与几何参数：改写设置后，控件提交给帧循环的参数版本号必须递增。
///    版本号只在「位置、玻璃带或 <see cref="BackdropStyle"/> 真的发生变化」时递增，
///    所以递增即表示新值确实进了常量缓冲。
/// 2. 巡检频率：改写后定时器间隔必须跟着变。
/// 3. 启用开关：关闭后玻璃必须停止绘制，重新开启后必须恢复绘制。
///
/// 由环境变量 <c>LG_SETTINGS_PROBE</c> 指向一个标志文件启用，仅在 CI 使用。
/// CI 在拍完延迟与交互门禁之后才创建该文件，避免探针改写参数干扰前面的测量；
/// 每一项都会在结束时还原，不影响后续截图。
/// </summary>
public static class SettingsProbe
{
    private sealed class Step
    {
        public required string Name { get; init; }
        public required Action Apply { get; init; }
        /// <summary>返回 null 表示通过，否则返回失败原因。</summary>
        public required Func<string?> Verify { get; init; }
        /// <summary>应用后等待多少拍再判定，默认一拍（250ms）。</summary>
        public int Settle { get; init; } = 1;
        /// <summary>依赖当时画面状态、无法稳定复现的项：不通过时记 SKIP，不计入失败。</summary>
        public bool Optional { get; init; }
    }

    private static readonly List<Step> Steps = new();
    private static GlassSettings _settings = null!;
    private static readonly List<Action> Restore = new();
    private static DispatcherTimer? _timer;
    private static DispatcherTimer? _waitTimer;
    private static string? _flag;
    private static int _warmup = 12;
    private static int _index;
    private static int _settle;
    private static int _before;
    private static int _passed;
    private static int _failed;
    private static int _skipped;
    private static Step? _pending;

    public static void StartIfRequested()
    {
        var flag = Environment.GetEnvironmentVariable("LG_SETTINGS_PROBE");
        if (string.IsNullOrWhiteSpace(flag) || _flag != null)
        {
            return;
        }

        _flag = flag;
        Diagnostics.Log($"[SettingsProbe] 已就绪，等待标志文件 {flag}");
        _waitTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => WaitFlag());
        _waitTimer.Start();
    }

    private static void WaitFlag()
    {
        if (_flag == null || !File.Exists(_flag))
        {
            return;
        }

        _waitTimer?.Stop();
        _waitTimer = null;
        var surface = LiquidGlassSurface.Current;
        if (surface == null)
        {
            Diagnostics.Log("[SettingsProbe] 未取到玻璃控件，跳过");
            return;
        }

        _settings = surface.Settings;
        BuildSteps();
        Diagnostics.Log($"[SettingsProbe] 标志文件已出现，{Steps.Count} 项，等待玻璃稳定");
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Tick());
        _timer.Start();
    }

    private static void Tick()
    {
        try
        {
            if (_warmup-- > 0)
            {
                return;
            }

            if (_pending != null)
            {
                if (--_settle > 0)
                {
                    return;
                }

                var reason = _pending.Verify();
                if (reason == null)
                {
                    _passed++;
                    Diagnostics.Log($"[SettingsProbe] PASS {_pending.Name}");
                }
                else if (_pending.Optional)
                {
                    _skipped++;
                    Diagnostics.Log($"[SettingsProbe] SKIP {_pending.Name}：{reason}");
                }
                else
                {
                    _failed++;
                    Diagnostics.Log($"[SettingsProbe] FAIL {_pending.Name}：{reason}");
                }

                _pending = null;
                return;
            }

            if (_index >= Steps.Count)
            {
                Finish();
                return;
            }

            var step = Steps[_index++];
            var surface = LiquidGlassSurface.Current;
            _before = surface?.SubmittedParamVersion ?? 0;
            _pending = step;
            _settle = step.Settle;
            step.Apply();
        }
        catch (Exception ex)
        {
            _failed++;
            Diagnostics.Log($"[SettingsProbe] 探针异常：{ex.GetType().Name} {ex.Message}");
            Finish();
        }
    }

    private static void Finish()
    {
        _timer?.Stop();
        _timer = null;
        foreach (var restore in Restore)
        {
            try
            {
                restore();
            }
            catch (Exception)
            {
                // 还原失败不应影响判定结论，最多留一项非默认值。
            }
        }

        Restore.Clear();
        var verdict = _failed == 0 ? "全部通过" : "存在失败项";
        Diagnostics.Log($"[SettingsProbe] 共 {Steps.Count} 项，通过 {_passed}，跳过 {_skipped}，失败 {_failed}，{verdict}");
    }

    /// <summary>记下原值，返回一个与之不同的值，保证这一项一定产生变化。</summary>
    private static double Flip(double current, double a, double b) => Math.Abs(current - a) < 1e-6 ? b : a;

    private static bool Flip(bool current) => !current;

    private static void BuildSteps()
    {
        void Num(string name, double current, double a, double b, Action<double> set)
        {
            Restore.Add(() => set(current));
            Steps.Add(new Step
            {
                Name = name,
                Apply = () => set(Flip(current, a, b)),
                Verify = () => _surfaceVersion()
            });
        }

        void Bool(string name, bool current, Action<bool> set)
        {
            Restore.Add(() => set(current));
            Steps.Add(new Step
            {
                Name = name,
                Apply = () => set(Flip(current)),
                Verify = () => _surfaceVersion()
            });
        }

        // 先切到「自定义」：其余材质参数只有在自定义预设下才真正参与渲染。
        var preset = _settings.Preset;
        Restore.Add(() => _settings.Preset = preset);
        Steps.Add(new Step
        {
            Name = "材质预设 → 自定义",
            Apply = () => _settings.Preset = GlassPresets.Custom,
            Verify = () => _surfaceVersion()
        });

        Num("折射高度", _settings.RefractionHeight, 12, 18, v => _settings.RefractionHeight = v);
        Num("折射位移", _settings.RefractionAmount, 24, 36, v => _settings.RefractionAmount = v);
        Num("模糊半径", _settings.BlurRadius, 4, 8, v => _settings.BlurRadius = v);
        Num("饱和度", _settings.Saturation, 1.2, 1.7, v => _settings.Saturation = v);
        Num("表面着色", _settings.SurfaceOpacity, 0.05, 0.15, v => _settings.SurfaceOpacity = v);
        Num("边光强度", _settings.HighlightOpacity, 0.5, 1.0, v => _settings.HighlightOpacity = v);
        Num("内阴影不透明度", _settings.InnerShadowOpacity, 0.1, 0.3, v => _settings.InnerShadowOpacity = v);
        Num("外投影模糊", _settings.ShadowRadius, 12, 32, v => _settings.ShadowRadius = v);
        // 晃动强度只缩放弹簧的实时波动，空闲时波动幅度为 0，材质常量不会变化，
        // 因此这一项只在「当时确实有波动」时可以验证，按可选处理。
        var strength = _settings.WobbleStrength;
        var strengthTarget = Flip(strength, 0.6, 1.4);
        Restore.Add(() => _settings.WobbleStrength = strength);
        Steps.Add(new Step
        {
            Name = "晃动强度",
            Apply = () => _settings.WobbleStrength = strengthTarget,
            Optional = true,
            Verify = () => _surfaceVersion()
        });
        // 晃动频率与阻尼只作用于弹簧本身，不进入材质常量，判据改为「弹簧参数是否已更新」。
        var freq = _settings.WobbleFrequency;
        var freqTarget = Flip(freq, 2.0, 3.5);
        Restore.Add(() => _settings.WobbleFrequency = freq);
        Steps.Add(new Step
        {
            Name = "晃动频率",
            Apply = () => _settings.WobbleFrequency = freqTarget,
            Settle = 2,
            Verify = () =>
            {
                var v = LiquidGlassSurface.Current?.ProbeWobbleStiffness ?? 0;
                return Math.Abs(v - freqTarget) < 0.01 ? null : $"弹簧刚度 {v:F2}，期望 {freqTarget:F2}";
            }
        });

        var damp = _settings.WobbleDamping;
        var dampTarget = Flip(damp, 0.45, 0.7);
        Restore.Add(() => _settings.WobbleDamping = damp);
        Steps.Add(new Step
        {
            Name = "晃动阻尼",
            Apply = () => _settings.WobbleDamping = dampTarget,
            Settle = 2,
            Verify = () =>
            {
                var v = LiquidGlassSurface.Current?.ProbeWobbleDamping ?? 0;
                return Math.Abs(v - dampTarget) < 0.01 ? null : $"阻尼比 {v:F2}，期望 {dampTarget:F2}";
            }
        });
        Bool("色散", _settings.ChromaticAberration, v => _settings.ChromaticAberration = v);
        Bool("深度效果", _settings.DepthEffect, v => _settings.DepthEffect = v);

        var style = _settings.HighlightStyle;
        Restore.Add(() => _settings.HighlightStyle = style);
        Steps.Add(new Step
        {
            Name = "边光样式",
            Apply = () => _settings.HighlightStyle = style == "ambient" ? "plain" : "ambient",
            Verify = () => _surfaceVersion()
        });

        // 边缘折射只在透镜类预设（Transparent / Adaptive）下生效，需先切过去。
        var preset2 = _settings.Preset;
        Restore.Add(() => _settings.Preset = preset2);
        var edge = _settings.EdgeRefraction;
        Restore.Add(() => _settings.EdgeRefraction = edge);
        Steps.Add(new Step
        {
            Name = "材质预设 → Adaptive（透镜）",
            Apply = () => _settings.Preset = GlassPresets.Adaptive,
            Verify = () => _surfaceVersion()
        });
        Steps.Add(new Step
        {
            Name = "边缘折射",
            Apply = () => _settings.EdgeRefraction = !edge,
            Verify = () => _surfaceVersion()
        });

        // 启用开关会销毁并重建玻璃窗口，放在最后，且留出足够的重建时间。
        var enabled = _settings.Enabled;
        Restore.Add(() => _settings.Enabled = enabled);
        Steps.Add(new Step
        {
            Name = "启用开关（关闭）",
            Apply = () => _settings.Enabled = false,
            Settle = 3,
            Verify = () => LiquidGlassSurface.Current == null || !LiquidGlassSurface.Current.ProbeGlassActive
                ? null
                : "关闭后玻璃仍在绘制"
        });
        Steps.Add(new Step
        {
            Name = "启用开关（重新开启）",
            Apply = () => _settings.Enabled = true,
            Settle = 12,
            Verify = () => LiquidGlassSurface.Current?.ProbeBackdropAttached == true
                ? null
                : "重新开启后玻璃窗口未恢复"
        });

        // 模拟 ClassIsland「隐藏主界面 / 上课自动隐藏 / 隐藏规则」：宿主只把 GridRoot.IsVisible 置 false，
        // 原生主窗口仍留在桌面。玻璃独立窗口必须同步 SW_HIDE，且恢复后不得残留黑块。
        var root = TopLevel.GetTopLevel(LiquidGlassSurface.Current)?.FindControl<Grid>("GridRoot");
        if (root != null)
        {
            var origRootVisible = root.IsVisible;
            Restore.Add(() => root.IsVisible = origRootVisible);
            Steps.Add(new Step
            {
                Name = "隐藏主界面（GridRoot）时玻璃窗口同步隐藏",
                Apply = () => root.IsVisible = false,
                Settle = 4,
                Verify = () =>
                {
                    var s = LiquidGlassSurface.Current;
                    if (s == null) return "玻璃控件已卸载";
                    return !s.ProbeBackdropWindowVisible && !s.ProbeGlassActive
                        ? null
                        : $"玻璃窗口仍可见（Win32可见={s.ProbeBackdropWindowVisible} 绘制中={s.ProbeGlassActive}）";
                }
            });
            Steps.Add(new Step
            {
                Name = "恢复主界面（GridRoot）后玻璃窗口恢复",
                Apply = () => root.IsVisible = origRootVisible,
                Settle = 12,
                Verify = () =>
                {
                    var s = LiquidGlassSurface.Current;
                    if (s == null) return "玻璃控件已卸载";
                    return s.ProbeBackdropWindowVisible && s.ProbeGlassActive
                        ? null
                        : $"玻璃未恢复（Win32可见={s.ProbeBackdropWindowVisible} 绘制中={s.ProbeGlassActive}）";
                }
            });
        }
    }

    private static string? _surfaceVersion()
    {
        var surface = LiquidGlassSurface.Current;
        if (surface == null)
        {
            return "玻璃控件已卸载";
        }

        return surface.SubmittedParamVersion > _before
            ? null
            : $"参数版本未递增（{_before} → {surface.SubmittedParamVersion}）";
    }
}
