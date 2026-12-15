using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Numerics;
using System.Text;
using ClassIsland.LiquidGlass;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace ClassIsland.LiquidGlass.Rendering.Dcomp;

/// <summary>
/// 模糊内核自检：在离屏纹理上渲染一张方波图，量出边缘的上升宽度与二阶差分，
/// 判定结果是否为连续高斯。E2E 在 Windows 上直接跑这一步，模糊一旦退化为稀疏采样就能被发现。
/// </summary>
/// <remarks>
/// 画面观感无法在 CI 里截图核对（玻璃本身被排除出捕获），但模糊是纯数值过程：
/// 方波边缘经过高斯后应当是单调上升、无振荡；稀疏采样则会在边缘两侧留下周期性的梳状起伏，
/// 也就是实测中看到的「散光」。这里把这件事量化成两条判据：
/// 边缘 10%→90% 的宽度应当对应 <c>2.563σ</c>，且整条剖面的二阶差分不得出现明显振荡。
/// </remarks>
internal static class BlurSelfTest
{
    private const int SourceSize = 512;
    private const int TargetSize = 256;
    private const int SquareStart = 128;
    private const int SquareEnd = 384;

    private const byte LowValue = 20;
    private const byte HighValue = 235;

    private static readonly double[] Cases = { 38.0, 4.8 };

    /// <summary>环境变量 <c>LG_BLUR_SELFTEST=1</summary> 时执行，结果写进诊断目录。</summary>
    public static void RunIfRequested()
    {
        if (Environment.GetEnvironmentVariable("LG_BLUR_SELFTEST") != "1")
        {
            return;
        }

        string json;
        try
        {
            json = Run();
        }
        catch (Exception ex)
        {
            json = "{\"pass\":false,\"error\":\"" + Escape(ex.Message) + "\"}";
        }

        try
        {
            var logPath = Diagnostics.LogPath;
            var dir = logPath == null ? null : Path.GetDirectoryName(logPath);
            if (dir != null)
            {
                File.WriteAllText(Path.Combine(dir, "blur-selftest.json"), json, Encoding.UTF8);
            }
        }
        catch
        {
            // 写文件失败不应影响插件运行。
        }

        // 完整结果已写入 blur-selftest.json，日志只留结论，避免一坨 JSON 淹没别的线索。
        Diagnostics.Log("[BlurTest] " + Summarize(json));
    }

    /// <summary>把自检 JSON 压成一行结论：通过与否，以及各档 sigma。</summary>
    private static string Summarize(string json)
    {
        var pass = json.Contains("\"pass\":true", StringComparison.Ordinal);
        var sigmas = System.Text.RegularExpressions.Regex
            .Matches(json, "\"sigma\":([0-9.]+)")
            .Select(m => m.Groups[1].Value)
            .ToArray();
        return $"pass={pass} sigma={string.Join('/', sigmas)}";
    }

