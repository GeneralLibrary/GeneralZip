using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GeneralZip;
using GeneralZip.Abstractions;
using GeneralZip.Native;
using Xunit;

namespace GeneralZip.Native.Tests;

/// <summary>
/// 压缩等级透传测试（P0 #2）：<see cref="ArchiveWriteOptions.Level"/> 必须真正影响
/// 单文件编解码格式（BZ2/XZ/ZSTD/BROTLI）与 TAR.BZ2 的产物大小，而不是被硬编码等级覆盖。
/// 原生核心缺失时跳过。
/// </summary>
public class CodecLevelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"gzp-levels-{Guid.NewGuid():N}");

    public CodecLevelTests()
    {
        Directory.CreateDirectory(_dir);
        NativeCoreLoader.TryLoad();
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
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

    /// <summary>
    /// 可压缩载荷：固定种子下从词表随机取词的文本。重复度低到足以让不同压缩等级产生不同结果，
    /// 又保留足够冗余（词表有限）使其确实可压缩。
    /// </summary>
    private static byte[] CompressiblePayload(int size)
    {
        var words = new[]
        {
            "archive", "stream", "native", "codec", "levels", "compress", "extract", "buffer",
            "channel", "segment", "window", "header", "index", "block", "frame", "dictionary",
            "压缩", "等级", "归档", "内核", "编码", "解码", "窗口", "字典",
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

    private long Compress(string extension, CompressionLevelChoice level, out string path)
    {
        path = Path.Combine(_dir, $"{extension.TrimStart('.')}-{(int)level}{extension}");
        var payload = CompressiblePayload(200_000);
        using (var w = GeneralZipWriter.CreateNew(path, o => o.Level = level))
        {
            w.AddStream("payload.bin", new MemoryStream(payload), payload.Length);
            w.Finish();
        }

        return new FileInfo(path).Length;
    }

    [Theory]
    [InlineData("bzip2", ".bz2")]
    [InlineData("xz", ".xz")]
    [InlineData("zstd", ".zst")]
    [InlineData("brotli", ".br")]
    public void SingleFileCodec_HonoursLevel(string codec, string extension)
    {
        if (SkipIfNoCore()) return;

        var fastest = Compress(extension, CompressionLevelChoice.Fastest, out var fastestPath);
        var smallest = Compress(extension, CompressionLevelChoice.SmallestSize, out var smallestPath);

        Assert.True(
            smallest < fastest,
            $"{codec}: SmallestSize ({smallest} B) should be smaller than Fastest ({fastest} B) — level is not reaching the codec");

        // 两个等级都必须可解压回原始内容（xz 的字典属性随等级变化，解码器必须接受）
        var expected = CompressiblePayload(200_000);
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
    public void TarBz2_HonoursLevel()
    {
        if (SkipIfNoCore()) return;

        long Compress(CompressionLevelChoice level, out string path)
        {
            path = Path.Combine(_dir, $"tar-{(int)level}.tar.bz2");
            var payload = CompressiblePayload(200_000);
            using (var w = GeneralZipWriter.CreateNew(path, o => o.Level = level))
            {
                w.AddStream("payload.bin", new MemoryStream(payload), payload.Length);
                w.Finish();
            }

            // TAR.BZ2 的 bzip2 收尾发生在写入器 Dispose（缓冲编码流），必须以 Dispose 后的长度为准
            return new FileInfo(path).Length;
        }

        var fastest = Compress(CompressionLevelChoice.Fastest, out _);
        var smallest = Compress(CompressionLevelChoice.SmallestSize, out _);
        Assert.True(smallest < fastest, $"TAR.BZ2 SmallestSize ({smallest} B) should be < Fastest ({fastest} B)");
    }

    [Fact]
    public void ZipEntryBzip2_HonoursLevel()
    {
        if (SkipIfNoCore()) return;

        long Compress(CompressionLevelChoice level, out string path)
        {
            path = Path.Combine(_dir, $"zip-{(int)level}.zip");
            var payload = CompressiblePayload(200_000);
            using (var w = GeneralZipWriter.CreateNew(path, o =>
                   {
                       o.ZipCompressionMethod = ZipCompressionMethodChoice.BZip2;
                       o.Level = level;
                   }))
            {
                w.AddStream("payload.bin", new MemoryStream(payload), payload.Length);
                w.Finish();
            }

            return new FileInfo(path).Length;
        }

        var fastest = Compress(CompressionLevelChoice.Fastest, out _);
        var smallest = Compress(CompressionLevelChoice.SmallestSize, out _);
        Assert.True(smallest < fastest, $"ZIP BZip2 SmallestSize ({smallest} B) should be < Fastest ({fastest} B)");
    }

    [Fact]
    public void Lz4_HasNoLevel_ButStaysReadable()
    {
        if (SkipIfNoCore()) return;

        var payload = CompressiblePayload(50_000);
        foreach (var level in new[] { CompressionLevelChoice.Fastest, CompressionLevelChoice.SmallestSize })
        {
            var path = Path.Combine(_dir, $"lz4-{(int)level}.lz4");
            using (var w = GeneralZipWriter.CreateNew(path, o => o.Level = level))
            {
                w.AddStream("p.bin", new MemoryStream(payload), payload.Length);
                w.Finish();
            }

            using var r = GeneralZipReader.Open(path);
            using var s = r.OpenEntryStream(r.Entries[0]);
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            Assert.Equal(payload, ms.ToArray());
        }
    }
}
