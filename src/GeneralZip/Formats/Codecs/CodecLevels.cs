using GeneralZip.Abstractions;

namespace GeneralZip.Formats.Codecs;

/// <summary>
/// 压缩等级 → 各编解码器本地参数映射（单文件编解码格式与 ZIP 扩展方法共用）。
/// <para>
/// 统一语义：<see cref="CompressionLevelChoice.NoCompression"/> 取各算法的最低成本档
/// （这些流格式没有 "store" 模式，0/无等级时退化为 "最快"），
/// <see cref="CompressionLevelChoice.Optimal"/> 为各算法常用默认档。
/// LZ4 帧格式规范没有等级字段，等级对 LZ4 不生效（保持默认块大小/加速参数）。
/// </para>
/// </summary>
internal static class CodecLevels
{
    /// <summary>编解码器默认等级（等价于 Optimal），用于选项缺省或调用方未传等级的路径。</summary>
    internal static int DefaultFor(string codec) => ForCodec(codec, CompressionLevelChoice.Optimal);

    /// <summary>按编解码器 id 映射本地等级参数。</summary>
    /// <param name="codec">原生编解码器 id（bzip2/xz/zstd/lz4/brotli/lzma-zip）。</param>
    /// <param name="level">统一压缩等级。</param>
    internal static int ForCodec(string codec, CompressionLevelChoice level)
    {
        switch (codec)
        {
            case "bzip2":
                // bzip2 块大小 1..9（每块 100KB 基数）；9 = 最高压缩
                return level switch
                {
                    CompressionLevelChoice.NoCompression => 1,
                    CompressionLevelChoice.Fastest => 1,
                    CompressionLevelChoice.SmallestSize => 9,
                    _ => 6,
                };
            case "zstd":
                // zstd 1..22；19 为 "ultra" 前的高压缩档
                return level switch
                {
                    CompressionLevelChoice.NoCompression => 1,
                    CompressionLevelChoice.Fastest => 3,
                    CompressionLevelChoice.SmallestSize => 19,
                    _ => 6,
                };
            case "xz":
                // xz 预设 0..9
                return level switch
                {
                    CompressionLevelChoice.NoCompression => 0,
                    CompressionLevelChoice.Fastest => 1,
                    CompressionLevelChoice.SmallestSize => 9,
                    _ => 6,
                };
            case "brotli":
                // brotli 质量 0..11
                return level switch
                {
                    CompressionLevelChoice.NoCompression => 1,
                    CompressionLevelChoice.Fastest => 3,
                    CompressionLevelChoice.SmallestSize => 11,
                    _ => 9,
                };
            case "lzma-zip":
                // ZIP method 14（LZMA1）：lzma-rs 不暴露预设，固定为默认参数
                return 0;
            case "lz4":
                // LZ4 帧格式无等级字段
                return 0;
            default:
                return 0;
        }
    }
}
