using System;
using System.IO;
using System.Threading;
using GeneralZip.Abstractions;

namespace GeneralZip;

/// <summary>
/// 重打包核心：把源归档条目忠实复制到目标归档（读出→重写语义）。
/// Append / Remove / Convert 三个门面操作共用。条目名称、大小、时间戳、注释、目录占位保留；
/// 加密状态不保留（源条目被解密后按目标写入选项重新加密）。
/// </summary>
internal static class Repack
{
    /// <summary>
    /// 把 reader 的全部条目（满足 keepEntry 的）复制进 writer。返回 (复制数, 跳过数)。
    /// </summary>
    /// <param name="reader">源归档读取器。</param>
    /// <param name="writer">目标归档写入器。</param>
    /// <param name="keepEntry">条目过滤器；null 表示全部复制。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="preserveEntryEncryption">
    /// true 时把源条目的加密算法写入条目元数据（ZIP 逐条目算法保留，用于混合算法归档重写）；
    /// false 时全部条目按写入选项的全局算法重新加密。
    /// </param>
    public static (int copied, int skipped) CopyEntries(
        GeneralZipReader reader,
        GeneralZipWriter writer,
        Func<IArchiveEntry, bool>? keepEntry,
        CancellationToken cancellationToken,
        bool preserveEntryEncryption = false)
    {
        var copied = 0;
        var skipped = 0;
        foreach (var entry in reader.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (keepEntry != null && !keepEntry(entry))
            {
                skipped++;
                continue;
            }

            if (entry.IsDirectory)
            {
                writer.AddDirectoryEntry(entry.FullName, new ArchiveEntryMetadata
                {
                    LastWriteTime = entry.LastWriteTime,
                    UnixMode = (entry as IUnixEntry)?.UnixMode,
                });
                copied++;
                continue;
            }

            var meta = new ArchiveEntryMetadata
            {
                Size = entry.Size,
                LastWriteTime = entry.LastWriteTime,
                Comment = entry.Comment,
                UnixMode = (entry as IUnixEntry)?.UnixMode,
                EncryptionAlgorithm = preserveEntryEncryption
                    ? (entry.IsEncrypted ? entry.EncryptionAlgorithm : string.Empty)
                    : null,
            };

            using var content = reader.OpenEntryStream(entry);
            if (meta.UnixMode.HasValue && (meta.UnixMode.Value & 0xF000u) == 0xA000u)
            {
                string target;
                if ((entry as IUnixEntry)?.SymlinkTarget is { } headerTarget)
                {
                    target = headerTarget;
                }
                else
                {
                    using var targetText = new MemoryStream();
                    content.CopyTo(targetText);
                    target = System.Text.Encoding.UTF8.GetString(targetText.ToArray());
                }

                writer.AddSymlink(entry.FullName, target, meta);
            }
            else if (meta.Size < 0)
            {
                using var tempDirectory = new Internal.PrivateTempDirectory("gzp-repack");
                var tempPath = tempDirectory.FilePath("entry.bin");
                using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    content.CopyTo(output);
                    meta.Size = output.Length;
                }

                using var measured = File.OpenRead(tempPath);
                writer.AddStream(entry.FullName, measured, meta);
            }
            else
            {
                writer.AddStream(entry.FullName, content, meta);
            }
            copied++;
        }

        return (copied, skipped);
    }

    /// <summary>把文件或目录源（CompressAsync 语义）追加进 writer。</summary>
    public static void AddSourcePath(GeneralZipWriter writer, string sourcePath, CancellationToken cancellationToken)
    {
        if (File.Exists(sourcePath))
        {
            writer.AddFileAsync(sourcePath, null, cancellationToken).GetAwaiter().GetResult();
            return;
        }

        if (Directory.Exists(sourcePath))
        {
            var name = new System.IO.DirectoryInfo(sourcePath).Name;
            var hasChildren = System.IO.Directory.EnumerateFileSystemEntries(sourcePath).GetEnumerator().MoveNext();
            writer.AddDirectoryAsync(sourcePath, hasChildren ? name : null, cancellationToken: cancellationToken)
                .GetAwaiter().GetResult();
            return;
        }

        throw new FileNotFoundException("Source path does not exist", sourcePath);
    }

    /// <summary>在目标文件所在目录生成同后缀名临时文件路径（保留 ".tar.gz" 类复合后缀以正确推断格式）。</summary>
    public static string TempSiblingPath(string targetPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(targetPath)) ?? ".";
        var name = Path.GetFileName(targetPath);
        return Path.Combine(dir, $"gz-rewrite-{Guid.NewGuid():N}-{name}");
    }

    /// <summary>覆盖式移动（netstandard2.0 无 File.Move(string,string,bool)）。</summary>
    public static void MoveOverwrite(string sourcePath, string targetPath)
    {
#if NET8_0_OR_GREATER
        File.Move(sourcePath, targetPath, overwrite: true);
#else
        if (File.Exists(targetPath))
        {
            File.Replace(sourcePath, targetPath, destinationBackupFileName: null);
            return;
        }

        File.Move(sourcePath, targetPath);
#endif
    }
}
