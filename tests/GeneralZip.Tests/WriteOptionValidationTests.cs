using System;
using System.IO;
using System.Text;
using GeneralZip;
using GeneralZip.Abstractions;
using GeneralZip.Cryptography;
using Xunit;

namespace GeneralZip.Tests;

/// <summary>
/// 写入选项的前置校验（P0 行为正确性）：加密选项不再被静默忽略，
/// KDF 迭代次数默认值与合法区间受控。
/// </summary>
public class WriteOptionValidationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"gzp-opts-{Guid.NewGuid():N}");

    public WriteOptionValidationTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static byte[] Payload() => Encoding.UTF8.GetBytes("validation payload 校验载荷");

    [Theory]
    [InlineData("a.tar")]
    [InlineData("a.tar.gz")]
    [InlineData("a.cpio")]
    [InlineData("a.gz")]
    public void EncryptionRequest_OnFormatWithoutEncryption_Throws(string fileName)
    {
        var path = Path.Combine(_dir, fileName);
        var ex = Assert.Throws<UnsupportedFormatException>(() =>
        {
            using var w = GeneralZipWriter.CreateNew(path, o =>
            {
                o.EncryptionAlgorithm = "SM4-GM";
                o.Password = "p@ssw0rd";
            });
            w.AddStream("x.txt", new MemoryStream(Payload()), Payload().Length);
        });

        Assert.Contains("does not support encrypted archives", ex.Message);

        // 失败必须发生在建立归档之前：不留半成品文件
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void EncryptionRequest_OnTarStream_Throws()
    {
        using var output = new MemoryStream();
        Assert.Throws<UnsupportedFormatException>(() =>
        {
            using var w = GeneralZipWriter.CreateNew(output, "TAR", o =>
            {
                o.EncryptionAlgorithm = "WinZipAES256";
                o.Password = "p@ssw0rd";
            });
        });
    }

    [Fact]
    public void PasswordWithoutAlgorithm_Throws()
    {
        var zip = Path.Combine(_dir, "pw-only.zip");
        var ex = Assert.Throws<ArgumentException>(() =>
        {
            using var w = GeneralZipWriter.CreateNew(zip, o => o.Password = "p@ssw0rd");
        });

        Assert.Contains("no encryption algorithm", ex.Message);
    }

    [Fact]
    public void Zip_WithEncryption_StillWorks()
    {
        var zip = Path.Combine(_dir, "enc.zip");
        using (var w = GeneralZipWriter.CreateNew(zip, o =>
               {
                   o.EncryptionAlgorithm = "SM4-GM";
                   o.Password = "p@ssw0rd";
                   o.KdfIterations = TestSecrets.FastKdfIterations;
               }))
        {
            w.AddStream("x.txt", new MemoryStream(Payload()), Payload().Length);
            w.Finish();
        }

        using var r = GeneralZipReader.Open(zip, o => o.Password = "p@ssw0rd");
        Assert.True(r.IsEncrypted);
        Assert.Equal("SM4-GM", r.Entries[0].EncryptionAlgorithm);
    }

    [Fact]
    public void KdfIterations_DefaultIsRaised()
    {
        // 2026 基线：默认迭代次数从 10_000 提高到 200_000（20×）
        Assert.Equal(200_000, new ArchiveWriteOptions().KdfIterations);
        Assert.Equal(KdfDefaults.Iterations, Sm4GmProvider.DefaultIterations);
        Assert.Equal(KdfDefaults.Iterations, Pbkdf2Sm3KdfProvider.DefaultIterations);
        Assert.Equal(KdfDefaults.Iterations, Pbkdf2Sha256KdfProvider.DefaultIterations);
        Assert.True(KdfDefaults.IsValid(KdfDefaults.Iterations));
        Assert.False(KdfDefaults.IsValid(KdfDefaults.MinIterations - 1));
        Assert.False(KdfDefaults.IsValid(KdfDefaults.MaxIterations + 1));
    }

    [Theory]
    [InlineData(999)]
    [InlineData(10_000_001)]
    public void KdfIterations_OutOfRange_Throws(int iterations)
    {
        var zip = Path.Combine(_dir, $"range-{iterations}.zip");
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            using var w = GeneralZipWriter.CreateNew(zip, o =>
            {
                o.EncryptionAlgorithm = "SM4-GM";
                o.Password = "p@ssw0rd";
                o.KdfIterations = iterations;
            });
            w.AddStream("x.txt", new MemoryStream(Payload()), Payload().Length);
        });
    }

    [Fact]
    public void KdfIterations_AtLowerBound_Roundtrips()
    {
        var zip = Path.Combine(_dir, "bound-min.zip");
        using (var w = GeneralZipWriter.CreateNew(zip, o =>
               {
                   o.EncryptionAlgorithm = "SM4-GM";
                   o.Password = "p@ssw0rd";
                   o.KdfIterations = KdfDefaults.MinIterations;
               }))
        {
            w.AddStream("x.txt", new MemoryStream(Payload()), Payload().Length);
            w.Finish();
        }

        using var r = GeneralZipReader.Open(zip, o => o.Password = "p@ssw0rd");
        using var s = r.OpenEntryStream(r.Entries[0]);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        Assert.Equal(Payload(), ms.ToArray());
    }
}
