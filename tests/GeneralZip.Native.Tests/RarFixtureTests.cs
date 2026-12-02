using System;
using System.IO;
using System.Linq;
using System.Text;
using GeneralZip;
using GeneralZip.Native;
using Xunit;

namespace GeneralZip.Native.Tests;

/// <summary>
/// RAR 读取回归测试（fixtures 来自 unrar 官方源码的测试归档，见 samples/fixtures/README.md）。
/// 仅在原生核心具备 rar 能力位（--features rar 构建）时执行；否则跳过。
/// 发布流水线的 smoke test 覆盖同一批 fixture，防止"README 承诺 ≠ 发布产物"复发。
/// </summary>
public class RarFixtureTests
{
    private static string? FindFixturesDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 10 && dir != null; i++)
        {
            var probe = Path.Combine(dir.FullName, "samples", "fixtures");
            if (Directory.Exists(probe))
            {
                return probe;
            }

            dir = dir.Parent!;
        }

        return null;
    }

    private static bool RarCapabilityAvailable()
    {
        return NativeCoreLoader.TryLoad()
               && (NativeCoreLoader.Capabilities & NativeCoreLoader.CapabilityRar) != 0;
    }

    private static string RequireFixture(string fileName)
    {
        var fixturesDir = FindFixturesDir();
        Assert.True(fixturesDir != null, "samples/fixtures directory not found");
        var path = Path.Combine(fixturesDir!, "interop", fileName);
        Assert.True(File.Exists(path), $"fixture missing: {path}");
        return path;
    }

    /// <summary>核心不具备 rar 能力时静默跳过（与 NativeFixtureTests 的 skip 约定一致）。</summary>
    private static bool SkipWithoutRarCapability()
    {
        var available = RarCapabilityAvailable();
        if (string.Equals(Environment.GetEnvironmentVariable("GENERALZIP_REQUIRE_RAR"), "1", StringComparison.Ordinal))
        {
            Assert.True(available, "RAR capability is required by this test job but the native core is unavailable or lacks RAR support");
            return false;
        }

        if (available) return false;
        Assert.True(true, "SKIPPED: native core lacks the 'rar' capability (built without --features rar)");
        return true;
    }

    [Fact]
    public void Rar_Plain_Version_Lists_And_Extracts()
    {
        if (SkipWithoutRarCapability()) return;
        var path = RequireFixture("unrar-version.rar");

        using var reader = GeneralZipReader.Open(path);
        Assert.Equal("RAR", reader.Format.Name);

        var entry = Assert.Single(reader.Entries.Where(e => !e.IsDirectory));
        Assert.Equal("VERSION", entry.FullName);

        using var stream = reader.OpenEntryStream(entry);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        Assert.Equal("unrar-0.4.0", Encoding.UTF8.GetString(ms.ToArray()));
    }

    [Fact]
    public void Rar_Solid_And_Unicode_List_And_Extract()
    {
        if (SkipWithoutRarCapability()) return;

        // solid 归档：整包顺序解码后内容必须完整
        var solid = RequireFixture("unrar-solid.rar");
        using (var reader = GeneralZipReader.Open(solid))
        {
            foreach (var entry in reader.Entries.Where(e => !e.IsDirectory))
            {
                using var stream = reader.OpenEntryStream(entry);
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                Assert.True(ms.Length > 0, $"solid entry {entry.FullName} extracted empty");
            }
        }

        // unicode 文件名（RAR5 unicode 路径编码）
        var unicode = RequireFixture("unrar-unicode.rar");
        using (var reader = GeneralZipReader.Open(unicode))
        {
            var entry = Assert.Single(reader.Entries.Where(e => !e.IsDirectory));
            Assert.False(string.IsNullOrEmpty(entry.FullName));
            using var stream = reader.OpenEntryStream(entry);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            Assert.True(ms.Length > 0);
        }
    }

    [Fact]
    public void Rar_Encrypted_Extracts_WithPassword_And_FailsWithout()
    {
        if (SkipWithoutRarCapability()) return;
        var path = RequireFixture("unrar-crypted.rar");

        // 列表无需口令（内容加密而非头部加密）
        string entryName;
        using (var lister = GeneralZipReader.Open(path))
        {
            entryName = Assert.Single(lister.Entries.Where(e => !e.IsDirectory)).FullName;
            Assert.Equal(".gitignore", entryName);
        }

        // 无口令解压 → 条目级错误（口令缺失/错误），走加密读错误协议
        Assert.ThrowsAny<Exception>(() =>
        {
            using var bad = GeneralZipReader.Open(path);
            using var stream = bad.OpenEntryStream(bad.Entries.First(e => !e.IsDirectory));
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
        });

        // 正确口令 → 明文一致（unrar 官方测试锚点值）
        using var reader = GeneralZipReader.Open(path, o => o.Password = "unrar");
        var entry = Assert.Single(reader.Entries.Where(e => !e.IsDirectory));
        using var s = reader.OpenEntryStream(entry);
        using var ok = new MemoryStream();
        s.CopyTo(ok);
        Assert.Equal("target\nCargo.lock\n", Encoding.UTF8.GetString(ok.ToArray()));
    }

    [Fact]
    public void Rar_EncryptedHeaders_RequirePasswordToOpen()
    {
        if (SkipWithoutRarCapability()) return;
        var path = RequireFixture("unrar-hpw-password.rar");

        // 头部加密：无口令连列表都拿不到 → 打开即口令错误
        Assert.ThrowsAny<Exception>(() =>
        {
            using var bad = GeneralZipReader.Open(path);
            _ = bad.Entries.Count;
        });

        // 提供口令 → 正常列出并解出
        using var reader = GeneralZipReader.Open(path, o => o.Password = "password");
        Assert.True(reader.Entries.Count > 0);
        foreach (var entry in reader.Entries.Where(e => !e.IsDirectory))
        {
            using var stream = reader.OpenEntryStream(entry);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            Assert.True(ms.Length > 0, $"encrypted-header entry {entry.FullName} extracted empty");
        }
    }
}
