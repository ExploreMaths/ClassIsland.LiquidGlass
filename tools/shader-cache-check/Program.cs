using System.Security.Cryptography;
using ClassIsland.LiquidGlass.Rendering.Dcomp;

// Usage: shader-cache-check cold|warm <cacheDir> <manifestPath>
string mode = args.Length > 0 ? args[0] : "cold";
string cacheDir = args[1];
string manifestPath = args[2];

Directory.CreateDirectory(cacheDir);
Environment.SetEnvironmentVariable("LG_SHADER_CACHE_DIR", cacheDir);
Environment.SetEnvironmentVariable("LG_SHADER_CACHE", null);

(string Entry, string Profile)[] targets =
{
    (BackdropShaders.VertexEntry, BackdropShaders.VertexProfile),
    (BackdropShaders.DownEntry, BackdropShaders.PixelProfile),
    (BackdropShaders.BlurEntry, BackdropShaders.PixelProfile),
    (BackdropShaders.BlurDenseEntry, BackdropShaders.PixelProfile),
    (BackdropShaders.CompositeEntry, BackdropShaders.PixelProfile),
    (BackdropShaders.ShadowEntry, BackdropShaders.PixelProfile),
    (BackdropShaders.InnerEntry, BackdropShaders.PixelProfile),
};

static void Require(bool cond, string msg)
{
    if (!cond) throw new Exception("FAIL: " + msg);
}

List<string> CompileAll(string? suffix = null)
{
    var hashes = new List<string>();
    foreach (var (entry, profile) in targets)
    {
        byte[] bytes = HlslCompiler.Compile(BackdropShaders.Common + (suffix ?? ""), entry, profile).ToArray();
        Require(bytes.Length >= 32, $"compiled {entry} bytecode too small: {bytes.Length}");
        hashes.Add(Convert.ToHexString(SHA256.HashData(bytes)));
    }
    return hashes;
}

if (mode == "cold")
{
    Require(!Directory.EnumerateFiles(cacheDir, "*.dxbc").Any(), "cold run cache dir must start empty");
    HlslCompiler.ResetMemoryCacheForTests();
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var hashes = CompileAll();
    sw.Stop();
    Console.WriteLine($"cold wallMs={sw.ElapsedMilliseconds} compiles={HlslCompiler.CompileCount} diskHits={HlslCompiler.DiskHitCount} memHits={HlslCompiler.MemHitCount}");
    Require(HlslCompiler.CompileCount == 7 && HlslCompiler.DiskHitCount == 0 && HlslCompiler.MemHitCount == 0,
        "cold pass must compile all 7 shaders and hit zero caches");
    Require(Directory.EnumerateFiles(cacheDir, "*.dxbc").Count() == 7, "cold pass must write 7 .dxbc files");

    // In-memory hit check in same process
    var hashes2 = CompileAll();
    Require(hashes.SequenceEqual(hashes2), "in-memory cached bytecode must be identical");
    Require(HlslCompiler.MemHitCount == 7 && HlslCompiler.CompileCount == 7 && HlslCompiler.DiskHitCount == 0,
        "second in-process compile must hit 7 memory entries without calling D3DCompile");
    Console.WriteLine($"in-memory warm wall verified: memHits={HlslCompiler.MemHitCount} compiles={HlslCompiler.CompileCount}");

    // Source change must produce different key (compile 1 extra variant, not stale reuse)
    byte[] variant = HlslCompiler.Compile(BackdropShaders.Common + "\n// cache-key-source-sensitivity\n", BackdropShaders.VertexEntry, BackdropShaders.VertexProfile).ToArray();
    Require(HlslCompiler.CompileCount == 8, $"modified source must bypass cache (expected compiles=8, got {HlslCompiler.CompileCount})");
    Require(variant.Length > 32 && variant.Length % 4 == 0, "modified source must produce valid DXBC container");
    var variant2 = HlslCompiler.Compile(BackdropShaders.Common + "\n// cache-key-source-sensitivity\n", BackdropShaders.VertexEntry, BackdropShaders.VertexProfile);
    Require(variant.SequenceEqual(variant2.ToArray()) && HlslCompiler.CompileCount == 8,
        "re-compiling the modified source must hit the new cache entry (compiles must stay 8)");

    File.WriteAllLines(manifestPath, hashes);
    Console.WriteLine("PASS: cold pass (disk write + memory hit + source-key sensitivity)");
}
else if (mode == "warm")
{
    // Fresh process, empty memory cache
    HlslCompiler.ResetMemoryCacheForTests();
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var hashes = CompileAll();
    sw.Stop();
    var expected = File.ReadAllLines(manifestPath).ToList();
    Require(hashes.SequenceEqual(expected), "warm process bytecode must be byte-identical to cold compiled output");
    Console.WriteLine($"warm(fresh process) wallMs={sw.ElapsedMilliseconds} compiles={HlslCompiler.CompileCount} diskHits={HlslCompiler.DiskHitCount}");
    Require(HlslCompiler.CompileCount == 0 && HlslCompiler.DiskHitCount == 7 && HlslCompiler.MemHitCount == 0,
        $"fresh process must hit 7 disk cache entries and call D3DCompile zero times (compiles={HlslCompiler.CompileCount}, disk={HlslCompiler.DiskHitCount})");

    // Corrupt 1 cache file -> must self-heal via recompiling exactly 1 entry
    string victim = Directory.EnumerateFiles(cacheDir, "*.dxbc").First();
    File.WriteAllBytes(victim, new byte[256]); // wrong magic + wrong length
    HlslCompiler.ResetMemoryCacheForTests();
    CompileAll();
    Require(HlslCompiler.CompileCount == 1 && HlslCompiler.DiskHitCount == 6,
        $"corrupt file must trigger 1 recompile + 6 disk hits (got compiles={HlslCompiler.CompileCount}, disk={HlslCompiler.DiskHitCount})");
    HlslCompiler.ResetMemoryCacheForTests();
    CompileAll();
    Require(HlslCompiler.CompileCount == 0 && HlslCompiler.DiskHitCount == 7, "corrupted entry must be repaired on disk");
    Console.WriteLine("PASS: corrupt cache entry auto-detected and recompiled, then re-cached");

    // Disable switch test: LG_SHADER_CACHE=0 forces compile and writes nothing
    Environment.SetEnvironmentVariable("LG_SHADER_CACHE", "0");
    HlslCompiler.ResetMemoryCacheForTests();
    int before = Directory.EnumerateFiles(cacheDir, "*.dxbc").Count();
    CompileAll();
    int after = Directory.EnumerateFiles(cacheDir, "*.dxbc").Count();
    Require(HlslCompiler.CompileCount == 7 && HlslCompiler.DiskHitCount == 0 && before == after,
        "LG_SHADER_CACHE=0 must bypass disk read and write");
    Environment.SetEnvironmentVariable("LG_SHADER_CACHE", null);
    Console.WriteLine("PASS: LG_SHADER_CACHE=0 bypass verified");
}
else
{
    throw new Exception("unknown mode " + mode);
}
