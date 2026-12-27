using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Controls;
using ClassIsland.LiquidGlass.Controls;
using ClassIsland.LiquidGlass.Models;
using FluentAvalonia.UI.Controls;

namespace ClassIsland.LiquidGlass.Views;

/// <summary>
/// 液态玻璃设置页。排版对齐 ClassIsland 官方设置页：
/// 分组小标题用 <see cref="IconText"/>，每一项是 FluentAvalonia 的 <see cref="SettingsExpander"/>
/// （Header + Description + 右侧 Footer 控件），一个分组里有多条时用 <see cref="SettingsExpanderItem"/>。
/// 界面仍然全部用代码构建，不引入 XAML 文件。
/// </summary>
[SettingsPageInfo("classisland.liquidglass.settings", "液态玻璃", "\uEE69", "\uEE69")]
public class LiquidGlassSettingsPage : SettingsPageBase
{
    private readonly GlassSettings _settings;

    private bool _syncingRenderPath;
    private bool _renderPathDialogOpen;

    /// <summary>上一次读到的心跳值：只比较「有没有变化」，避免把陈旧的计数当成在线。</summary>
    private uint _lastReaderTick;

    private static readonly string[] PresetKeys =
    {
        GlassPresets.Transparent, GlassPresets.Surface, GlassPresets.Adaptive,
        GlassPresets.AdaptiveFull, GlassPresets.Custom
    };

    private static readonly string[] PresetLabels =
    {
        "Transparent（全透明）",
        "Surface（磨砂）",
        "Adaptive（文本自适应）",
        "Adaptive Full（文本 + 背景全自适应）",
        "自定义"
    };

    public LiquidGlassSettingsPage(GlassSettings settings)
    {
        _settings = settings;
        Rebuild();
    }

