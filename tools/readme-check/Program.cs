using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Markdown.Avalonia;

// README 渲染自检：把插件说明按宿主同样的引擎（ClassIsland.Markdown.Avalonia）
// 在一组窄宽度下排一遍，任何段落抛异常就打印出块号与文本，供定位根因。
// 宿主崩溃栈落在 ColorTextBlock 的文本拆分上，因此这里必须走真实的 Skia 排版。

sealed class App : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());
}

static class Program
{
    static int Main(string[] args)
    {
        var path = args.Length > 0 ? args[0] : "src/README.md";
        var text = File.ReadAllText(path);

        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();

        double[] widths = { 700, 520, 380, 300, 240, 200, 160, 120 };
        var chunks = text.Split("\n\n");
        var bad = 0;

        Render("整篇", text, widths, ref bad);
        for (var i = 0; i < chunks.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(chunks[i])) continue;
            Render($"块 {i}", chunks[i], widths, ref bad);
        }

        Console.WriteLine($"readme-check：共 {chunks.Length} 块，异常 {bad} 个");
        return bad == 0 ? 0 : 1;
    }

    static void Render(string label, string markdown, double[] widths, ref int bad)
    {
        foreach (var w in widths)
        {
            try
            {
                var viewer = new MarkdownScrollViewer { Markdown = markdown };
                var win = new Window { Width = w, Height = 900, Content = viewer };
                win.Show();
                Dispatcher.UIThread.RunJobs();
                win.Close();
            }
            catch (Exception ex)
            {
                bad++;
                Console.WriteLine($"[{label} 宽 {w}] {ex.GetType().Name}: {ex.Message}");
                Console.WriteLine("  " + ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim());
                var preview = markdown.Length > 120 ? markdown[..120] : markdown;
                Console.WriteLine("  内容: " + preview.Replace("\n", " "));
            }
        }
    }
}
