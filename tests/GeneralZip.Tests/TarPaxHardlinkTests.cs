using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using GeneralZip;
using GeneralZip.Abstractions;
using Xunit;
using static GeneralZip.GeneralZip;

namespace GeneralZip.Tests;

/// <summary>
/// TAR 扩展特性回归：PAX 扩展头（'x' path/linkpath/size 覆盖）、PAX 全局头（'g'）跳过、
/// GNU 'K' 长链接名、硬链接（typeflag '1'）提取语义、GNU 稀疏明确拒绝、
/// gzip 多 member 解码。均为手工构造字节流（写侧不产出这些变体）。
/// </summary>
public class TarPaxHardlinkTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"gzp-pax-{Guid.NewGuid():N}");

    public TarPaxHardlinkTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ---------- 手工 ustar 头构造 ----------

    private static void WriteOctal(byte[] header, int offset, int length, long value)
    {
        var text = System.Convert.ToString(value, 8).PadLeft(length - 1, '0') + "\0";
        var bytes = Encoding.ASCII.GetBytes(text);
        Array.Copy(bytes, 0, header, offset, Math.Min(bytes.Length, length));
    }

    private static byte[] TarHeader(string name, long size, byte typeFlag, string? linkName = null)
    {
        var header = new byte[512];
        var nameBytes = Encoding.UTF8.GetBytes(name);
        Array.Copy(nameBytes, 0, header, 0, Math.Min(nameBytes.Length, 100));
        WriteOctal(header, 100, 8, 420); // 0644
        WriteOctal(header, 108, 8, 0);   // uid
        WriteOctal(header, 116, 8, 0);   // gid
        WriteOctal(header, 124, 12, size);
        WriteOctal(header, 136, 12, 0);  // mtime
        header[156] = typeFlag;
        if (linkName != null)
        {
            var linkBytes = Encoding.UTF8.GetBytes(linkName);
            Array.Copy(linkBytes, 0, header, 157, Math.Min(linkBytes.Length, 100));
        }

        Array.Copy(Encoding.ASCII.GetBytes("ustar\0"), 0, header, 257, 6);
        Array.Copy(Encoding.ASCII.GetBytes("00"), 0, header, 263, 2);

        // 校验和：头 148 字节 + 8 空格 + 后 356 字节
        var computed = 0L;
        for (var i = 0; i < 512; i++)
        {
            computed += i >= 148 && i < 156 ? 32 : header[i];
        }

        WriteOctal(header, 148, 8, computed);
        return header;
    }

    private static byte[] Padded(byte[] data)
    {
        var pad = (512 - (data.Length % 512)) % 512;
        var outBytes = new byte[data.Length + pad];
        Array.Copy(data, outBytes, data.Length);
        return outBytes;
    }

    private static byte[] EndBlocks()
    {
        return new byte[1024]; // 两个全零块
    }

    private static byte[] PaxRecord(string key, string value)
    {
        // "<len> key=value\n"：len 为记录总长（含自身）；len 的位数影响总长，需迭代收敛
        var body = $" {key}={value}\n";
        var len = body.Length + 1;
        while (len.ToString().Length + body.Length != len)
        {
            len = len.ToString().Length + body.Length;
        }

        return Encoding.UTF8.GetBytes(len + body);
    }

    // ---------- PAX 扩展头 ----------

    [Fact]
    public void Tar_PaxPath_OverridesName_And_IsNotListed()
    {
        // 超长路径（>100 字节，ustar name 字段装不下）经 PAX path 键承载
        var longName = "very/deep/path/" + new string('n', 80) + "/pax.txt";
        var content = Encoding.UTF8.GetBytes("PAX 覆盖内容");

        using var ms = new MemoryStream();
        var paxHeader = TarHeader("PaxHeaders/pax.txt", 0, (byte)'x');
        var record = Padded(PaxRecord("path", longName));
        WriteOctal(paxHeader, 124, 12, record.Length);
        // 重算带 size 的校验和
        paxHeader = TarHeader("PaxHeaders/pax.txt", record.Length, (byte)'x');
        ms.Write(paxHeader);
        ms.Write(record);
        ms.Write(TarHeader("placeholder", content.Length, 0));
        ms.Write(Padded(content));
        ms.Write(EndBlocks());

        var tar = Path.Combine(_dir, "pax-path.tar");
        File.WriteAllBytes(tar, ms.ToArray());

        using var reader = GeneralZipReader.Open(tar);
        var entry = Assert.Single(reader.Entries.Where(e => !e.IsDirectory));
        Assert.Equal(longName, entry.FullName);

        using var stream = reader.OpenEntryStream(entry);
        using var outBytes = new MemoryStream();
        stream.CopyTo(outBytes);
        Assert.Equal(content, outBytes.ToArray());
    }

    [Fact]
    public void Tar_PaxSize_OverridesHeaderSize()
    {
        // 头部 size 字段为故意夸大的错误值，真实尺寸由 PAX size 键给出
        var content = Encoding.UTF8.GetBytes("12345"); // 5 字节

        using var ms = new MemoryStream();
        var record = Padded(PaxRecord("size", "5"));
        ms.Write(TarHeader("PaxHeaders/size.txt", record.Length, (byte)'x'));
        ms.Write(record);
        ms.Write(TarHeader("size.txt", 999, 0)); // 头部声称 999 字节
        ms.Write(Padded(content));
        ms.Write(EndBlocks());

        var tar = Path.Combine(_dir, "pax-size.tar");
        File.WriteAllBytes(tar, ms.ToArray());

        using var reader = GeneralZipReader.Open(tar);
        var entry = Assert.Single(reader.Entries.Where(e => !e.IsDirectory));
        Assert.Equal(5, entry.Size);

        using var stream = reader.OpenEntryStream(entry);
        using var outBytes = new MemoryStream();
        stream.CopyTo(outBytes);
        Assert.Equal(content, outBytes.ToArray());
    }

    [Fact]
    public void Tar_PaxGlobalHeader_IsSkipped()
    {
        var content = Encoding.UTF8.GetBytes("after global");

        using var ms = new MemoryStream();
        var record = Padded(PaxRecord("mtime", "1700000000.1234567890"));
        ms.Write(TarHeader("pax_global_header", record.Length, (byte)'g'));
        ms.Write(record);
        ms.Write(TarHeader("real.txt", content.Length, 0));
        ms.Write(Padded(content));
        ms.Write(EndBlocks());

        var tar = Path.Combine(_dir, "pax-global.tar");
        File.WriteAllBytes(tar, ms.ToArray());

        using var reader = GeneralZipReader.Open(tar);
        var entry = Assert.Single(reader.Entries.Where(e => !e.IsDirectory));
        Assert.Equal("real.txt", entry.FullName);
    }

    // ---------- GNU 扩展 ----------

    [Fact]
    public void Tar_GnuLongLinkName_ForSymlink()
    {
        var longTarget = "target/" + new string('t', 120) + "/real.txt";

        using var ms = new MemoryStream();
        var record = Padded(Encoding.UTF8.GetBytes(longTarget + "\0"));
        ms.Write(TarHeader("PaxHeaders/lnk", record.Length, (byte)'K'));
        ms.Write(record);
        ms.Write(TarHeader("lnk", 0, (byte)'2'));
        ms.Write(EndBlocks());

        var tar = Path.Combine(_dir, "gnu-k.tar");
        File.WriteAllBytes(tar, ms.ToArray());

        using var reader = GeneralZipReader.Open(tar);
        var entry = Assert.Single(reader.Entries.Where(e => !e.IsDirectory));
        var unix = Assert.IsAssignableFrom<IUnixEntry>(entry);
        Assert.Equal(longTarget, unix.SymlinkTarget);
    }

    [Fact]
    public void Tar_GnuLongNameAndLongLinkName_AreBothApplied()
    {
        var longName = "links/" + new string('n', 110) + ".txt";
        var longTarget = "targets/" + new string('t', 110) + ".txt";

        using var ms = new MemoryStream();
        var target = Padded(Encoding.UTF8.GetBytes(longTarget + "\0"));
        ms.Write(TarHeader("long-link", target.Length, (byte)'K'));
        ms.Write(target);
        var name = Padded(Encoding.UTF8.GetBytes(longName + "\0"));
        ms.Write(TarHeader("long-name", name.Length, (byte)'L'));
        ms.Write(name);
        ms.Write(TarHeader("placeholder", 0, (byte)'2', linkName: "truncated"));
        ms.Write(EndBlocks());

        var tar = Path.Combine(_dir, "gnu-k-l.tar");
        File.WriteAllBytes(tar, ms.ToArray());

        using var reader = GeneralZipReader.Open(tar);
        var entry = Assert.Single(reader.Entries.Where(e => !e.IsDirectory));
        Assert.Equal(longName, entry.FullName);
        Assert.Equal(longTarget, Assert.IsAssignableFrom<IUnixEntry>(entry).SymlinkTarget);
    }

    [Fact]
    public void Tar_PaxSizeAndPath_PersistAcrossMetadataHeaders()
    {
        var content = Encoding.UTF8.GetBytes("12345");
        var paxSize = Padded(PaxRecord("size", "5"));
        var longPath = "renamed/" + new string('p', 110) + ".txt";
        var paxPath = Padded(PaxRecord("path", longPath));

        using var ms = new MemoryStream();
        ms.Write(TarHeader("PaxHeaders/size", paxSize.Length, (byte)'x'));
        ms.Write(paxSize);
        ms.Write(TarHeader("PaxHeaders/path", paxPath.Length, (byte)'x'));
        ms.Write(paxPath);
        ms.Write(TarHeader("placeholder", 999, 0));
        ms.Write(Padded(content));
        ms.Write(EndBlocks());

        var tar = Path.Combine(_dir, "pax-metadata-chain.tar");
        File.WriteAllBytes(tar, ms.ToArray());

        using var reader = GeneralZipReader.Open(tar);
        var entry = Assert.Single(reader.Entries.Where(e => !e.IsDirectory));
        Assert.Equal(longPath, entry.FullName);
        Assert.Equal(content.Length, entry.Size);
        using var stream = reader.OpenEntryStream(entry);
        using var extracted = new MemoryStream();
        stream.CopyTo(extracted);
        Assert.Equal(content, extracted.ToArray());
    }

    [Fact]
    public void Tar_TruncatedInitialHeader_IsRejected()
    {
        var partial = TarHeader("truncated.txt", 0, 0);
        var tar = Path.Combine(_dir, "truncated-header.tar");
        File.WriteAllBytes(tar, partial[..500]);

        Assert.Throws<ArchiveCorruptedException>(() => GeneralZipReader.Open(tar));
    }

    // ---------- 硬链接 ----------

    [Fact]
    public void Tar_Hardlink_Extraction_CopiesFromTarget()
    {
        var content = Encoding.UTF8.GetBytes("硬链接目标内容 AAA");

        using var ms = new MemoryStream();
        ms.Write(TarHeader("dir/real.txt", content.Length, 0));
        ms.Write(Padded(content));
        ms.Write(TarHeader("dir/link.txt", 0, (byte)'1', linkName: "dir/real.txt"));
        ms.Write(EndBlocks());

        var tar = Path.Combine(_dir, "hardlink.tar");
        File.WriteAllBytes(tar, ms.ToArray());

        using var reader = GeneralZipReader.Open(tar);
        Assert.Equal(2, reader.Entries.Count);
        var hardlink = reader.Entries.First(e => e.FullName == "dir/link.txt");
        var hardlinkView = Assert.IsAssignableFrom<IArchiveHardlinkEntry>(hardlink);
        Assert.Equal("dir/real.txt", hardlinkView.HardLinkTarget);
        Assert.Equal(0, hardlink.Size); // 硬链接条目无数据段

        var dest = Path.Combine(_dir, "out");
        var result = GeneralZip.ExtractAsync(tar, dest).GetAwaiter().GetResult();
        Assert.Equal(0, result.FailedCount);

        var real = File.ReadAllBytes(Path.Combine(dest, "dir", "real.txt"));
        var link = File.ReadAllBytes(Path.Combine(dest, "dir", "link.txt"));
        Assert.Equal(content, real);
        Assert.Equal(content, link); // 复制语义：内容与目标一致
    }

    [Fact]
    public void Tar_Hardlink_MissingTarget_ReportsError()
    {
        // 链接目标被过滤器排除 → 硬链接条目按错误策略报告
        using var ms = new MemoryStream();
        ms.Write(TarHeader("real.txt", 3, 0));
        ms.Write(Padded(Encoding.UTF8.GetBytes("abc")));
        ms.Write(TarHeader("link.txt", 0, (byte)'1', linkName: "real.txt"));
        ms.Write(EndBlocks());

        var tar = Path.Combine(_dir, "hardlink-missing.tar");
        File.WriteAllBytes(tar, ms.ToArray());
        var destination = Path.Combine(_dir, "out2");
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "real.txt"), "unrelated pre-existing content");

        using var reader = GeneralZipReader.Open(tar);
        var result = reader.ExtractToDirectory(destination, new ExtractionOptions
        {
            ErrorPolicy = ErrorPolicy.SkipAll,
            Filter = e => e.FullName != "real.txt", // 目标被过滤
        });

        Assert.Equal(0, result.ProcessedCount);
        Assert.NotNull(result.Failures);
        Assert.True(result.Failures!.Count > 0, "missing hardlink target should surface as failure");
        Assert.False(File.Exists(Path.Combine(destination, "link.txt")));
    }

    [Fact]
    public void Tar_Hardlink_ParallelOnlySelectedLink_ReportsMissingTarget()
    {
        using var ms = new MemoryStream();
        ms.Write(TarHeader("real.txt", 3, 0));
        ms.Write(Padded(Encoding.UTF8.GetBytes("abc")));
        ms.Write(TarHeader("link.txt", 0, (byte)'1', linkName: "real.txt"));
        ms.Write(EndBlocks());

        var tar = Path.Combine(_dir, "hardlink-only-parallel.tar");
        File.WriteAllBytes(tar, ms.ToArray());

        using var reader = GeneralZipReader.Open(tar);
        var result = reader.ExtractToDirectory(Path.Combine(_dir, "out-only-link"), new ExtractionOptions
        {
            MaxDegreeOfParallelism = 2,
            ErrorPolicy = ErrorPolicy.SkipAll,
            Filter = e => e.FullName == "link.txt",
        });

        Assert.Equal(0, result.ProcessedCount);
        Assert.NotEmpty(result.Failures);
        Assert.False(File.Exists(Path.Combine(_dir, "out-only-link", "link.txt")));
    }

    [Fact]
    public void Tar_Hardlink_ParallelUsesOriginalExtractionRoot()
    {
        var content = Encoding.UTF8.GetBytes("parallel target content");
        using var ms = new MemoryStream();
        ms.Write(TarHeader("dir/real.txt", content.Length, 0));
        ms.Write(Padded(content));
        ms.Write(TarHeader("dir/link.txt", 0, (byte)'1', linkName: "dir/real.txt"));
        ms.Write(EndBlocks());

        var tar = Path.Combine(_dir, "hardlink-parallel.tar");
        File.WriteAllBytes(tar, ms.ToArray());
        var destination = Path.Combine(_dir, "out-parallel");

        using var reader = GeneralZipReader.Open(tar);
        var result = reader.ExtractToDirectory(destination, new ExtractionOptions { MaxDegreeOfParallelism = 2 });

        Assert.Equal(0, result.FailedCount);
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(destination, "dir", "link.txt")));
    }

    [Fact]
    public void Tar_Hardlink_UsesRenamedExtractedTargetPath()
    {
        var content = Encoding.UTF8.GetBytes("archive target content");
        using var ms = new MemoryStream();
        ms.Write(TarHeader("real.txt", content.Length, 0));
        ms.Write(Padded(content));
        ms.Write(TarHeader("link.txt", 0, (byte)'1', linkName: "real.txt"));
        ms.Write(EndBlocks());

        var tar = Path.Combine(_dir, "hardlink-renamed-target.tar");
        File.WriteAllBytes(tar, ms.ToArray());
        var destination = Path.Combine(_dir, "out-renamed");
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "real.txt"), "pre-existing");

        var result = GeneralZip.Extract(tar, destination, extraction: new ExtractionOptions
        {
            OverwritePolicy = OverwritePolicy.Rename,
        });

        Assert.Equal(0, result.FailedCount);
        Assert.Equal("pre-existing", File.ReadAllText(Path.Combine(destination, "real.txt")));
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(destination, "real (2).txt")));
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(destination, "link.txt")));
    }

    [Fact]
    public void Tar_Hardlink_RejectsSourceReplacedWithSymlink()
    {
        if (OperatingSystem.IsWindows()) return;

        var content = Encoding.UTF8.GetBytes("archive target content");
        using var ms = new MemoryStream();
        ms.Write(TarHeader("real.txt", content.Length, 0));
        ms.Write(Padded(content));
        ms.Write(TarHeader("link.txt", 0, (byte)'1', linkName: "real.txt"));
        ms.Write(EndBlocks());

        var tar = Path.Combine(_dir, "hardlink-symlink-source.tar");
        File.WriteAllBytes(tar, ms.ToArray());
        var destination = Path.Combine(_dir, "out-symlink-source");
        Directory.CreateDirectory(destination);
        var outside = Path.Combine(_dir, "outside.txt");
        File.WriteAllText(outside, "outside content");

        using var reader = GeneralZipReader.Open(tar);
        reader.EntryCompleted += (_, args) =>
        {
            if (args.Entry.FullName != "real.txt") return;
            var source = Path.Combine(destination, "real.txt");
            File.Delete(source);
            File.CreateSymbolicLink(source, outside);
        };
        var result = reader.ExtractToDirectory(destination, new ExtractionOptions { ErrorPolicy = ErrorPolicy.SkipAll });

        Assert.NotEmpty(result.Failures);
        Assert.False(File.Exists(Path.Combine(destination, "link.txt")));
        Assert.Equal("outside content", File.ReadAllText(outside));
    }

    // ---------- 稀疏明确拒绝 ----------

    [Fact]
    public void Tar_GnuSparse_IsRejectedWithClearError()
    {
        using var ms = new MemoryStream();
        ms.Write(TarHeader("sparse.bin", 1024, (byte)'S'));
        ms.Write(Padded(new byte[32])); // 稀疏数据布局与普通数据不同
        ms.Write(EndBlocks());

        var tar = Path.Combine(_dir, "sparse.tar");
        File.WriteAllBytes(tar, ms.ToArray());

        var ex = Assert.Throws<UnsupportedFormatException>(() => GeneralZipReader.Open(tar));
        Assert.Contains("sparse", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Tar_PaxGnuSparse_IsRejectedWithClearError()
    {
        using var ms = new MemoryStream();
        var record = Padded(PaxRecord("GNU.sparse.size", "4096"));
        ms.Write(TarHeader("PaxHeaders/sparse2", record.Length, (byte)'x'));
        ms.Write(record);
        ms.Write(TarHeader("sparse2.bin", 4096, 0));
        ms.Write(Padded(new byte[32]));
        ms.Write(EndBlocks());

        var tar = Path.Combine(_dir, "pax-sparse.tar");
        File.WriteAllBytes(tar, ms.ToArray());

        var ex = Assert.Throws<UnsupportedFormatException>(() => GeneralZipReader.Open(tar));
        Assert.Contains("sparse", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---------- gzip 多 member ----------

    [Fact]
    public void Gzip_MultiMember_ConcatenatedContent_ReadsFully()
    {
        var part1 = Encoding.UTF8.GetBytes("member one 的内容;");
        var part2 = Encoding.UTF8.GetBytes("member two 的内容");

        using var gz = new MemoryStream();
        foreach (var part in new[] { part1, part2 })
        {
            using var gzip = new GZipStream(gz, CompressionLevel.Optimal, leaveOpen: true);
            gzip.Write(part, 0, part.Length);
        }

        var path = Path.Combine(_dir, "multi.gz");
        File.WriteAllBytes(path, gz.ToArray());

        var info = GeneralZip.DetectFormat(path);
        Assert.Equal("GZIP", info?.Name);

        using var reader = GeneralZipReader.Open(path);
        using var stream = reader.OpenEntryStream(reader.Entries[0]);
        using var outBytes = new MemoryStream();
        stream.CopyTo(outBytes);

        var expected = new byte[part1.Length + part2.Length];
        Array.Copy(part1, 0, expected, 0, part1.Length);
        Array.Copy(part2, 0, expected, part1.Length, part2.Length);
        Assert.Equal(expected, outBytes.ToArray());
    }

    [Fact]
    public void Gzip_ZeroLengthRead_DoesNotInterruptMemberTransition()
    {
        var first = Encoding.UTF8.GetBytes("first member");
        var second = Encoding.UTF8.GetBytes("second member");
        var compressed = JoinGzipMembers(first, second);

        using var input = new MemoryStream(compressed);
        using var reader = GeneralZipReader.Open(input, "GZIP");
        using var stream = reader.OpenEntryStream(reader.Entries[0]);
        Assert.Equal(0, stream.Read(Array.Empty<byte>(), 0, 0));

        using var output = new MemoryStream();
        stream.CopyTo(output);
        Assert.Equal(first.Concat(second).ToArray(), output.ToArray());
    }

    [Fact]
    public void Gzip_MultiMember_NonSeekableInputPreservesReadAheadBytes()
    {
        var first = Encoding.UTF8.GetBytes("first member payload");
        var second = Encoding.UTF8.GetBytes("second member payload");
        var compressed = JoinGzipMembers(first, second);

        using var input = new NonSeekableReadStream(compressed);
        using var reader = GeneralZipReader.Open(input, "GZIP");
        using var stream = reader.OpenEntryStream(reader.Entries[0]);
        using var output = new MemoryStream();
        stream.CopyTo(output);

        Assert.Equal(first.Concat(second).ToArray(), output.ToArray());
    }

    private static byte[] JoinGzipMembers(params byte[][] members)
    {
        using var output = new MemoryStream();
        foreach (var member in members)
        {
            using var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true);
            gzip.Write(member, 0, member.Length);
        }

        return output.ToArray();
    }

    [Fact]
    public void Gzip_SingleMember_ExtractsExactContent()
    {
        // 单 member（绝大多数 .gz）：条目大小按 -1 报告（.NET 解压 GZipStream 不可寻址，
        // 与底层流无关——平台行为），内容读取不受影响
        var payload = Encoding.UTF8.GetBytes("exact size payload");

        using var gz = new MemoryStream();
        using (var gzip = new GZipStream(gz, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(payload, 0, payload.Length);
        }

        var path = Path.Combine(_dir, "single.gz");
        File.WriteAllBytes(path, gz.ToArray());

        using var reader = GeneralZipReader.Open(path);
        var entry = reader.Entries[0];
        Assert.Equal(-1, entry.Size);
        using var stream = reader.OpenEntryStream(entry);
        using var got = new MemoryStream();
        stream.CopyTo(got);
        Assert.Equal(payload, got.ToArray());
    }

    [Fact]
    public void TarGz_MultiMember_CrossesMembersOnExtract()
    {
        // 多 member .tar.gz（两个独立 tar 流拼接）：顺序提取必须跨 member 完整
        var c1 = Encoding.UTF8.GetBytes("from member one");
        var c2 = Encoding.UTF8.GetBytes("member two 的数据");

        var tar1 = new MemoryStream();
        tar1.Write(TarHeader("first.txt", c1.Length, 0));
        tar1.Write(Padded(c1));
        tar1.Write(EndBlocks());

        var tar2 = new MemoryStream();
        tar2.Write(TarHeader("second.txt", c2.Length, 0));
        tar2.Write(Padded(c2));
        tar2.Write(EndBlocks());

        var tgz = Path.Combine(_dir, "multi.tar.gz");
        using (var gz = File.Create(tgz))
        using (var gzip = new GZipStream(gz, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(tar1.ToArray(), 0, (int)tar1.Length);
        }

        using (var gz = File.Open(tgz, FileMode.Append))
        using (var gzip = new GZipStream(gz, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(tar2.ToArray(), 0, (int)tar2.Length);
        }

        var dest = Path.Combine(_dir, "out-mm");
        var result = GeneralZip.ExtractAsync(tgz, dest).GetAwaiter().GetResult();
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(c1, File.ReadAllBytes(Path.Combine(dest, "first.txt")));
        Assert.Equal(c2, File.ReadAllBytes(Path.Combine(dest, "second.txt")));
    }

    [Fact]
    public void Gzip_MultiMember_ExtractToDirectory_WritesFullContent()
    {
        var part1 = new byte[64 * 1024];
        var part2 = new byte[32 * 1024];
        new Random(42).NextBytes(part1);
        new Random(7).NextBytes(part2);

        using var gz = new MemoryStream();
        foreach (var part in new[] { part1, part2 })
        {
            using var gzip = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true);
            gzip.Write(part, 0, part.Length);
        }

        var path = Path.Combine(_dir, "multi2.gz");
        File.WriteAllBytes(path, gz.ToArray());

        var dest = Path.Combine(_dir, "out3");
        GeneralZip.ExtractAsync(path, dest).GetAwaiter().GetResult();

        var written = File.ReadAllBytes(Path.Combine(dest, "multi2"));
        Assert.Equal(part1.Length + part2.Length, written.Length);
    }

    private sealed class NonSeekableReadStream : Stream
    {
        private readonly MemoryStream _inner;

        public NonSeekableReadStream(byte[] content) => _inner = new MemoryStream(content);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, 7));
    }
}
