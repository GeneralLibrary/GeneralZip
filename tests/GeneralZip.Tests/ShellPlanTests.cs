using System;
using System.IO;
using GeneralZip.Shell.Core;
using Xunit;

namespace GeneralZip.Tests;

/// <summary>右键集成纯逻辑（ShellPlan / LaunchRequest）单元测试。</summary>
public class ShellPlanTests : IDisposable
{
    private readonly string _root;

    public ShellPlanTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "gzp-shellplan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响断言
        }
    }

    // ---------- StripArchiveExtension ----------

    [Theory]
    [InlineData("a.zip", "a")]
    [InlineData("a.tar.gz", "a")]
    [InlineData("a.tar.bz2", "a")]
    [InlineData("v1.2.zip", "v1.2")]
    [InlineData("readme", "readme")]
    [InlineData("data.7z", "data")]
    [InlineData("photo.br", "photo")]
    [InlineData("a.ZIP", "a")]
    [InlineData("a.rar", "a")]
    public void StripArchiveExtension_StripsKnownExtensions(string input, string expected)
    {
        Assert.Equal(expected, ShellPlan.StripArchiveExtension(input));
    }

    [Fact]
    public void StripArchiveExtension_KeepsUnknownExtension()
    {
        Assert.Equal("movie.mp4", ShellPlan.StripArchiveExtension("movie.mp4"));
    }

    // ---------- GetBaseName ----------

    [Fact]
    public void GetBaseName_SingleFile_UsesNameWithoutExtension()
    {
        var file = Path.Combine(_root, "report.docx");
        File.WriteAllText(file, "x");
        Assert.Equal("report", ShellPlan.GetBaseName([file]));
    }

    [Fact]
    public void GetBaseName_SingleDirectory_UsesDirectoryName()
    {
        var dir = Path.Combine(_root, "Photos");
        Directory.CreateDirectory(dir);
        Assert.Equal("Photos", ShellPlan.GetBaseName([dir]));
    }

    [Fact]
    public void GetBaseName_MultipleSameParent_UsesParentName()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "a.txt"), "a");
        File.WriteAllText(Path.Combine(_root, "b.txt"), "b");
        Assert.Equal(Path.GetFileName(_root), ShellPlan.GetBaseName(
        [
            Path.Combine(_root, "a.txt"),
            Path.Combine(_root, "b.txt"),
        ]));
    }

    // ---------- DeriveDefaultArchivePath ----------

    [Fact]
    public void DeriveDefaultArchivePath_BuildsPathBesideSource()
    {
        var file = Path.Combine(_root, "notes.md");
        File.WriteAllText(file, "x");
        var archive = ShellPlan.DeriveDefaultArchivePath([file], ".zip");
        Assert.Equal(Path.Combine(_root, "notes.zip"), archive);
    }

    [Fact]
    public void DeriveDefaultArchivePath_AppendsTimestampWhenExists()
    {
        var file = Path.Combine(_root, "notes.md");
        File.WriteAllText(file, "x");
        File.WriteAllText(Path.Combine(_root, "notes.zip"), "old");
        var archive = ShellPlan.DeriveDefaultArchivePath([file], ".zip");
        Assert.NotEqual(Path.Combine(_root, "notes.zip"), archive);
        Assert.StartsWith(Path.Combine(_root, "notes."), archive);
        Assert.EndsWith(".zip", archive, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(archive));
    }

    // ---------- DeriveExtractDestination ----------

    [Fact]
    public void DeriveExtractDestination_Here_IsParentDirectory()
    {
        var archive = Path.Combine(_root, "sub", "a.zip");
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        Assert.Equal(Path.Combine(_root, "sub"), ShellPlan.DeriveExtractDestination(archive, ExtractPlacement.Here));
    }

    [Fact]
    public void DeriveExtractDestination_Subdir_StripsDoubleExtension()
    {
        var archive = Path.Combine(_root, "backup.tar.gz");
        Assert.Equal(Path.Combine(_root, "backup"), ShellPlan.DeriveExtractDestination(archive, ExtractPlacement.Subdir));
    }

    // ---------- ParseSizeBytes ----------

    [Theory]
    [InlineData("", 0)]
    [InlineData("100", 100)]
    [InlineData("10K", 10 * 1024)]
    [InlineData("10KB", 10 * 1024)]
    [InlineData("5m", 5L * 1024 * 1024)]
    [InlineData("100MB", 100L * 1024 * 1024)]
    [InlineData("2GB", 2L * 1024 * 1024 * 1024)]
    public void ParseSizeBytes_ParsesSuffixes(string text, long expected)
    {
        Assert.Equal(expected, ShellPlan.ParseSizeBytes(text));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-5")]
    [InlineData("10X")]
    public void ParseSizeBytes_RejectsInvalid(string text)
    {
        Assert.Throws<FormatException>(() => ShellPlan.ParseSizeBytes(text));
    }

    // ---------- LaunchRequest.Parse ----------

    [Fact]
    public void LaunchRequest_ParsesCompressWithPaths()
    {
        var request = LaunchRequest.Parse(["--compress", @"C:\a.txt", @"C:\dir"]);
        Assert.Equal(ShellMode.Compress, request.Mode);
        Assert.Equal(2, request.Paths.Count);
    }

    [Fact]
    public void LaunchRequest_ParsesExtractSubdir()
    {
        var request = LaunchRequest.Parse(["--extract", "--subdir", @"C:\a.zip"]);
        Assert.Equal(ShellMode.Extract, request.Mode);
        Assert.Equal(ExtractPlacement.Subdir, request.Placement);
        Assert.False(request.ShowDialog);
    }

    [Fact]
    public void LaunchRequest_ParsesExtractDialog()
    {
        var request = LaunchRequest.Parse(["--extract", "--dialog", @"C:\a.zip", @"C:\b.7z"]);
        Assert.True(request.ShowDialog);
        Assert.Equal(2, request.Paths.Count);
    }

    [Fact]
    public void LaunchRequest_RejectsMissingModeOrPaths()
    {
        Assert.NotNull(LaunchRequest.Parse([]).Error);
        Assert.NotNull(LaunchRequest.Parse(["--compress"]).Error);
        Assert.NotNull(LaunchRequest.Parse([@"C:\a.zip"]).Error);
    }

    [Fact]
    public void LaunchRequest_ParsesBrowse()
    {
        var request = LaunchRequest.Parse(["--browse", @"C:\a.zip", @"C:\b.7z"]);
        Assert.Equal(ShellMode.Browse, request.Mode);
        Assert.Equal(2, request.Paths.Count);
    }
}
