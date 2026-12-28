using System;
using System.IO;
using ClassIsland.Core.Abstractions;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Extensions.Registry;
using ClassIsland.LiquidGlass.Models;
using ClassIsland.LiquidGlass.Services;
using ClassIsland.LiquidGlass.Views;
using ClassIsland.Shared.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ClassIsland.LiquidGlass;

/// <summary>
/// 插件入口。「液态玻璃」是一个主题类插件：
/// 它将主界面背景换为由 DirectComposition 实时合成的玻璃，并在主界面长度变化时驱动弹簧动画。
/// </summary>
[PluginEntrance]
public class Plugin : PluginBase
{
    public GlassSettings Settings { get; private set; } = new();

    public override void Initialize(HostBuilderContext context, IServiceCollection services)
    {
        var settingsPath = Path.Combine(PluginConfigFolder, "GlassSettings.json");
        Settings = ConfigureFileHelper.LoadConfig<GlassSettings>(settingsPath);

        // 安装后即启用：旧的「启用液态玻璃」开关已移除；旧配置中若为关闭状态，在此修正。
        Settings.Enabled = true;
        if (string.IsNullOrWhiteSpace(Settings.Preset))
        {
            Settings.Preset = GlassPresets.Adaptive;
        }

        // 1.3.21 一次性迁移：「刷新率 30 + 渲染倍率 1.5」为旧版两项默认值，视为从未修改的
        // 出厂配置，随新默认值迁移（60fps / 渲染倍率自动跟随屏幕缩放），既有用户无需手动修改
        // （Issue #1 Bug 3/4）。渲染倍率由 MaxRenderScaleAuto 兜底（旧配置缺少该字段时默认为开启）。
        if (Settings.CaptureFrameRate == 30 && Settings.MaxRenderScale == 1.5)
        {
            Settings.CaptureFrameRate = 60;
        }

        Settings.PropertyChanged += (_, _) =>
        {
            try
            {
                ConfigureFileHelper.SaveConfig(settingsPath, Settings);
            }
            catch (Exception)
            {
                // ignored
            }
        };

        services.AddSingleton(Settings);
        services.AddSingleton<LiquidGlassController>();
        // 侧边栏顶层「组件」页：沿用宿主组件页的默认图标，按主界面行列出行级设置（如液态玻璃外观），
        // 与行设置抽屉读写同一份 LineGlassStore。注册在分组之前，让顶层入口排在「液态玻璃」分组上方。
        services.AddSettingsPage<LiquidGlassComponentsSettingsPage>();

        // 侧边栏下拉分组：点击「液态玻璃」展开「基本」「高级」「关于」三个子菜单（与 ExtraIsland / SystemTools 一致）。
        // 「基本」保留原设置页 id，既有 classisland://app/settings/classisland.liquidglass.settings 深链接继续直达。
        services.AddSettingsPageGroup("classisland.liquidglass", "\uEE69", "液态玻璃")
            .AddSettingsPage<LiquidGlassSettingsPage>()
            .AddSettingsPage<LiquidGlassAdvancedSettingsPage>()
            .AddSettingsPage<LiquidGlassAboutSettingsPage>();

        // 仅供 CI：把设置页整页离屏渲染成 PNG，方便对照设置项挑图标。
        SettingsShotProbe.StartIfRequested();

        // 仅供 CI：关闭弹簧后把主界面宽度瞬间收窄再恢复，录屏对照宿主默认行为。
        SpringDemo.StartIfRequested(Settings);

        // 主界面行设置里的「是否显示玻璃」覆盖项，独立于插件设置另存。
        LineGlassStore.Initialize(PluginConfigFolder);

        Diagnostics.LogEnvironment();

        // AppStarted 在插件 Initialize 之后触发，此时 MainWindow 已创建。
        var app = ClassIsland.Core.AppBase.Current;
        if (app != null)
        {
            app.AppStarted += OnAppStarted;
        }
    }

    private void OnAppStarted(object? sender, EventArgs e)
    {
        try
        {
            ClassIsland.Shared.IAppHost.GetService<LiquidGlassController>().Start();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[LiquidGlass] 启动失败：{ex}");
        }
    }
}
