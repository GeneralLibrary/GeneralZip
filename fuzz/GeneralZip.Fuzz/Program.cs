using System.Diagnostics;
using GeneralZip;
using GeneralZip.Abstractions;

namespace GeneralZip.Fuzz;

/// <summary>
/// 读路径 fuzz 入口。
/// <para>
/// 三种模式：
/// <list type="bullet">
/// <item><c>(无参数)</c> — SharpFuzz/AFL/libFuzzer 模式（需本地插桩，见 fuzz/README.md）；</item>
/// <item><c>&lt;路径…&gt;</c> — 重放：把给定文件/目录下的样本依次喂给 fuzz 目标；</item>
/// <item><c>--mutate N</c> — CI 友好的变异 fuzz：从种子语料随机变异 N 次（可加 <c>--seconds S</c>
/// 时间上限）。任何"预期外异常"都会打印输入字节并落盘，然后以非零码退出。</item>
/// </list>
/// </para>
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            SharpFuzz.Fuzzer.RunOnce(stream =>
            {
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                FuzzReadPath(ms.ToArray());
            });
            return 0;
        }

        if (args[0] is "--mutate" or "-m")
        {
            return RunMutationFuzz(args);
        }

        if (args[0] is "--help" or "-h" or "/?")
        {
            PrintUsage();
            return 0;
        }

        // 重放模式：把给定路径（文件或目录）当作 corpus 样本
        foreach (var path in args)
        {
            var files = Directory.Exists(path)
                ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                : new[] { path };
            foreach (var file in files)
            {
                FuzzReadPath(File.ReadAllBytes(file));
            }
        }

        return 0;
    }

    /// <summary>fuzz 目标：整段输入走 OpenRead → 全条目流式读取。</summary>
    public static void FuzzReadPath(byte[] input)
    {
        try
        {
            using var stream = new MemoryStream(input, writable: false);
            using var reader = GeneralZipReader.Open(stream);
            foreach (var entry in reader.Entries)
            {
                using var content = reader.OpenEntryStream(entry);
                content.CopyTo(Stream.Null);
            }
        }
        catch (Exception ex) when (
            ex is ArchiveException
            or IOException
            or NotSupportedException
            or ArgumentException
            or InvalidOperationException
            or System.Security.Cryptography.CryptographicException
            or System.IO.InvalidDataException)
        {
            // 预期内的拒识：格式/结构/口令/损坏 → 不是 fuzz 发现
        }
    }

    private static int RunMutationFuzz(string[] args)
    {
        var iterations = 0L;
        var seconds = 0;
        var seedDirectories = new List<string>();
        string? findingsDirectory = null;

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--mutate" or "-m":
                    break;
                case "--seconds" or "-s":
                    seconds = int.Parse(args[++i]);
                    break;
                case "--seed" or "--corpus":
                    seedDirectories.Add(args[++i]);
                    break;
                case "--out":
                    findingsDirectory = args[++i];
                    break;
                default:
                    if (long.TryParse(args[i], out var parsed))
                    {
                        iterations = parsed;
                    }
                    else
                    {
                        seedDirectories.Add(args[i]);
                    }

                    break;
            }
        }

        if (seedDirectories.Count == 0)
        {
            seedDirectories.Add(Path.Combine("samples", "fixtures"));
        }

        var seeds = new List<byte[]>();
        foreach (var directory in seedDirectories)
        {
            if (File.Exists(directory))
            {
                AddSeed(seeds, directory);
                continue;
            }

            if (!Directory.Exists(directory))
            {
                Console.Error.WriteLine($"fuzz: seed path not found: {directory}");
                return 2;
            }

            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                AddSeed(seeds, file);
            }
        }

        if (seeds.Count == 0)
        {
            Console.Error.WriteLine("fuzz: no seed files found; nothing to mutate");
            return 2;
        }

        findingsDirectory ??= Path.Combine(Path.GetTempPath(), $"gzp-fuzz-findings-{Guid.NewGuid():N}");
        Console.WriteLine($"fuzz: {seeds.Count} seeds, iterations={(iterations == 0 ? "until-time" : iterations.ToString())}, seconds={(seconds == 0 ? "none" : seconds.ToString())}");

        var stopwatch = Stopwatch.StartNew();
        var random = new Random(20261129);
        var executed = 0L;
        var findings = 0;

        while (true)
        {
            if (iterations > 0 && executed >= iterations)
            {
                break;
            }

            if (seconds > 0 && stopwatch.Elapsed.TotalSeconds >= seconds)
            {
                break;
            }

            var input = Mutate(seeds[random.Next(seeds.Count)], seeds, random);
            executed++;

            try
            {
                FuzzReadPath(input);
            }
#pragma warning disable CA1031 // fuzz harness deliberately catches everything to report it
            catch (Exception ex)
#pragma warning restore CA1031
            {
                findings++;
                Directory.CreateDirectory(findingsDirectory);
                var findingPath = Path.Combine(findingsDirectory, $"crash-{findings:D4}.bin");
                File.WriteAllBytes(findingPath, input);
                Console.Error.WriteLine($"FUZZ FINDING #{findings}: {ex.GetType().FullName}: {ex.Message}");
                Console.Error.WriteLine($"input saved: {findingPath} ({input.Length} bytes)");
                Console.Error.WriteLine(ex.StackTrace);
            }

            if (executed % 2000 == 0)
            {
                Console.WriteLine($"fuzz: {executed} execs, {findings} findings, {stopwatch.Elapsed.TotalSeconds:F1}s");
            }
        }

        Console.WriteLine($"fuzz: done — {executed} execs, {findings} findings, {stopwatch.Elapsed.TotalSeconds:F1}s");
        return findings == 0 ? 0 : 1;
    }

    /// <summary>只收小样本（变异语料保持可控；大文件对读路径覆盖没有额外价值）。</summary>
    private static void AddSeed(List<byte[]> seeds, string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length is 0 or > 512 * 1024)
            {
                return;
            }

            seeds.Add(File.ReadAllBytes(path));
        }
        catch (IOException)
        {
            // 读取失败（并发删除等）→ 忽略该种子
        }
    }

    /// <summary>随机变异：位翻转 / 字节覆写 / 区间删除 / 区间复制 / 插入 / 截断 / 拼接 / 关键字段覆写。</summary>
    /// <remarks>
    /// 变异位置偏向 magic 之后的偏移（前 4 字节是格式签名，打掉它只会让探测直接失败、
    /// 覆盖不到真正的解析逻辑），截断也保留下限，保证变异样本仍能进入格式解析。
    /// </remarks>
    private static byte[] Mutate(byte[] seed, List<byte[]> corpus, Random random)
    {
        var buffer = (byte[])seed.Clone();
        var rounds = random.Next(1, 9);
        for (var round = 0; round < rounds && buffer.Length > 8; round++)
        {
            var minimumOffset = Math.Min(4, buffer.Length - 1);
            switch (random.Next(8))
            {
                case 0: // 位翻转
                    buffer[random.Next(minimumOffset, buffer.Length)] ^= (byte)(1 << random.Next(8));
                    break;

                case 1: // 字节覆写
                    buffer[random.Next(minimumOffset, buffer.Length)] = (byte)random.Next(256);
                    break;

                case 2: // 区间删除
                {
                    var start = random.Next(minimumOffset, buffer.Length);
                    var length = random.Next(1, Math.Min(256, buffer.Length - start) + 1);
                    buffer = Remove(buffer, start, length);
                    break;
                }

                case 3: // 区间复制（重复数据）
                {
                    var start = random.Next(minimumOffset, buffer.Length);
                    var length = random.Next(1, Math.Min(256, buffer.Length - start) + 1);
                    buffer = Insert(buffer, random.Next(minimumOffset, buffer.Length), buffer.AsSpan(start, length).ToArray());
                    break;
                }

                case 4: // 随机插入
                {
                    var inserted = new byte[random.Next(1, 64)];
                    random.NextBytes(inserted);
                    buffer = Insert(buffer, random.Next(minimumOffset, buffer.Length), inserted);
                    break;
                }

                case 5: // 截断（保留下限，避免退化成"探测即失败"）
                    buffer = buffer.AsSpan(0, random.Next(8, buffer.Length)).ToArray();
                    break;

                case 6: // 与另一份语料拼接
                {
                    var other = corpus[random.Next(corpus.Count)];
                    var cut = random.Next(minimumOffset, buffer.Length);
                    var otherCut = random.Next(0, other.Length + 1);
                    buffer = buffer.AsSpan(0, cut).ToArray().Concat(other.AsSpan(0, otherCut).ToArray()).ToArray();
                    break;
                }

                default: // 关键字段覆写：2/4/8 字节小端整数（长度/偏移/尺寸字段）
                {
                    var width = random.Next(1, 4) switch { 1 => 2, 2 => 4, _ => 8 };
                    if (buffer.Length < minimumOffset + width)
                    {
                        break;
                    }

                    var offset = random.Next(minimumOffset, buffer.Length - width + 1);
                    var value = random.Next(6) switch
                    {
                        0 => 0UL,
                        1 => 1UL,
                        2 => ulong.MaxValue,
                        3 => (ulong)buffer.Length,
                        4 => 0xFFFF_FFFFUL,
                        _ => (ulong)random.NextInt64(),
                    };
                    for (var i = 0; i < width; i++)
                    {
                        buffer[offset + i] = (byte)(value >> (8 * i));
                    }

                    break;
                }
            }
        }

        return buffer;
    }

    private static byte[] Remove(byte[] source, int start, int length)
    {
        var result = new byte[source.Length - length];
        Buffer.BlockCopy(source, 0, result, 0, start);
        Buffer.BlockCopy(source, start + length, result, start, source.Length - start - length);
        return result;
    }

    private static byte[] Insert(byte[] source, int at, byte[] inserted)
    {
        var result = new byte[source.Length + inserted.Length];
        Buffer.BlockCopy(source, 0, result, 0, at);
        Buffer.BlockCopy(inserted, 0, result, at, inserted.Length);
        Buffer.BlockCopy(source, at, result, at + inserted.Length, source.Length - at);
        return result;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("GeneralZip fuzz harness");
        Console.WriteLine("  (no args)                        AFL/libFuzzer mode via SharpFuzz (needs local instrumentation)");
        Console.WriteLine("  <path...>                        replay files/directories through the fuzz target");
        Console.WriteLine("  --mutate <N> [--seed <dir>]...   mutation fuzzing for N iterations");
        Console.WriteLine("               [--seconds <S>] [--out <dir>]");
    }
}
