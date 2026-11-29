namespace GeneralZip.Cryptography;

/// <summary>
/// 口令派生（KDF）迭代次数的默认值与合法区间（规范见 docs/CRYPTO-SPEC.md §3）。
/// <para>
/// 迭代次数记录在加密容器内（SM4-GM extra field 的 Iterations 字段），因此调高默认值
/// 只影响新写入的归档；既有归档仍按其记录值解密，完全向后兼容。
/// </para>
/// <para>
/// 单次派生成本（纯 C# SM3）约为每 10 万次迭代 0.3~0.4 秒，且 SM4-GM 每条目独立盐
/// → 每条目一次派生。批量加密大量小文件时可用
/// <see cref="Abstractions.ArchiveWriteOptions.KdfIterations"/> 下调（不得低于
/// <see cref="MinIterations"/>），高价值数据建议上调至 1,000,000 以上。
/// </para>
/// </summary>
public static class KdfDefaults
{
    /// <summary>默认迭代次数（2026 基线：较 v2.0 的 10,000 提高 20 倍）。</summary>
    public const int Iterations = 200_000;

    /// <summary>规范允许的最小迭代次数。</summary>
    public const int MinIterations = 1_000;

    /// <summary>规范允许的最大迭代次数。</summary>
    public const int MaxIterations = 10_000_000;

    /// <summary>校验迭代次数是否落在规范区间内；越界返回 false。</summary>
    public static bool IsValid(int iterations) => iterations >= MinIterations && iterations <= MaxIterations;
}
