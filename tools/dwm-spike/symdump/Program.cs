using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace SymDump
{
    /// <summary>
    /// 用公开符号服务器解析一个系统模块（默认 dwmcore.dll）里的函数符号，输出名称与 RVA。
    /// 只读分析：不注入、不挂钩、不修改任何模块。
    /// </summary>
    internal static class Program
    {
        private delegate bool EnumSymbolsCallback(IntPtr symbolInfo, uint symbolSize, IntPtr context);

        [DllImport("dbghelp.dll", SetLastError = true)]
        private static extern bool SymInitialize(IntPtr process, string? searchPath, bool invade);

        [DllImport("dbghelp.dll", SetLastError = true)]
        private static extern uint SymSetOptions(uint options);

        [DllImport("dbghelp.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern bool SymSetSearchPath(IntPtr process, string searchPath);

        [DllImport("dbghelp.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern ulong SymLoadModuleEx(IntPtr process, IntPtr file, string imageName, string? moduleName,
                                                   ulong baseOfDll, uint dllSize, IntPtr data, uint flags);

        [DllImport("dbghelp.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern bool SymEnumSymbols(IntPtr process, ulong baseOfDll, string mask,
                                                 EnumSymbolsCallback callback, IntPtr context);

        [DllImport("dbghelp.dll", SetLastError = true)]
        private static extern bool SymCleanup(IntPtr process);

        private const uint SYMOPT_UNDNAME = 0x00000002;
        private const uint SYMOPT_DEFERRED_LOADS = 0x00000004;

        private static int Main(string[] args)
        {
            string modulePath = args.Length > 0 ? args[0] : Path.Combine(Environment.SystemDirectory, "dwmcore.dll");
            string cacheDir = args.Length > 1 ? args[1] : @"C:\dwm-sym";
            string[] masks = args.Length > 2
                ? args[2].Split(',', StringSplitOptions.RemoveEmptyEntries)
                : new[] { "*Composit*", "*Present*", "*Frame*", "*Render*" };
            int maxPerMask = args.Length > 3 && int.TryParse(args[3], out int parsed) ? parsed : 40;

            if (!File.Exists(modulePath))
            {
                Console.WriteLine($"[ERROR] 找不到模块：{modulePath}");
                return 2;
            }

            Console.WriteLine($"dwmcore.dll = {modulePath}（{new FileInfo(modulePath).Length} 字节）");
            Console.WriteLine($"dbghelp 目录 = {Path.GetDirectoryName(Environment.ProcessPath)}");

            IntPtr process = GetCurrentProcess();
            string symbolPath = $"srv*{cacheDir}*https://msdl.microsoft.com/download/symbols";

            SymSetOptions(SYMOPT_UNDNAME | SYMOPT_DEFERRED_LOADS);
            if (!SymInitialize(process, null, false))
            {
                Console.WriteLine($"[ERROR] SymInitialize 失败，err={Marshal.GetLastWin32Error()}");
                return 3;
            }

            SymSetSearchPath(process, symbolPath);
            Console.WriteLine($"符号路径 = {symbolPath}");

            var stopwatch = Stopwatch.StartNew();
            ulong moduleBase = SymLoadModuleEx(process, IntPtr.Zero, modulePath, "dwmcore", 0, 0, IntPtr.Zero, 0);
            stopwatch.Stop();
            if (moduleBase == 0)
            {
                Console.WriteLine($"[ERROR] SymLoadModuleEx 失败，err={Marshal.GetLastWin32Error()}");
                SymCleanup(process);
                return 4;
            }

            Console.WriteLine($"符号加载完成，基址=0x{moduleBase:X}，耗时 {stopwatch.Elapsed.TotalSeconds:F1}s");

            int total = 0;
            foreach (string mask in masks)
            {
                Console.WriteLine();
                Console.WriteLine($"===== 通配符 {mask} =====");

                var hits = new List<string>();
                int firstByte = -1;
                bool ok = SymEnumSymbols(process, moduleBase, mask, (info, _, _) =>
                {
                    // 回调的第一个参数实际是 SYMBOL_INFO 指针（首字段 SizeOfStruct = 88），
                    // 不是符号名字符串；按结构体偏移读取地址与名称。
                    if (firstByte < 0 && info != IntPtr.Zero)
                    {
                        firstByte = Marshal.ReadInt32(info, 0);
                    }

                    if (info == IntPtr.Zero) return true;

                    long address = Marshal.ReadInt64(info, 56);
                    int nameLen = Marshal.ReadInt32(info, 76);
                    if (address == 0 || nameLen <= 0) return true;

                    string name = Marshal.PtrToStringAnsi(info + 84, nameLen) ?? string.Empty;
                    if (name.Length == 0) return true;

                    hits.Add($"{name}  RVA=0x{address - (long)moduleBase:X}");
                    return true;
                }, IntPtr.Zero);

                if (!ok)
                {
                    Console.WriteLine($"  枚举失败，err={Marshal.GetLastWin32Error()}");
                    continue;
                }

                Console.WriteLine($"  命中 {hits.Count} 条（回调首字段={firstByte}，应为 88）");
                total += hits.Count;
                for (int i = 0; i < hits.Count && i < maxPerMask; i++)
                {
                    Console.WriteLine("  " + hits[i]);
                }
            }

            SymCleanup(process);
            Console.WriteLine();
            Console.WriteLine($"合计命中符号 {total} 条");
            return total == 0 ? 5 : 0;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();
    }
}
