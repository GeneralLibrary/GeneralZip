using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using GeneralZip;
using GeneralZip.Abstractions;
using Xunit;

namespace GeneralZip.Tests;

/// <summary>
/// CAB 压缩文件夹（MSZIP / LZX）回归测试。
/// <para>
/// fixture 由 Windows 自带的 makecab.exe 生成，源文件内容由本文件的 Build* 方法确定性生成，
/// 因此可用同一算法复算原文并逐字节比对。生成命令（工作目录为仓库根）：
/// </para>
/// <code>
/// # basic-none.cab：NONE（存储），嵌套逻辑名
/// # DDF 内容：
/// #   .Set CabinetNameTemplate=basic-none.cab
/// #   .Set DiskDirectory1=samples\fixtures\cab
/// #   .Set Cabinet=on / MaxDiskSize=0 / MaxCabinetSize=0
/// #   .Set Compress=off
/// #   src\hello.txt hello.txt
/// #   src\readme.txt docs\readme.txt
/// #   src\data.bin data.bin
/// makecab /F basic-none.ddf
///
/// # mszip-multi.cab：MSZIP，两个文件共约 300 KB，跨越多个 32 KiB CFDATA 块
/// # DDF 内容：.Set Compress=on / .Set CompressionType=MSZIP，文件列表：
/// #   src\big1.txt docs\big1.txt
/// #   src\big2.txt docs\big2.txt
/// makecab /F mszip-multi.ddf
///
/// # lzx-32k.cab：LZX window=15（32 KiB），同样的两个文件
/// # DDF 内容：.Set CompressionType=LZX / .Set CompressionMemory=15
/// makecab /F lzx-32k.ddf
///
/// # lzx-uncompressed.cab：LZX window=15，40 KB 确定性伪随机数据（verbatim 块 + E8）
/// # DDF 内容：.Set CompressionType=LZX / .Set CompressionMemory=15，文件列表：
/// #   src\random.bin random.bin
/// makecab /F lzx-uncompressed.ddf
///
/// # lzx-2m.cab：LZX window=21（2 MiB），2.79 MB 可压缩文本，输出跨越窗口边界（86 个 CFDATA 块）
/// # DDF 内容：.Set CompressionType=LZX / .Set CompressionMemory=21，文件列表：
/// #   huge.txt huge.txt
/// makecab /F lzx-2m.ddf
/// </code>
/// <para>
/// lzx-e8.cab 为手工构造：4096 字节确定性原文先按 LZX 编码器规则做 Intel E8 预处理，
/// 再封装为一个 LZX UNCOMPRESSED 块（位流头 intel 标志=1、intel_filesize=4096；
/// 块类型 3、块长 4096；R0=R1=R2=1）。用于覆盖 makecab 不会产生的 UNCOMPRESSED 块路径
/// 与 E8 逆变换；该 fixture 已用 bsdtar (libarchive) 独立提取校验。
/// </para>
/// <para>
/// 注意 typeCompress 低 4 位的实际取值：0=NONE、1=MSZIP、2=Quantum、3=LZX
/// （MS-CAB 规范与 libmspack 一致；makecab 的 LZX 产物即 0x0F03）。
/// </para>
/// </summary>
public class CabCompressionTests
{
    private static string FixtureDir
        => Path.Combine(AppContext.BaseDirectory, "samples", "fixtures", "cab");

    private static string Fixture(string name)
    {
        var path = Path.Combine(FixtureDir, name);
        Assert.True(File.Exists(path), $"fixture missing: {path}");
        return path;
    }

    // ---------- 确定性原文生成（与 fixture 生成脚本一致） ----------

    private static byte[] BuildText(string tag, int lineCount)
    {
        var sb = new StringBuilder(lineCount * 100);
        for (var i = 0; i < lineCount; i++)
        {
            sb.Append(tag)
              .Append(" line ")
              .Append(i.ToString("D5", CultureInfo.InvariantCulture))
              .Append(": The quick brown fox jumps over the lazy dog 0123456789.\n");
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static byte[] BuildBinary(int length, uint seed)
    {
        var data = new byte[length];
        var state = seed;
        for (var i = 0; i < length; i++)
        {
            state = unchecked(state * 1664525u + 1013904223u);
            data[i] = (byte)(state >> 24);
        }

        return data;
    }

    /// <summary>lzx-e8.cab 的原始明文（E8 预处理前，4096 字节）。</summary>
    private static byte[] BuildE8Payload()
    {
        var data = new byte[4096];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)('A' + i % 26);
        }

        for (var pos = 0; pos < data.Length - 200; pos += 137)
        {
            data[pos] = 0xE8;
            var relative = pos % 100;
            data[pos + 1] = (byte)relative;
            data[pos + 2] = (byte)(relative >> 8);
            data[pos + 3] = 0;
            data[pos + 4] = 0;
        }

        return data;
    }

