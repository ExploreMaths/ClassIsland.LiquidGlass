using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using ClassIsland.Core.Helpers;
using Markdown.Avalonia;

// 说明页渲染自检：与宿主完全同款 —— 同一个 Markdown 引擎（MarkdownConvertHelper.Engine）、
// 同一份 RichTextStyles（标题带固定高度、正文字号 16），在多个位宽下重排。
// 宿主崩溃栈落在 ColorTextBlock 的文本拆分上，只有把样式也带上才可能复现。

sealed class App : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Styles.Add(new StyleInclude(new Uri("avares://ClassIsland.Core/Themes/RichTextStyles.axaml"))
        {
            Source = new Uri("avares://ClassIsland.Core/Themes/RichTextStyles.axaml")
        });
    }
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

        double[] widths = { 900, 700, 520, 380, 300, 240, 200, 160, 120, 60 };
        var chunks = text.Replace("\r\n", "\n").Split("\n\n");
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
                var viewer = new MarkdownScrollViewer
                {
                    Markdown = markdown,
                    Engine = MarkdownConvertHelper.Engine
                };
                var win = new Window { Width = w, Height = 900, Content = viewer };
                win.Show();
                Dispatcher.UIThread.RunJobs();
                win.Close();
            }
            catch (Exception ex)
            {
                bad++;
                Console.WriteLine($"[{label} 宽 {w}] {ex.GetType().Name}: {ex.Message}");
                foreach (var frame in (ex.StackTrace ?? "").Split('\n').Take(4))
                    Console.WriteLine("  " + frame.Trim());
                var preview = markdown.Length > 140 ? markdown[..140] : markdown;
                Console.WriteLine("  内容: " + preview.Replace("\n", " "));
            }
        }
    }
}
