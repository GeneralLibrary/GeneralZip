using GeneralZip.Abstractions;

namespace GeneralZip.Formats.Cpio;

/// <summary>
/// CPIO 写入变体（仅写入端使用；读取端自动探测三种变体）。
/// <para>
/// 三种变体的磁盘布局差异：
/// </para>
/// <list type="bullet">
/// <item>
/// <term><see cref="Newc"/></term>
/// <description>
/// 现代 SVR4 newc：魔数 <c>"070701"</c>；随后 13 个固定 8 位大写十六进制 ASCII 字段
/// （c_ino、c_mode、c_uid、c_gid、c_nlink、c_mtime、c_filesize、c_devmajor、c_devminor、
/// c_rdevmajor、c_rdevminor、c_namesize、c_check）；名称以 NUL 结尾；头部+名称与数据均按
/// 绝对文件位置补齐到 4 字节边界；结尾为 <c>"TRAILER!!!"</c> 记录并补齐到 512 字节块。
/// 与 GNU <c>cpio -H newc</c> 互通，兼容性最好。
/// </description>
/// </item>
/// <item>
/// <term><see cref="Odc"/></term>
/// <description>
/// 旧 ASCII（odc，POSIX.1 早期）：魔数 <c>"070707"</c>；随后 10 个八进制 ASCII 字段，宽度依次为
/// c_dev(6)、c_ino(6)、c_mode(6)、c_uid(6)、c_gid(6)、c_nlink(6)、c_rdev(6)、c_mtime(11)、
/// c_namesize(6)、c_filesize(11)；名称为 NUL 结尾；odc 没有对齐要求，条目之间
/// <b>不插入任何填充</b>（名称后紧接数据，数据后紧接下一记录头）；结尾 trailer 与 512 字节块补齐。
/// </description>
/// </item>
/// <item>
/// <term><see cref="Binary"/></term>
/// <description>
/// portable binary：2 字节魔数（本库统一写小端 <c>0xC7,0x71</c>，即数值 0x71C7；读取端也接受大端）；
/// 随后 12 个 16 位小端字段，顺序与读取器一致：c_dev、c_ino、c_mode、c_uid、c_gid、c_nlink、
/// c_rdev、c_mtime 高 16 位、c_mtime 低 16 位、c_namesize、c_filesize 高 16 位、c_filesize
/// 低 16 位；名称 NUL 结尾；名称后与数据后均把绝对文件位置对齐到 2 字节（portable binary
/// 的偶数偏移要求）；结尾 trailer 与 512 字节块补齐。
/// </description>
/// </item>
/// </list>
/// <para>
/// 三种变体的符号链接均以 <c>S_IFLNK</c> 模式把目标路径写入数据段；目录为 <c>S_IFDIR</c>；
/// 普通文件默认 <c>S_IFREG | 0644</c>，并遵从 <see cref="ArchiveEntryMetadata.UnixMode"/>。
/// </para>
/// </summary>
public enum CpioWriteVariant
{
    /// <summary>newc（070701）：13 个 8 位十六进制字段，4 字节绝对偏移对齐。默认值。</summary>
    Newc = 0,

    /// <summary>odc（070707）：10 个八进制 ASCII 字段，条目之间无对齐填充。</summary>
    Odc = 1,

    /// <summary>portable binary（0x71C7，本库写小端）：16 位字段，名称/数据按 2 字节绝对偏移对齐。</summary>
    Binary = 2,
}