    private static unsafe string Run()
    {
        ID3D11Device device;
        ID3D11DeviceContext context;
        var result = D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_0 }, out device, out context);
        if (result.Failure)
        {
            result = D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_0 }, out device, out context);
        }

        if (result.Failure)
        {
            return "{\"pass\":false,\"error\":\"无法创建设备\"}";
        }

        try
        {
            return Measure(device, context);
        }
        finally
        {
            device.Dispose();
            context.Dispose();
        }
    }

    private static unsafe string Measure(ID3D11Device device, ID3D11DeviceContext context)
    {
        var vs = device.CreateVertexShader(
            HlslCompiler.Compile(BackdropShaders.Common, BackdropShaders.VertexEntry, BackdropShaders.VertexProfile).Span);
        var psDown = device.CreatePixelShader(
            HlslCompiler.Compile(BackdropShaders.Common, BackdropShaders.DownEntry, BackdropShaders.PixelProfile).Span);
        var psBlur = device.CreatePixelShader(
            HlslCompiler.Compile(BackdropShaders.Common, BackdropShaders.BlurDenseEntry, BackdropShaders.PixelProfile).Span);

        var sampler = device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp
        });

        var raster = device.CreateRasterizerState(new RasterizerDescription
        {
            CullMode = CullMode.None,
            FillMode = FillMode.Solid,
            ScissorEnable = false
        });

        var cbuffer = device.CreateBuffer(new BufferDescription(
            (uint)Marshal.SizeOf<BackdropWindow.CbParams>(), BindFlags.ConstantBuffer,
            ResourceUsage.Dynamic, CpuAccessFlags.Write, ResourceOptionFlags.None, 0));

        var source = CreateSource(device, context);
        var sourceSrv = device.CreateShaderResourceView(source);

        var targetDesc = new Texture2DDescription
        {
            Width = TargetSize,
            Height = TargetSize,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };
        var a = device.CreateTexture2D(targetDesc);
        var aRtv = device.CreateRenderTargetView(a);
        var aSrv = device.CreateShaderResourceView(a);
        var b = device.CreateTexture2D(targetDesc);
        var bRtv = device.CreateRenderTargetView(b);
        var bSrv = device.CreateShaderResourceView(b);

        var staging = device.CreateTexture2D(new Texture2DDescription
        {
            Width = TargetSize,
            Height = TargetSize,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
            BindFlags = BindFlags.None,
            MiscFlags = ResourceOptionFlags.None
        });

        try
        {
            context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            context.VSSetShader(vs);
            context.PSSetSampler(0, sampler);
            context.VSSetConstantBuffer(0, cbuffer);
            context.PSSetConstantBuffer(0, cbuffer);
            context.RSSetState(raster);
            context.RSSetViewport(new Viewport(0, 0, TargetSize, TargetSize));

            var report = new StringBuilder();
            report.Append("{\"pass\":");
            var allPass = true;
            var cases = new StringBuilder();

            for (var i = 0; i < Cases.Length; i++)
            {
                var sigma = Cases[i];
                var sigmaTex = sigma * 0.5;
                var taps = (float)Math.Clamp(Math.Ceiling(3.0 * sigmaTex / 1.3), 3.0, 40.0);
                var stepTex = (float)(3.0 * sigmaTex / taps);
                var stepUv = stepTex / TargetSize;

                WriteConstants(context, cbuffer, sigma, Vector2.Zero, taps, stepTex, (float)sigmaTex);
                context.OMSetRenderTargets(aRtv);
                context.PSSetShader(psDown);
                context.PSSetShaderResource(0, sourceSrv);
                context.Draw(3, 0);
                context.Flush();

                var downStats = ReadStats(context, staging, a);

                WriteConstants(context, cbuffer, sigma, new Vector2(stepUv, 0), taps, stepTex, (float)sigmaTex);
                context.OMSetRenderTargets(bRtv);
                context.PSSetShader(psBlur);
                context.PSSetShaderResource(0, aSrv);
                context.Draw(3, 0);
                context.Flush();
                var hStats = ReadStats(context, staging, b);

                WriteConstants(context, cbuffer, sigma, new Vector2(0, stepUv), taps, stepTex, (float)sigmaTex);
                context.OMSetRenderTargets(aRtv);
                context.PSSetShaderResource(0, bSrv);
                context.Draw(3, 0);
                context.Flush();

                context.CopyResource(staging, a);
                var mapped = context.Map(staging, 0, MapMode.Read);
                byte[] pixels;
                try
                {
                    pixels = new byte[TargetSize * TargetSize];
                    for (var y = 0; y < TargetSize; y++)
                    {
                        var row = (byte*)mapped.DataPointer.ToPointer() + y * mapped.RowPitch;
                        Marshal.Copy((IntPtr)row, pixels, y * TargetSize, TargetSize);
                    }
                }
                finally
                {
                    context.Unmap(staging, 0);
                }

                var sampleCenter = pixels[128 * TargetSize + 128];
                var sampleLeft = pixels[128 * TargetSize + 40];
                var sampleRight = pixels[128 * TargetSize + 216];
                var sampleTop = pixels[64 * TargetSize + 128];

                var profileX = Profile(pixels, true);
                var profileY = Profile(pixels, false);

                var downMin = downStats.Item1;
                var downMax = downStats.Item2;
                var hMin = hStats.Item1;
                var hMax = hStats.Item2;

                var sigmaX = RiseWidth(profileX, out var secondX, out var monotoneX);
                var sigmaY = RiseWidth(profileY, out var secondY, out var monotoneY);

                var ok = monotoneX && monotoneY &&
                         secondX < 0.02 && secondY < 0.02 &&
                         Math.Abs(sigmaX - sigma) < 0.35 * sigma &&
                         Math.Abs(sigmaY - sigma) < 0.35 * sigma;

                allPass &= ok;
                if (i > 0)
                {
                    cases.Append(',');
                }

                cases.Append('{')
                    .Append("\"sigma\":").Append(sigma.ToString("F1")).Append(',')
                    .Append("\"taps\":").Append(taps.ToString("F0")).Append(',')
                    .Append("\"measuredX\":").Append(sigmaX.ToString("F2")).Append(',')
                    .Append("\"measuredY\":").Append(sigmaY.ToString("F2")).Append(',')
                    .Append("\"secondDiffX\":").Append(secondX.ToString("F4")).Append(',')
                    .Append("\"secondDiffY\":").Append(secondY.ToString("F4")).Append(',')
                    .Append("\"downMin\":").Append(downMin).Append(',')
                    .Append("\"downMax\":").Append(downMax).Append(',')
                    .Append("\"hMin\":").Append(hMin).Append(',')
                    .Append("\"hMax\":").Append(hMax).Append(',')
                    .Append("\"pxCenter\":").Append(sampleCenter).Append(',')
                    .Append("\"pxLeft\":").Append(sampleLeft).Append(',')
                    .Append("\"pxRight\":").Append(sampleRight).Append(',')
                    .Append("\"pxTop\":").Append(sampleTop).Append(',')
                    .Append("\"monotone\":").Append(monotoneX && monotoneY ? "true" : "false").Append(',')
                    .Append("\"pass\":").Append(ok ? "true" : "false")
                    .Append('}');
            }

            report.Append(allPass ? "true" : "false").Append(",\"cases\":[").Append(cases).Append("]}");
            return report.ToString();
        }
        finally
        {
            source.Dispose();
            sourceSrv.Dispose();
            a.Dispose();
            aRtv.Dispose();
            aSrv.Dispose();
            b.Dispose();
            bRtv.Dispose();
            bSrv.Dispose();
            staging.Dispose();
            sampler.Dispose();
            raster.Dispose();
            cbuffer.Dispose();
            vs.Dispose();
            psDown.Dispose();
            psBlur.Dispose();
        }
    }

    /// <summary>把一张纹理拷进暂存区，返回最小与最大亮度，用来判断某一趟是否真的写了内容。</summary>
    private static (byte Min, byte Max) ReadStats(ID3D11DeviceContext context, ID3D11Texture2D staging,
        ID3D11Texture2D source)
    {
        context.CopyResource(staging, source);
        var mapped = context.Map(staging, 0, MapMode.Read);
        try
        {
            byte min = 255;
            byte max = 0;
            unsafe
            {
                for (var y = 0; y < TargetSize; y++)
                {
                    var row = (byte*)mapped.DataPointer.ToPointer() + y * mapped.RowPitch;
                    for (var x = 0; x < TargetSize; x++)
                    {
                        var v = row[x * 4];
                        if (v < min) min = v;
                        if (v > max) max = v;
                    }
                }
            }

            return (min, max);
        }
        finally
        {
            context.Unmap(staging, 0);
        }
    }

    /// <summary>方波图：中间一块亮区，四周暗底，两条边各测试一个方向的模糊。</summary>
    private static unsafe ID3D11Texture2D CreateSource(ID3D11Device device, ID3D11DeviceContext context)
    {
        var texture = device.CreateTexture2D(new Texture2DDescription
        {
            Width = SourceSize,
            Height = SourceSize,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.Write,
            MiscFlags = ResourceOptionFlags.None
        });

        var mapped = context.Map(texture, 0, MapMode.WriteDiscard);
        try
        {
            for (var y = 0; y < SourceSize; y++)
            {
                var row = (byte*)mapped.DataPointer.ToPointer() + y * mapped.RowPitch;
                var insideY = y >= SquareStart && y < SquareEnd;
                for (var x = 0; x < SourceSize; x++)
                {
                    var insideX = x >= SquareStart && x < SquareEnd;
                    var value = insideX && insideY ? HighValue : LowValue;
                    var offset = x * 4;
                    row[offset] = value;
                    row[offset + 1] = value;
                    row[offset + 2] = value;
                    row[offset + 3] = 255;
                }
            }
        }
        finally
        {
            context.Unmap(texture, 0);
        }

        return texture;
    }

    /// <summary>取中心一行的横向剖面（或中心一列的纵向剖面），红色通道即亮度。</summary>
    private static double[] Profile(byte[] pixels, bool horizontal)
    {
        var values = new double[TargetSize];
        var center = TargetSize / 2;
        for (var i = 0; i < TargetSize; i++)
        {
            var x = horizontal ? i : center;
            var y = horizontal ? center : i;
            values[i] = pixels[y * TargetSize + x];
        }

        return values;
    }

    /// <summary>
    /// 由剖面的上升沿估出 sigma：10%→90% 的宽度等于 <c>2.563σ</c>。
    /// 同时给出归一化的最大二阶差分（振荡强度）与单调性。
    /// </summary>
    private static double RiseWidth(double[] values, out double maxSecondDiff, out bool monotone)
    {
        var range = HighValue - LowValue;
        var lowLevel = LowValue + 0.1 * range;
        var highLevel = LowValue + 0.9 * range;

        var start = -1;
        var end = -1;
        for (var i = 0; i < values.Length; i++)
        {
            if (start < 0 && values[i] >= lowLevel) start = i;
            if (start >= 0 && values[i] >= highLevel)
            {
                end = i;
                break;
            }
        }

        if (start < 0 || end < 0 || end <= start)
        {
            maxSecondDiff = 1.0;
            monotone = false;
            return 0.0;
        }

        var width = end - start;
        var sigma = width / 2.563;

        var maxDiff = 0.0;
        monotone = true;
        for (var i = Math.Max(1, start - 2); i < Math.Min(values.Length - 1, end + 2); i++)
        {
            var second = Math.Abs(values[i - 1] - 2 * values[i] + values[i + 1]);
            if (second > maxDiff) maxDiff = second;

            // 上升沿内出现下降即视为振荡（抖动容差取 0.5 灰阶，避免量化噪声误判）。
            if (i >= start - 1 && i < end + 1 && values[i + 1] < values[i] - 0.5)
            {
                monotone = false;
            }
        }

        maxSecondDiff = maxDiff / range;
        return sigma;
    }

    private static void WriteConstants(ID3D11DeviceContext context, ID3D11Buffer cbuffer, double sigma,
        Vector2 dir, float taps, float stepTex, float sigmaTex)
    {
        var cb = new BackdropWindow.CbParams
        {
            BX = SourceSize,
            BY = SourceSize,
            SX = SourceSize,
            SY = SourceSize,
            OX = 0,
            OY = 0,
            TX = SourceSize,
            TY = SourceSize,
            RefractionHeight = 1,
            RefractionAmount = 0,
            BlurRadius = (float)sigma,
            Saturation = 1,
            Brightness = 0,
            Contrast = 1,
            Opacity = 0,
            HighlightOpacity = 0,
            InnerShadowOpacity = 0,
            Chromatic = 0,
            DepthEffect = 0,
            StrokeWidth = 1,
            StrokeBlur = 0.25f,
            HighlightStyle = 0,
            BandCount = 0,
            RefractionPad = 0,
            BDX = dir.X,
            BDY = dir.Y,
            ShadowOy = 0,
            ShadowAlpha = 0.1f,
            InnerSigma = 1,
            FullRes = 0,
            ApplyColor = 0,
            BlurTaps = taps,
            BlurStepTex = stepTex,
            BlurSigmaTex = sigmaTex,
            PointerX = 0,
            PointerY = 0,
            PointerR = 0,
            PointerOn = 0
        };

        var mapped = context.Map(cbuffer, 0, MapMode.WriteDiscard);
        try
        {
            Marshal.StructureToPtr(cb, mapped.DataPointer, false);
        }
        finally
        {
            context.Unmap(cbuffer, 0);
        }
    }

    private static string Escape(string message)
    {
        return message.Replace("\\", "/").Replace("\"", "'").Replace("\r", " ").Replace("\n", " ");
    }
}
