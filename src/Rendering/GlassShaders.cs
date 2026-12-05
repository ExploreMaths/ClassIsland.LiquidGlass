using System;
using System.IO;
using System.Reflection;

namespace ClassIsland.LiquidGlass.Rendering;

/// <summary>
/// SkSL 版的液态玻璃着色器。
/// 折射（含七次采样色散）与边光笔刷移植自 kyant0/AndroidLiquidGlass
/// （backdrop/src/commonMain/kotlin/com/kyant/backdrop/internal/Shaders.kt），
/// 把上游 AGSL 的 <c>content.eval()</c> 语义换成 SkSL 的 <c>content.eval()</c>，
/// 逐通道权重与常量保持不变，仅新增了「尺寸变化晃动」用的 ripple / glint 均匀变量。
/// 着色器正文放在 Shaders/*.sksl，通过 //{{SDF}} 标记插入圆角矩形 SDF，
/// 这样离线预览脚本可以读到与运行时完全相同的源码。
/// </summary>
internal static class GlassShaders
{
    private const string SdfMarker = "//{{SDF}}";

    /// <summary>折射 + 色散 + 晃动水波。</summary>
    public static string Refraction { get; } = Compose("refraction.sksl");

    /// <summary>边光（含晃动高光扫过）。</summary>
    public static string Highlight { get; } = Compose("highlight.sksl");

    /// <summary>环境光（上游 HighlightStyle.Ambient 的逐行移植）。</summary>
    public static string Ambient { get; } = Compose("ambient.sksl");

    private static string Compose(string fileName)
    {
        var sdf = ReadShader("rounded-rect-sdf.sksl").TrimEnd();
        var text = ReadShader(fileName).Replace(SdfMarker, sdf);
#if LEGACY_SKIA
        // SkiaSharp 2.88 没有 shader.eval(coord)，子着色器只能用 sample(shader, coord)
        text = text.Replace("return content.eval(p);", "return sample(content, p);");
#endif
        return text;
    }

    private static string ReadShader(string fileName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream($"ClassIsland.LiquidGlass.Shaders.{fileName}");
        if (stream != null)
        {
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        var fallback = Path.Combine(AppContext.BaseDirectory, "Shaders", fileName);
        return File.Exists(fallback)
            ? File.ReadAllText(fallback)
            : throw new InvalidOperationException($"找不到着色器资源 {fileName}。");
    }
}
