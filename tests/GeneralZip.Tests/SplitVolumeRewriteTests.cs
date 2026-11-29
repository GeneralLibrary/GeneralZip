using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using GeneralZip;
using GeneralZip.Abstractions;
using Xunit;

namespace GeneralZip.Tests;

/// <summary>
/// 分卷 ZIP 的追加/删除（P1 #6）：读出走多卷拼接流，写回沿用源卷大小，
/// 并把临时卷集搬成目标卷集、清理多余的旧卷。
/// </summary>
public class SplitVolumeRewriteTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"gzp-split-rw-{Guid.NewGuid():N}");
    private const long VolumeSize = 512;

    public SplitVolumeRewriteTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>确定性伪随机字节（不可压缩，保证归档确实跨多卷）。</summary>
    private static byte[] Payload(int size, int seed = 0)
    {
        var bytes = new byte[size];
        new Random(seed * 7919 + 13).NextBytes(bytes);
        return bytes;
    }

    private string FirstVolume => Path.Combine(_dir, "vol.zip.001");

    private List<int> VolumeNumbers()
        => Directory.EnumerateFiles(_dir, "vol.zip.*")
            .Select(p => int.Parse(p.Substring(p.Length - 3)))
            .OrderBy(n => n)
            .ToList();

    private void CreateSplitArchive(params (string name, int size)[] files)
    {
        // 分卷由 VolumeSize 触发：基名 vol.zip 产出 vol.zip.001/002/…
        using var w = GeneralZipWriter.CreateNew(Path.Combine(_dir, "vol.zip"), o => o.VolumeSize = VolumeSize);
        foreach (var (name, size) in files)
        {
            w.AddStream(name, new MemoryStream(Payload(size, name.Length)), size);
        }

        w.Finish();
    }

    [Fact]
    public void SplitArchive_IsReadable_AndSpansMultipleVolumes()
    {
        CreateSplitArchive(("a.txt", 1000), ("b.txt", 1000));

        Assert.True(File.Exists(Path.Combine(_dir, "vol.zip.001")));
        Assert.True(File.Exists(Path.Combine(_dir, "vol.zip.002")));
        Assert.Equal(VolumeSize, new FileInfo(Path.Combine(_dir, "vol.zip.001")).Length);

        using var r = GeneralZipReader.Open(FirstVolume);
        Assert.Equal(2, r.Entries.Count);
        Assert.Equal("ZIP", r.Format.Name);
    }

    [Fact]
    public void Append_KeepsVolumesReadable_AndKeepsVolumeSize()
    {
        CreateSplitArchive(("a.txt", 1000), ("b.txt", 1000));

        var addition = Path.Combine(_dir, "c.txt");
        File.WriteAllBytes(addition, Payload(700, 3));

        GeneralZip.Append(FirstVolume, addition);

        // 卷大小沿用源归档：首卷仍是满卷
        Assert.Equal(VolumeSize, new FileInfo(Path.Combine(_dir, "vol.zip.001")).Length);
        Assert.Equal(1, VolumeNumbers()[0]);

        using var r = GeneralZipReader.Open(FirstVolume);
        Assert.Equal(3, r.Entries.Count);
        using var s = r.OpenEntryStream(r.Entries.Single(e => e.FullName == "c.txt"));
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        Assert.Equal(Payload(700, 3), ms.ToArray());
    }

    [Fact]
    public void Remove_ShrinksVolumeSet_AndDeletesStaleVolumes()
    {
        CreateSplitArchive(("a.txt", 1000), ("b.txt", 1000));
        var addition = Path.Combine(_dir, "c.txt");
        File.WriteAllBytes(addition, Payload(1000, 5));
        GeneralZip.Append(FirstVolume, addition);

        var before = VolumeNumbers();
        Assert.True(before.Count >= 5, $"expected a multi-volume archive, got {before.Count} volumes");

        // 只保留 a.txt → 归档显著变小，卷数必须随之减少且旧卷被删除
        GeneralZip.Remove(FirstVolume, predicate: e => e.FullName != "a.txt");

        var after = VolumeNumbers();
        Assert.True(after.Count < before.Count, $"volume count should shrink ({before.Count} -> {after.Count})");
        Assert.Equal(Enumerable.Range(1, after.Count), after);

        // 残留的旧卷会让尾部的 EOCD 找不到/拼进旧数据，能完整读出即为清理正确
        using var r = GeneralZipReader.Open(FirstVolume);
        Assert.Single(r.Entries);
        Assert.Equal("a.txt", r.Entries[0].FullName);
        using var s = r.OpenEntryStream(r.Entries[0]);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        Assert.Equal(Payload(1000, "a.txt".Length), ms.ToArray());

        Assert.Equal(VolumeSize, new FileInfo(Path.Combine(_dir, "vol.zip.001")).Length);
    }

    [Fact]
    public void Remove_AllEntriesFromSplitArchive_StaysReadable()
    {
        CreateSplitArchive(("x.txt", 600));

        GeneralZip.Remove(FirstVolume, predicate: _ => true);

        using var r = GeneralZipReader.Open(FirstVolume);
        Assert.Empty(r.Entries);
    }

    [Fact]
    public void SingleVolumeNamed001_IsRewrittenAsPlainFile()
    {
        // 只有 .001 且没有后续卷：按普通单文件归档重写（不引入卷大小约束）
        var plain = Path.Combine(_dir, "solo.zip");
        using (var w = GeneralZipWriter.CreateNew(plain))
        {
            w.AddStream("a.txt", new MemoryStream(Payload(100)), 100);
            w.Finish();
        }

        var path = Path.Combine(_dir, "solo.zip.001");
        File.Move(plain, path);

        var addition = Path.Combine(_dir, "b.txt");
        File.WriteAllBytes(addition, Payload(64, 2));
        GeneralZip.Append(path, addition);

        using var r = GeneralZipReader.Open(path);
        Assert.Equal(2, r.Entries.Count);
        Assert.False(File.Exists(Path.Combine(_dir, "solo.zip.002")));
    }
}
