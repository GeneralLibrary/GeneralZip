using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace GeneralZip.Abstractions;

/// <summary>
/// 归档写入器（格式级）。顺序写入模型：条目逐个落盘，Finish 收尾（如 ZIP 中央目录）。
/// 门面层负责事件与进度；实现聚焦格式本身。
/// </summary>
public interface IArchiveWriter : IDisposable, IAsyncDisposable
{
    ArchiveFormatInfo Info { get; }

    /// <summary>写入选项快照（含加密提供者等）。</summary>
    ArchiveWriteOptions Options { get; }

    /// <summary>把内容流写入为新条目。entryName 使用 '/' 分隔。</summary>
    void AddEntry(string entryName, Stream content, ArchiveEntryMetadata metadata, CancellationToken cancellationToken);

    /// <summary>写入一个目录占位条目（部分格式支持；不支持时实现可忽略）。</summary>
    void AddDirectoryEntry(string entryName, ArchiveEntryMetadata metadata);

    /// <summary>完成归档（写中央目录/索引、刷新缓冲）。重复调用为无操作。</summary>
    void Finish(CancellationToken cancellationToken);

    /// <summary>异步完成归档。</summary>
    Task FinishAsync(CancellationToken cancellationToken);
}

/// <summary>条目元数据。</summary>
public sealed class ArchiveEntryMetadata
{
    /// <summary>未压缩大小；未知（流式）为 -1。</summary>
    public long Size { get; set; } = -1;

    public DateTimeOffset? LastWriteTime { get; set; }

    public uint? Crc32 { get; set; }

    public string? Comment { get; set; }

    /// <summary>
    /// Unix 权限模式（st_mode，含类型位）。ZIP 以 Unix host（3）写入 ExternalAttributes，
    /// TAR 写入 mode 字段；null = 不携带（ZIP 用 MS-DOS host，TAR 用 0644/0755 默认）。
    /// </summary>
    public uint? UnixMode { get; set; }

    /// <summary>归档内不可见的外部源路径（供实现优化，如原生核心直接落盘文件）；门面层设置。</summary>
    public string? SourcePath { get; set; }

    /// <summary>
    /// 条目级加密算法标识：null = 使用 <see cref="ArchiveWriteOptions.EncryptionAlgorithm"/>；
    /// 空字符串 = 该条目**明文写入**（即使写入选项要求加密）；其它值为注册表中的算法 id。
    /// <para>
    /// 仅"逐条目独立加密"的格式（ZIP）支持；其它格式忽略该值。
    /// 用于把包含多种加密算法（或加密 + 明文混合）的归档原样重写（Append/Remove 的逐条目算法保留），
    /// 也可用于显式构造混合算法归档。口令仍取自写入选项（所有条目共用）。
    /// </para>
    /// </summary>
    public string? EncryptionAlgorithm { get; set; }

    /// <summary>深拷贝（调用方可继续复用原对象）。</summary>
    public ArchiveEntryMetadata Clone() => new()
    {
        Size = Size,
        LastWriteTime = LastWriteTime,
        Crc32 = Crc32,
        Comment = Comment,
        UnixMode = UnixMode,
        SourcePath = SourcePath,
        EncryptionAlgorithm = EncryptionAlgorithm,
    };
}
