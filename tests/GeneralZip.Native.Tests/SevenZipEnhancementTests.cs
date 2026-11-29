using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using GeneralZip;
using GeneralZip.Abstractions;
using GeneralZip.Native;
using Xunit;

namespace GeneralZip.Native.Tests;

/// <summary>
/// TODO 5（7z 写读增强）回归测试：
/// 5a 头部（文件名）加密选项，5b 无镜像暂存的增量写入，5c 无临时文件的拉式读取。
/// 原生核心缺失时跳过（无 cargo 产物时不失败）。
/// </summary>
public class SevenZipEnhancementTests : IDisposable
{
    private const string Password = "Enh-7z-Passw0rd";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"gzp-enh-{Guid.NewGuid():N}");

    public SevenZipEnhancementTests()
    {
        Directory.CreateDirectory(_dir);
        NativeCoreLoader.TryLoad();
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* 清理失败忽略 */ }
    }

    private bool SkipIfNoCore()
    {
        if (NativeCoreLoader.IsAvailable)
        {
            return false;
        }

        Assert.True(true, $"SKIPPED: native core not loaded: {NativeCoreLoader.FailureReason}");
        return true;
    }

    // ---------- 5a：头部加密 ----------

    private static GeneralZipWriter CreateEncryptedWriter(string path, bool? encryptHeader)
    {
        return GeneralZipWriter.CreateNew(path, o =>
        {
            o.Password = Password;
            // 7z 的加密方案由原生核心固定为 AES-256；算法标识仅用于通过门面的写入前置校验。
            o.EncryptionAlgorithm = "WinZipAES256";
            if (encryptHeader.HasValue)
            {
                o.EncryptSevenZipHeader = encryptHeader.Value;
            }
        }, formatName: "7Z");
    }

    private static void WriteSingleSecret(string path, string payload, bool? encryptHeader)
    {
        using var w = CreateEncryptedWriter(path, encryptHeader);
        var bytes = Encoding.UTF8.GetBytes(payload);
        w.AddStream("secret.txt", new MemoryStream(bytes), bytes.Length);
        w.Finish();
    }

    private static string ReadSingleEntry(GeneralZipReader reader)
    {
        var entry = Assert.Single(reader.Entries, e => !e.IsDirectory);
        Assert.Equal("secret.txt", entry.FullName);
        using var stream = reader.OpenEntryStream(entry);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    [Fact]
    public void HeaderEncrypted_Default_ListsOnlyWithCorrectPassword()
    {
        if (SkipIfNoCore()) return;

        var archive = Path.Combine(_dir, "hdr-default.7z");
        var payload = "头部加密默认开启 payload";
        WriteSingleSecret(archive, payload, encryptHeader: null);

        // 缺口令 → 列表失败（头部无法解析），必须是口令类异常
        using (var noPassword = GeneralZipReader.Open(archive))
        {
            Assert.Throws<InvalidPasswordException>(() => _ = noPassword.Entries);
        }

        // 错误口令 → 同样的口令类异常
        using (var wrong = GeneralZipReader.Open(archive, o => o.Password = "definitely-wrong"))
        {
            Assert.Throws<InvalidPasswordException>(() => _ = wrong.Entries);
        }

        // 正确口令 → 条目名可见且内容可读
        using (var right = GeneralZipReader.Open(archive, o => o.Password = Password))
        {
            Assert.Equal(payload, ReadSingleEntry(right));
        }
    }

    [Fact]
    public void HeaderEncryptionDisabled_ListsWithoutPassword_ButContentStillEncrypted()
    {
        if (SkipIfNoCore()) return;

        var archive = Path.Combine(_dir, "hdr-off.7z");
        var payload = "仅内容加密 payload";
        WriteSingleSecret(archive, payload, encryptHeader: false);

        // 无口令即可列出文件名（头部为明文编码），但内容仍为 AES-256
        using (var noPassword = GeneralZipReader.Open(archive))
        {
            var entry = Assert.Single(noPassword.Entries, e => !e.IsDirectory);
            Assert.Equal("secret.txt", entry.FullName);

            using var stream = noPassword.OpenEntryStream(entry);
            Assert.ThrowsAny<ArchiveException>(() => stream.Read(new byte[16], 0, 16));
        }

        // 错误口令读取内容：口令类异常（不走文件损坏路径）
        using (var wrong = GeneralZipReader.Open(archive, o => o.Password = "wrong-content-pw"))
        {
            var entry = Assert.Single(wrong.Entries, e => !e.IsDirectory);
            using var stream = wrong.OpenEntryStream(entry);
            Assert.Throws<InvalidPasswordException>(() => stream.Read(new byte[16], 0, 16));
        }

        // 正确口令 → 内容正确
        using (var right = GeneralZipReader.Open(archive, o => o.Password = Password))
        {
            Assert.Equal(payload, ReadSingleEntry(right));
        }
    }

    [Fact]
    public void HeaderEncrypted_ManyEntries_ListsAndReadsAll()
    {
        if (SkipIfNoCore()) return;

        var archive = Path.Combine(_dir, "hdr-many.7z");
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        using (var w = CreateEncryptedWriter(archive, encryptHeader: null))
        {
            for (var i = 0; i < 24; i++)
            {
                var name = $"folder-{i:D2}/entry-{i:D2}-{new string('x', 24)}.bin";
                var data = DeterministicBytes(100 + i, 0x1000u + (uint)i);
                payloads[name] = data;
                w.AddStream(name, new MemoryStream(data), data.Length);
            }

            w.Finish();
        }

        using var reader = GeneralZipReader.Open(archive, o => o.Password = Password);
        var fileEntries = reader.Entries.Where(e => !e.IsDirectory).ToList();
        Assert.Equal(payloads.Count, fileEntries.Count);
        Assert.Equal(payloads.Keys.OrderBy(k => k, StringComparer.Ordinal),
            fileEntries.Select(e => e.FullName).OrderBy(k => k, StringComparer.Ordinal));

        foreach (var entry in fileEntries)
        {
            Assert.Equal(payloads[entry.FullName], ReadAllBytes(reader, entry));
        }
    }

    // ---------- 5b：无镜像暂存的增量写入 ----------

    private static HashSet<string> SnapshotTempEntries(string pattern)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(Path.GetTempPath(), pattern, SearchOption.TopDirectoryOnly))
            {
                result.Add(Path.GetFileName(directory));
            }

            foreach (var file in Directory.EnumerateFiles(Path.GetTempPath(), pattern, SearchOption.TopDirectoryOnly))
            {
                result.Add(Path.GetFileName(file));
            }
        }
        catch
        {
            // 临时目录枚举失败不影响断言（返回已采集部分）
        }

        return result;
    }

    private static byte[] DeterministicBytes(int length, uint seed)
    {
        var data = new byte[length];
        var state = seed;
        for (var i = 0; i < data.Length; i++)
        {
            state = state * 1664525u + 1013904223u;
            data[i] = (byte)(state >> 24);
        }

        return data;
    }

    [Fact]
    public void Writer_StreamsEntries_WithoutMirrorStagingDirectory()
    {
        if (SkipIfNoCore()) return;

        var stagingBefore = SnapshotTempEntries("gzp-stage-*");
        var archive = Path.Combine(_dir, "multi.7z");
        var large = DeterministicBytes(1_572_864, 0x5EED_0005u); // 1.5 MiB > 1 MiB
        var rootText = Encoding.UTF8.GetBytes("root payload 根条目");
        var dirTime = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero);

        using (var w = GeneralZipWriter.CreateNew(archive, formatName: "7Z"))
        {
            w.AddDirectoryEntry("nested/", dirTime);
            w.AddDirectoryEntry("nested/deeper/", dirTime);
            w.AddStream("nested/deeper/empty.txt", new MemoryStream(Array.Empty<byte>()), 0);
            w.AddStream("nested/deeper/large.bin", new MemoryStream(large), large.Length);
            w.AddStream("root.txt", new MemoryStream(rootText), rootText.Length, dirTime);
            w.Finish();
        }

        // 关键回归：写入器不得创建任何 gzp-stage-* 镜像目录
        var stagingAfter = SnapshotTempEntries("gzp-stage-*");
        Assert.True(stagingBefore.SetEquals(stagingAfter),
            $"gzp-stage-* 目录不应被创建，before=[{string.Join(",", stagingBefore)}] after=[{string.Join(",", stagingAfter)}]");

        using var reader = GeneralZipReader.Open(archive);
        Assert.Equal("7Z", reader.Format.Name);
        Assert.Equal(5, reader.Entries.Count);

        var directories = reader.Entries.Where(e => e.IsDirectory).Select(e => e.FullName).ToList();
        Assert.Contains("nested/", directories);
        Assert.Contains("nested/deeper/", directories);

        var byName = reader.Entries.Where(e => !e.IsDirectory).ToDictionary(e => e.FullName, StringComparer.Ordinal);
        Assert.Equal(new[] { "nested/deeper/empty.txt", "nested/deeper/large.bin", "root.txt" }, byName.Keys.OrderBy(k => k, StringComparer.Ordinal));

        // 空文件
        using (var empty = reader.OpenEntryStream(byName["nested/deeper/empty.txt"]))
        using (var ms = new MemoryStream())
        {
            empty.CopyTo(ms);
            Assert.Empty(ms.ToArray());
        }

        // 大条目（跨多个 64 KiB 拉取块）
        using (var largeStream = reader.OpenEntryStream(byName["nested/deeper/large.bin"]))
        using (var ms = new MemoryStream())
        {
            largeStream.CopyTo(ms);
            Assert.Equal(large, ms.ToArray());
        }

        // 普通条目 + 最后写入时间
        Assert.Equal(rootText, ReadAllBytes(reader, byName["root.txt"]));
        Assert.NotNull(byName["root.txt"].LastWriteTime);
        Assert.Equal(dirTime.UtcDateTime, byName["root.txt"].LastWriteTime!.Value.UtcDateTime);

        // 7z 读回删除后无残留临时文件（成品文件本身由调用方持有）
        Assert.DoesNotContain(Directory.EnumerateFiles(_dir), f => Path.GetFileName(f).StartsWith("gzp-", StringComparison.Ordinal));
    }

    [Fact]
    public void Writer_EntryNames_KeepNestedPrefixes_AndSynthesizeMissingParents()
    {
        if (SkipIfNoCore()) return;

        var archive = Path.Combine(_dir, "names.7z");
        using (var w = GeneralZipWriter.CreateNew(archive, formatName: "7Z"))
        {
            // 未显式提供父目录：应与旧镜像暂存语义一致地补出 a/、a/b/
            w.AddStream("a/b/c.txt", new MemoryStream(Encoding.UTF8.GetBytes("c")), 1);
            w.Finish();
        }

        using var reader = GeneralZipReader.Open(archive);
        var names = reader.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("a/", names);
        Assert.Contains("a/b/", names);
        Assert.Contains("a/b/c.txt", names);
        Assert.Contains(reader.Entries, e => e.FullName == "a/" && e.IsDirectory);
        Assert.Contains(reader.Entries, e => e.FullName == "a/b/" && e.IsDirectory);
        Assert.Equal("c", Encoding.UTF8.GetString(ReadAllBytes(reader, reader.Entries.Single(e => e.FullName == "a/b/c.txt"))));
    }

    [Fact]
    public void Writer_RequiresAtLeastOneEntry_AndLeavesNoWorkFile()
    {
        if (SkipIfNoCore()) return;

        var before = SnapshotTempEntries("gzp-7z-*.tmp");
        var archive = Path.Combine(_dir, "empty.7z");

        using (var w = GeneralZipWriter.CreateNew(archive, formatName: "7Z"))
        {
            Assert.Throws<InvalidOperationException>(() => w.Finish());
        }

        var after = SnapshotTempEntries("gzp-7z-*.tmp");
        Assert.True(before.SetEquals(after), "失败的写入必须清理 gzp-7z-*.tmp 工作文件");
    }

    [Fact]
    public void Writer_ToMemoryStream_Roundtrips()
    {
        if (SkipIfNoCore()) return;

        var payload = DeterministicBytes(200_000, 0x0BAD_F00Du);
        using var output = new MemoryStream();
        using (var w = GeneralZipWriter.CreateNew(output, "7Z", o =>
               {
                   o.Password = Password;
                   o.EncryptionAlgorithm = "WinZipAES256";
                   o.EncryptSevenZipHeader = false;
               }))
        {
            w.AddStream("mem.bin", new MemoryStream(payload), payload.Length);
            w.Finish();
        }

        Assert.True(output.Length > 0);
        output.Position = 0;
        using var reader = GeneralZipReader.Open(output, "7Z", o => o.Password = Password);
        var entry = Assert.Single(reader.Entries);
        Assert.Equal(payload, ReadAllBytes(reader, entry));
    }

    private static byte[] ReadAllBytes(GeneralZipReader reader, IArchiveEntry entry)
    {
        using var stream = reader.OpenEntryStream(entry);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    // ---------- 5c：无临时文件的拉式读取 ----------

    private static string BuildStreamingFixture(string directory)
    {
        var archive = Path.Combine(directory, "stream.7z");
        var payload = DeterministicBytes(300_000, 0x000A_11CEu);
        using (var w = GeneralZipWriter.CreateNew(archive, formatName: "7Z"))
        {
            w.AddStream("big.bin", new MemoryStream(payload), payload.Length);
            w.AddStream("small.txt", new MemoryStream(Encoding.UTF8.GetBytes("small 内容")), 13);
            w.Finish();
        }

        return archive;
    }

    [Fact]
    public void Reader_StreamsEntryContents_WithoutTempFiles_AndSupportsRepeatedReads()
    {
        if (SkipIfNoCore()) return;

        var archive = BuildStreamingFixture(_dir);
        var expected = DeterministicBytes(300_000, 0x000A_11CEu);
        var binBefore = SnapshotTempEntries("gzp-*.bin");

        using var reader = GeneralZipReader.Open(archive);
        var big = reader.Entries.Single(e => e.FullName == "big.bin");

        // 同一归档两个并发条目流：各自独立句柄，交错读取
        using var first = reader.OpenEntryStream(big);
        using var second = reader.OpenEntryStream(big);
        using var firstData = new MemoryStream();
        using var secondData = new MemoryStream();

        var buffer = new byte[4096];
        var chunkSizes = new[] { 1, 7, 1024, 4096, 333 };
        var chunkIndex = 0;
        bool firstDone = false, secondDone = false;
        while (!firstDone || !secondDone)
        {
            if (!firstDone)
            {
                var n = first.Read(buffer, 0, buffer.Length);
                if (n == 0) firstDone = true;
                else firstData.Write(buffer, 0, n);
            }

            if (!secondDone)
            {
                var size = Math.Min(chunkSizes[chunkIndex++ % chunkSizes.Length], buffer.Length);
                var n = second.Read(buffer, 0, size);
                if (n == 0) secondDone = true;
                else secondData.Write(buffer, 0, n);
            }
        }

        Assert.Equal(expected, firstData.ToArray());
        Assert.Equal(expected, secondData.ToArray());

        // 无 gzp-*.bin 逐条目临时文件
        var binAfter = SnapshotTempEntries("gzp-*.bin");
        Assert.True(binBefore.SetEquals(binAfter),
            $"条目读取不应产生 gzp-*.bin 临时文件，before=[{string.Join(",", binBefore)}] after=[{string.Join(",", binAfter)}]");
    }

    [Fact]
    public void Reader_CopyEntryTo_WorksThroughNativePullPath()
    {
        if (SkipIfNoCore()) return;

        var archive = BuildStreamingFixture(_dir);
        var expected = DeterministicBytes(300_000, 0x000A_11CEu);

        // 直接使用格式级读取器以调用 CopyEntryTo（门面把该能力用于落盘）。
        using var source = File.OpenRead(archive);
        using var nativeReader = new SevenZipNativeFormat().OpenRead(source, new ArchiveOpenOptions());
        var entry = nativeReader.Entries.Single(e => e.FullName == "big.bin");

        using var destination = new MemoryStream();
        nativeReader.CopyEntryTo(entry, destination, CancellationToken.None);
        Assert.Equal(expected, destination.ToArray());
    }

    [Fact]
    public void Reader_DisposeBeforeEof_ClosesCleanly_AndArchiveRemainsUsable()
    {
        if (SkipIfNoCore()) return;

        var archive = BuildStreamingFixture(_dir);
        var expected = DeterministicBytes(300_000, 0x000A_11CEu);
        var binBefore = SnapshotTempEntries("gzp-*.bin");

        using var reader = GeneralZipReader.Open(archive);
        var big = reader.Entries.Single(e => e.FullName == "big.bin");

        var early = reader.OpenEntryStream(big);
        var probe = new byte[1024];
        Assert.Equal(probe.Length, early.Read(probe, 0, probe.Length));

        // Dispose 早于 EOF：不得挂起、不得抛出
        early.Dispose();
        Assert.Throws<ObjectDisposedException>(() => early.Read(probe, 0, 1));

        // 同一个归档仍可继续读取完整内容
        using var again = reader.OpenEntryStream(big);
        using var ms = new MemoryStream();
        again.CopyTo(ms);
        Assert.Equal(expected, ms.ToArray());

        var binAfter = SnapshotTempEntries("gzp-*.bin");
        Assert.True(binBefore.SetEquals(binAfter));
    }
}
