using System;
using System.IO;
using System.Threading.Tasks;
using GeneralZip;
using GeneralZip.Shell.Core;
using Xunit;

namespace GeneralZip.Tests;

/// <summary>ShellJob 解压逻辑（EntryFilter 按条目解压）单元测试。</summary>
public class ShellJobExtractTests : IDisposable
{
    private readonly string _root;

    public ShellJobExtractTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "gzp-shelljob-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public async Task EntryFilter_ExtractsOnlySelectedEntries()
    {
        // 源：a.txt + sub/b.txt
        var sub = Path.Combine(_root, "src", "sub");
        Directory.CreateDirectory(sub);
        var fileA = Path.Combine(_root, "src", "a.txt");
        var fileB = Path.Combine(sub, "b.txt");
        File.WriteAllText(fileA, "alpha");
        File.WriteAllText(fileB, "beta");

        var zip = Path.Combine(_root, "src.zip");
        await GeneralZip.CompressAsync(Path.Combine(_root, "src"), zip);

        var dest = Path.Combine(_root, "out");
        var job = new ShellJob(new ShellJobInteractions());
        var result = await job.RunExtractAsync(new ExtractOptions
        {
            Archives = [zip],
            DestinationOf = _ => dest,
            Overwrite = OverwritePolicyChoice.Overwrite,
            EntryFilter = e => e.Name == "a.txt",
        }, default);

        Assert.True(result.Success, string.Join("; ", result.Failures.Select(f => f.Message)));
        Assert.True(File.Exists(Path.Combine(dest, "src", "a.txt")));
        Assert.False(File.Exists(Path.Combine(dest, "src", "sub", "b.txt")));
    }

    [Fact]
    public async Task NullFilter_ExtractsEverything()
    {
        var sub = Path.Combine(_root, "src", "sub");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(_root, "src", "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(sub, "b.txt"), "beta");

        var zip = Path.Combine(_root, "src.zip");
        await GeneralZip.CompressAsync(Path.Combine(_root, "src"), zip);

        var dest = Path.Combine(_root, "out");
        var job = new ShellJob(new ShellJobInteractions());
        var result = await job.RunExtractAsync(new ExtractOptions
        {
            Archives = [zip],
            DestinationOf = _ => dest,
            Overwrite = OverwritePolicyChoice.Overwrite,
        }, default);

        Assert.True(result.Success, string.Join("; ", result.Failures.Select(f => f.Message)));
        Assert.True(File.Exists(Path.Combine(dest, "src", "a.txt")));
        Assert.True(File.Exists(Path.Combine(dest, "src", "sub", "b.txt")));
    }
}
