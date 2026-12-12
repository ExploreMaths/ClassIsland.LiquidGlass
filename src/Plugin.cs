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
/// 它把主界面背景换成由 Skia 实时折射的玻璃，并在主界面长度变化时驱动晃动。
/// </summary>
[PluginEntrance]
public class Plugin : PluginBase
{
    public GlassSettings Settings { get; private set; } = new();

    public override void Initialize(HostBuilderContext context, IServiceCollection services)
    {
        var settingsPath = Path.Combine(PluginConfigFolder, "GlassSettings.json");
        Settings = ConfigureFileHelper.LoadConfig<GlassSettings>(settingsPath);

        // 装了就必须启用：旧的「启用液态玻璃」开关已经移除，老配置里关着的话在这里纠正过来。
        Settings.Enabled = true;
        if (string.IsNullOrWhiteSpace(Settings.Preset))
        {
            Settings.Preset = GlassPresets.Adaptive;
        }

        // 1.3.21 一次性迁移：「刷新率 30 + 渲染倍率 1.5」恰好是旧版双默认值，视为从未动过的
        // 出厂配置，跟着新默认走（60fps / 渲染倍率自动跟随屏幕缩放），老用户无需手动改设置
        // （Issue #1 Bug 3/4）。渲染倍率有 MaxRenderScaleAuto（旧配置缺该字段默认为开）兜底。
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
        services.AddSettingsPage<LiquidGlassSettingsPage>();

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
