using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using GeneralZip;
using GeneralZip.Abstractions;
using GeneralZip.Formats.Cpio;
using Xunit;

namespace GeneralZip.Tests;

/// <summary>
/// CPIO 写入变体测试：newc / odc / portable binary 的自写自读、原始字节布局
/// （魔数、字段宽度、对齐/填充、TRAILER 偏移）以及 Append/Remove 重写路径一致性。
/// </summary>
public class CpioWriteVariantTests : IDisposable
{
    private const string TrailerName = "TRAILER!!!";
    private const string LinkTarget = "dir/data.txt";
    private const uint RegularMode = 0x81A4u;   // S_IFREG | 0644
    private const uint DirectoryMode = 0x41EDu; // S_IFDIR | 0755
    private const uint SymlinkMode = 0xA1FFu;   // S_IFLNK | 0777
    private const uint ExplicitMode = 0x81EDu;  // S_IFREG | 0755

    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("hello cpio 数据");
    private static readonly byte[] ScriptPayload = Encoding.UTF8.GetBytes("#!/bin/sh\necho hi\n");
    private static readonly byte[] KeepPayload = Encoding.UTF8.GetBytes("keep-payload");
    private static readonly byte[] ExtraPayload = Encoding.UTF8.GetBytes("extra-payload");

