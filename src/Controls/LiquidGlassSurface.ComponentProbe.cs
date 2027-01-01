using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.LiquidGlass.Services;
using Line = Avalonia.Controls.Shapes.Line;

namespace ClassIsland.LiquidGlass.Controls;

public sealed partial class LiquidGlassSurface
{
    private static bool _componentProbeCompleted;
    private string? _componentProbeFlag;
    private DispatcherTimer? _componentProbeTimer;
    private DateTime _componentProbeStart;
    private int _componentProbePasses;

    /// <summary>
    /// E2E 探针：在左白右黑分割背景（flicker=split）下逐个主界面组件检查文字、天气图标与分割线，
    /// 确认每个控件的实际颜色与所在屏幕位置的背景明暗一致。只读，不修改任何设置或布局。
    /// </summary>
    private void StartComponentProbeIfRequested()
    {
        var flag = Environment.GetEnvironmentVariable("LG_COMPONENT_PROBE");
        if (string.IsNullOrWhiteSpace(flag) || _componentProbeFlag != null ||
            _componentProbeCompleted || File.Exists(flag + ".result"))
        {
            return;
        }

        _componentProbeFlag = flag;
        Diagnostics.Log($"[ComponentProbe] 已就绪，等待标志文件 {flag}");
        _componentProbeTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background,
            (_, _) => PollComponentProbe());
        _componentProbeTimer.Start();
    }

    private void PollComponentProbe()
    {
        if (_componentProbeFlag == null || !File.Exists(_componentProbeFlag) || _componentProbeTimer == null)
        {
            return;
        }

        _componentProbeTimer.Stop();
        _componentProbeTimer = null;
        _componentProbeStart = DateTime.UtcNow;
        DispatcherTimer.RunOnce(() => TickComponentProbe(), TimeSpan.FromSeconds(2));
    }

    private void TickComponentProbe()
    {
        if (_componentProbeFlag == null || _componentProbeCompleted)
        {
            return;
        }

        try
        {
            if (_appliedGray < 0 || _segmentBands.Length == 0 ||
                !_segmentBands.Any(b => b.Gray.Any(g => g >= 0)))
            {
                RetryComponentProbe("亮度采样尚未就绪");
                return;
            }

            double fraction = 0.44;
            var fractionText = Environment.GetEnvironmentVariable("LG_COMPONENT_PROBE_SPLIT");
            if (!string.IsNullOrWhiteSpace(fractionText) &&
                double.TryParse(fractionText, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                parsed > 0.05 && parsed < 0.95)
            {
                fraction = parsed;
            }

            var result = EvaluateComponentColors(fraction, out var pass);
            if (pass)
            {
                _componentProbePasses++;
                if (_componentProbePasses >= 3)
                {
                    FinishComponentProbe(true, result);
                    return;
                }
            }
            else
            {
                _componentProbePasses = 0;
            }

            if ((DateTime.UtcNow - _componentProbeStart).TotalSeconds > 30)
            {
                FinishComponentProbe(false, result);
                return;
            }

            DispatcherTimer.RunOnce(() => TickComponentProbe(), TimeSpan.FromMilliseconds(800));
        }
        catch (Exception ex)
        {
            FinishComponentProbe(false, $"探针异常：{ex.GetType().Name} {ex.Message}");
        }
    }

    private void RetryComponentProbe(string reason)
    {
        if ((DateTime.UtcNow - _componentProbeStart).TotalSeconds > 30)
        {
            FinishComponentProbe(false, $"FAIL {reason}，等待超时");
            return;
        }

        DispatcherTimer.RunOnce(() => TickComponentProbe(), TimeSpan.FromMilliseconds(500));
    }

    private void FinishComponentProbe(bool pass, string body)
    {
        if (_componentProbeFlag == null || _componentProbeCompleted)
        {
            return;
        }

        _componentProbeCompleted = true;
        var resultPath = _componentProbeFlag + ".result";
        try
        {
            File.WriteAllText(resultPath, (pass ? "PASS " : "FAIL ") + body);
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"[ComponentProbe] 写结果失败：{ex.Message}");
        }

        var flat = body.Replace("\r", " ").Replace("\n", " | ");
        foreach (var line in body.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
            {
                Diagnostics.Log($"[ComponentProbe] {trimmed}");
            }
        }
        Diagnostics.Log($"[ComponentProbe] {(pass ? "PASS" : "FAIL")} {flat}");
    }

    private sealed class ComponentProbeStat
    {
        public required object Instance;
        public required string TypeName;
        public int Index;
        public int Order;
        public string Hint = string.Empty;
        public string Geometry = string.Empty;
        public string Pattern = string.Empty;
        public int TextBlocks;
        public int TextChars;
        public int Icons;
        public int Lines;
        public int Skipped;
        public int Failed;
    }

    private string EvaluateComponentColors(double splitFraction, out bool pass)
    {
        var stats = new Dictionary<object, ComponentProbeStat>();
        var typeCounters = new Dictionary<string, int>();
        var mismatches = new List<string>();
        int order = 0;
        int totalChecked = 0;
        int totalFailed = 0;
        int totalSkipped = 0;

        var top = TopLevel.GetTopLevel(this);
        var items = _itemsControl;
        if (top == null || items == null)
        {
            pass = false;
            return "FAIL 缺少主界面容器";
        }

        var screen = top.Screens.Primary;
        if (screen == null)
        {
            pass = false;
            return "FAIL 未取得屏幕信息";
        }

        if (!TryGetScreenRect(out var glassScreenRect))
        {
            pass = false;
            return "FAIL 未取得玻璃窗口屏幕位置";
        }

        var scale = _windowPixelScale > 0.05f ? (double)_windowPixelScale : 1.0;
        var boundaryDip = screen.Bounds.X + screen.Bounds.Width * splitFraction;
        var surfaceScreenX = glassScreenRect.X;

        ComponentProbeStat GetStat(Visual v)
        {
            Visual? component = null;
            foreach (var ancestor in v.GetVisualAncestors())
            {
                var type = ancestor.GetType();
                if (type.Name.EndsWith("Component", StringComparison.Ordinal) &&
                    (type.Namespace?.StartsWith("ClassIsland", StringComparison.Ordinal) ?? false))
                {
                    component = ancestor;
                    break;
                }
            }

            if (component == null)
            {
                component = v;
            }

            if (stats.TryGetValue(component, out var found))
            {
                return found;
            }

            var name = component.GetType().Name;
            typeCounters.TryGetValue(name, out var count);
            count++;
            typeCounters[name] = count;
            var stat = new ComponentProbeStat
            {
                Instance = component,
                TypeName = name,
                Index = count,
                Order = order++
            };
            stats[component] = stat;
            return stat;
        }

        void AddMismatch(ComponentProbeStat stat, string detail)
        {
            stat.Failed++;
            totalFailed++;
            if (mismatches.Count < 24)
            {
                mismatches.Add($"{stat.TypeName}#{stat.Index}({stat.Hint}): {detail}");
            }
        }

        bool IsVisibleInMain(Visual v)
        {
            if (!v.IsEffectivelyVisible)
            {
                return false;
            }

            double opacity = 1.0;
            Visual? cur = v;
            while (cur != null)
            {
                if (cur is Visual vis)
                {
                    opacity *= vis.Opacity;
                }
                if (opacity < 0.05)
                {
                    return false;
                }
                if (ReferenceEquals(cur, items))
                {
                    break;
                }
                cur = cur.GetVisualParent();
            }
            return opacity >= 0.05;
        }

        static bool IsGrayscale(Color c, out double lum)
        {
            lum = (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
            var max = Math.Max(c.R, Math.Max(c.G, c.B));
            var min = Math.Min(c.R, Math.Min(c.G, c.B));
            return max - min <= 24;
        }

        // —— 文字 ——
        foreach (var tb in items.GetVisualDescendants().OfType<TextBlock>())
        {
            if (!IsVisibleInMain(tb))
            {
                continue;
            }

            if (tb.Bounds.Width <= 0.5 || tb.Bounds.Height <= 0.5)
            {
                continue;
            }

            var stat = GetStat(tb);
            if (IsInsideAccentMask(tb) || IsInsideNotificationOverlay(tb) || HasChromaticSurface(tb) ||
                TryGetSiblingBackdrop(tb, out _))
            {
                stat.Skipped++;
                totalSkipped++;
                continue;
            }

            var runs = new List<(string Text, Color Color)>();
            if (tb.Inlines != null && tb.Inlines.Count > 0)
            {
                var unsupported = false;
                foreach (var inline in tb.Inlines)
                {
                    if (inline is not Run run)
                    {
                        unsupported = true;
                        break;
                    }

                    var runBrush = run.Foreground as ISolidColorBrush ??
                                   tb.Foreground as ISolidColorBrush ??
                                   TextElement.GetForeground(tb) as ISolidColorBrush;
                    if (runBrush == null)
                    {
                        unsupported = true;
                        break;
                    }

                    runs.Add((run.Text ?? string.Empty, runBrush.Color));
                }

                if (unsupported)
                {
                    stat.Skipped++;
                    totalSkipped++;
                    continue;
                }
            }
            else
            {
                var text = tb.Text;
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                var brush = tb.Foreground as ISolidColorBrush ?? TextElement.GetForeground(tb) as ISolidColorBrush;
                if (brush == null)
                {
                    stat.Skipped++;
                    totalSkipped++;
                    continue;
                }

                runs.Add((text, brush.Color));
            }

            var fullText = string.Concat(runs.Select(r => r.Text));
            if (string.IsNullOrWhiteSpace(fullText))
            {
                continue;
            }

            if (stat.Hint.Length == 0)
            {
                var preview = fullText.Replace("\r", " ").Replace("\n", " ").Trim();
                stat.Hint = preview.Length > 12 ? preview[..12] + "…" : preview;
            }

            var layout = tb.TextLayout;
            var origin = tb.TranslatePoint(new Point(0, 0), this);
            if (layout == null || origin == null)
            {
                stat.Skipped++;
                totalSkipped++;
                continue;
            }

            var synthetic = _splitTextStates.TryGetValue(tb, out var splitState) && splitState.Synthetic;
            if (stat.Geometry.Length == 0)
            {
                stat.Geometry = $"pos={origin.Value.X:F0},{origin.Value.Y:F0} wh={tb.Bounds.Width:F0}×{tb.Bounds.Height:F0}";
            }
            var blockLeft = surfaceScreenX + origin.Value.X * scale;
            var blockRight = blockLeft + tb.Bounds.Width * scale;
            if (!synthetic && blockLeft < boundaryDip - 1.0 && blockRight > boundaryDip + 1.0)
            {
                // 仍有宿主自带 Inlines 的文本块不支持逐字拆分，整块按中心取色；跨越分界时不误判。
                stat.Skipped++;
                totalSkipped++;
                continue;
            }

            // 构造每个 UTF-16 字符对应的画刷颜色
            var colorByIndex = new Color[fullText.Length];
            var cursor = 0;
            foreach (var run in runs)
            {
                for (var k = 0; k < run.Text.Length && cursor + k < colorByIndex.Length; k++)
                {
                    colorByIndex[cursor + k] = run.Color;
                }
                cursor += run.Text.Length;
            }

            var checkedBlock = false;
            var pattern = new StringBuilder();
            var idx = 0;
            while (idx < fullText.Length)
            {
                var len = StringInfo.GetNextTextElementLength(fullText, idx);
                if (len <= 0)
                {
                    len = 1;
                }
                if (idx + len > fullText.Length)
                {
                    len = fullText.Length - idx;
                }

                var gotRect = false;
                var charRect = default(Rect);
                foreach (var rect in layout.HitTestTextRange(idx, len))
                {
                    if (rect.Width > 0.01 || rect.Height > 0.01)
                    {
                        charRect = rect;
                        gotRect = true;
                        break;
                    }
                }

                if (!gotRect)
                {
                    stat.Skipped++;
                    totalSkipped++;
                    idx += len;
                    continue;
                }

                var left = surfaceScreenX + (origin.Value.X + tb.Padding.Left + charRect.X) * scale;
                var right = left + Math.Max(charRect.Width, 0.01) * scale;
                bool expectedWhite;
                if (right <= boundaryDip - 1.0)
                {
                    expectedWhite = false;
                }
                else if (left >= boundaryDip + 1.0)
                {
                    expectedWhite = true;
                }
                else
                {
                    stat.Skipped++;
                    totalSkipped++;
                    idx += len;
                    continue;
                }

                var color = colorByIndex[idx];
                if (color.A < 40)
                {
                    stat.Skipped++;
                    totalSkipped++;
                    idx += len;
                    continue;
                }

                if (!IsGrayscale(color, out var lum))
                {
                    stat.Skipped++;
                    totalSkipped++;
                    idx += len;
                    continue;
                }

                if (Math.Abs(lum - 0.5) < 0.15)
                {
                    stat.Skipped++;
                    totalSkipped++;
                    idx += len;
                    continue;
                }

                checkedBlock = true;
                stat.TextChars++;
                totalChecked++;
                var actualWhite = lum >= 0.5;
                pattern.Append(actualWhite ? '白' : '黑').Append(expectedWhite ? 'e' : 'x').Append(' ');
                if (actualWhite != expectedWhite)
                {
                    var ch = fullText.Substring(idx, Math.Min(len, 4));
                    AddMismatch(stat,
                        $"字符「{ch}」x={left:F0}..{right:F0} 实际=#{(int)(lum * 255):X2} 期望={(expectedWhite ? "白" : "黑")}");
                }

                idx += len;
            }

            if (checkedBlock)
            {
                stat.TextBlocks++;
            }
            if (pattern.Length > 0 && stat.Pattern.Length < 120)
            {
                stat.Pattern += pattern.ToString();
            }
        }

        // —— 天气图标（WeatherPackIconControl 及其子图标） ——
        var seenControls = new HashSet<Control>();
        foreach (var container in items.GetVisualDescendants().OfType<Control>()
                     .Where(c => c.GetType().Name == "WeatherPackIconControl"))
        {
            foreach (var ctrl in new[] { container }.Concat(container.GetVisualDescendants().OfType<Control>()))
            {
                if (!seenControls.Add(ctrl) || !IsVisibleInMain(ctrl))
                {
                    continue;
                }

                var prop = GetWeatherForegroundProperty(ctrl.GetType());
                if (prop == null || IsInsideAccentMask(ctrl) || IsInsideNotificationOverlay(ctrl))
                {
                    continue;
                }

                var stat = GetStat(ctrl);
                if (ctrl.Bounds.Width <= 0.5 || ctrl.Bounds.Height <= 0.5)
                {
                    continue;
                }

                var tl = ctrl.TranslatePoint(new Point(0, 0), this);
                var br = ctrl.TranslatePoint(new Point(ctrl.Bounds.Width, ctrl.Bounds.Height), this);
                if (tl == null || br == null)
                {
                    stat.Skipped++;
                    totalSkipped++;
                    continue;
                }

                var left = surfaceScreenX + tl.Value.X * scale;
                var right = surfaceScreenX + br.Value.X * scale;
                bool expectedWhite;
                if (right <= boundaryDip - 1.0)
                {
                    expectedWhite = false;
                }
                else if (left >= boundaryDip + 1.0)
                {
                    expectedWhite = true;
                }
                else
                {
                    stat.Skipped++;
                    totalSkipped++;
                    continue;
                }

                if (prop.GetValue(ctrl) is not ISolidColorBrush brush)
                {
                    stat.Skipped++;
                    totalSkipped++;
                    continue;
                }

                var color = brush.Color;
                if (color.A < 40 || !IsGrayscale(color, out var lum) || Math.Abs(lum - 0.5) < 0.15)
                {
                    stat.Skipped++;
                    totalSkipped++;
                    continue;
                }

                stat.Icons++;
                totalChecked++;
                var actualWhite = lum >= 0.5;
                if (actualWhite != expectedWhite)
                {
                    AddMismatch(stat,
                        $"天气图标 {ctrl.GetType().Name} x={left:F0}..{right:F0} 实际=#{(int)(lum * 255):X2} 期望={(expectedWhite ? "白" : "黑")}");
                }
            }
        }

        // —— 分割线 ——
        foreach (var line in items.GetVisualDescendants().OfType<Line>())
        {
            if (!IsVisibleInMain(line) || IsInsideAccentMask(line) || IsInsideNotificationOverlay(line))
            {
                continue;
            }

            if (line.Stroke is not ISolidColorBrush brush)
            {
                continue;
            }

            var stat = GetStat(line);
            if (line.Bounds.Width <= 0.5)
            {
                continue;
            }

            var tl = line.TranslatePoint(new Point(0, 0), this);
            if (tl == null)
            {
                stat.Skipped++;
                totalSkipped++;
                continue;
            }

            var left = surfaceScreenX + tl.Value.X * scale;
            var right = left + line.Bounds.Width * scale;
            bool expectedWhite;
            if (right <= boundaryDip - 1.0)
            {
                expectedWhite = false;
            }
            else if (left >= boundaryDip + 1.0)
            {
                expectedWhite = true;
            }
            else
            {
                stat.Skipped++;
                totalSkipped++;
                continue;
            }

            var color = brush.Color;
            if (color.A < 40 || !IsGrayscale(color, out var lum) || Math.Abs(lum - 0.5) < 0.15)
            {
                stat.Skipped++;
                totalSkipped++;
                continue;
            }

            stat.Lines++;
            totalChecked++;
            var actualWhite = lum >= 0.5;
            if (actualWhite != expectedWhite)
            {
                AddMismatch(stat,
                    $"分割线 x={left:F0}..{right:F0} 实际=#{(int)(lum * 255):X2} 期望={(expectedWhite ? "白" : "黑")}");
            }
        }

        var ordered = stats.Values.Where(s => s.TextChars > 0 || s.Icons > 0 || s.Lines > 0 || s.Skipped > 0 || s.TextBlocks > 0)
            .OrderBy(s => s.Order).ToList();
        var sb = new StringBuilder();
        sb.Append($"组件={ordered.Count} 检查字符={totalChecked} 失败={totalFailed} 跳过={totalSkipped} 屏幕左={glassScreenRect.X:F0} 比例={scale:F2} 分界={boundaryDip:F0} 局部界={(boundaryDip - surfaceScreenX) / scale:F0}");
        foreach (var stat in ordered)
        {
            sb.Append('\n');
            sb.Append($"{stat.TypeName}#{stat.Index}({stat.Hint}) 文本块={stat.TextBlocks} 字符={stat.TextChars} 图标={stat.Icons} 分割线={stat.Lines} 跳过={stat.Skipped} 失败={stat.Failed} {stat.Geometry} 模式={stat.Pattern}");
        }

        if (mismatches.Count > 0)
        {
            sb.Append("\n不匹配：");
            foreach (var mismatch in mismatches)
            {
                sb.Append('\n').Append(mismatch);
            }
        }

        pass = totalChecked > 0 && totalFailed == 0;
        return sb.ToString();
    }
}
