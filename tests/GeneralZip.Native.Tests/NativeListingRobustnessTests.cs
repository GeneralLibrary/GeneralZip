using System;
using GeneralZip;
using GeneralZip.Native;
using Xunit;

namespace GeneralZip.Native.Tests;

/// <summary>
/// 原生条目列表解析的健壮性（fuzz 发现回归）：损坏归档/核心内部错误可能让 7z/RAR
/// 列表返回空串或半截 JSON，必须统一翻译成 <see cref="ArchiveCorruptedException"/>，
/// 不允许把 System.Text.Json 的异常泄漏给调用方。
/// </summary>
public class NativeListingRobustnessTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[")]
    [InlineData("null")]
    [InlineData("{\"name\":\"x\"}")]
    [InlineData("<html>not json</html>")]
    public void MalformedListing_ThrowsArchiveCorrupted(string json)
    {
        var ex = Assert.Throws<ArchiveCorruptedException>(() => NativeEntryView.Parse(json));
        Assert.Contains("listing", ex.Message);
    }

    [Fact]
    public void ValidListing_Parses()
    {
        var entries = NativeEntryView.Parse(
            "[{\"name\":\"dir\\\\a.txt\",\"size\":12,\"isDir\":false,\"mtime\":0,\"hasMtime\":false}]");

        var entry = Assert.Single(entries);
        Assert.Equal("dir/a.txt", entry.FullName);
        Assert.Equal(12, entry.Size);
        Assert.False(entry.IsDirectory);
    }

    [Fact]
    public void EmptyListing_ParsesToEmptyList()
    {
        Assert.Empty(NativeEntryView.Parse("[]"));
    }
}
