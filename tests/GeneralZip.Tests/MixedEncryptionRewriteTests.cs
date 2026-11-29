using System;
using System.IO;
using System.Linq;
using System.Text;
using GeneralZip;
using GeneralZip.Abstractions;
using Xunit;

namespace GeneralZip.Tests;

/// <summary>
/// 混合加密算法归档的安全重写（P1 #7）：逐条目算法原样保留，
/// 不再因为"同一归档里有多种加密算法"而拒绝 rm/convert。
/// </summary>
public class MixedEncryptionRewriteTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"gzp-mixed-{Guid.NewGuid():N}");
    private readonly string _password = TestSecrets.Fixed(17);

    public MixedEncryptionRewriteTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static byte[] Payload(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>
    /// 构造混合算法归档：aes.txt=WinZipAES256、sm4.txt=SM4-GM（继承全局）、plain.txt=显式明文。
    /// </summary>
    private string CreateMixedArchive()
    {
        var zip = Path.Combine(_dir, "mixed.zip");
        using var w = GeneralZipWriter.CreateNew(zip, o =>
        {
            o.EncryptionAlgorithm = "SM4-GM"; // 全局默认（会被逐条目覆盖）
            o.Password = _password;
            o.KdfIterations = TestSecrets.FastKdfIterations;
        });

        var aes = Payload("aes 内容");
        w.AddStream("aes.txt", new MemoryStream(aes), new ArchiveEntryMetadata
        {
            Size = aes.Length,
            EncryptionAlgorithm = "WinZipAES256",
        });

        var sm4 = Payload("sm4 内容");
        w.AddStream("sm4.txt", new MemoryStream(sm4), new ArchiveEntryMetadata
        {
            Size = sm4.Length,
        });

        var plain = Payload("plain 内容");
        w.AddStream("plain.txt", new MemoryStream(plain), new ArchiveEntryMetadata
        {
            Size = plain.Length,
            EncryptionAlgorithm = string.Empty, // 显式明文
        });

        w.Finish();
        return zip;
    }

    private static string ReadEntry(GeneralZipReader reader, string name)
    {
        using var s = reader.OpenEntryStream(reader.Entries.Single(e => e.FullName == name));
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    [Fact]
    public void PerEntryAlgorithms_AreWrittenAndReported()
    {
        var zip = CreateMixedArchive();

        using var r = GeneralZipReader.Open(zip, o => o.Password = _password);
        Assert.True(r.IsEncrypted);

        var aes = r.Entries.Single(e => e.FullName == "aes.txt");
        Assert.True(aes.IsEncrypted);
        Assert.Equal("WinZipAES256", aes.EncryptionAlgorithm);

        var sm4 = r.Entries.Single(e => e.FullName == "sm4.txt");
        Assert.True(sm4.IsEncrypted);
        Assert.Equal("SM4-GM", sm4.EncryptionAlgorithm);

        var plain = r.Entries.Single(e => e.FullName == "plain.txt");
        Assert.False(plain.IsEncrypted);
        Assert.Null(plain.EncryptionAlgorithm);

        Assert.Equal("aes 内容", ReadEntry(r, "aes.txt"));
        Assert.Equal("sm4 内容", ReadEntry(r, "sm4.txt"));
        Assert.Equal("plain 内容", ReadEntry(r, "plain.txt"));
    }

    [Fact]
    public void Remove_FromMixedArchive_PreservesEveryEntryAlgorithm()
    {
        var zip = CreateMixedArchive();

        // 删掉明文条目：剩余条目必须各自保留原算法（不再抛"混合算法"异常）
        GeneralZip.Remove(zip, predicate: e => e.FullName == "plain.txt", configure: o => o.Password = _password);

        using var r = GeneralZipReader.Open(zip, o => o.Password = _password);
        Assert.Equal(2, r.Entries.Count);
        Assert.Equal("WinZipAES256", r.Entries.Single(e => e.FullName == "aes.txt").EncryptionAlgorithm);
        Assert.Equal("SM4-GM", r.Entries.Single(e => e.FullName == "sm4.txt").EncryptionAlgorithm);
        Assert.Equal("aes 内容", ReadEntry(r, "aes.txt"));
        Assert.Equal("sm4 内容", ReadEntry(r, "sm4.txt"));
    }

    [Fact]
    public void Append_ToMixedArchive_PreservesExistingAlgorithms()
    {
        var zip = CreateMixedArchive();
        var addition = Path.Combine(_dir, "new.txt");
        File.WriteAllBytes(addition, Payload("new 内容"));

        GeneralZip.Append(zip, addition, o => o.Password = _password);

        using var r = GeneralZipReader.Open(zip, o => o.Password = _password);
        Assert.Equal(4, r.Entries.Count);
        Assert.Equal("WinZipAES256", r.Entries.Single(e => e.FullName == "aes.txt").EncryptionAlgorithm);
        Assert.Equal("SM4-GM", r.Entries.Single(e => e.FullName == "sm4.txt").EncryptionAlgorithm);
        Assert.False(r.Entries.Single(e => e.FullName == "plain.txt").IsEncrypted);
        Assert.Equal("new 内容", ReadEntry(r, "new.txt"));
    }

    [Fact]
    public void Remove_FromMixedArchive_RequiresPassword()
    {
        var zip = CreateMixedArchive();

        // 没有口令 → 必须显式失败，而不是"静默解密后写成明文归档"
        var error = Record.Exception(() => GeneralZip.Remove(zip, predicate: e => e.FullName == "plain.txt"));
        Assert.NotNull(error);
        Assert.Contains("requires a password", error!.Message);
    }

    [Fact]
    public void Convert_MixedArchive_ToTar_DoesNotNeedEncryption()
    {
        // 转换到无加密能力的格式：目标不带加密（显式语义），不应因源混合算法而失败
        var zip = CreateMixedArchive();
        var tar = Path.Combine(_dir, "out.tar");

        GeneralZip.Convert(zip, tar, openConfigure: o => o.Password = _password);

        using var r = GeneralZipReader.Open(tar);
        Assert.Equal(3, r.Entries.Count);
        Assert.Equal("aes 内容", ReadEntry(r, "aes.txt"));
    }
}
