// ddcap：用 DXGI Desktop Duplication 抓取当前显示输出上的最后合成画面并写成 32 位 BMP。
//
// 用途：E2E 里用 GDI（CopyFromScreen / BitBlt）抓屏来判定「DWM 玻璃是否上屏」。GDI 抓屏本身
// 会扰动 DWM（截图期间出现整屏重绘、dcomp 表面集中呈现），因此需要一条独立的、不经过 GDI
// 的抓屏路径作对照：若 DD 画面里有玻璃而 GDI 截图里没有，则说明「玻璃没上屏」的结论是抓屏方式造成的。
//
// 用法：ddcap <out.bmp> [waitMs=2500] [sampleX,sampleY ...]
// 输出：stdout 打印 W/H、帧数、以及每个采样点的 BGR 十六进制值（与载荷日志同格式，方便对照）。
//
// 逐帧轨迹模式：ddcap trace <out.csv> <durationMs> <x,y> [x,y ...]
//   持续抓取 durationMs 毫秒内每一帧 DD 画面，逐帧把每个采样点的 RGB 写进 CSV（首列 t_ms 为抓到此帧的时刻）。
//   用于「同帧」判定：背景整块翻转时，比对壁纸点与玻璃点是否在同一帧切换（玻璃比画面慢 1 帧会出现错帧）。
//
// 稳态闪耀模式：ddcap flick <out.csv> <durationMs> <gx> <rx> <y0> <y1>
//   连续抓取 durationMs 内每一帧 DD 画面，逐帧把「玻璃列 x=gx」与「裸壁纸列 x=rx」在 y0..y1 行上的
//   平均色差（逐行 |dR|+|dG|+|dB| 求均值）写进 CSV：t_ms,diff,meanR,meanG,meanB。
//   玻璃在时两列存在固定色差；玻璃没画上屏/被覆盖时两列同色，diff≈0。用来逐帧判「玻璃是否在闪」。
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

