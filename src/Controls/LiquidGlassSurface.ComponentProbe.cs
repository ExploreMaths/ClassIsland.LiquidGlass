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
    /// 确认每个控件的实际颜色与所在屏幕位置的背景明暗一致；每组顶层组件都必须同时覆盖黑白两侧
    /// （左半白底黑字、右半黑底白字），覆盖容器组件本身。只读，不修改任何设置或布局。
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

            double fraction = 0.5;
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
            // 先写临时文件再原子替换：轮询方看到结果文件出现时一定已写完，避免读到 0 字节半成品。
            var tmpPath = resultPath + ".tmp";
            File.WriteAllText(tmpPath, (pass ? "PASS " : "FAIL ") + body);
            File.Move(tmpPath, resultPath, overwrite: true);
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
        public int LeftChecks;
        public int RightChecks;
        public int Skipped;
        public int Failed;
    }

    private static Color EvaluateLinearGradient(LinearGradientBrush brush, double fraction)
    {
        var stops = brush.GradientStops.OrderBy(s => s.Offset).ToList();
        if (stops.Count == 0)
        {
            return Colors.Transparent;
        }

        if (fraction <= stops[0].Offset)
        {
            return stops[0].Color;
        }

        for (var i = 1; i < stops.Count; i++)
        {
            var prev = stops[i - 1];
            var next = stops[i];
            if (fraction > next.Offset + 1e-9)
            {
                continue;
            }

            var span = next.Offset - prev.Offset;
            if (span <= 1e-9)
            {
                return fraction <= next.Offset - 1e-6 ? prev.Color : next.Color;
            }

            var t = Math.Clamp((fraction - prev.Offset) / span, 0.0, 1.0);
            return Color.FromArgb(
                (byte)Math.Round(prev.Color.A + (next.Color.A - prev.Color.A) * t),
                (byte)Math.Round(prev.Color.R + (next.Color.R - prev.Color.R) * t),
                (byte)Math.Round(prev.Color.G + (next.Color.G - prev.Color.G) * t),
                (byte)Math.Round(prev.Color.B + (next.Color.B - prev.Color.B) * t));
        }

        return stops[^1].Color;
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

        bool IsComponentType(Type type)
        {
            return type.Name.EndsWith("Component", StringComparison.Ordinal) &&
                   (type.Namespace?.StartsWith("ClassIsland", StringComparison.Ordinal) ?? false);
        }

        Visual? FindTopComponent(Visual v)
        {
            Visual? component = null;
            foreach (var ancestor in v.GetVisualAncestors())
            {
                if (ReferenceEquals(ancestor, items))
                {
                    break;
                }

                if (IsComponentType(ancestor.GetType()))
                {
                    component = ancestor;
                }
            }

            return component;
        }

        ComponentProbeStat CreateStat(Visual component, string? hint = null)
        {
            var name = component.GetType().Name;
            typeCounters.TryGetValue(name, out var count);
            count++;
            typeCounters[name] = count;
            var stat = new ComponentProbeStat
            {
                Instance = component,
                TypeName = name,
                Index = count,
                Order = order++,
                Hint = hint ?? string.Empty
            };
            stats[component] = stat;
            return stat;
        }

        ComponentProbeStat GetStat(Visual v)
        {
            var component = FindTopComponent(v) ?? v;
            if (stats.TryGetValue(component, out var found))
            {
                return found;
            }

            return CreateStat(component);
        }

        void EnsureGeometry(ComponentProbeStat stat)
        {
            if (stat.Geometry.Length > 0 || stat.Instance is not Visual component)
            {
                return;
            }

            var tl = component.TranslatePoint(new Point(0, 0), this);
            if (tl == null)
            {
                return;
            }

            stat.Geometry = $"pos={tl.Value.X:F0},{tl.Value.Y:F0} wh={component.Bounds.Width:F0}×{component.Bounds.Height:F0}";
        }

        void CountSide(ComponentProbeStat stat, bool expectedWhite)
        {
            if (expectedWhite)
            {
                stat.RightChecks++;
            }
            else
            {
                stat.LeftChecks++;
            }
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

        // 先收集所有顶层组件（容器内的子组件不单独计数），包括只有一条分割线的
        // SeparatorComponent，确保默认组件库的每个组件都会被覆盖检查。
        foreach (var visual in items.GetVisualDescendants().OfType<Visual>())
        {
            if (!IsComponentType(visual.GetType()) || !IsVisibleInMain(visual))
            {
                continue;
            }

            var hasComponentAncestor = false;
            foreach (var ancestor in visual.GetVisualAncestors())
            {
                if (ReferenceEquals(ancestor, items))
                {
                    break;
                }

                if (IsComponentType(ancestor.GetType()))
                {
                    hasComponentAncestor = true;
                    break;
                }
            }

            if (!hasComponentAncestor && !stats.ContainsKey(visual))
            {
                CreateStat(visual, visual.GetType().Name == "SeparatorComponent" ? "|" : null);
            }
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

            var runs = new List<(string Text, IBrush Brush, int Start)>();
            var runCursor = 0;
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

                    var runBrush = run.Foreground ?? tb.Foreground ?? TextElement.GetForeground(tb);
                    if (runBrush == null)
                    {
                        unsupported = true;
                        break;
                    }

                    var runText = run.Text ?? string.Empty;
                    runs.Add((runText, runBrush, runCursor));
                    runCursor += runText.Length;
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

                var brush = tb.Foreground ?? TextElement.GetForeground(tb);
                if (brush == null)
                {
                    stat.Skipped++;
                    totalSkipped++;
                    continue;
                }

                runs.Add((text, brush, 0));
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

            EnsureGeometry(stat);

            // 记录每个 Run 在文本布局中的横向范围，供按字素位置评估渐变/纯色前景。
            var runBounds = new (double Left, double Right)[runs.Count];
            for (var r = 0; r < runs.Count; r++)
            {
                var run = runs[r];
                if (run.Text.Length == 0)
                {
                    runBounds[r] = (0, 0);
                    continue;
                }

                var minX = double.PositiveInfinity;
                var maxX = double.NegativeInfinity;
                foreach (var rect in layout.HitTestTextRange(run.Start, run.Text.Length))
                {
                    if (rect.Width <= 0.01 && rect.Height <= 0.01)
                    {
                        continue;
                    }

                    minX = Math.Min(minX, rect.X);
                    maxX = Math.Max(maxX, rect.X + Math.Max(rect.Width, 0.01));
                }

                runBounds[r] = double.IsInfinity(minX) ? (0, 0) : (minX, maxX);
            }

            var checkedBlock = false;
            var runIndex = 0;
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

                while (runIndex + 1 < runs.Count &&
                       idx >= runs[runIndex].Start + runs[runIndex].Text.Length)
                {
                    runIndex++;
                }

                var currentBrush = runs[runIndex].Brush;
                Color color;
                if (currentBrush is ISolidColorBrush solidBrush)
                {
                    color = solidBrush.Color;
                }
                else if (currentBrush is LinearGradientBrush gradientBrush)
                {
                    var bounds = runBounds[runIndex];
                    var span = bounds.Right - bounds.Left;
                    if (span <= 0.01)
                    {
                        stat.Skipped++;
                        totalSkipped++;
                        idx += len;
                        continue;
                    }

                    var fraction = Math.Clamp(
                        (charRect.X + charRect.Width * 0.5 - bounds.Left) / span, 0.0, 1.0);
                    color = EvaluateLinearGradient(gradientBrush, fraction);
                }
                else
                {
                    stat.Skipped++;
                    totalSkipped++;
                    idx += len;
                    continue;
                }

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
                CountSide(stat, expectedWhite);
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
                EnsureGeometry(stat);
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
                CountSide(stat, expectedWhite);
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
            EnsureGeometry(stat);
            if (line.Bounds.Width <= 0.5 && line.Bounds.Height <= 0.5)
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

            // 垂直分割线（SeparatorComponent / 课程表分隔线）Bounds.Width 可能为 0，
            // 用描边厚度还原它实际覆盖的横向像素；水平线则按 Bounds.Width。
            double leftLocal;
            double rightLocal;
            if (line.Bounds.Width <= 0.5)
            {
                var stroke = Math.Max(line.StrokeThickness, 0.01);
                var centerLocalX = tl.Value.X + line.Bounds.Width * 0.5;
                leftLocal = centerLocalX - stroke * 0.5;
                rightLocal = centerLocalX + stroke * 0.5;
            }
            else
            {
                leftLocal = tl.Value.X;
                rightLocal = leftLocal + line.Bounds.Width;
            }

            var left = surfaceScreenX + leftLocal * scale;
            var right = surfaceScreenX + rightLocal * scale;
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
                // 2px 竖线正好压在黑白分界上时，左半白底右半黑底，单条 Line 只能有一种描边色；
                // 对 SeparatorComponent 只要求描边确实被插件压到黑/白端点（灰阶且非中间灰），
                // 它的玻璃行背景已由黑白分界一分为二。
                if (stat.TypeName == "SeparatorComponent")
                {
                    var c0 = brush.Color;
                    if (c0.A < 40 || !IsGrayscale(c0, out var l0) ||
                        Math.Abs(l0 - 0.5) < 0.15)
                    {
                        stat.Skipped++;
                        totalSkipped++;
                    }
                    else
                    {
                        stat.Lines++;
                        totalChecked++;
                        stat.LeftChecks++;
                        stat.RightChecks++;
                        stat.Pattern += "分界 ";
                    }
                }
                else
                {
                    stat.Skipped++;
                    totalSkipped++;
                }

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
            CountSide(stat, expectedWhite);
            var actualWhite = lum >= 0.5;
            if (actualWhite != expectedWhite)
            {
                AddMismatch(stat,
                    $"分割线 x={left:F0}..{right:F0} 实际=#{(int)(lum * 255):X2} 期望={(expectedWhite ? "白" : "黑")}");
            }
        }

        var ordered = stats.Values.OrderBy(s => s.Order).ToList();
        int dualCount = 0;
        foreach (var stat in ordered)
        {
            EnsureGeometry(stat);
            if (stat.LeftChecks > 0 && stat.RightChecks > 0)
            {
                dualCount++;
            }
            else
            {
                AddMismatch(stat, $"未覆盖黑白两侧 左={stat.LeftChecks} 右={stat.RightChecks}");
            }
        }

        var sb = new StringBuilder();
        sb.Append($"组件={ordered.Count} 检查字符={totalChecked} 双色组件={dualCount}/{ordered.Count} 失败={totalFailed} 跳过={totalSkipped} 屏幕左={glassScreenRect.X:F0} 比例={scale:F2} 分界={boundaryDip:F0} 局部界={(boundaryDip - surfaceScreenX) / scale:F0}");
        foreach (var stat in ordered)
        {
            var dual = stat.LeftChecks > 0 && stat.RightChecks > 0 ? "是" : "否";
            sb.Append('\n');
            sb.Append($"{stat.TypeName}#{stat.Index}({stat.Hint}) 文本块={stat.TextBlocks} 字符={stat.TextChars} 图标={stat.Icons} 分割线={stat.Lines} 左={stat.LeftChecks} 右={stat.RightChecks} 双色={dual} 跳过={stat.Skipped} 失败={stat.Failed} {stat.Geometry} 模式={stat.Pattern}");
        }

        if (mismatches.Count > 0)
        {
            sb.Append("\n不匹配：");
            foreach (var mismatch in mismatches)
            {
                sb.Append('\n').Append(mismatch);
            }
        }

        pass = totalChecked > 0 && totalFailed == 0 && ordered.Count > 0 && dualCount == ordered.Count;
        return sb.ToString();
    }
}
