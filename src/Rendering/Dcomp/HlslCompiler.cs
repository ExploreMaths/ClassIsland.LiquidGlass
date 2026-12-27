using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace ClassIsland.LiquidGlass.Rendering.Dcomp;

/// <summary>
/// 直接调用系统自带的 d3dcompiler_47 编译 HLSL，并提供内存 + 磁盘两级 DXBC 缓存。
/// 源串以 UTF-8 字节提交，长度按字节数给出：驱动层按字节解析，若把字符串长度当作字节
/// 长度传入，含多字节字符的注释会把源码截断，编译报「unexpected end of file」。
///
/// 缓存键包含源文本 SHA-256、入口点、profile、优化级别与 d3dcompiler_47.dll 文件版本，
/// 系统/编译器升级或 HLSL 任一字符改动都会自动换键，不会误用旧字节码。
/// 缓存目录默认 %LOCALAPPDATA%\ClassIsland\ShaderCache（当前用户可写，无需管理员权限），
/// 可用环境变量 LG_SHADER_CACHE_DIR 覆盖目录、LG_SHADER_CACHE=0 临时关闭。
/// </summary>
internal static class HlslCompiler
{
    private const string Library = "d3dcompiler_47.dll";
    private const string SourceName = "lg-dcomp.hlsl";
    private const uint OptimizationLevel3 = 3;
    private const int CacheSchemaVersion = 1;

    private const int BufferPointerSlot = 3;
    private const int BufferSizeSlot = 4;

    private static readonly ConcurrentDictionary<string, byte[]> MemoryCache = new(StringComparer.Ordinal);

    private static long _memHits;
    private static long _diskHits;
    private static long _compileCount;
    private static long _d3dCompileMs;

    public static long MemHitCount => Interlocked.Read(ref _memHits);
    public static long DiskHitCount => Interlocked.Read(ref _diskHits);
    public static long CompileCount => Interlocked.Read(ref _compileCount);
    public static long D3DCompileMilliseconds => Interlocked.Read(ref _d3dCompileMs);

