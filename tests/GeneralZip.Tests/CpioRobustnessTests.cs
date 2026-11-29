using System;
using System.IO;
using System.Text;
using GeneralZip;
using Xunit;

namespace GeneralZip.Tests;

/// <summary>
/// CPIO 头的损坏输入健壮性（fuzz 发现回归）：
/// 非法十六进制/八进制字段、超长名称、越界时间戳只能以 <see cref="ArchiveException"/>
/// 家族拒识，不允许泄漏 FormatException / OverflowException / 超大分配。
/// </summary>
public class CpioRobustnessTests
{
    private static Stream Ascii(string text) => new MemoryStream(Encoding.ASCII.GetBytes(text));

    private static string NewcHeader(string mode = "000081A4", string mtime = "00000000", string nameSize = "00000004",
        string fileSize = "00000000")
        => "070701" + "00000001" + mode + "00000000" + "00000000" + "00000001" + mtime + fileSize
           + "00000000" + "00000000" + "00000000" + "00000000" + nameSize + "00000000";

    [Fact]
    public void Newc_NonHexMode_ThrowsCorrupted()
    {
        using var stream = Ascii(NewcHeader(mode: "ZZZZZZZZ") + "a\0\0\0");
        Assert.Throws<ArchiveCorruptedException>(() => GeneralZipReader.Open(stream));
    }

    [Fact]
    public void Newc_EmptyHexField_ThrowsCorrupted()
    {
        using var stream = Ascii(NewcHeader(mode: "        ") + "a\0\0\0");
        Assert.Throws<ArchiveCorruptedException>(() => GeneralZipReader.Open(stream));
    }

    [Fact]
    public void Newc_HugeNameSize_ThrowsCorrupted_WithoutAllocating()
    {
        using var stream = Ascii(NewcHeader(nameSize: "FFFFFFFF") + "a\0\0\0");
        var ex = Assert.Throws<ArchiveCorruptedException>(() => GeneralZipReader.Open(stream));
        Assert.Contains("name size", ex.Message);
    }

    [Fact]
    public void Newc_HugeMTime_IsAcceptedWithoutThrowing()
    {
        // 0xFFFFFFFF 秒 = 2106 年：仍在可表示范围内，不得抛异常（旧实现的 uint→int 溢出风险点）
        using var stream = Ascii(NewcHeader(mtime: "FFFFFFFF", nameSize: "00000002") + "a\0"
                                 + "070701" + "00000002" + "00000000" + "00000000" + "00000000" + "00000001"
                                 + "00000000" + "00000000" + "00000000" + "00000000" + "00000000" + "00000000"
                                 + "0000000B" + "00000000" + "TRAILER!!!\0\0");
        using var reader = GeneralZipReader.Open(stream);
        var entry = Assert.Single(reader.Entries);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(uint.MaxValue), entry.LastWriteTime);
    }

    [Fact]
    public void Odc_NonOctalField_ThrowsCorrupted()
    {
        // 070707 + dev(6) ino(6) mode(6) uid(6) gid(6) nlink(6) rdev(6) mtime(11) namesize(6) filesize(11)
        var header = "070707" + "000001" + "000002" + "ZZZZZZ" + "000000" + "000000" + "000001"
                     + "000000" + "00000000000" + "000002" + "00000000000";
        using var stream = Ascii(header + "a\0");
        Assert.Throws<ArchiveCorruptedException>(() => GeneralZipReader.Open(stream));
    }

    [Fact]
    public void TruncatedBinaryHeader_IsTreatedAsEndOfArchive()
    {
        var bytes = new byte[] { 0xC7, 0x71, 0x00 }; // 合法魔数 + 截断
        using var stream = new MemoryStream(bytes);
        using var reader = GeneralZipReader.Open(stream, "CPIO");
        Assert.Empty(reader.Entries);
    }
}
