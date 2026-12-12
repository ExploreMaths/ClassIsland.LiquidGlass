using System.Runtime.InteropServices;
using System.Text;

namespace ClassIsland.LiquidGlass.Rendering.Dcomp;

/// <summary>
/// 直接调用系统自带的 d3dcompiler_47 编译 HLSL。
/// 源串以 UTF-8 字节提交，长度按字节数给出：驱动层按字节解析，若把字符串长度当作字节
/// 长度传入，含多字节字符的注释会把源码截断，编译报「unexpected end of file」。
/// </summary>
internal static class HlslCompiler
{
    private const string Library = "d3dcompiler_47.dll";
    private const string SourceName = "lg-dcomp.hlsl";
    private const uint OptimizationLevel3 = 3;

    private const int BufferPointerSlot = 3;
    private const int BufferSizeSlot = 4;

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
    /// 编译指定入口点，返回字节码。失败时抛出包含编译器诊断信息的异常。
    /// </summary>
    public static ReadOnlyMemory<byte> Compile(string source, string entryPoint, string profile)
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

    /// <summary>
    /// 读取 ID3DBlob 的内容。该接口只有 GetBufferPointer 与 GetBufferSize 两个方法，
    /// 位置在 IUnknown 之后，故按虚表槽位直接调用，避免为两种 blob 各引一套封装。
    /// </summary>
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
