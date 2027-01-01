using ClassIsland.LiquidGlass.Views;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Models.Components;
using ClassIsland.LiquidGlass.Controls;
using ClassIsland.LiquidGlass.Models;
using ClassIsland.Shared;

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

        string? splitNavErr = null;
        Steps.Add(new Step
        {
            Name = "设置侧边栏分组「液态玻璃」与四个子页注册",
            Apply = () => { },
            Settle = 1,
            Verify = () =>
            {
                var regSvc = ClassIsland.Core.Services.Registry.SettingsWindowRegistryService.Registered;
                if (!ClassIsland.Core.Services.Registry.SettingsWindowRegistryService.Groups
                        .TryGetValue("classisland.liquidglass", out var grp))
                    return "未找到分组注册 classisland.liquidglass";
                if (grp.Name != "液态玻璃") return $"分组名称异常：{grp.Name}";
                var basic = regSvc.FirstOrDefault(x => x.Id == "classisland.liquidglass.settings");
                var advanced = regSvc.FirstOrDefault(x => x.Id == "classisland.liquidglass.advanced");
                var about = regSvc.FirstOrDefault(x => x.Id == "classisland.liquidglass.about");
                if (basic == null || basic.Name != "基本" || basic.GroupId != "classisland.liquidglass")
                    return "「基本」子页注册信息异常";
                if (advanced == null || advanced.Name != "高级" || advanced.GroupId != "classisland.liquidglass")
                    return "「高级」子页注册信息异常";
                if (about == null || about.Name != "关于" || about.GroupId != "classisland.liquidglass")
                    return "「关于」子页注册信息异常";
                var components = regSvc.FirstOrDefault(x => x.Id == "classisland.liquidglass.components");
                if (components == null || components.Name != "组件" || components.GroupId != "classisland.liquidglass")
                    return "「组件」子页注册信息异常";
                if (components.UnSelectedIconGlyph != "\uE06F")
                    return $"「组件」设置页图标不是宿主默认组件图标：{components.UnSelectedIconGlyph}";
                var ordered = regSvc.Where(x => x.GroupId == "classisland.liquidglass").Select(x => x.Name).ToList();
                var expected = new[] { "基本", "组件", "高级", "关于" };
                if (!ordered.SequenceEqual(expected))
                    return $"「液态玻璃」下拉子页顺序不符：[{string.Join(", ", ordered)}]";
                return null;
            }
        });
        Steps.Add(new Step
        {
            Name = "关于子页导航渲染（含 QQ 群号）与侧边栏下拉四项菜单",
            Apply = () =>
            {
                splitNavErr = null;
                try
                {
                    ClassIsland.Shared.IAppHost.GetService<ClassIsland.Core.Abstractions.Services.IUriNavigationService>()
                        .Navigate(new Uri("classisland://app/settings/classisland.liquidglass.about"));
                }
                catch (Exception ex) { splitNavErr = ex.Message; }
            },
            Settle = 8,
            Verify = () =>
            {
                if (splitNavErr != null) return "导航异常：" + splitNavErr;
                var lifetime = Avalonia.Application.Current?.ApplicationLifetime as
                    Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
                if (lifetime == null) return "非桌面生命周期，无法检查窗口";

                LiquidGlassAboutSettingsPage? aboutPage = null;
                foreach (var w in lifetime.Windows)
                {
                    aboutPage = w.GetVisualDescendants().OfType<LiquidGlassAboutSettingsPage>().FirstOrDefault();
                    if (aboutPage != null) break;
                }
                if (aboutPage == null) return "可视树中未找到关于页 LiquidGlassAboutSettingsPage";
                if (!aboutPage.ProbeHasIcon) return "关于页未加载到 icon.png";
                if (!aboutPage.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "1141985013"))
                    return "关于页未找到 QQ 交流群群号 1141985013";
                Diagnostics.Log($"[SettingsProbe] 关于页版本={aboutPage.ProbeVersion}");

                FluentAvalonia.UI.Controls.NavigationViewItem? parentItem = null;
                foreach (var w in lifetime.Windows)
                {
                    parentItem = w.GetVisualDescendants()
                        .OfType<FluentAvalonia.UI.Controls.NavigationViewItem>()
                        .FirstOrDefault(i => i.Content as string == "液态玻璃" && i.MenuItems.Count > 0);
                    if (parentItem != null) break;
                }
                if (parentItem == null) return "侧边栏中未找到带下拉的「液态玻璃」NavigationViewItem";
                var childNames = parentItem.MenuItems
                    .OfType<FluentAvalonia.UI.Controls.NavigationViewItem>()
                    .Select(x => x.Content as string).ToList();
                if (parentItem.MenuItems.Count != 4 || childNames.Count != 4
                    || childNames[0] != "基本" || childNames[1] != "组件"
                    || childNames[2] != "高级" || childNames[3] != "关于")
                    return $"下拉子菜单不符：共 {parentItem.MenuItems.Count} 项 [{string.Join(", ", childNames)}]";
                return null;
            }
        });
        Steps.Add(new Step
        {
            Name = "「组件」子页渲染行标题与液态玻璃设置项，并与行设置共用同一状态",
            Apply = () =>
            {
                splitNavErr = null;
                try
                {
                    ClassIsland.Shared.IAppHost.GetService<ClassIsland.Core.Abstractions.Services.IUriNavigationService>()
                        .Navigate(new Uri("classisland://app/settings/classisland.liquidglass.components"));
                }
                catch (Exception ex) { splitNavErr = ex.Message; }
            },
            Settle = 8,
            Verify = () =>
            {
                if (splitNavErr != null) return "导航异常：" + splitNavErr;
                var lifetime = Avalonia.Application.Current?.ApplicationLifetime as
                    Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
                if (lifetime == null) return "非桌面生命周期";

                LiquidGlassComponentsSettingsPage? page = null;
                foreach (var w in lifetime.Windows)
                {
                    page = w.GetVisualDescendants().OfType<LiquidGlassComponentsSettingsPage>().FirstOrDefault();
                    if (page != null) break;
                }
                if (page == null) return "切到「组件」子页后未在可视树中找到 LiquidGlassComponentsSettingsPage";

                var compSvc = ClassIsland.Shared.IAppHost.GetService<IComponentsService>();
                var lines = compSvc.CurrentComponents.Lines;
                if (lines.Count == 0) return "没有主界面行可验证";
                if (page.ProbeLineCount != lines.Count)
                    return $"「组件」页行数不符：页面={page.ProbeLineCount}，实际={lines.Count}";
                var titles = page.ProbeTitles;
                if (titles.Count == 0 || titles[0] != "主界面1")
                    return $"行标题异常：[{string.Join(", ", titles)}]";
                var combos = page.ProbeComboTexts;
                if (combos.Count != lines.Count || combos[0] != LineGlassStore.DisplayName(LineGlassStore.GetMode(lines, lines[0])))
                    return $"液态玻璃下拉未按当前状态回填：[{string.Join(", ", combos)}]";

                // 在组件页改下拉，应直接写入行设置共用的 LineGlassStore；再改回原值。
                var original = page.ProbeModeAt(0);
                var target = original == LineGlassMode.None ? LineGlassMode.Native : LineGlassMode.None;
                page.ProbeSelectAt(0, target);
                if (LineGlassStore.GetMode(lines, lines[0]) != target)
                    return "在「组件」页修改下拉后，行设置存储未同步";
                page.ProbeSelectAt(0, original);
                if (LineGlassStore.GetMode(lines, lines[0]) != original)
                    return "在「组件」页恢复下拉后，行设置存储未恢复";
                return null;
            }
        });
        Steps.Add(new Step
        {
            Name = "高级子页导航渲染（渲染路径对比表 + 下拉 + 日志入口）",
            Apply = () =>
            {
                splitNavErr = null;
                try
                {
                    ClassIsland.Shared.IAppHost.GetService<ClassIsland.Core.Abstractions.Services.IUriNavigationService>()
                        .Navigate(new Uri("classisland://app/settings/classisland.liquidglass.advanced"));
                }
                catch (Exception ex) { splitNavErr = ex.Message; }
            },
            Settle = 8,
            Verify = () =>
            {
                if (splitNavErr != null) return "导航异常：" + splitNavErr;
                var lifetime = Avalonia.Application.Current?.ApplicationLifetime as
                    Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
                if (lifetime == null) return "非桌面生命周期";
                bool found = lifetime.Windows.Any(w =>
                    w.GetVisualDescendants().OfType<LiquidGlassAdvancedSettingsPage>().Any());
                return found ? null : "切到高级子页后未在可视树中找到 LiquidGlassAdvancedSettingsPage";
            }
        });
        Steps.Add(new Step
        {
            Name = "切回基本设置页并正常显示",
            Apply = () =>
            {
                try
                {
                    ClassIsland.Shared.IAppHost.GetService<ClassIsland.Core.Abstractions.Services.IUriNavigationService>()
                        .Navigate(new Uri("classisland://app/settings/classisland.liquidglass.settings"));
                }
                catch (Exception ex) { splitNavErr = ex.Message; }
            },
            Settle = 8,
            Verify = () =>
            {
                var lifetime = Avalonia.Application.Current?.ApplicationLifetime as
                    Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
                if (lifetime == null) return "非桌面生命周期";
                bool found = lifetime.Windows.Any(w =>
                    w.GetVisualDescendants().OfType<LiquidGlassSettingsPage>().Any());
                return found ? null : "切回基本设置页后未在可视树中找到 LiquidGlassSettingsPage";
            }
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

        var weatherModeOrig = _settings.WeatherIconColorMode;
        Restore.Add(() => _settings.WeatherIconColorMode = weatherModeOrig);
        var weatherSelfResult = (string?)"not-run";
        Steps.Add(new Step
        {
            Name = "天气图标反色/跟随管线自检（Issue #11）",
            Apply = () =>
            {
                weatherSelfResult = LiquidGlassSurface.ProbeWeatherIconPipelineSelfTest();
            },
            Settle = 2,
            Verify = () => weatherSelfResult
        });
        var splitSelfResult = (string?)"not-run";
        Steps.Add(new Step
        {
            Name = "逐字反色宿主重写同文本自检",
            Apply = () => { splitSelfResult = LiquidGlassSurface.ProbeSplitStateResetSelfTest(); },
            Settle = 1,
            Verify = () => splitSelfResult
        });
        Steps.Add(new Step
        {
            Name = "天气图标颜色模式实时生效（Issue #11）",
            Apply = () =>
            {
                _settings.WeatherIconColorMode = weatherModeOrig == "default" ? "invert" : "default";
            },
            Settle = 2,
            Verify = () =>
            {
                var s = LiquidGlassSurface.Current;
                if (s == null) return "玻璃控件不存在";
                var mode = _settings.WeatherIconColorMode;
                var err = s.ProbeSyncAndVerifyWeatherIcons();
                if (err != null) return err;
                if (s.ProbeLastWeatherMode != mode) return $"天气图标模式未同步：{s.ProbeLastWeatherMode} != {mode}";
                _settings.WeatherIconColorMode = weatherModeOrig;
                s.SyncWeatherIconsProbeNow();
                return s.ProbeLastWeatherMode == weatherModeOrig ? null : "恢复默认天气配色失败";
            }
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

        // 单行隐藏（自动化/规则隐藏某一行）：临时加一行凑成双行，走真实的 MainWindowLine.IsVisible 变更，
        // 验证隐藏行玻璃带清零、提交给渲染端的总带数同步减少且剩余行玻璃照常显示，恢复后重新出现。
        var compSvc = IAppHost.TryGetService<IComponentsService>();
        if (compSvc != null)
        {
            var lines = compSvc.CurrentComponents.Lines;
            var seedChildId = lines.FirstOrDefault(l => l.Children.Count > 0)?.Children[0].Id
                ?? "df3f8295-21f6-482e-bada-fa0e5f14bb66";
            var addedLine = new MainWindowLineSettings
            {
                IsMainLine = false,
                Children =
                {
                    new ComponentSettings { Id = seedChildId }
                }
            };
            Control? targetContainer = null;
            Control? targetInnerLine = null;
            var origInnerVisible = true;
            int baselineTotalBands = 0;

            Restore.Add(() =>
            {
                if (targetInnerLine != null)
                {
                    targetInnerLine.IsVisible = origInnerVisible;
                }
                if (lines.Contains(addedLine))
                {
                    lines.Remove(addedLine);
                }
            });

            Steps.Add(new Step
            {
                Name = "多行主界面每行各自产生玻璃带（准备单行隐藏测试）",
                Apply = () =>
                {
                    if (!lines.Contains(addedLine))
                    {
                        lines.Add(addedLine);
                    }
                },
                Settle = 16,
                Verify = () =>
                {
                    var s = LiquidGlassSurface.Current;
                    if (s == null) return "玻璃控件已卸载";
                    targetContainer = s.ProbeRowContainers.FirstOrDefault(c => ReferenceEquals(c.DataContext, addedLine));
                    if (targetContainer == null) return "新增的测试行未生成行容器";
                    targetInnerLine = targetContainer.GetVisualDescendants()
                        .FirstOrDefault(v => v.GetType().Name == "MainWindowLine") as Control;
                    if (targetInnerLine == null) return "测试行内未找到 MainWindowLine 控件";
                    origInnerVisible = targetInnerLine.IsVisible;

                    var rowBands = s.ProbeRowMeasuredBands(targetContainer);
                    baselineTotalBands = s.ProbeExpectedTotalBands;
                    var otherRowsBands = s.ProbeRowContainers
                        .Where(c => !ReferenceEquals(c, targetContainer))
                        .Sum(s.ProbeRowMeasuredBands);
                    if (rowBands <= 0 || otherRowsBands <= 0)
                    {
                        return $"双行玻璃带未就绪（目标行带={rowBands} 其余行带={otherRowsBands}）";
                    }
                    return baselineTotalBands >= 2 ? null
                        : $"双行总玻璃带数异常：{baselineTotalBands}";
                }
            });

            Steps.Add(new Step
            {
                Name = "隐藏其中一行（MainWindowLine.IsVisible=false）时该行玻璃消失、其余行保留",
                Apply = () =>
                {
                    if (targetInnerLine != null)
                    {
                        targetInnerLine.IsVisible = false;
                    }
                },
                Settle = 10,
                Verify = () =>
                {
                    var s = LiquidGlassSurface.Current;
                    if (s == null || targetContainer == null) return "玻璃控件或目标行已失效";
                    if (targetInnerLine == null || targetInnerLine.IsVisible) return "目标行 IsVisible 未变为 false";
                    var rowBands = s.ProbeRowMeasuredBands(targetContainer);
                    var expectedTotal = s.ProbeExpectedTotalBands;
                    var committedBands = s.ProbeBackdropBandCount;
                    if (rowBands != 0)
                    {
                        return $"隐藏行仍测出 {rowBands} 条玻璃带";
                    }
                    if (expectedTotal <= 0)
                    {
                        return "剩余可见行玻璃带异常归零";
                    }
                    if (committedBands != expectedTotal)
                    {
                        return $"渲染端玻璃带未同步去掉隐藏行（渲染端={committedBands}，预期剩余={expectedTotal}，隐藏前={baselineTotalBands}）";
                    }
                    return s.ProbeBackdropWindowVisible && s.ProbeGlassActive
                        ? null
                        : $"其余行仍可见时玻璃窗口却不可见（Win32可见={s.ProbeBackdropWindowVisible} 绘制中={s.ProbeGlassActive}）";
                }
            });

            Steps.Add(new Step
            {
                Name = "恢复该行（MainWindowLine.IsVisible=true）后该行玻璃恢复",
                Apply = () =>
                {
                    if (targetInnerLine != null)
                    {
                        targetInnerLine.IsVisible = origInnerVisible;
                    }
                },
                Settle = 12,
                Verify = () =>
                {
                    var s = LiquidGlassSurface.Current;
                    if (s == null || targetContainer == null) return "玻璃控件或目标行已失效";
                    var rowBands = s.ProbeRowMeasuredBands(targetContainer);
                    var expectedTotal = s.ProbeExpectedTotalBands;
                    var committedBands = s.ProbeBackdropBandCount;
                    if (rowBands <= 0)
                    {
                        return "恢复后目标行仍无玻璃带";
                    }
                    if (committedBands != expectedTotal)
                    {
                        return $"恢复后渲染端玻璃带数不符（渲染端={committedBands}，预期={expectedTotal}）";
                    }
                    return s.ProbeBackdropWindowVisible && s.ProbeGlassActive
                        ? null
                        : "恢复后玻璃窗口未正常显示";
                }
            });
        }
        else
        {
            Steps.Add(new Step
            {
                Name = "单行隐藏测试前置条件（IComponentsService 可用）",
                Apply = () => { },
                Settle = 1,
                Verify = () => "未能从 IAppHost 获取 IComponentsService"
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