    private static byte[] BuildBasicHello() => BuildText("CAB basic hello", 8);

    private static byte[] BuildBasicReadme() => BuildText("CAB nested readme", 12);

    private static byte[] BuildBasicBinary() => BuildBinary(512, 0x5EED1234u);

    private static byte[] BuildBig1() => BuildText("GeneralZip MSZIP fixture A", 2200);

    private static byte[] BuildBig2() => BuildText("GeneralZip MSZIP fixture B", 1100);

    private static byte[] BuildRandom() => BuildBinary(40000, 0x0BADF00Du);

    // ---------- 测试 ----------

    [Fact]
    public void None_Fixture_ReadsNestedNamesSizesAndContent()
    {
        var path = Fixture("basic-none.cab");
        var layout = ParseFirstFolder(File.ReadAllBytes(path));
        Assert.Equal(0, layout.Method);
        Assert.Single(layout.Blocks);

        var expected = new Dictionary<string, byte[]>
        {
            ["hello.txt"] = BuildBasicHello(),
            ["docs\\readme.txt"] = BuildBasicReadme(),
            ["data.bin"] = BuildBasicBinary(),
        };

        using var reader = GeneralZipReader.Open(path);
        Assert.Equal(expected.Count, reader.Entries.Count);
        foreach (var entry in reader.Entries)
        {
            Assert.True(expected.ContainsKey(entry.FullName), "unexpected entry " + entry.FullName);
            Assert.Equal(expected[entry.FullName].Length, entry.Size);
            Assert.NotNull(entry.LastWriteTime);
            using var stream = reader.OpenEntryStream(entry);
            Assert.Equal(expected[entry.FullName], ReadAll(stream));
        }
    }

    [Fact]
    public void MsZip_MultiBlockFixture_ReadsExactContentAndRewinds()
    {
        var path = Fixture("mszip-multi.cab");
        var layout = ParseFirstFolder(File.ReadAllBytes(path));
        Assert.Equal(1, layout.Method);
        Assert.Equal(10, layout.Blocks.Count); // 每个 CFDATA 块解压 32 KiB，末块 18588 字节
        Assert.Equal(209000 + 104500, layout.Blocks.Sum(b => b.UncompressedLength));

        var big1 = BuildBig1();
        var big2 = BuildBig2();
        using var reader = GeneralZipReader.Open(path);
        Assert.Equal(2, reader.Entries.Count);

        var entry1 = reader.Entries.Single(e => e.FullName == "docs\\big1.txt");
        var entry2 = reader.Entries.Single(e => e.FullName == "docs\\big2.txt");
        Assert.Equal(big1.Length, entry1.Size);
        Assert.Equal(big2.Length, entry2.Size);
        Assert.Equal(big1.Length + big2.Length, layout.Blocks.Sum(b => b.UncompressedLength));

        using (var stream = reader.OpenEntryStream(entry1))
        {
            Assert.Equal(big1, ReadAll(stream));
        }

        // big2 的 folder 偏移 209000 落在第 7 个 CFDATA 块中间：必须正确跳到该处再解码
        using (var stream = reader.OpenEntryStream(entry2))
        {
            var head = new byte[1000];
            ReadFully(stream, head);
            Assert.Equal(big2.AsSpan(0, head.Length).ToArray(), head);

            stream.Seek(big2.Length - 500, SeekOrigin.Begin);
            var tail = new byte[500];
            ReadFully(stream, tail);
            Assert.Equal(big2.AsSpan(big2.Length - 500).ToArray(), tail);

            // 回退：从块 0 重启解码器
            stream.Seek(0, SeekOrigin.Begin);
            Assert.Equal(big2, ReadAll(stream));
        }
    }