    /// <summary>按当前设置重建页面内容，恢复默认值后用它刷新全部控件。</summary>
    private void Rebuild()
    {
        // 边距与间距交由宿主的 settings-container 样式统一处理，避免覆盖其内边距。
        var panel = new StackPanel();
        panel.Classes.Add("settings-container");
        panel.Classes.Add("animated-intro");

        // ── 黄色提醒：ClassIsland 开启「阻止截图」会让玻璃背景变黑 ──
        // 常驻在设置页最上面，右侧按钮直接跳到「设置 → 窗口 → 阻止截图」。
        panel.Children.Add(CaptureBlockingNotice());

        // ── 材质 ────────────────────────────────────────────────
        panel.Children.Add(Group("材质", "\uEA2F"));

        var presetBox = new ComboBox
        {
            ItemsSource = PresetLabels,
            SelectedIndex = Math.Max(0, Array.IndexOf(PresetKeys, NormalizePreset(_settings.Preset))),
            Width = 280,
            VerticalAlignment = VerticalAlignment.Center
        };

        var presetRow = Row("材质预设", GlassPresets.Describe(_settings.Preset), "\uE929", presetBox);
        panel.Children.Add(presetRow);

        // 透镜类预设（Transparent / Adaptive）专属：折射为总开关；折射开启后显示
        // 「边缘反射」（深度分量依附于折射位移）与「边缘彩色」（色散采样折射位移）。
        var edgeRefractionRow = ToggleRow("边缘折射",
            "玻璃边缘的光线弯折（背景在边缘向内偏移）。关闭后边缘完全直通。仅 Transparent / Adaptive 预设生效。",
            "\uF4D1",
            v => _settings.EdgeRefraction = v, _settings.EdgeRefraction);
        var edgeReflectionRow = ToggleRow("边缘反射",
            "在折射上叠加向心深度分量（凸起厚度感、高光聚集）。仅在「边缘折射」开启时生效。",
            "\uEA84",
            v => _settings.EdgeReflection = v, _settings.EdgeReflection);
        var edgeChromaticRow = ToggleRow("边缘彩色",
            "在边缘折射上叠加色散彩虹纹。仅在「边缘折射」开启时生效。",
            "\uE51E",
            v => _settings.EdgeChromatic = v, _settings.EdgeChromatic);
        panel.Children.Add(edgeRefractionRow);
        panel.Children.Add(edgeReflectionRow);
        panel.Children.Add(edgeChromaticRow);

        // 变色过渡：只在对应自适应生效时出现。文本自适应属于 Adaptive 及以上，
        // 背景自适应只有 Adaptive Full 打开，因此两行的显隐条件不同。
        var textTransitionBox = Choice(
            new[] { "instant", "smooth" },
            new[] { "立即切换", "平滑过渡" },
            v => _settings.AdaptiveTextTransition = v,
            _settings.AdaptiveTextTransition);
        var textTransitionRow = Row("文本变色",
            "背景明暗变化时文本颜色的切换方式。立即切换为判定当拍换色；平滑过渡为随亮度渐变后再换色。仅在文本自适应生效时可用。",
            "\uE929",
            textTransitionBox);
        panel.Children.Add(textTransitionRow);

        var backgroundTransitionBox = Choice(
            new[] { "instant", "smooth" },
            new[] { "立即切换", "平滑过渡" },
            v => _settings.AdaptiveBackgroundTransition = v,
            _settings.AdaptiveBackgroundTransition);
        var backgroundTransitionRow = Row("背景变色",
            "玻璃明暗随背景变化的方式。立即切换为当拍映射；平滑过渡为随亮度渐变。仅在「Adaptive Full」预设下可用。",
            "\uEA84",
            backgroundTransitionBox);
        panel.Children.Add(backgroundTransitionRow);

        var customSection = BuildCustomSection();
        panel.Children.Add(customSection);

        // ── 弹簧 ────────────────────────────────────────────────
        panel.Children.Add(Group("弹簧", "\uE099"));

        var springToggleRow = ToggleRow("弹簧",
            "行宽变化时玻璃沿宽度方向形变并回弹，形成液面波动。关闭后玻璃宽度即时贴合布局，不产生形变与余摆。",
            "\uE099",
            v => _settings.WobbleEnabled = v, _settings.WobbleEnabled);

        var springExampleRow = Row("触发弹簧示例",
            "把主界面收窄到最窄，再展开回当前宽度，用于观察形变与回弹。",
            "\uEDB9",
            SpringPreviewButton());
        springExampleRow.IsVisible = _settings.WobbleEnabled;

        _settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(GlassSettings.WobbleEnabled))
            {
                springExampleRow.IsVisible = _settings.WobbleEnabled;
            }
        };

        panel.Children.Add(springToggleRow);
        panel.Children.Add(springExampleRow);

        void SyncPresetUi()
        {
            presetRow.Description = GlassPresets.Describe(_settings.Preset);
            customSection.IsVisible = _settings.Preset == GlassPresets.Custom;
            var lens = _settings.IsLensPreset;
            edgeRefractionRow.IsVisible = lens;
            edgeReflectionRow.IsVisible = lens && _settings.EdgeRefraction;
            edgeChromaticRow.IsVisible = lens && _settings.EdgeRefraction;
            textTransitionRow.IsVisible = _settings.ActiveAdaptiveForeground;
            backgroundTransitionRow.IsVisible = _settings.ActiveAdaptiveBackground;
        }

        presetBox.SelectionChanged += (_, _) =>
        {
            var index = presetBox.SelectedIndex;
            if (index < 0 || index >= PresetKeys.Length)
            {
                return;
            }

            _settings.Preset = PresetKeys[index];
            SyncPresetUi();
        };

        // 「边缘折射/反射」开关变化时联动「边缘彩色」的可见性（预设变化由上方 SelectionChanged 处理）。
        _settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(GlassSettings.EdgeReflection) or nameof(GlassSettings.EdgeRefraction))
            {
                SyncPresetUi();
            }
        };

        // ── 背景 ────────────────────────────────────────────────
        // 2.x 只有一条背景来源（桌面复制），且抓取节拍由内部策略决定，
        // 该分组已没有可调项，故整体移除，不留空标题。

        // 2.x 只有一条背景来源：桌面复制（Desktop Duplication）。旧的 wallpaper / none / auto
        // 分支属于 1.x 的放大镜抓屏路径，随该路径一并移除，因此不再提供该选项。

        // 「巡检频率」不再提供：2.x 的巡检间隔由内部策略决定（自适应前景 100ms，其余 250ms），
        // 画面本身随合成器节拍上屏，该值改不动任何可见行为。

        // ── 行为 ────────────────────────────────────────────────
        panel.Children.Add(Group("行为", "\uEC34"));

        // 「截屏时排除本窗口」不再提供：2.x 用桌面复制抓屏，玻璃窗口与宿主窗口必须始终排除出捕获，
        // 否则桌面复制会把玻璃自身抓回去，形成层层反馈的糊图。该开关在 2.x 无法生效，故移除。

        panel.Children.Add(ToggleRow("透明化主界面行背景",
            "由插件直接清除主界面行的底色，无需依赖主题包即可呈现玻璃效果。",
            "\uF37D",
            v => _settings.ForceTransparentBackground = v, _settings.ForceTransparentBackground));

        panel.Children.Add(Row("诊断日志",
            "记录窗口排除、抓取失败与背景变化。显示异常时请附上此文件。",
            "\uE74F",
            LogButton()));

        panel.Children.Add(Row("把日志传到云端",
            "选择日期范围上传，返回短链接，凭链接可在任意设备下载。上传后文件对持有链接者可见。",
            "\uE898",
            ShareLogButton()));

        // ── 渲染路径 ────────────────────────────────────────────
        panel.Children.Add(Group("渲染路径", "\uEC34"));

        var renderPathBox = new ComboBox
        {
            Name = "DwmRenderPathBox",
            Width = 190,
            ItemsSource = new[] { "插件自绘（DComp）", "DWM 合成器（注入）" },
            SelectedIndex = _settings.DwmComposite ? 1 : 0,
            VerticalAlignment = VerticalAlignment.Center
        };

        void SyncRenderPathSelection(int idx)
        {
            _syncingRenderPath = true;
            renderPathBox.SelectedIndex = idx;
            _syncingRenderPath = false;
        }

        async Task PromptDwmPathAsync()
        {
            if (_renderPathDialogOpen) return;
            _renderPathDialogOpen = true;
            try
            {
                SyncRenderPathSelection(_settings.DwmComposite ? 1 : 0);
                var owner = TopLevel.GetTopLevel(this) as Window;
                var win = new DwmInjectionCheckWindow(_settings);
                var confirmed = await win.OpenForSelectionAsync(owner);
                if (confirmed && win.LastReport != null && win.LastReport.CoreSupported)
                {
                    _settings.DwmComposite = true;
                    SyncRenderPathSelection(1);
                    RefreshDwmStatus();
                    if (win.LastReport.HookConfigReady)
                    {
                        // 已通过检测且符号配置就绪：立即触发一次载荷注入，避免等 90 秒心跳宽限回退。
                        if (!InjectPayload())
                        {
                            ShowTip(renderPathBox, "已启用 DWM 路径，但自动注入未能启动（可能取消了管理员授权）。请点下方「注入」重试。");
                        }
                    }
                    else
                    {
                        ShowTip(renderPathBox, "已启用 DWM 路径，但当前缺少挂钩符号配置（dwm-hook-probe.txt），玻璃可能暂时不显示。请先点下方「注入」或生成匹配本机系统的符号配置。");
                    }
                }
                else
                {
                    SyncRenderPathSelection(_settings.DwmComposite ? 1 : 0);
                }
            }
            catch (Exception ex)
            {
                Diagnostics.Log("[DwmCheck] 弹窗异常：" + ex.GetType().Name + " " + ex.Message);
                SyncRenderPathSelection(_settings.DwmComposite ? 1 : 0);
            }
            finally
            {
                _renderPathDialogOpen = false;
            }
        }

        panel.Children.Add(Row("渲染路径",
            "默认由插件自绘（DComp）；DWM 路径由系统合成器 dwm.exe 绘制玻璃。" +
            "选择 DWM 时先检测本机是否支持注入，确认通过后才切换。",
            "\uEC34", renderPathBox));

        // 登录自动注入：一次授权换长期免手动，覆盖重启与注销。
        var autoInjectRow = Row("随登录自动注入",
            "注册一个登录时以最高权限运行的计划任务，由它再次注入载荷。适合经常重启或注销的场景；" +
            "dwm 自行崩溃重启不会触发；若载荷离线，可在下方「合成器载荷状态」点「重试注入」。",
            "\uE161", Toggle(enable =>
            {
                _settings.AutoInjectPayload = enable;
                SetAutoInject(enable);
            }, _settings.AutoInjectPayload));
        autoInjectRow.IsVisible = _settings.DwmComposite;
        panel.Children.Add(autoInjectRow);

        // 载荷心跳：开关打开却看不到玻璃时，这一行能区分「载荷没跑」与「载荷在跑但画错了」。
        // 手动注入只在离线时提供「重试注入」入口；在线时不显示注入按钮，避免用户手动反复注入。
        var dwmStatus = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var retryInjectBtn = new Button
        {
            Name = "DwmRetryInjectBtn",
            Content = "重试注入",
            FontSize = 12,
            Height = 28,
            Padding = new Thickness(12, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
            IsEnabled = false
        };
        var statusRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children = { dwmStatus, retryInjectBtn }
        };
        var dwmStatusRow = Row("合成器载荷状态", "载荷每帧递增一次帧计数；连续两次取到不同的非零值即视为在线。仅当离线时显示「重试注入」。",
            "\uE7F4", statusRight);
        panel.Children.Add(dwmStatusRow);

        bool retryInjectRunning = false;
        void RefreshDwmStatus()
        {
            var showDwm = _settings.DwmComposite;
            dwmStatusRow.IsVisible = showDwm;
            autoInjectRow.IsVisible = showDwm;
            if (!showDwm)
            {
                retryInjectBtn.IsVisible = false;
                return;
            }

            var tick = ClassIsland.LiquidGlass.Services.DwmParamsWriter.ReadReaderTick();
            var online = tick != 0 && tick != _lastReaderTick;
            _lastReaderTick = tick;
            dwmStatus.Text = online ? "在线" : "离线（载荷未注入或已退出）";
            dwmStatus.Foreground = online ? Brushes.ForestGreen : Brushes.IndianRed;
            if (online)
            {
                retryInjectRunning = false;
                retryInjectBtn.IsVisible = false;
                retryInjectBtn.IsEnabled = false;
            }
            else
            {
                retryInjectBtn.IsVisible = true;
                retryInjectBtn.IsEnabled = !retryInjectRunning;
            }
        }

        retryInjectBtn.Click += async (_, _) =>
        {
            if (retryInjectRunning || !_settings.DwmComposite) return;
            retryInjectRunning = true;
            retryInjectBtn.IsEnabled = false; // 点击瞬间锁死：本次重试结束前不可再次点击
            retryInjectBtn.Content = "注入中…";
            try
            {
                var p = StartInjectProcess();
                if (p != null)
                {
                    using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(60));
                    try { await p.WaitForExitAsync(cts.Token); }
                    catch (OperationCanceledException) { Diagnostics.Log("[DWM] 重试注入脚本 60 秒未退出，先恢复按钮状态"); }
                    catch { }
                    finally { p.Dispose(); }
                }
                // 给载荷留出加载与出帧时间，最多观察 8 秒心跳。
                for (int i = 0; i < 8; i++)
                {
                    await Task.Delay(1000);
                    RefreshDwmStatus();
                    if (!retryInjectBtn.IsVisible) break; // 已上线，按钮隐藏
                }
            }
            catch (Exception ex)
            {
                Diagnostics.Log("[DWM] 重试注入异常：" + ex.GetType().Name + " " + ex.Message);
            }
            finally
            {
                retryInjectRunning = false;
                retryInjectBtn.Content = "重试注入";
                RefreshDwmStatus();
                retryInjectBtn.IsEnabled = retryInjectBtn.IsVisible && !retryInjectRunning;
            }
        };

        var statusTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) => RefreshDwmStatus());
        DetachedFromVisualTree += (_, _) => statusTimer.Stop();
        RefreshDwmStatus();
        statusTimer.Start();

        renderPathBox.SelectionChanged += (_, _) =>
        {
            if (_syncingRenderPath) return;
            var idx = renderPathBox.SelectedIndex;
            if (idx == 1 && !_settings.DwmComposite)
            {
                // 未通过检测前不改设置：先把下拉框退回原选项，弹窗确认后再正式切换。
                SyncRenderPathSelection(0);
                _ = PromptDwmPathAsync();
            }
            else if (idx == 0 && _settings.DwmComposite)
            {
                _settings.DwmComposite = false;
                SyncRenderPathSelection(0);
                RefreshDwmStatus();
            }
        };

        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = panel
        };

        SyncPresetUi();
    }

    private static string NormalizePreset(string? preset)
    {
        var p = preset?.Trim().ToLowerInvariant();
        if (p is "adaptive-full" or "adaptive_full")
        {
            p = GlassPresets.AdaptiveFull;
        }

        return p != null && GlassPresets.IsKnown(p) ? p : GlassPresets.Custom;
    }

    /// <summary>自定义材质参数：一整组卡片，只有预设选「自定义」时出现。</summary>
    private Control BuildCustomSection()
    {
        var expander = new SettingsExpander
        {
            Header = "自定义材质",
            Description = "以下参数仅在预设为「自定义」时参与渲染计算。",
            IconSource = new FluentIconSource("\uEC4A"),
            IsExpanded = true,
            IsVisible = false,
            Margin = new Thickness(0, 4, 0, 0)
        };

        expander.Items.Add(Item("折射高度", "边缘向内弯折区域的宽度（dp），取值应小于行的圆角半径。",
            SliderRow(2, 32, 0.5, v => _settings.RefractionHeight = v, _settings.RefractionHeight)));
        expander.Items.Add(Item("折射位移", "边缘处的横向位移量（dp），数值越大弯折越明显。",
            SliderRow(2, 64, 1, v => _settings.RefractionAmount = v, _settings.RefractionAmount)));
        expander.Items.Add(Item("模糊半径", "背景模糊半径（dp）。取值为 0 时完全透明，数值越大越接近磨砂。",
            SliderRow(0, 24, 0.5, v => _settings.BlurRadius = v, _settings.BlurRadius)));
        expander.Items.Add(Item("饱和度", "背景饱和度，上游 vibrancy 实现取值为 1.5。",
            SliderRow(0.8, 2.5, 0.05, v => _settings.Saturation = v, _settings.Saturation)));
        expander.Items.Add(Item("表面着色", "在玻璃层内叠加一层白色，用于提升文字可读性。",
            SliderRow(0, 1, 0.01, v => _settings.SurfaceOpacity = v, _settings.SurfaceOpacity)));
        expander.Items.Add(Item("边光样式", "对应上游 HighlightStyle：方向边光为 45° 对称高光，环境光沿边缘均匀发亮，纯色边光不带光照。",
            Choice(new[] { "default", "ambient", "plain" }, new[] { "方向边光", "环境光", "纯色边光" },
                v => _settings.HighlightStyle = v, _settings.HighlightStyle)));
        expander.Items.Add(Item("边光强度", "沿 45° 方向的高光强度，等同上游 Highlight.alpha，1 为上游默认值。",
            SliderRow(0, 1, 0.01, v => _settings.HighlightOpacity = v, _settings.HighlightOpacity)));
        expander.Items.Add(Item("内阴影不透明度", "玻璃内侧暗边的强度，用于强化磨砂质感。",
            SliderRow(0, 0.6, 0.01, v => _settings.InnerShadowOpacity = v, _settings.InnerShadowOpacity)));
        expander.Items.Add(Item("外投影模糊", "玻璃下方投影的模糊半径（dp），取值为 0 时不绘制投影。",
            SliderRow(0, 48, 1, v => _settings.ShadowRadius = v, _settings.ShadowRadius)));
        expander.Items.Add(Item("晃动强度", "行宽变化时液面波的幅度。",
            SliderRow(0, 2, 0.05, v => _settings.WobbleStrength = v, _settings.WobbleStrength)));
        expander.Items.Add(Item("晃动频率", "弹簧刚度（Hz）。",
            SliderRow(1, 9, 0.1, v => _settings.WobbleFrequency = v, _settings.WobbleFrequency)));
        expander.Items.Add(Item("晃动阻尼", "阻尼比。取值 0.4~0.6 时可保留一次可见的余摆。",
            SliderRow(0.05, 0.9, 0.01, v => _settings.WobbleDamping = v, _settings.WobbleDamping)));
        // 渲染倍率两项属于 1.x 的烘焙路径：旧实现先把玻璃烘成位图再按倍率缩放，
        // 2.x 直接在屏幕物理像素上合成，倍率恒为 1:1，没有可调空间，故移除。

        expander.Items.Add(Item("色散（彩虹边）", "启用 7 次采样色散，四角强度最高，沿坐标轴方向为零。",
            Toggle(v => _settings.ChromaticAberration = v, _settings.ChromaticAberration)));
        expander.Items.Add(Item("深度效果", "在折射中叠加向心分量，使玻璃呈现更明显的厚度感。",
            Toggle(v => _settings.DepthEffect = v, _settings.DepthEffect)));
        expander.Items.Add(Item("文字颜色随背景自适应", "背景偏亮时使用黑色文字，偏暗时使用白色文字。接近黑色时直接取纯白，不经过灰色中间态。",
            Toggle(v => _settings.AdaptiveForeground = v, _settings.AdaptiveForeground)));

        expander.Items.Add(Item("恢复默认设置", "将以上参数全部恢复为初始值，预设保持不变。",
            RestoreDefaultsButton()));

        return expander;
    }

    /// <summary>
    /// 注册或移除登录自动注入的计划任务。脚本自带提权逻辑，这里直接用 runas 启动，
    /// 避免脚本再重启一次；用户取消 UAC 时保持原状，具体原因见 %TEMP%\dwm-auto-inject.log。
    /// </summary>
    private static void SetAutoInject(bool enable)
    {
        var dir = Path.GetDirectoryName(typeof(LiquidGlassSettingsPage).Assembly.Location);
        if (string.IsNullOrEmpty(dir)) return;

        var script = Path.Combine(dir, "dwm", "auto-inject.ps1");
        var dll = Path.Combine(dir, "dwm", "dwm_pass.dll");
        if (!File.Exists(script)) return;

        var arguments = enable
            ? $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Dll \"{dll}\""
            : $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Remove";

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas"
            });
        }
        catch (Exception)
        {
            // 取消 UAC 或找不到 PowerShell 时静默返回。
        }
    }

    /// <summary>
    /// 把 dwm 子目录里的载荷注入 dwm.exe。通过 runas 直接以管理员启动 Windows PowerShell 5.1，
    /// 并带 -NoSelfElevate 避免脚本二次提权丢失参数；脚本必须带 UTF-8 BOM 才能被 5.1 正确解析中文。
    /// </summary>
    private static DateTime _lastInjectScriptUtc = DateTime.MinValue;

    private static bool IsPayloadModuleLoadedInDwm()
    {
        try
        {
            foreach (var proc in Process.GetProcessesByName("dwm"))
            {
                try
                {
                    foreach (ProcessModule m in proc.Modules)
                    {
                        if (string.Equals(m.ModuleName, "dwm_pass.dll", StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
                catch { /* 权限不足时交给提权的 dwm-spike.ps1 做权威检查 */ }
                finally { proc.Dispose(); }
            }
        }
        catch { }
        return false;
    }

    /// <summary>确认开启 DWM 路径时的自动注入（带 15 秒冷却与模块预检）。</summary>
    private static bool InjectPayload()
    {
        // 15 秒冷却：防止连点或重复触发在几秒内拉起多个注入脚本同时写远程内存。
        var nowUtc = DateTime.UtcNow;
        if ((nowUtc - _lastInjectScriptUtc).TotalSeconds < 15)
        {
            Diagnostics.Log("[DWM] 距上次启动注入脚本不足 15 秒，已忽略重复注入请求");
            return true;
        }
        if (IsPayloadModuleLoadedInDwm())
        {
            _lastInjectScriptUtc = nowUtc;
            Diagnostics.Log("[DWM] dwm.exe 中已存在 dwm_pass.dll 模块，跳过重复注入（防止多副本叠钩崩溃）");
            return true;
        }
        return StartInjectProcess() != null;
    }

    /// <summary>
    /// 启动提权的 dwm-spike.ps1 并返回其进程对象，供手动重试等待退出。
    /// 脚本内部还会做权威模块检查，已加载载荷时走 SKIP_ALREADY_LOADED 安全退出。
    /// </summary>
    private static Process? StartInjectProcess()
    {
        var dir = Path.GetDirectoryName(typeof(LiquidGlassSettingsPage).Assembly.Location);
        if (string.IsNullOrEmpty(dir)) return null;

        var dll = Path.Combine(dir, "dwm", "dwm_pass.dll");
        var script = Path.Combine(dir, "dwm", "dwm-spike.ps1");
        if (!File.Exists(dll) || !File.Exists(script))
        {
            Diagnostics.Log($"[DWM] 载荷或注入脚本缺失：dll={File.Exists(dll)} script={File.Exists(script)}");
            return null;
        }

        var sys = Environment.SystemDirectory;
        var ps5 = Path.Combine(sys, "WindowsPowerShell", "v1.0", "powershell.exe");
        try
        {
            var p = Process.Start(new ProcessStartInfo
            {
                FileName = File.Exists(ps5) ? ps5 : "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Target \"{dll}\" -Keep -NoSelfElevate",
                UseShellExecute = true,
                Verb = "runas"
            });
            _lastInjectScriptUtc = DateTime.UtcNow;
            Diagnostics.Log($"[DWM] 已启动载荷注入脚本 pid={p?.Id}");
            return p;
        }
        catch (Exception ex)
        {
            // 用户取消 UAC 时 Start 抛 Win32Exception；记录日志并在 UI 提示，不再静默吞掉。
            Diagnostics.Log($"[DWM] 启动载荷注入失败：{ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

    /// <summary>弹簧示例按钮：点击后收窄主界面再展开，观察回弹。</summary>
    private Button SpringPreviewButton()
    {
        var button = new Button
        {
            Content = "触发示例",
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Click += (_, _) => _ = RunSpringPreviewAsync();
        return button;
    }

    /// <summary>
    /// 触发一次弹簧示例。宿主窗口宽度由宿主自己接管，插件写进去会被立刻夺回（实测点了没有任何反应），
    /// 因此示例不再改窗口，而是交给玻璃控件在几何层做「收窄后回弹」，与真实换行时的形变同源。
    /// </summary>
    private Task RunSpringPreviewAsync()
    {
        var surface = LiquidGlassSurface.Current;
        if (surface is null)
        {
            Diagnostics.Log("[SPRING] 无玻璃控件");
            return Task.CompletedTask;
        }

        Diagnostics.Log("[SPRING] 设置页触发");
        surface.TriggerSpringPreview();
        return Task.CompletedTask;
    }

    private Button RestoreDefaultsButton()
    {
        var button = new Button
        {
            Content = "恢复默认",
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Click += (_, _) => _ = ConfirmRestoreAsync();
        return button;
    }

    private async Task ConfirmRestoreAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            Title = "恢复默认设置",
            Content = "确认将自定义材质参数恢复为默认值吗？",
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };

        var result = await dialog.ShowAsync(topLevel);
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        RestoreDefaults();
    }

    /// <summary>把自定义材质参数写回默认值，并重建界面让所有控件同步。</summary>
    private void RestoreDefaults()
    {
        var defaults = new GlassSettings();
        _settings.RefractionHeight = defaults.RefractionHeight;
        _settings.RefractionAmount = defaults.RefractionAmount;
        _settings.BlurRadius = defaults.BlurRadius;
        _settings.Saturation = defaults.Saturation;
        _settings.SurfaceOpacity = defaults.SurfaceOpacity;
        _settings.HighlightOpacity = defaults.HighlightOpacity;
        _settings.InnerShadowOpacity = defaults.InnerShadowOpacity;
        _settings.ShadowRadius = defaults.ShadowRadius;
        _settings.WobbleEnabled = defaults.WobbleEnabled;
        _settings.WobbleStrength = defaults.WobbleStrength;
        _settings.WobbleFrequency = defaults.WobbleFrequency;
        _settings.WobbleDamping = defaults.WobbleDamping;
        _settings.ChromaticAberration = defaults.ChromaticAberration;
        _settings.DepthEffect = defaults.DepthEffect;
        _settings.AdaptiveForeground = defaults.AdaptiveForeground;

        Rebuild();
    }

    private static SettingsExpanderItem Item(string header, string description, Control footer) => new()
    {
        Content = header,
        Description = description,
        Footer = footer
    };

    private Border? _captureNotice;
    private TextBlock? _captureNoticeIcon;
    private TextBlock? _captureNoticeTitle;
    private Button? _captureNoticeJump;
    private INotifyPropertyChanged? _captureSettingSource;

    private const string CaptureNoticeBlockedText =
        "ClassIsland 开启「阻止截图」后，液态玻璃背景会变黑。想看到正常的玻璃效果，请先关闭「阻止截图」。";

    private const string CaptureNoticeOkText = "「阻止截图」已关闭，液态玻璃背景显示正常。";

    private const string CaptureNoticeSafetyText =
        "关闭后也不用担心被截到：使用本插件后，玻璃和主界面永远不会出现在截屏、录屏中。";

    /// <summary>
    /// 设置页顶部的「阻止截图」提醒块：开启时是黄色警告（右侧按钮跳到该开关）；
    /// 用户关掉后不再是警告，换成普通的正常状态提示。第二行始终说明不会被截到。
    /// </summary>
    private Control CaptureBlockingNotice()
    {
        var icon = GlyphIcon("\uE7BA", 18);
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 2, 10, 0);
        _captureNoticeIcon = icon;

        var title = new TextBlock
        {
            Text = CaptureNoticeBlockedText,
            TextWrapping = TextWrapping.Wrap
        };
        _captureNoticeTitle = title;
        var safety = new TextBlock
        {
            Text = CaptureNoticeSafetyText,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.78,
            Margin = new Thickness(0, 2, 0, 0)
        };
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(title);
        text.Children.Add(safety);
        Grid.SetColumn(text, 1);

        var jump = new Button
        {
            Content = "前往关闭",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0)
        };
        _captureNoticeJump = jump;
        Grid.SetColumn(jump, 2);
        jump.Click += (_, _) => OpenCaptureBlockingSetting();

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto")
        };
        grid.Children.Add(icon);
        grid.Children.Add(text);
        grid.Children.Add(jump);

        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 10),
            Child = grid
        };
        _captureNotice = border;
        RefreshCaptureNotice();
        WatchCaptureBlockingSetting();
        return border;
    }

    /// <summary>按宿主的「阻止截图」开关刷新提醒块：开=黄色警告，关=正常状态（不再是警告）。</summary>
    private void RefreshCaptureNotice()
    {
        var blocked = ReadCaptureBlockingSetting();
        if (_captureNotice != null)
        {
            _captureNotice[!Border.BackgroundProperty] = new DynamicResourceExtension(
                blocked ? "SystemFillColorCautionBackgroundBrush" : "SystemFillColorSuccessBackgroundBrush");
        }
        if (_captureNoticeIcon != null) _captureNoticeIcon.Text = blocked ? "\uE7BA" : "\uE73E";
        if (_captureNoticeTitle != null) _captureNoticeTitle.Text = blocked ? CaptureNoticeBlockedText : CaptureNoticeOkText;
        if (_captureNoticeJump != null) _captureNoticeJump.IsVisible = blocked;
    }

    /// <summary>读取宿主设置对象（ClassIsland.Services.SettingsService.Settings），读不到返回 null。</summary>
    private static object? TryGetHostSettings()
    {
        try
        {
            var host = IAppHost.Host;
            if (host == null) return null;
            var serviceType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a =>
                {
                    try { return a.GetType("ClassIsland.Services.SettingsService"); }
                    catch { return null; }
                })
                .FirstOrDefault(t => t != null);
            if (serviceType == null) return null;
            var service = host.Services?.GetService(serviceType);
            return serviceType.GetProperty("Settings")?.GetValue(service);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>宿主设置里的 IsWindowCaptureBlockingEnabled；读不到时按开启处理（保持警告，不误报正常）。</summary>
    private static bool ReadCaptureBlockingSetting()
    {
        try
        {
            var settings = TryGetHostSettings();
            var value = settings?.GetType().GetProperty("IsWindowCaptureBlockingEnabled")?.GetValue(settings);
            if (value is bool b) return b;
        }
        catch
        {
        }
        return true;
    }

    /// <summary>订阅宿主设置变化，用户在「设置 → 窗口」切换「阻止截图」后提醒块即时更新。</summary>
    private void WatchCaptureBlockingSetting()
    {
        if (_captureSettingSource != null) return;
        if (TryGetHostSettings() is INotifyPropertyChanged settings)
        {
            _captureSettingSource = settings;
            settings.PropertyChanged += OnCaptureBlockingSettingChanged;
        }
    }

    private void OnCaptureBlockingSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName) && e.PropertyName != "IsWindowCaptureBlockingEnabled") return;
        Dispatcher.UIThread.Post(RefreshCaptureNotice);
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_captureSettingSource != null)
        {
            _captureSettingSource.PropertyChanged -= OnCaptureBlockingSettingChanged;
            _captureSettingSource = null;
        }
    }

    /// <summary>跳到 ClassIsland 设置里的「阻止截图」开关（设置 → 窗口）。</summary>
    private static void OpenCaptureBlockingSetting()
    {
        try
        {
            IAppHost.GetService<IUriNavigationService>().Navigate(new Uri("classisland://app/settings/window"));
        }
        catch
        {
            // 导航服务不可用（预览/测试环境）时忽略，不影响设置页其它功能。
        }
    }

    /// <summary>官方设置页里的分组小标题（图标 + 文字）。</summary>
    private static IconText Group(string text, string glyph) => new()
    {
        Glyph = glyph,
        Text = text,
        Margin = new Thickness(0, 12, 0, 2)
    };

    /// <summary>一张设置卡片：标题 + 说明 + 右侧控件。</summary>
    private static SettingsExpander Row(string header, string description, string glyph, Control footer) => new()
    {
        Header = header,
        Description = description,
        IconSource = new FluentIconSource(glyph),
        Footer = footer
    };

    private static SettingsExpander ToggleRow(string header, string description, string glyph,
        Action<bool> set, bool value) =>
        Row(header, description, glyph, Toggle(set, value));

    private static ToggleSwitch Toggle(Action<bool> set, bool value)
    {
        var toggle = new ToggleSwitch
        {
            IsChecked = value,
            OnContent = "开",
            OffContent = "关",
            VerticalAlignment = VerticalAlignment.Center
        };
        toggle.PropertyChanged += (_, e) =>
        {
            if (e.Property == ToggleSwitch.IsCheckedProperty)
            {
                set(toggle.IsChecked == true);
            }
        };
        return toggle;
    }

    /// <summary>打开诊断日志所在位置，并在资源管理器中选中文件。</summary>
    private static Button LogButton()
    {
        var button = new Button
        {
            Content = "查看日志",
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Click += (_, _) => OpenLog();
        return button;
    }

    /// <summary>「上传日志」按钮。</summary>
    private Button ShareLogButton()
    {
        var button = new Button
        {
            Content = "上传日志",
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Click += (_, _) => ShowLogUpload(button);
        return button;
    }

    /// <summary>
    /// 上传弹窗：先选日期范围（最多三天）与是否带上宿主日志，再点上传；
    /// 完成后内容换成「日志已上传」、链接与确定按钮。
    /// </summary>
    private void ShowLogUpload(Control anchor)
    {
        var days = ClassIsland.LiquidGlass.Diagnostics.AvailableDays().ToList();
        if (days.Count == 0)
        {
            ShowTip(anchor, "还没有日志文件。使用一段时间后再上传。");
            return;
        }

        var panel = new StackPanel { Spacing = 12, Margin = new Thickness(20) };

        var fromBox = new ComboBox
        {
            Width = 140,
            ItemsSource = days.Select(d => d.ToString("yyyy-MM-dd")).ToList(),
            // 默认只传今天：最新一天。
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var toBox = new ComboBox
        {
            Width = 140,
            ItemsSource = days.Select(d => d.ToString("yyyy-MM-dd")).ToList(),
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var hint = new TextBlock
        {
            Text = "",
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.Gray,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center
        };

        var rangePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        rangePanel.Children.Add(new TextBlock { Text = "从", VerticalAlignment = VerticalAlignment.Center });
        rangePanel.Children.Add(fromBox);
        rangePanel.Children.Add(new TextBlock { Text = "到", VerticalAlignment = VerticalAlignment.Center });
        rangePanel.Children.Add(toBox);
        panel.Children.Add(rangePanel);

        var hostCheck = new CheckBox
        {
            Content = "同时上传 ClassIsland 日志",
            // 默认带上：宿主日志里的异常栈往往才是问题现场，用户不必自己判断要不要勾。
            IsChecked = true,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        panel.Children.Add(hostCheck);

        // 上传路线：自动依次尝试各匿名通道，或固定某条；选择写入设置，下次打开保留上次。
        var routeKeys = new[] { "auto", "filebin", "qu.ax", "gofile" };
        var routeBox = new ComboBox
        {
            Width = 160,
            ItemsSource = new[] { "自动（依次尝试）", "filebin.net", "qu.ax", "gofile.io" },
            SelectedIndex = Math.Max(0, Array.IndexOf(routeKeys, _settings.LogShareRoute)),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        routeBox.SelectionChanged += (_, _) =>
        {
            if (routeBox.SelectedIndex >= 0)
            {
                _settings.LogShareRoute = routeKeys[routeBox.SelectedIndex];
            }
        };
        var routePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        routePanel.Children.Add(new TextBlock { Text = "上传路线", VerticalAlignment = VerticalAlignment.Center });
        routePanel.Children.Add(routeBox);
        panel.Children.Add(routePanel);

        panel.Children.Add(hint);

        // 与完成态「确定」同款：通栏、文字居中。
        var upload = new Button
        {
            Content = "上传",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        panel.Children.Add(upload);

        // 校验：日期顺序反过来时提示起始晚于结束并禁用上传；
        // 天数按区间内「实际有日志的天数」计（13、16 两天即便隔着 14、15 也只算 2 天），
        // 超过 3 天禁用上传，由用户自己缩小范围，不再自动改动其选择。
        void Validate()
        {
            if (fromBox.SelectedIndex < 0 || toBox.SelectedIndex < 0)
            {
                return;
            }

            var from = days[fromBox.SelectedIndex];
            var to = days[toBox.SelectedIndex];
            if (from > to)
            {
                hint.Text = "起始日期不能晚于结束日期。";
                upload.IsEnabled = false;
                return;
            }

            var count = days.Count(d => d >= from && d <= to);
            if (count > 3)
            {
                hint.Text = "最多上传 3 天的日志，请缩小日期范围。";
                upload.IsEnabled = false;
                return;
            }

            hint.Text = $"共 {count} 天。";
            upload.IsEnabled = true;
        }

        fromBox.SelectionChanged += (_, _) => Validate();
        toBox.SelectionChanged += (_, _) => Validate();
        Validate();

        var window = new Window
        {
            Title = "上传诊断日志",
            Content = panel,
            // 宽高都跟着内容走：完成态的短链接有多长，窗口就多宽。
            // 不限制最大宽度，避免长链接把「复制」按钮挤出去。
            SizeToContent = SizeToContent.WidthAndHeight,
            MinWidth = 300,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        upload.Click += async (_, _) =>
        {
            upload.IsEnabled = false;
            upload.Content = "正在上传…";
            // 上传期间保留「共 X 天」的范围提示，只在失败/完成时才改写。

            var from = days[fromBox.SelectedIndex];
            var to = days[toBox.SelectedIndex];
            var zip = ClassIsland.LiquidGlass.Services.LogUploader.BuildZip(
                from, to, hostCheck.IsChecked == true);
            var result = await ClassIsland.LiquidGlass.Services.LogUploader.UploadAsync(zip, _settings.LogShareRoute).ConfigureAwait(true);

            if (!result.Ok || string.IsNullOrEmpty(result.Url))
            {
                Diagnostics.Log("[LOG] 上传失败 " + result.Error);
                hint.Text = "上传失败：" + result.Error;
                upload.IsEnabled = true;
                upload.Content = "上传";
                return;
            }

            Diagnostics.Log("[LOG] 已上传 " + result.Url);

            // 换成完成态：一句结果 + 大号链接 + 确定。
            panel.Children.Clear();
            panel.Children.Add(new TextBlock
            {
                Text = "日志已上传",
                FontSize = 16,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            var urlText = new SelectableTextBlock
            {
                Text = result.Url,
                // 等宽字体，短码里的 O/0、l/1 一眼可分。
                FontFamily = new FontFamily("Cascadia Code, Consolas, Cascadia Mono, DejaVu Sans Mono, monospace"),
                // 18px：短链接（26 字符）在 360 宽弹窗里正好一行，不折行。
                FontSize = 18,
                FontWeight = FontWeight.Bold,
                TextWrapping = TextWrapping.NoWrap,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var copy = new Button
            {
                // 正方形图标按钮：复制 U+E8C8，已复制对勾 U+E73E（1 秒后恢复），悬停有文字提示。
                // 字形字体统一走 GlyphIcon（SymbolThemeFontFamily 资源），不手写字体名。
                Content = GlyphIcon("\uE8C8", 16),
                Width = 34,
                Height = 34,
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTip.SetTip(copy, "复制");
            copy.Click += async (_, _) =>
            {
                var target = TopLevel.GetTopLevel(copy);
                if (target?.Clipboard == null)
                {
                    return;
                }

                await target.Clipboard.SetTextAsync(result.Url);
                copy.Content = GlyphIcon("\uE73E", 16);
                ToolTip.SetTip(copy, "已复制");

                // 一秒后恢复复制图标。
                await Task.Delay(1000);
                copy.Content = GlyphIcon("\uE8C8", 16);
                ToolTip.SetTip(copy, "复制");
            };

            var urlRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            urlRow.Children.Add(urlText);
            urlRow.Children.Add(copy);
            panel.Children.Add(urlRow);

            var done = new Button
            {
                Content = "确定",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center
            };
            done.Click += (_, _) => window.Close();
            panel.Children.Add(done);
        };

        var owner = TopLevel.GetTopLevel(anchor) as Window;
        if (owner != null)
        {
            _ = window.ShowDialog(owner);
        }
        else
        {
            window.Show();
        }
    }

    /// <summary>
    /// 字形图标：字体不写死，绑定宿主的 SymbolThemeFontFamily 主题资源（Segoe Fluent Icons，
    /// 缺字体时按资源里的回退链退到 Segoe MDL2 Assets），和 ClassIsland 自身图标同一套。
    /// 之前手写 "Segoe Fluent Icons" 时，缺该字体的机器上 U+E8C8 会回退成「30 FPS」。
    /// </summary>
    private static TextBlock GlyphIcon(string glyph, double size)
    {
        var icon = new TextBlock
        {
            Text = glyph,
            FontSize = size,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        icon[!TextBlock.FontFamilyProperty] = new DynamicResourceExtension("SymbolThemeFontFamily");
        return icon;
    }

    /// <summary>没有对话框可用时的兜底提示。</summary>
    private static void ShowTip(Control anchor, string message)
    {
        try
        {
            var window = TopLevel.GetTopLevel(anchor) as Window;
            if (window == null) return;
            var tip = new Window
            {
                Title = "提示",
                Content = new TextBlock { Text = message, Margin = new Thickness(20), TextWrapping = TextWrapping.Wrap },
                Width = 320,
                SizeToContent = SizeToContent.Height
            };
            _ = tip.ShowDialog(window);
        }
        catch
        {
            // 提示失败不影响主流程。
        }
    }

    private static void OpenLog()
    {
        try
        {
            var path = Diagnostics.LogPath;
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            Diagnostics.Log("[LOG] 打开日志目录");

            if (!File.Exists(path))
            {
                File.WriteAllText(path, "（尚无记录，运行一段时间后重新查看）" + Environment.NewLine);
            }

            if (OperatingSystem.IsWindows())
            {
                // 选中文件而不是仅打开目录，用户可以直接复制。
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                {
                    UseShellExecute = true
                });
            }
            else
            {
                Process.Start(new ProcessStartInfo(Path.GetDirectoryName(path)!)
                {
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[LOG] 打开失败 " + ex.Message);
        }
    }

    private static ComboBox Choice(string[] keys, string[] labels, Action<string> set, string value)
    {
        var combo = new ComboBox
        {
            ItemsSource = labels,
            SelectedIndex = Math.Max(0, Array.IndexOf(keys, value ?? "")),
            Width = 200,
            VerticalAlignment = VerticalAlignment.Center
        };
        combo.SelectionChanged += (_, _) =>
        {
            var index = combo.SelectedIndex;
            if (index >= 0 && index < keys.Length)
            {
                set(keys[index]);
            }
        };
        return combo;
    }

    /// <summary>滑块与右侧数值，宽度固定为官方紧凑尺寸。</summary>
    private static Control SliderRow(double min, double max, double step, Action<double> set, double value)
    {
        var valueText = new TextBlock
        {
            Text = value.ToString("0.##"),
            Width = 38,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.7
        };

        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            Value = value,
            Width = 200,
            TickFrequency = step,
            IsSnapToTickEnabled = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        slider.PropertyChanged += (_, args) =>
        {
            if (args.Property != Avalonia.Controls.Primitives.RangeBase.ValueProperty)
            {
                return;
            }
            valueText.Text = slider.Value.ToString("0.##");
            set(slider.Value);
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(slider);
        row.Children.Add(valueText);
        return row;
    }
}