internal static unsafe class Program
{
    private static int Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.WriteLine("usage: ddcap <out.bmp> [waitMs] [x,y ...]");
            return 1;
        }

        var outPath = args[0];
        var traceMode = outPath == "trace";
        var flickMode = outPath == "flick";
        if (traceMode && args.Length < 4)
        {
            Console.WriteLine("usage: ddcap trace <out.csv> <durationMs> <x,y> [x,y ...]");
            return 1;
        }
        if (flickMode && args.Length < 7)
        {
            Console.WriteLine("usage: ddcap flick <out.csv> <durationMs> <gx> <rx> <y0> <y1>");
            return 1;
        }

        // trace 模式的参数位置与单图模式不同（args[1] 是 CSV 路径，args[2] 是持续毫秒数），
        // 所以 waitMs 不能在分支之前直接 int.Parse(args[1])——那会把 CSV 路径当数字解析。
        int waitMs;
        var samples = new List<(int X, int Y)>();
        int flickGx = 0, flickRx = 0, flickY0 = 0, flickY1 = 0;
        string? flickFrameDir = null;
        int flickFx0 = 0, flickFy0 = 0, flickFx1 = 0, flickFy1 = 0;
        if (flickMode)
        {
            outPath = args[1];
            waitMs = int.Parse(args[2]);
            flickGx = int.Parse(args[3]);
            flickRx = int.Parse(args[4]);
            flickY0 = int.Parse(args[5]);
            flickY1 = int.Parse(args[6]);
            // 可选：flick 同时把每一帧的裁切区域落盘成 BMP（fNNNN.bmp + timeline.csv），用来合成录屏视频。
            if (args.Length >= 8) flickFrameDir = args[7];
            if (args.Length >= 12)
            {
                flickFx0 = int.Parse(args[8]);
                flickFy0 = int.Parse(args[9]);
                flickFx1 = int.Parse(args[10]);
                flickFy1 = int.Parse(args[11]);
            }
        }
        else if (traceMode)
        {
            outPath = args[1];
            waitMs = int.Parse(args[2]);
            for (var i = 3; i < args.Length; i++)
            {
                var p = args[i].Split(',');
                if (p.Length == 2) samples.Add((int.Parse(p[0]), int.Parse(p[1])));
            }

            if (samples.Count == 0)
            {
                Console.WriteLine("usage: ddcap trace <out.csv> <durationMs> <x,y> [x,y ...]");
                return 1;
            }
        }
        else
        {
            waitMs = args.Length > 1 ? int.Parse(args[1]) : 2500;
            for (var i = 2; i < args.Length; i++)
            {
                var p = args[i].Split(',');
                if (p.Length == 2) samples.Add((int.Parse(p[0]), int.Parse(p[1])));
            }
        }

        ID3D11Device device;
        ID3D11DeviceContext context;
        var hr = D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_0 }, out device, out context);
        if (hr.Failure)
        {
            hr = D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_0 }, out device, out context);
        }

        if (hr.Failure)
        {
            Console.WriteLine($"DDCAP device-failed hr=0x{(uint)hr.Code:X8}");
            return 2;
        }

        using (device)
        using (context)
        using (var factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false))
        {
            IDXGIOutputDuplication? dup = null;
            var bestArea = -1;
            var bestW = 0;
            var bestH = 0;
            for (uint a = 0; a < 8; a++)
            {
                if (factory.EnumAdapters1(a, out var adapter).Failure || adapter == null) break;
                using (adapter)
                {
                    for (uint o = 0; o < 8; o++)
                    {
                        if (adapter.EnumOutputs(o, out var output).Failure || output == null) break;
                        using (output)
                        {
                            var r = output.Description.DesktopCoordinates;
                            var w = (int)(r.Right - r.Left);
                            var h = (int)(r.Bottom - r.Top);
                            if (w * h <= bestArea) continue;
                            try
                            {
                                using var output1 = output.QueryInterface<IDXGIOutput1>();
                                var d = output1.DuplicateOutput(device);
                                dup?.Dispose();
                                dup = d;
                                bestArea = w * h;
                                bestW = w;
                                bestH = h;
                            }
                            catch (Exception ex)
                            {
                                Console.WriteLine($"DDCAP dup-fail adapter={a} output={o}: {ex.GetType().Name} {ex.Message}");
                            }
                        }
                    }
                }
            }

            if (dup == null)
            {
                Console.WriteLine("DDCAP no-duplication");
                return 3;
            }

            using (dup)
            {
                if (traceMode)
                {
                    return RunTrace(device, context, dup, outPath, waitMs, samples);
                }
                if (flickMode)
                {
                    return RunFlick(device, context, dup, outPath, waitMs, flickGx, flickRx, flickY0, flickY1,
                        flickFrameDir, flickFx0, flickFy0, flickFx1, flickFy1);
                }

                var sw = Stopwatch.StartNew();
                var frames = 0;
                var saved = false;
                byte[]? last = null;
                var lastW = 0;
                var lastH = 0;
                var lastPitch = 0;
                while (sw.ElapsedMilliseconds < waitMs)
                {
                    var res = dup.AcquireNextFrame(200, out var info, out var resource);
                    if (res.Failure || resource == null) continue;
                    using (resource)
                    using (var tex = resource.QueryInterface<ID3D11Texture2D>())
                    {
                        var desc = tex.Description;
                        using var staging = device.CreateTexture2D(new Texture2DDescription
                        {
                            Width = desc.Width,
                            Height = desc.Height,
                            MipLevels = 1,
                            ArraySize = 1,
                            Format = desc.Format,
                            SampleDescription = new SampleDescription(1, 0),
                            Usage = ResourceUsage.Staging,
                            BindFlags = BindFlags.None,
                            CPUAccessFlags = CpuAccessFlags.Read,
                            MiscFlags = ResourceOptionFlags.None
                        });
                        context.CopyResource(staging, tex);
                        var mapped = context.Map(staging, 0, MapMode.Read);
                        var w = (int)desc.Width;
                        var h = (int)desc.Height;
                        var pitch = (int)mapped.RowPitch;
                        if (last == null || last.Length != pitch * h)
                            last = new byte[pitch * h];
                        Marshal.Copy(mapped.DataPointer, last, 0, pitch * h);
                        context.Unmap(staging, 0);
                        lastW = w;
                        lastH = h;
                        lastPitch = pitch;
                        saved = true;
                    }

                    dup.ReleaseFrame();
                    frames++;
                }

                if (!saved || last == null)
                {
                    Console.WriteLine($"DDCAP no-frame wait={waitMs} dupW={bestW} dupH={bestH}");
                    return 4;
                }

                WriteBmp(outPath, last, lastW, lastH, lastPitch);
                var sb = new StringBuilder();
                sb.Append($"DDCAP ok {lastW}x{lastH} frames={frames} file={outPath}");
                foreach (var (x, y) in samples)
                {
                    if (x < 0 || y < 0 || x >= lastW || y >= lastH) continue;
                    fixed (byte* p = last)
                    {
                        var q = p + y * lastPitch + x * 4;
                        // 与载荷日志一致：打印 RGB 顺序（BMP 内存里是 BGRA）。
                        sb.Append($" ({x},{y})={q[2]:X2}{q[1]:X2}{q[0]:X2}");
                    }
                }

                Console.WriteLine(sb.ToString());
                return 0;
            }
        }
    }

    // 逐帧轨迹：durationMs 内每抓到一帧就记下每个采样点的 RGB，供上层逐帧判定「同帧」。
    // 只把每个采样点周围 3x3 的小块 CopySubresourceRegion 到一张很小的 staging 再 Map：
    // 整帧 CopyResource+Map 在 CI 虚拟显示上单帧要几百毫秒，采样率被压到 2~3Hz，
    // 看不出「错一帧」到底是真延迟还是两帧之间漏采；小块拷贝后每帧只剩几毫秒，能跟到逐帧。
    private static unsafe int RunTrace(ID3D11Device device, ID3D11DeviceContext context, IDXGIOutputDuplication dup,
        string csvPath, int durationMs, List<(int X, int Y)> pts)
    {
        const int Box = 3;
        var sw = Stopwatch.StartNew();
        ID3D11Texture2D? staging = null;
        var frames = 0;
        using var writer = new StreamWriter(csvPath, false, new UTF8Encoding(false));
        var header = new StringBuilder("t_ms");
        for (var i = 0; i < pts.Count; i++) header.Append($",x{i}_r,x{i}_g,x{i}_b");
        writer.WriteLine(header.ToString());

        while (sw.ElapsedMilliseconds < durationMs)
        {
            var res = dup.AcquireNextFrame(100, out _, out var resource);
            if (res.Failure || resource == null) continue;
            try
            {
                using var tex = resource.QueryInterface<ID3D11Texture2D>();
                var desc = tex.Description;
                var wpx = (int)desc.Width;
                var hpx = (int)desc.Height;
                if (staging == null || staging.Description.Width != (uint)(Box * pts.Count) || staging.Description.Height != Box)
                {
                    staging?.Dispose();
                    staging = device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = (uint)(Box * pts.Count),
                        Height = Box,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = desc.Format,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Staging,
                        BindFlags = BindFlags.None,
                        CPUAccessFlags = CpuAccessFlags.Read,
                        MiscFlags = ResourceOptionFlags.None
                    });
                }

                for (var i = 0; i < pts.Count; i++)
                {
                    var (x, y) = pts[i];
                    if (x < 1 || y < 1 || x >= wpx - 1 || y >= hpx - 1) continue;
                    var box = new Vortice.Mathematics.Box(x - 1, y - 1, 0, x + 2, y + 2, 1);
                    context.CopySubresourceRegion(staging, 0, (uint)(i * Box), 0, 0, tex, 0, box);
                }

                var mapped = context.Map(staging, 0, MapMode.Read);
                var pitch = (int)mapped.RowPitch;
                var line = new StringBuilder();
                line.Append(sw.Elapsed.TotalMilliseconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
                byte* basePtr = (byte*)mapped.DataPointer;
                for (var i = 0; i < pts.Count; i++)
                {
                    var (x, y) = pts[i];
                    if (x < 1 || y < 1 || x >= wpx - 1 || y >= hpx - 1)
                    {
                        line.Append(",-1,-1,-1");
                        continue;
                    }

                    // 每个采样点占一行 3 像素宽的小格，取中间行（第 1 行）中间列（第 1 列）。
                    var q = basePtr + pitch + (i * Box + 1) * 4;
                    // CSV 按 RGB 顺序写（内存里是 BGRA）。
                    line.Append($",{q[2]},{q[1]},{q[0]}");
                }

                context.Unmap(staging, 0);
                writer.WriteLine(line.ToString());
                frames++;
            }
            finally
            {
                dup.ReleaseFrame();
            }
        }

        staging?.Dispose();
        writer.Flush();
        Console.WriteLine($"DDCAP trace ok frames={frames} file={csvPath} durationMs={durationMs}");
        return frames > 0 ? 0 : 4;
    }

    // 稳态闪耀模式：durationMs 内每来一帧 DD 画面，就把「玻璃列 x=gx」与「裸壁纸列 x=rx」各 1 像素宽的
    // 竖条（y0..y1）CopySubresourceRegion 到一张 2×(y1-y0) 的 staging 纹理里，逐行求两列的平均色差。
    // 玻璃在时两列有固定色差（红底约 4.7、蓝底约 9.7）；玻璃没画上屏或被覆盖时两列同色，diff≈0。
    private static unsafe int RunFlick(ID3D11Device device, ID3D11DeviceContext context, IDXGIOutputDuplication dup,
        string csvPath, int durationMs, int gx, int rx, int y0, int y1,
        string? frameDir, int fx0, int fy0, int fx1, int fy1)
    {
        var h = y1 - y0;
        if (gx < 0 || rx < 0 || h <= 0)
        {
            Console.WriteLine("DDCAP flick bad-args");
            return 1;
        }
        var sw = Stopwatch.StartNew();
        ID3D11Texture2D? staging = null;
        var frames = 0;
        using var writer = new StreamWriter(csvPath, false, new UTF8Encoding(false));
        writer.WriteLine("t_ms,diff,meanR,meanG,meanB");
        ID3D11Texture2D? cropStaging = null;
        byte[]? cropBuf = null;
        var cropW = 0;
        var cropH = 0;
        StreamWriter? timeline = null;
        if (frameDir != null)
        {
            Directory.CreateDirectory(frameDir);
            timeline = new StreamWriter(Path.Combine(frameDir, "timeline.csv"), false, new UTF8Encoding(false));
            timeline.WriteLine("idx,t_ms,diff,meanR,meanG,meanB");
        }

        while (sw.ElapsedMilliseconds < durationMs)
        {
            var res = dup.AcquireNextFrame(100, out _, out var resource);
            if (res.Failure || resource == null) continue;
            try
            {
                using var tex = resource.QueryInterface<ID3D11Texture2D>();
                var desc = tex.Description;
                if (gx >= (int)desc.Width || rx >= (int)desc.Width || y1 > (int)desc.Height) continue;
                if (staging == null)
                {
                    staging = device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = 2,
                        Height = (uint)h,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = desc.Format,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Staging,
                        BindFlags = BindFlags.None,
                        CPUAccessFlags = CpuAccessFlags.Read,
                        MiscFlags = ResourceOptionFlags.None
                    });
                }

                context.CopySubresourceRegion(staging, 0, 0, 0, 0, tex, 0, new Vortice.Mathematics.Box(gx, y0, 0, gx + 1, y1, 1));
                context.CopySubresourceRegion(staging, 0, 1, 0, 0, tex, 0, new Vortice.Mathematics.Box(rx, y0, 0, rx + 1, y1, 1));
                var mapped = context.Map(staging, 0, MapMode.Read);
                var pitch = (int)mapped.RowPitch;
                byte* p = (byte*)mapped.DataPointer;
                double sum = 0;
                double sr = 0, sg = 0, sb = 0;
                var cnt = 0;
                for (var i = 0; i < h; i += 2)
                {
                    var row = p + i * pitch;
                    int gb = row[0], gg = row[1], gr = row[2];
                    int rb = row[4], rg = row[5], rr = row[6];
                    sum += Math.Abs(gr - rr) + Math.Abs(gg - rg) + Math.Abs(gb - rb);
                    sr += gr; sg += gg; sb += gb;
                    cnt++;
                }

                context.Unmap(staging, 0);
                var diff = cnt > 0 ? sum / (cnt * 3.0) : 0;
                var tMs = sw.Elapsed.TotalMilliseconds;
                writer.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "{0:F1},{1:F2},{2:F1},{3:F1},{4:F1}",
                    tMs, diff, cnt > 0 ? sr / cnt : 0, cnt > 0 ? sg / cnt : 0, cnt > 0 ? sb / cnt : 0));
                if (frameDir != null)
                {
                    if (cropStaging == null)
                    {
                        cropW = fx1 > fx0 ? Math.Min(fx1, (int)desc.Width) - fx0 : (int)desc.Width;
                        cropH = fy1 > fy0 ? Math.Min(fy1, (int)desc.Height) - fy0 : (int)desc.Height;
                        cropStaging = device.CreateTexture2D(new Texture2DDescription
                        {
                            Width = (uint)cropW,
                            Height = (uint)cropH,
                            MipLevels = 1,
                            ArraySize = 1,
                            Format = desc.Format,
                            SampleDescription = new SampleDescription(1, 0),
                            Usage = ResourceUsage.Staging,
                            BindFlags = BindFlags.None,
                            CPUAccessFlags = CpuAccessFlags.Read,
                            MiscFlags = ResourceOptionFlags.None
                        });
                        cropBuf = new byte[cropW * 4 * cropH];
                    }

                    context.CopySubresourceRegion(cropStaging, 0, 0, 0, 0, tex, 0,
                        new Vortice.Mathematics.Box(fx0, fy0, 0, fx0 + cropW, fy0 + cropH, 1));
                    var cm = context.Map(cropStaging, 0, MapMode.Read);
                    for (var yy = 0; yy < cropH; yy++)
                        Marshal.Copy((IntPtr)((byte*)cm.DataPointer + yy * cm.RowPitch), cropBuf!, yy * cropW * 4, cropW * 4);
                    context.Unmap(cropStaging, 0);
                    WriteBmp(Path.Combine(frameDir, $"f{frames:D4}.bmp"), cropBuf!, cropW, cropH, cropW * 4);
                    timeline!.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "{0},{1:F1},{2:F2},{3:F1},{4:F1},{5:F1}",
                        frames, tMs, diff, cnt > 0 ? sr / cnt : 0, cnt > 0 ? sg / cnt : 0, cnt > 0 ? sb / cnt : 0));
                    timeline.Flush();
                }

                frames++;
            }
            finally
            {
                dup.ReleaseFrame();
            }
        }

        staging?.Dispose();
        cropStaging?.Dispose();
        timeline?.Flush();
        timeline?.Dispose();
        writer.Flush();
        Console.WriteLine($"DDCAP flick ok frames={frames} file={csvPath} durationMs={durationMs}");
        return frames > 0 ? 0 : 4;
    }

    // 写 32 位 BI_RGB BMP（自下而上，行宽 4 字节对齐，BGRA 字节序与 D3D 的 B8G8R8A8 一致）。
    private static void WriteBmp(string path, byte[] data, int w, int h, int pitch)
    {
        var stride = w * 4;
        var size = 54 + stride * h;
        var header = new byte[54];
        header[0] = (byte)'B';
        header[1] = (byte)'M';
        BitConverter.GetBytes(size).CopyTo(header, 2);
        BitConverter.GetBytes(54).CopyTo(header, 10);
        BitConverter.GetBytes(40).CopyTo(header, 14);
        BitConverter.GetBytes(w).CopyTo(header, 18);
        BitConverter.GetBytes(h).CopyTo(header, 22);
        BitConverter.GetBytes((short)1).CopyTo(header, 26);
        BitConverter.GetBytes((short)32).CopyTo(header, 28);
        BitConverter.GetBytes(stride * h).CopyTo(header, 34);
        using var fs = File.Create(path);
        fs.Write(header, 0, 54);
        var row = new byte[stride];
        for (var y = h - 1; y >= 0; y--)
        {
            Buffer.BlockCopy(data, y * pitch, row, 0, stride);
            fs.Write(row, 0, stride);
        }
    }
}