    [Fact]
    public void Lzx_MultiBlockFixture_ReadsExactContentAndRewinds()
    {
        var path = Fixture("lzx-32k.cab");
        var cab = File.ReadAllBytes(path);
        var layout = ParseFirstFolder(cab);
        Assert.Equal(3, layout.Method); // 3 = LZX（2 = Quantum）
        Assert.Equal(15, layout.WindowBits);
        Assert.Equal(10, layout.Blocks.Count);
        Assert.Equal(209000 + 104500, layout.Blocks.Sum(b => b.UncompressedLength));

        // makecab 的首个 LZX 块为 ALIGNED，块长 313500（超过 32 KiB 帧，跨 10 个 CFDATA 帧）
        var header = ReadFirstLzxBlockHeader(cab, layout);
        Assert.Equal(2, header.BlockType);
        Assert.Equal(313500, header.BlockLength);

        var big1 = BuildBig1();
        var big2 = BuildBig2();
        using var reader = GeneralZipReader.Open(path);
        Assert.Equal(2, reader.Entries.Count);

        var entry1 = reader.Entries.Single(e => e.FullName == "docs\\big1.txt");
        var entry2 = reader.Entries.Single(e => e.FullName == "docs\\big2.txt");
        Assert.Equal(big1.Length, entry1.Size);
        Assert.Equal(big2.Length, entry2.Size);

        using (var stream = reader.OpenEntryStream(entry1))
        {
            Assert.Equal(big1, ReadAll(stream));
        }

        using (var stream = reader.OpenEntryStream(entry2))
        {
            // 先读尾部（正向跳转到 folder 偏移 209000 之后再跨块解码），再回到开头
            stream.Seek(big2.Length - 1000, SeekOrigin.Begin);
            var tail = new byte[1000];
            ReadFully(stream, tail);
            Assert.Equal(big2.AsSpan(big2.Length - 1000).ToArray(), tail);

            stream.Seek(0, SeekOrigin.Begin);
            Assert.Equal(big2, ReadAll(stream));
        }
    }

    [Fact]
    public void Lzx_TwoMiBWindowFixture_ReadsExactContentAcrossWindowWrap()
    {
        var path = Fixture("lzx-2m.cab");
        var cab = File.ReadAllBytes(path);
        var layout = ParseFirstFolder(cab);
        Assert.Equal(3, layout.Method);
        Assert.Equal(21, layout.WindowBits);
        Assert.Equal(86, layout.Blocks.Count);

        var expected = BuildText("GeneralZip LZX 2M window", 30000);
        Assert.Equal(2790000, expected.Length);
        Assert.Equal(expected.Length, layout.Blocks.Sum(b => b.UncompressedLength));

        // 整个 folder 是单个 ALIGNED 块，跨越 86 个 CFDATA 帧和 2 MiB 窗口边界
        var header = ReadFirstLzxBlockHeader(cab, layout);
        Assert.Equal(2, header.BlockType);
        Assert.Equal(2790000, header.BlockLength);

        using var reader = GeneralZipReader.Open(path);
        var entry = Assert.Single(reader.Entries);
        Assert.Equal("huge.txt", entry.FullName);
        Assert.Equal(expected.Length, entry.Size);

        // 输出 2.79 MB > 2 MiB 窗口：解码过程必然发生窗口回绕与跨窗口历史引用
        using var stream = reader.OpenEntryStream(entry);
        Assert.Equal(expected, ReadAll(stream));
    }

    [Fact]
    public void Lzx_VerbatimRandomFixture_ReadsExactContent()
    {
        var path = Fixture("lzx-uncompressed.cab");
        var cab = File.ReadAllBytes(path);
        var layout = ParseFirstFolder(cab);
        Assert.Equal(3, layout.Method);
        Assert.Equal(15, layout.WindowBits);
        Assert.Equal(2, layout.Blocks.Count);
        Assert.Equal(40000, layout.Blocks.Sum(b => b.UncompressedLength));

        // makecab 对不可压缩数据使用 VERBATIM 块（块长 40000，跨 2 个 CFDATA 帧）
        var header = ReadFirstLzxBlockHeader(cab, layout);
        Assert.Equal(1, header.BlockType);
        Assert.Equal(40000, header.BlockLength);

        using var reader = GeneralZipReader.Open(path);
        var entry = Assert.Single(reader.Entries);
        Assert.Equal("random.bin", entry.FullName);
        Assert.Equal(40000, entry.Size);

        // 伪随机数据包含 0xE8 字节，makecab 的 LZX 流带有 intel_filesize，
        // 因此该测试同时覆盖 verbatim 块与 E8 还原。
        using var stream = reader.OpenEntryStream(entry);
        Assert.Equal(BuildRandom(), ReadAll(stream));
    }

