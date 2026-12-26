using GeneralZip.Abstractions;

namespace GeneralZip.Shell.Core;

/// <summary>CompressDialog 的确认结果（映射到 ArchiveWriteOptions 的用户输入）。</summary>
public sealed class CompressOptions
{
    /// <summary>压缩包完整路径（含扩展名）。</summary>
    public required string ArchivePath { get; init; }

    /// <summary>要压缩的源（文件/文件夹）。</summary>
    public required IReadOnlyList<string> Sources { get; init; }

    /// <summary>压缩等级。</summary>
    public CompressionLevelChoice Level { get; init; } = CompressionLevelChoice.Optimal;

    /// <summary>ZIP 条目压缩方法（仅 ZIP 格式使用）。</summary>
    public ZipCompressionMethodChoice Method { get; init; } = ZipCompressionMethodChoice.Auto;

    /// <summary>并行度（1 = 顺序）。</summary>
    public int Threads { get; init; } = 1;

    /// <summary>分卷大小（字节；0 = 单文件）。</summary>
    public long VolumeBytes { get; init; }

    /// <summary>目标已存在时追加（GeneralZip.Append）而非覆盖重建。</summary>
    public bool AppendIfExists { get; init; }

    /// <summary>完成后删除源文件/文件夹。</summary>
    public bool DeleteSourceAfter { get; init; }

    /// <summary>加密口令；null = 不加密。</summary>
    public string? Password { get; init; }

    /// <summary>加密算法标识（WinZipAES256/WinZipAES128/SM4-GM/ZipCrypto）。</summary>
    public string? EncryptionAlgorithm { get; init; }
}

/// <summary>ExtractDialog 的确认结果。</summary>
public sealed class ExtractOptions
{
    /// <summary>归档路径列表（每个归档独立解压）。</summary>
    public required IReadOnlyList<string> Archives { get; init; }

    /// <summary>解压根目录推导（入参为归档路径；同名子文件夹模式由调用方逐归档推导）。</summary>
    public required Func<string, string> DestinationOf { get; init; }

    /// <summary>覆盖策略。</summary>
    public OverwritePolicyChoice Overwrite { get; init; } = OverwritePolicyChoice.Ask;

    /// <summary>预置口令（对话框密码框）；null = 无（加密归档走密码询问事件）。</summary>
    public string? Password { get; init; }

    /// <summary>条目过滤（解压所选条目；null = 全部）。目录占位条目由库自动处理。</summary>
    public Func<IArchiveEntry, bool>? EntryFilter { get; init; }
}

/// <summary>覆盖策略（对话框下拉项）。</summary>
public enum OverwritePolicyChoice
{
    /// <summary>覆盖前询问（事件弹窗）。</summary>
    Ask,

    /// <summary>直接覆盖。</summary>
    Overwrite,

    /// <summary>跳过已存在文件。</summary>
    Skip,

    /// <summary>自动重命名 name (2).ext。</summary>
    Rename,
}

/// <summary>ShellJob 的交互应答委托（实现方负责调度到 UI 线程并阻塞等待结果）。</summary>
public sealed class ShellJobInteractions
{
    /// <summary>口令询问（第 attempt 次尝试，attempt 从 1 起）；返回 null = 放弃。</summary>
    public Func<string?, int, Task<string?>>? ResolvePasswordAsync { get; init; }

    /// <summary>覆盖询问（条目名/目标路径/大小/时间）；返回动作（可携带应用到全部）。</summary>
    public Func<string, string, long, DateTimeOffset?, Task<OverwriteDecision>>? ResolveOverwriteAsync { get; init; }
}

/// <summary>覆盖询问的应答（动作 + 是否记忆为"全部"）。</summary>
public sealed record OverwriteDecision(OverwriteAction Action, bool ApplyToAll = false);