    private static readonly string[] ExpectedNames =
    {
        "dir/", "dir/data.txt", "empty.txt", "link", "script.sh",
    };

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"gzp-cpio-write-{Guid.NewGuid():N}");

    public CpioWriteVariantTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ---------- 自写自读 ----------

    [Theory]
    [InlineData(CpioWriteVariant.Newc)]
    [InlineData(CpioWriteVariant.Odc)]
    [InlineData(CpioWriteVariant.Binary)]
    public void WriteThenRead_AllVariants(CpioWriteVariant variant)
    {
        var path = Path.Combine(_dir, $"{variant}.cpio");
        using (var output = File.Create(path))
        {
            WriteFixtureArchive(output, variant);
        }

        Assert.Equal("CPIO", GeneralZip.DetectFormat(path)?.Name);

        // 门面读取路径。
        using (var reader = GeneralZipReader.Open(path))
        {
            AssertLayout(reader.Entries, reader.OpenEntryStream);
        }

        // 直接使用格式提供者的读取路径。
        var format = new CpioFormat();
        using var input = File.OpenRead(path);
        using var direct = format.OpenRead(input, new ArchiveOpenOptions());
        AssertLayout(direct.Entries, direct.OpenEntryStream);
    }

    // ---------- 原始字节布局 ----------

    [Fact]
    public void RawLayout_Newc()
    {
        var archive = BuildArchive(CpioWriteVariant.Newc);
        Assert.Equal("070701", Encoding.ASCII.GetString(archive, 0, 6));

        var (records, trailerOffset) = ParseRecords(archive, CpioWriteVariant.Newc);
        Assert.Equal(ExpectedNames, records.Select(r => r.Name));
        Assert.All(records, r => Assert.Equal(0, r.DataOffset % 4));
        Assert.All(records, r => Assert.Equal(0, r.EndOffset % 4));

        // 第一条记录：0 + 110 字节头 + 5 字节名称 "dir/\0" = 115 → 4 字节对齐到 116。
        Assert.Equal(116, records[0].DataOffset);
        Assert.Equal(116, records[1].HeaderOffset);

        Assert.Equal(ExpectedTrailerOffset(CpioWriteVariant.Newc), trailerOffset);
        Assert.Equal(648, trailerOffset);
        Assert.Equal(1024, archive.Length);
        Assert.Equal(TrailerName + "\0", Encoding.ASCII.GetString(archive, trailerOffset + 110, 11));
        AssertZero(archive, TrailerEnd(trailerOffset, CpioWriteVariant.Newc), archive.Length);
    }

    [Fact]
    public void RawLayout_Odc()
    {
        var archive = BuildArchive(CpioWriteVariant.Odc);
        Assert.Equal("070707", Encoding.ASCII.GetString(archive, 0, 6));

        var (records, trailerOffset) = ParseRecords(archive, CpioWriteVariant.Odc);
        Assert.Equal(ExpectedNames, records.Select(r => r.Name));

        // odc 没有任何条目间填充：头（76 字节）+ 名称后立即是数据，数据后立即是下一记录头。
        for (var i = 0; i < records.Count; i++)
        {
            Assert.Equal(
                76 + Encoding.UTF8.GetByteCount(records[i].Name) + 1,
                records[i].DataOffset - records[i].HeaderOffset);
            Assert.Equal(records[i].DataOffset + records[i].Size, records[i].EndOffset);
            if (i > 0)
            {
                Assert.Equal(records[i - 1].EndOffset, records[i].HeaderOffset);
            }
        }

        Assert.Equal(81, records[0].DataOffset);  // 76 + 5("dir/\0")
        Assert.Equal(81, records[1].HeaderOffset);
        Assert.Equal(ExpectedTrailerOffset(CpioWriteVariant.Odc), trailerOffset);
        Assert.Equal(470, trailerOffset);
        Assert.Equal(1024, archive.Length);
        Assert.Equal(TrailerName + "\0", Encoding.ASCII.GetString(archive, trailerOffset + 76, 11));
        AssertZero(archive, TrailerEnd(trailerOffset, CpioWriteVariant.Odc), archive.Length);
    }

    [Fact]
    public void RawLayout_Binary()
    {
        var archive = BuildArchive(CpioWriteVariant.Binary);
        Assert.Equal(0xC7, archive[0]); // 小端 0x71C7
        Assert.Equal(0x71, archive[1]);

        var (records, trailerOffset) = ParseRecords(archive, CpioWriteVariant.Binary);
        Assert.Equal(ExpectedNames, records.Select(r => r.Name));
        Assert.All(records, r => Assert.Equal(0, r.DataOffset % 2));
        Assert.All(records, r => Assert.Equal(0, r.EndOffset % 2));

        // 第一条记录：26 字节头 + 5 字节名称 = 31 → 2 字节对齐到 32。
        Assert.Equal(32, records[0].DataOffset);
        Assert.Equal(32, records[1].HeaderOffset);

        Assert.Equal(ExpectedTrailerOffset(CpioWriteVariant.Binary), trailerOffset);
        Assert.Equal(224, trailerOffset);
        Assert.Equal(512, archive.Length);
        Assert.Equal(TrailerName + "\0", Encoding.ASCII.GetString(archive, trailerOffset + 26, 11));
        AssertZero(archive, TrailerEnd(trailerOffset, CpioWriteVariant.Binary), archive.Length);
    }

    // ---------- Append / Remove 重写路径 ----------

    [Theory]
    [InlineData(CpioWriteVariant.Odc)]
    [InlineData(CpioWriteVariant.Binary)]
    public void Append_And_Remove_Rewrite_RoundTrip(CpioWriteVariant variant)
    {
        var archive = Path.Combine(_dir, $"rewrite-{variant}.cpio");
        using (var output = File.Create(archive))
        {
            WriteFixtureArchive(output, variant);
        }

        AssertVariantMagic(archive, variant);

        var extraPath = Path.Combine(_dir, "extra.bin");
        File.WriteAllBytes(extraPath, ExtraPayload);

        // Append 走 reader → writer：源 odc/binary 必须可读，并按同一变体重写。
        GeneralZip.Append(archive, extraPath, o => o.CpioVariant = variant);
        AssertVariantMagic(archive, variant);

        using (var reader = GeneralZipReader.Open(archive))
        {
            Assert.Equal(new[] { "dir/", "dir/data.txt", "empty.txt", "link", "script.sh", "extra.bin" },
                reader.Entries.Select(e => e.FullName));
            Assert.Equal(Payload, ReadEntry(reader, "dir/data.txt"));
            Assert.Equal(ExtraPayload, ReadEntry(reader, "extra.bin"));
        }

        // Remove 的公开签名只接收打开选项，因此重写使用默认 newc；这同时验证 odc/binary 读取与 newc 写入。
        GeneralZip.Remove(archive, new[] { "extra.bin" });
        Assert.Equal("070701", Encoding.ASCII.GetString(File.ReadAllBytes(archive), 0, 6));

        using (var reader = GeneralZipReader.Open(archive))
        {
            Assert.Equal(ExpectedNames, reader.Entries.Select(e => e.FullName));
            Assert.Equal(Payload, ReadEntry(reader, "dir/data.txt"));
            Assert.Equal(ScriptPayload, ReadEntry(reader, "script.sh"));
        }
    }

    // ---------- 既有 fixture 与选项 ----------

    [Fact]
    public void GnuNewcFixture_StillParses()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "samples", "fixtures", "interop", "gnu-cpio-newc.cpio");
        Assert.True(File.Exists(path), $"fixture missing: {path}");
        Assert.Equal("CPIO", GeneralZip.DetectFormat(path)?.Name);

        using var reader = GeneralZipReader.Open(path);
        Assert.Contains("readme.txt", reader.Entries.Select(e => e.FullName));
        var link = reader.Entries.Single(e => e.FullName == "link");
        Assert.Equal(0xA000u, Assert.IsAssignableFrom<IUnixEntry>(link).UnixMode & 0xF000u);
        Assert.Equal("readme.txt", Encoding.UTF8.GetString(ReadEntry(reader, "link")));
    }

    [Fact]
    public void Options_DefaultAndClone_ExposeCpioVariant()
    {
        Assert.Equal("cpio: newc/odc/binary read+write", new CpioFormat().Info.Description);

        var options = new ArchiveWriteOptions();
        Assert.Equal(CpioWriteVariant.Newc, options.CpioVariant);

        options.CpioVariant = CpioWriteVariant.Binary;
        var clone = options.CloneForFormat();
        Assert.Equal(CpioWriteVariant.Binary, clone.CpioVariant);
    }

    // ---------- 测试辅助 ----------

    private static void WriteFixtureArchive(Stream output, CpioWriteVariant variant)
    {
        using var writer = GeneralZipWriter.CreateNew(output, "CPIO", o => o.CpioVariant = variant);

        writer.AddDirectoryEntry("dir/");
        writer.AddStream("dir/data.txt", new MemoryStream(Payload), Payload.Length);
        writer.AddStream("empty.txt", new MemoryStream(Array.Empty<byte>()), 0);
        writer.AddSymlink("link", LinkTarget);
        writer.AddStream("script.sh", new MemoryStream(ScriptPayload), new ArchiveEntryMetadata
        {
            Size = ScriptPayload.Length,
            UnixMode = ExplicitMode,
        });
        writer.Finish();
    }

    private static byte[] BuildArchive(CpioWriteVariant variant)
    {
        using var buffer = new MemoryStream();
        WriteFixtureArchive(buffer, variant);
        return buffer.ToArray();
    }

    private static void AssertLayout(IReadOnlyList<IArchiveEntry> entries, Func<IArchiveEntry, Stream> open)
    {
        Assert.Equal(ExpectedNames, entries.Select(e => e.FullName));

        var dir = entries[0];
        Assert.True(dir.IsDirectory);
        Assert.Equal(0, dir.Size);
        var dirUnix = Assert.IsAssignableFrom<IUnixEntry>(dir);
        Assert.Equal(DirectoryMode, dirUnix.UnixMode);
        Assert.Equal(0x4000u, dirUnix.UnixMode & 0xF000u);

        var data = entries[1];
        Assert.False(data.IsDirectory);
        Assert.Equal(Payload.Length, data.Size);
        var dataUnix = Assert.IsAssignableFrom<IUnixEntry>(data);
        Assert.Equal(RegularMode, dataUnix.UnixMode);
        Assert.Equal(Payload, ReadAll(open, data));

        var empty = entries[2];
        Assert.False(empty.IsDirectory);
        Assert.Equal(0, empty.Size);
        Assert.Empty(ReadAll(open, empty));

        var link = entries[3];
        Assert.False(link.IsDirectory);
        var linkUnix = Assert.IsAssignableFrom<IUnixEntry>(link);
        Assert.Equal(SymlinkMode, linkUnix.UnixMode);
        Assert.Equal(0xA000u, linkUnix.UnixMode & 0xF000u);
        Assert.Equal(LinkTarget, Encoding.UTF8.GetString(ReadAll(open, link)));

        var script = entries[4];
        Assert.Equal(ScriptPayload.Length, script.Size);
        Assert.Equal(ExplicitMode, Assert.IsAssignableFrom<IUnixEntry>(script).UnixMode);
        Assert.Equal(ScriptPayload, ReadAll(open, script));
    }

    private static byte[] ReadAll(Func<IArchiveEntry, Stream> open, IArchiveEntry entry)
    {
        using var source = open(entry);
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static byte[] ReadEntry(GeneralZipReader reader, string fullName)
    {
        using var source = reader.OpenEntryStream(reader.Entries.Single(e => e.FullName == fullName));
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static void AssertVariantMagic(string path, CpioWriteVariant variant)
    {
        var bytes = File.ReadAllBytes(path);
        switch (variant)
        {
            case CpioWriteVariant.Newc:
                Assert.Equal("070701", Encoding.ASCII.GetString(bytes, 0, 6));
                break;
            case CpioWriteVariant.Odc:
                Assert.Equal("070707", Encoding.ASCII.GetString(bytes, 0, 6));
                break;
            case CpioWriteVariant.Binary:
                Assert.Equal(0xC7, bytes[0]);
                Assert.Equal(0x71, bytes[1]);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(variant));
        }
    }

    /// <summary>按变体规则逐记录解析原始字节；解析过程本身即断言字段宽度、对齐与填充。</summary>
    private static (List<RawRecord> Records, int TrailerOffset) ParseRecords(byte[] archive, CpioWriteVariant variant)
    {
        var records = new List<RawRecord>();
        var pos = 0;
        while (true)
        {
            string name;
            uint mode;
            int dataOffset;
            int size;
            int end;

            switch (variant)
            {
                case CpioWriteVariant.Newc:
                {
                    Assert.Equal("070701", Encoding.ASCII.GetString(archive, pos, 6));
                    var fields = new uint[13];
                    for (var i = 0; i < fields.Length; i++)
                    {
                        var field = Encoding.ASCII.GetString(archive, pos + 6 + i * 8, 8);
                        Assert.Equal(8, field.Length);
                        Assert.True(field.All(IsHexDigit), $"newc field {i} is not 8 hex digits: '{field}'");
                        fields[i] = uint.Parse(field, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    }

                    mode = fields[1];
                    size = checked((int)fields[6]);
                    var nameSize = checked((int)fields[11]);
                    name = ReadName(archive, pos + 110, nameSize);
                    var afterName = pos + 110 + nameSize;
                    dataOffset = Align(afterName, 4);
                    AssertZero(archive, afterName, dataOffset);
                    end = Align(dataOffset + size, 4);
                    AssertZero(archive, dataOffset + size, end);
                    break;
                }

                case CpioWriteVariant.Odc:
                {
                    Assert.Equal("070707", Encoding.ASCII.GetString(archive, pos, 6));
                    var widths = new[] { 6, 6, 6, 6, 6, 6, 6, 11, 6, 11 };
                    var fields = new string[widths.Length];
                    var cursor = pos + 6;
                    for (var i = 0; i < widths.Length; i++)
                    {
                        fields[i] = Encoding.ASCII.GetString(archive, cursor, widths[i]);
                        Assert.Equal(widths[i], fields[i].Length);
                        Assert.True(fields[i].All(c => c >= '0' && c <= '7'),
                            $"odc field {i} is not octal: '{fields[i]}'");
                        cursor += widths[i];
                    }

                    Assert.Equal(pos + 76, cursor); // 6 字节魔数 + 70 字节定宽字段
                    mode = Convert.ToUInt32(fields[2], 8);
                    var nameSize = checked((int)Convert.ToUInt32(fields[8], 8));
                    size = checked((int)Convert.ToUInt32(fields[9], 8));
                    name = ReadName(archive, pos + 76, nameSize);
                    dataOffset = pos + 76 + nameSize; // 无填充
                    end = dataOffset + size;          // 无填充
                    break;
                }

                case CpioWriteVariant.Binary:
                {
                    Assert.Equal(0xC7, archive[pos]);
                    Assert.Equal(0x71, archive[pos + 1]);
                    ushort U16(int offset) => (ushort)(archive[pos + offset] | (archive[pos + offset + 1] << 8));
                    mode = U16(6);
                    var nameSize = U16(20);
                    size = checked((int)(((uint)U16(22) << 16) | U16(24)));
                    name = ReadName(archive, pos + 26, nameSize);
                    var afterName = pos + 26 + nameSize;
                    dataOffset = Align(afterName, 2);
                    AssertZero(archive, afterName, dataOffset);
                    end = Align(dataOffset + size, 2);
                    AssertZero(archive, dataOffset + size, end);
                    break;
                }

                default:
                    throw new ArgumentOutOfRangeException(nameof(variant));
            }

            if (name == TrailerName)
            {
                Assert.Equal(0u, mode);
                Assert.Equal(0, size);
                return (records, pos);
            }

            records.Add(new RawRecord(name, mode, pos, dataOffset, size, end));
            pos = end;
        }
    }

    /// <summary>与解析器独立的期望 trailer 偏移计算（按各变体的头长/名称长度/数据长度/对齐规则）。</summary>
    private static int ExpectedTrailerOffset(CpioWriteVariant variant)
    {
        var entries = new (string Name, int Size)[]
        {
            ("dir/", 0),
            ("dir/data.txt", Payload.Length),
            ("empty.txt", 0),
            ("link", Encoding.UTF8.GetByteCount(LinkTarget)),
            ("script.sh", ScriptPayload.Length),
        };

        var pos = 0;
        foreach (var (name, size) in entries)
        {
            var nameSize = Encoding.UTF8.GetByteCount(name) + 1;
            pos = variant switch
            {
                CpioWriteVariant.Newc => Align(Align(pos + 110 + nameSize, 4) + size, 4),
                CpioWriteVariant.Odc => pos + 76 + nameSize + size,
                CpioWriteVariant.Binary => Align(Align(pos + 26 + nameSize, 2) + size, 2),
                _ => throw new ArgumentOutOfRangeException(nameof(variant)),
            };
        }

        return pos;
    }

    private static int TrailerEnd(int trailerOffset, CpioWriteVariant variant)
    {
        const int trailerNameSize = 11; // "TRAILER!!!" + NUL
        return variant switch
        {
            CpioWriteVariant.Newc => Align(trailerOffset + 110 + trailerNameSize, 4),
            CpioWriteVariant.Odc => trailerOffset + 76 + trailerNameSize,
            CpioWriteVariant.Binary => Align(trailerOffset + 26 + trailerNameSize, 2),
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };
    }

    private static string ReadName(byte[] archive, int offset, int nameSize)
    {
        Assert.True(nameSize > 0);
        Assert.Equal(0, archive[offset + nameSize - 1]);
        return Encoding.UTF8.GetString(archive, offset, nameSize - 1);
    }

    private static void AssertZero(byte[] bytes, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            Assert.Equal(0, bytes[i]);
        }
    }

    private static bool IsHexDigit(char c)
        => c is >= '0' and <= '9' or >= 'A' and <= 'F' or >= 'a' and <= 'f';

    private static int Align(int value, int alignment) => (value + alignment - 1) / alignment * alignment;

    private sealed record RawRecord(string Name, uint Mode, int HeaderOffset, int DataOffset, int Size, int EndOffset);
}
