using System;
using System.IO;
using System.Text;
using GeneralZip;
using GeneralZip.Abstractions;
using Xunit;

namespace GeneralZip.Tests;

/// <summary>
/// 托管编解码路径的压缩等级透传（P0 #2）：GZ 与 TAR.GZ 必须使用
/// <see cref="ArchiveWriteOptions.Level"/>，而不是固定 Optimal。
/// </summary>
public class CompressionLevelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"gzp-levels-mgd-{Guid.NewGuid():N}");

    public CompressionLevelTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static byte[] Payload(int size)
    {
        var words = new[]
        {
            "archive", "stream", "managed", "level", "compress", "extract", "buffer", "header",
            "index", "block", "frame", "dictionary", "压缩", "等级", "归档", "编码", "窗口", "字典",
        };
        var random = new Random(20261129);
        var builder = new StringBuilder(size + 64);
        while (builder.Length < size)
        {
            builder.Append(words[random.Next(words.Length)]).Append(' ');
            if (random.Next(12) == 0) builder.Append('\n');
        }

        return Encoding.UTF8.GetBytes(builder.ToString(0, size));
    }

    private long Write(string extension, CompressionLevelChoice level, out string path)
    {
        path = Path.Combine(_dir, $"{Guid.NewGuid():N}{extension}");
        var payload = Payload(200_000);
        using (var w = GeneralZipWriter.CreateNew(path, o => o.Level = level))
        {
            w.AddStream("payload.bin", new MemoryStream(payload), payload.Length);
            w.Finish();
        }

        return new FileInfo(path).Length;
    }

    [Theory]
    [InlineData(".gz")]
    [InlineData(".tar.gz")]
    public void GzipFamily_HonoursLevel(string extension)
    {
        var fastest = Write(extension, CompressionLevelChoice.Fastest, out var fastestPath);
        var smallest = Write(extension, CompressionLevelChoice.SmallestSize, out var smallestPath);

        Assert.True(
            smallest < fastest,
            $"{extension}: SmallestSize ({smallest} B) should be smaller than Fastest ({fastest} B)");

        // 两个等级都能解回原始内容
        var expected = Payload(200_000);
        foreach (var path in new[] { fastestPath, smallestPath })
        {
            using var r = GeneralZipReader.Open(path);
            using var s = r.OpenEntryStream(r.Entries[0]);
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            Assert.Equal(expected, ms.ToArray());
        }
    }

    [Fact]
    public void NoCompression_OnGzip_ProducesStoredDeflate()
    {
        var noCompression = Write(".gz", CompressionLevelChoice.NoCompression, out _);
        var optimal = Write(".gz", CompressionLevelChoice.Optimal, out _);
        Assert.True(noCompression > optimal, $"NoCompression ({noCompression} B) should be larger than Optimal ({optimal} B)");
    }
}