    [Fact]
    public void Lzx_UncompressedBlockAndIntelE8Fixture_ReadsExactContent()
    {
        var path = Fixture("lzx-e8.cab");
        var cab = File.ReadAllBytes(path);
        var layout = ParseFirstFolder(cab);
        Assert.Equal(3, layout.Method);
        Assert.Equal(15, layout.WindowBits);
        Assert.Single(layout.Blocks);
        Assert.Equal(4096, layout.Blocks[0].UncompressedLength);

        var header = ReadFirstLzxBlockHeader(cab, layout);
        Assert.Equal(1, header.IntelFlag);
        Assert.Equal(4096L, header.IntelFileSize);
        Assert.Equal(3, header.BlockType); // UNCOMPRESSED
        Assert.Equal(4096, header.BlockLength);

        using var reader = GeneralZipReader.Open(path);
        var entry = Assert.Single(reader.Entries);
        Assert.Equal("prog.exe", entry.FullName);
        Assert.Equal(4096, entry.Size);

        // 载荷中的 E8 后继 4 字节是绝对地址；只有正确执行 E8 逆变换才能得到原文
        using var stream = reader.OpenEntryStream(entry);
        Assert.Equal(BuildE8Payload(), ReadAll(stream));
    }

    [Fact]
    public void QuantumCabinet_FailsWithUnsupportedFormatException()
    {
        // 压缩类型 2 = Quantum（3 = LZX）。读取器必须在打开阶段干净地报不支持。
        var cab = BuildMinimalCab(2, "quantum.bin", new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, 16);
        var path = TempPath("quantum");
        File.WriteAllBytes(path, cab);
        try
        {
            var ex = Assert.Throws<UnsupportedFormatException>(() => GeneralZipReader.Open(path));
            Assert.Contains("Quantum", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void LzxCabinetWithInvalidWindow_FailsWithUnsupportedFormatException()
    {
        var cab = BuildMinimalCab(0x0C03, "badlzx.bin", new byte[] { 1, 2, 3, 4 }, 16); // window 12
        var path = TempPath("badlzx");
        File.WriteAllBytes(path, cab);
        try
        {
            Assert.Throws<UnsupportedFormatException>(() => GeneralZipReader.Open(path));
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void CorruptMsZip_FailsWithArchiveCorruptedException()
    {
        var cab = File.ReadAllBytes(Fixture("mszip-multi.cab"));
        var layout = ParseFirstFolder(cab);
        // 破坏第一个 CFDATA 的 "CK" 签名
        cab[layout.Blocks[0].PayloadOffset] = (byte)'X';
        var path = TempPath("corrupt-mszip");
        File.WriteAllBytes(path, cab);
        try
        {
            using var reader = GeneralZipReader.Open(path);
            var ex = Assert.ThrowsAny<Exception>(() => ReadEntry(reader, reader.Entries[0]));
            Assert.True(ex is ArchiveCorruptedException || ex is UnsupportedFormatException,
                "expected clean corruption error, got " + ex.GetType().FullName + ": " + ex.Message);
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void CorruptLzx_FailsCleanly()
    {
        var cab = File.ReadAllBytes(Fixture("lzx-32k.cab"));
        var layout = ParseFirstFolder(cab);
        // 清零第一个 LZX 位流的头两个字节 → intel 标志 0、块类型 0（非法）
        cab[layout.Blocks[0].PayloadOffset] = 0;
        cab[layout.Blocks[0].PayloadOffset + 1] = 0;
        var path = TempPath("corrupt-lzx");
        File.WriteAllBytes(path, cab);
        try
        {
            using var reader = GeneralZipReader.Open(path);
            var ex = Assert.ThrowsAny<Exception>(() => ReadEntry(reader, reader.Entries[0]));
            Assert.True(ex is ArchiveCorruptedException || ex is UnsupportedFormatException,
                "expected clean corruption error, got " + ex.GetType().FullName + ": " + ex.Message);
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Theory]
    [InlineData(1)] // VERBATIM
    [InlineData(2)] // ALIGNED
    public void CorruptLzx_AllZeroPreTree_ThrowsArchiveCorruptedInsteadOfIndexOutOfRange(int blockType)
    {
        // 回归（nightly fuzz 发现）：LZX 块的 pretree 全零码长曾导致 MakeDecodeTable 返回 true
        // 且解码表全填 0xFFFF，随后 ReadHuffSym 直接用 0xFFFF<<1 索引数组抛出 IndexOutOfRangeException。
        // 构造合法的 CAB + LZX(window=15)：intelFlag=0, blockType=1/2, blockLength=1, 后接全零码长。
        var lzx = new byte[48];
        var word0 = (ushort)(blockType << 12); // bit15=0 (intelFlag), bits14..12=blockType, bits11..0=hi[15:4]=0
        var word1 = (ushort)0x0010;            // bits15..12=hi[3:0]=0, bits11..4=lo=1 (blockLength=1), bits3..0=0
        lzx[0] = (byte)(word0 & 0xFF);
        lzx[1] = (byte)(word0 >> 8);
        lzx[2] = (byte)(word1 & 0xFF);
        lzx[3] = (byte)(word1 >> 8);

        var cab = BuildMinimalCab(0x0F03, "zero-pretree.bin", lzx, 1); // method=3(LZX), window=15
        var path = TempPath($"corrupt-lzx-zero-pretree-{blockType}");
        File.WriteAllBytes(path, cab);
        try
        {
            using var reader = GeneralZipReader.Open(path);
            Assert.Throws<ArchiveCorruptedException>(() => ReadEntry(reader, reader.Entries[0]));
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void TruncatedCabinet_FailsWithArchiveCorruptedException()
    {
        var cab = File.ReadAllBytes(Fixture("basic-none.cab")).AsSpan(0, 20).ToArray();
        var path = TempPath("truncated");
        File.WriteAllBytes(path, cab);
        try
        {
            Assert.Throws<ArchiveCorruptedException>(() => GeneralZipReader.Open(path));
        }
        finally
        {
            TryDelete(path);
        }
    }

    // ---------- 辅助：解析 CAB / LZX 头 ----------

    private sealed class CabLayout
    {
        public int Method { get; init; }
        public int WindowBits { get; init; }
        public List<CabBlock> Blocks { get; } = new();
    }

    private sealed class CabBlock
    {
        public int PayloadOffset { get; init; }
        public int PayloadLength { get; init; }
        public int UncompressedLength { get; init; }
    }

    private readonly record struct LzxBlockHeader(
        int IntelFlag, long IntelFileSize, int BlockType, int BlockLength);

    /// <summary>解析第一个 folder 的 CFDATA 块位置（fixture 均为单 folder）。</summary>
    private static CabLayout ParseFirstFolder(byte[] cab)
    {
        int cFolders = U16(cab, 26);
        Assert.True(cFolders >= 1, "cabinet has no folders");
        int flags = U16(cab, 30);
        var p = 36;
        var dataReserve = 0;
        if ((flags & 0x0004) != 0)
        {
            var headerReserve = U16(cab, p);
            dataReserve = cab[p + 3];
            p += 4 + headerReserve;
        }

        if ((flags & 0x0001) != 0)
        {
            p = SkipCString(cab, p);
            p = SkipCString(cab, p);
        }

        if ((flags & 0x0002) != 0)
        {
            p = SkipCString(cab, p);
            p = SkipCString(cab, p);
        }

        var dataStart = (int)U32(cab, p);
        var cBlocks = U16(cab, p + 4);
        var typeCompress = U16(cab, p + 6);
        var layout = new CabLayout
        {
            Method = typeCompress & 0x0F,
            WindowBits = (typeCompress >> 8) & 0x1F,
        };

        var q = dataStart;
        for (var i = 0; i < cBlocks; i++)
        {
            var cbData = U16(cab, q + 4);
            var cbUncomp = U16(cab, q + 6);
            var payloadOffset = q + 8 + dataReserve;
            layout.Blocks.Add(new CabBlock
            {
                PayloadOffset = payloadOffset,
                PayloadLength = cbData,
                UncompressedLength = cbUncomp,
            });
            q = payloadOffset + cbData;
        }

        return layout;
    }

    /// <summary>读取 LZX 位流头部：intel 标志/filesize 与第一个块类型/长度。位序为 16 位小端字内 MSB 优先。</summary>
    private static LzxBlockHeader ReadFirstLzxBlockHeader(byte[] cab, CabLayout layout)
    {
        var block = layout.Blocks[0];
        var bitIndex = 0;

        int ReadBits(int n)
        {
            var value = 0;
            for (var i = 0; i < n; i++)
            {
                var wordIndex = block.PayloadOffset + (bitIndex / 16) * 2;
                var word = cab[wordIndex] | (cab[wordIndex + 1] << 8);
                var bit = 15 - bitIndex % 16;
                value = (value << 1) | ((word >> bit) & 1);
                bitIndex++;
            }

            return value;
        }

        var intelFlag = ReadBits(1);
        long intelFileSize = 0;
        if (intelFlag != 0)
        {
            int high = ReadBits(16);
            int low = ReadBits(16);
            intelFileSize = ((long)high << 16) | (uint)low;
        }

        var blockType = ReadBits(3);
        var blockLength = (ReadBits(16) << 8) | ReadBits(8);
        return new LzxBlockHeader(intelFlag, intelFileSize, blockType, blockLength);
    }

    private static ushort U16(byte[] data, int offset)
        => (ushort)(data[offset] | (data[offset + 1] << 8));

    private static uint U32(byte[] data, int offset)
        => (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));

    private static int SkipCString(byte[] data, int offset)
    {
        while (data[offset] != 0) offset++;
        return offset + 1;
    }

    // ---------- 辅助：最小 CAB 构造（负向测试） ----------

    private static byte[] BuildMinimalCab(ushort typeCompress, string name, byte[] payload, ushort uncompressedSize)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var filesOffset = 36 + 8;
        var dataOffset = filesOffset + 16 + nameBytes.Length + 1;
        var cabinetSize = dataOffset + 8 + payload.Length;

        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("MSCF"));
        writer.Write(0u);                      // reserved1
        writer.Write((uint)cabinetSize);       // cbCabinet
        writer.Write(0u);                      // reserved2
        writer.Write((uint)filesOffset);       // coffFiles
        writer.Write(0u);                      // reserved3
        writer.Write((byte)3);                 // versionMinor
        writer.Write((byte)1);                 // versionMajor
        writer.Write((ushort)1);               // cFolders
        writer.Write((ushort)1);               // cFiles
        writer.Write((ushort)0);               // flags
        writer.Write((ushort)0x1234);          // setID
        writer.Write((ushort)0);               // iCabinet

        writer.Write((uint)dataOffset);        // coffCabStart
        writer.Write((ushort)1);               // cCFData
        writer.Write(typeCompress);            // typeCompress

        writer.Write((uint)uncompressedSize);  // cbFile
        writer.Write(0u);                      // uoffFolderStart
        writer.Write((ushort)0);               // iFolder
        writer.Write((ushort)0x5D7D);          // date
        writer.Write((ushort)0x6503);          // time
        writer.Write((ushort)0x20);            // attribs
        writer.Write(nameBytes);
        writer.Write((byte)0);

        writer.Write(0u);                      // csum（0 = 不校验）
        writer.Write((ushort)payload.Length);  // cbData
        writer.Write(uncompressedSize);        // cbUncomp
        writer.Write(payload);
        writer.Flush();
        return ms.ToArray();
    }

    // ---------- 辅助：IO ----------

    private static byte[] ReadAll(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static byte[] ReadEntry(GeneralZipReader reader, IArchiveEntry entry)
    {
        using var stream = reader.OpenEntryStream(entry);
        return ReadAll(stream);
    }

    private static void ReadFully(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer, total, buffer.Length - total);
            Assert.True(n > 0, "unexpected end of entry stream");
            total += n;
        }
    }

    private static string TempPath(string label)
        => Path.Combine(Path.GetTempPath(), $"gzp-cab-{label}-{Guid.NewGuid():N}.cab");

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // 忽略清理失败
        }
    }
}