    [DllImport(Library, ExactSpelling = true, CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(
        IntPtr sourceData,
        nuint sourceSize,
        string sourceName,
        IntPtr defines,
        IntPtr include,
        string entryPoint,
        string target,
        uint flags1,
        uint flags2,
        out IntPtr code,
        out IntPtr errorMessages);

    /// <summary>
    /// 编译指定入口点，返回字节码。命中内存或磁盘缓存时不再调用 D3DCompile；
    /// 失败时抛出包含编译器诊断信息的异常。
    /// </summary>
    public static ReadOnlyMemory<byte> Compile(string source, string entryPoint, string profile)
    {
        string key = ComputeCacheKey(source, entryPoint, profile);
        if (MemoryCache.TryGetValue(key, out byte[]? inMemory) && IsValidDxbc(inMemory))
        {
            Interlocked.Increment(ref _memHits);
            return inMemory;
        }

        string? cacheFile = GetCacheFilePath(key);
        if (cacheFile != null && TryReadCacheFile(cacheFile, out byte[]? diskBytes))
        {
            MemoryCache[key] = diskBytes;
            Interlocked.Increment(ref _diskHits);
            return diskBytes;
        }

        var sw = Stopwatch.StartNew();
        byte[] bytecode = CompileNative(source, entryPoint, profile);
        sw.Stop();
        Interlocked.Increment(ref _compileCount);
        Interlocked.Add(ref _d3dCompileMs, sw.ElapsedMilliseconds);

        MemoryCache[key] = bytecode;
        if (cacheFile != null && IsValidDxbc(bytecode))
        {
            TryWriteCacheFile(cacheFile, bytecode);
        }

        return bytecode;
    }

    /// <summary>仅供自检/探针清空内存缓存并重置计数，不影响磁盘文件。</summary>
    internal static void ResetMemoryCacheForTests()
    {
        MemoryCache.Clear();
        Interlocked.Exchange(ref _memHits, 0);
        Interlocked.Exchange(ref _diskHits, 0);
        Interlocked.Exchange(ref _compileCount, 0);
        Interlocked.Exchange(ref _d3dCompileMs, 0);
    }

    private static string ComputeCacheKey(string source, string entryPoint, string profile)
    {
        string compilerStamp = GetCompilerStamp();
        string material = string.Join("\n",
            $"schema={CacheSchemaVersion}",
            $"compiler={compilerStamp}",
            $"profile={profile}",
            $"entry={entryPoint}",
            $"flags1={OptimizationLevel3}",
            source);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return Convert.ToHexString(hash);
    }

    private static string GetCompilerStamp()
    {
        try
        {
            string path = Path.Combine(Environment.SystemDirectory, Library);
            var info = FileVersionInfo.GetVersionInfo(path);
            long len = new FileInfo(path).Length;
            return $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}:{len}";
        }
        catch
        {
            return "unknown";
        }
    }

    private static string? GetCacheFilePath(string key)
    {
        if (string.Equals(Environment.GetEnvironmentVariable("LG_SHADER_CACHE"), "0", StringComparison.Ordinal))
        {
            return null;
        }
        try
        {
            string? dir = Environment.GetEnvironmentVariable("LG_SHADER_CACHE_DIR");
            if (string.IsNullOrWhiteSpace(dir))
            {
                dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ClassIsland", "ShaderCache");
            }
            return Path.Combine(dir, key + ".dxbc");
        }
        catch
        {
            return null;
        }
    }

    private static bool IsValidDxbc(byte[]? bytes)
    {
        if (bytes == null || bytes.Length < 32 || (bytes.Length & 3) != 0)
        {
            return false;
        }
        // DXBC 容器头：0..3 'DXBC'，24..27 容器总字节数（必须与文件长度一致）
        if (bytes[0] != 0x44 || bytes[1] != 0x58 || bytes[2] != 0x42 || bytes[3] != 0x43)
        {
            return false;
        }
        uint declaredSize = BitConverter.ToUInt32(bytes, 24);
        return declaredSize == (uint)bytes.Length;
    }

    private static bool TryReadCacheFile(string path, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        try
        {
            if (!File.Exists(path)) return false;
            byte[] data = File.ReadAllBytes(path);
            if (!IsValidDxbc(data))
            {
                // 损坏缓存：尽力删掉，下次编译后重写干净副本
                try { File.Delete(path); } catch { }
                return false;
            }
            bytes = data;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryWriteCacheFile(string path, byte[] bytes)
    {
        string? tmp = null;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir)) return;
            Directory.CreateDirectory(dir);
            tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // 磁盘不可写、只读或杀软拦截时静默退回无缓存模式，绝不影响插件启动。
            if (tmp != null)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    private static byte[] CompileNative(string source, string entryPoint, string profile)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(source);
        IntPtr buffer = Marshal.AllocHGlobal(utf8.Length + 1);
        try
        {
            Marshal.Copy(utf8, 0, buffer, utf8.Length);
            Marshal.WriteByte(buffer, utf8.Length, 0);

            int hr = D3DCompile(buffer, (nuint)utf8.Length, SourceName, IntPtr.Zero, IntPtr.Zero,
                entryPoint, profile, OptimizationLevel3, 0, out IntPtr code, out IntPtr errors);

            string message = errors != IntPtr.Zero ? ReadBlobText(errors) : string.Empty;
            ReleaseBlob(errors);

            if (hr < 0 || code == IntPtr.Zero)
            {
                ReleaseBlob(code);
                throw new InvalidOperationException(
                    message.Length > 0 ? message : $"HRESULT 0x{hr:X8}");
            }

            byte[] bytecode = ReadBlobBytes(code);
            ReleaseBlob(code);
            return bytecode;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static byte[] ReadBlobBytes(IntPtr blob)
    {
        int size = checked((int)ReadBlobSize(blob));
        byte[] data = new byte[size];
        if (size > 0)
        {
            Marshal.Copy(ReadBlobPointer(blob), data, 0, size);
        }

        return data;
    }

    private static string ReadBlobText(IntPtr blob)
    {
        int size = checked((int)ReadBlobSize(blob));
        return size <= 0
            ? string.Empty
            : Marshal.PtrToStringAnsi(ReadBlobPointer(blob), size) ?? string.Empty;
    }

    private static IntPtr ReadBlobPointer(IntPtr blob)
    {
        IntPtr vtable = Marshal.ReadIntPtr(blob);
        var getter = Marshal.GetDelegateForFunctionPointer<GetBufferPointer>(
            Marshal.ReadIntPtr(vtable, BufferPointerSlot * IntPtr.Size));
        return getter(blob);
    }

    private static nuint ReadBlobSize(IntPtr blob)
    {
        IntPtr vtable = Marshal.ReadIntPtr(blob);
        var getter = Marshal.GetDelegateForFunctionPointer<GetBufferSize>(
            Marshal.ReadIntPtr(vtable, BufferSizeSlot * IntPtr.Size));
        return getter(blob);
    }

    private static void ReleaseBlob(IntPtr blob)
    {
        if (blob != IntPtr.Zero)
        {
            Marshal.Release(blob);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr GetBufferPointer(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint GetBufferSize(IntPtr self);
}
