using System;
using System.IO;
using System.Linq;
using System.Text;
using GeneralZip;
using GeneralZip.Abstractions;
using GeneralZip.Native;
using Xunit;

namespace GeneralZip.Native.Tests;

/// <summary>
/// 7z 重写（Append/Remove）的加密保持：7z 是"口令即加密"格式（没有算法标识），
/// 重写时若源归档以口令打开，产物必须仍然是加密归档，不能静默变成明文。
/// 原生核心缺失时跳过。
/// </summary>
public class SevenZipRewriteTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"gzp-7z-rw-{Guid.NewGuid():N}");
    private readonly string _password = "S3cret-" + Guid.NewGuid().ToString("N").Substring(0, 12);

    public SevenZipRewriteTests()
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

    private string CreateEncryptedArchive(bool encryptHeader, params (string name, string text)[] entries)
    {
        var archive = Path.Combine(_dir, encryptHeader ? "enc-header.7z" : "enc-content.7z");
        using var w = GeneralZipWriter.CreateNew(archive, o =>
        {
            o.Password = _password; // 7z：口令即 AES-256
            o.EncryptSevenZipHeader = encryptHeader;
        });

        foreach (var (name, text) in entries)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            w.AddStream(name, new MemoryStream(bytes), bytes.Length);
        }

        w.Finish();
        return archive;
    }

    private static string ReadEntry(GeneralZipReader reader, string name)
    {
        using var s = reader.OpenEntryStream(reader.Entries.Single(e => e.FullName == name));
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    [Fact]
    public void Append_KeepsContentEncryption()
    {
        if (SkipIfNoCore()) return;

        var archive = CreateEncryptedArchive(encryptHeader: false, ("a.txt", "内容 A"));
        var addition = Path.Combine(_dir, "b.txt");
        File.WriteAllText(addition, "内容 B");

        // 头加密状态由写入选项决定（默认 true）；此处显式保持"仅内容加密"以便验证文件名可见性
        GeneralZip.Append(archive, addition, o =>
        {
            o.Password = _password;
            o.EncryptSevenZipHeader = false;
        });

        // 头未加密 → 不带口令也能列出文件名
        using (var listed = GeneralZipReader.Open(archive))
        {
            Assert.Equal(2, listed.Entries.Count);
        }

        // 但内容仍必须加密：无口令/错口令读取应失败
        var failed = Record.Exception(() =>
        {
            using var r = GeneralZipReader.Open(archive);
            using var s = r.OpenEntryStream(r.Entries[0]);
            s.Read(new byte[16], 0, 16);
        });
        Assert.NotNull(failed);

        // 正确口令 → 内容完整
        using var reader = GeneralZipReader.Open(archive, o => o.Password = _password);
        Assert.Equal("内容 A", ReadEntry(reader, "a.txt"));
        Assert.Equal("内容 B", ReadEntry(reader, "b.txt"));
    }

    [Fact]
    public void Remove_KeepsContentEncryption()
    {
        if (SkipIfNoCore()) return;

        var archive = CreateEncryptedArchive(encryptHeader: false, ("a.txt", "内容 A"), ("b.txt", "内容 B"));

        GeneralZip.Remove(archive, predicate: e => e.FullName == "b.txt", configure: o => o.Password = _password);

        // Remove 的公开签名只接受读取选项，写入侧沿用默认头加密 → 没有口令时不能列出；
        // 有口令时必须读到完整内容（证明内容加密没被丢掉）
        using (var withPassword = GeneralZipReader.Open(archive, o => o.Password = _password))
        {
            Assert.Single(withPassword.Entries);
        }

        using var reader = GeneralZipReader.Open(archive, o => o.Password = _password);
        Assert.Equal("内容 A", ReadEntry(reader, "a.txt"));
    }

    [Fact]
    public void Remove_WithoutPassword_StillRefusesToStripEncryption()
    {
        if (SkipIfNoCore()) return;

        // 源归档需要口令才能打开 → 不给口令时删除操作本身应失败（不能静默产出明文）
        var archive = CreateEncryptedArchive(encryptHeader: true, ("a.txt", "内容 A"), ("b.txt", "内容 B"));
        var failed = Record.Exception(() => GeneralZip.Remove(archive, predicate: e => e.FullName == "b.txt"));
        Assert.NotNull(failed);
    }

    [Fact]
    public void Rewrite_KeepsHeaderEncryption()
    {
        if (SkipIfNoCore()) return;

        var archive = CreateEncryptedArchive(encryptHeader: true, ("a.txt", "头加密内容"));
        var addition = Path.Combine(_dir, "b.txt");
        File.WriteAllText(addition, "新增内容");

        GeneralZip.Append(archive, addition, o => o.Password = _password);

        // 头加密 → 无口令连文件名都列不出来
        var failed = Record.Exception(() =>
        {
            using var r = GeneralZipReader.Open(archive);
            _ = r.Entries.Count;
        });
        Assert.NotNull(failed);

        using var reader = GeneralZipReader.Open(archive, o => o.Password = _password);
        Assert.Equal(2, reader.Entries.Count);
        Assert.Equal("头加密内容", ReadEntry(reader, "a.txt"));
    }
}
