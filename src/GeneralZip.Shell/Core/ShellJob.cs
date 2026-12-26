using GeneralZip;
using GeneralZip.Abstractions;
using GeneralZip.Formats.Codecs;

namespace GeneralZip.Shell.Core;

/// <summary>
/// 右键压缩/解压执行器：在后台线程调用 GeneralZip 库，
/// 口令/覆盖询问经 <see cref="ShellJobInteractions"/> 委托（实现方调度到 UI 线程阻塞应答），
/// 进度经事件外抛（订阅方自行调度）。
/// </summary>
public sealed class ShellJob
{
    private readonly ShellJobInteractions _interactions;

    public ShellJob(ShellJobInteractions interactions)
    {
        _interactions = interactions;
    }

    /// <summary>库回调线程触发的进度快照。</summary>
    public event Action<ArchiveProgress>? Progress;

    /// <summary>归档批次切换（路径、1 起始序号、总数）。</summary>
    public event Action<string, int, int>? ArchiveChanged;

    /// <summary>压缩：单归档多源。校验格式合法性后按选项写入。</summary>
    public async Task<ShellJobResult> RunCompressAsync(CompressOptions options, CancellationToken ct)
    {
        var result = new ShellJobResult();
        try
        {
            var format = GeneralZipFormatRegistry.Default.DetectByExtension(options.ArchivePath);
            if (format == null)
            {
                throw new UnsupportedFormatException($"无法识别的压缩包扩展名: {Path.GetFileName(options.ArchivePath)}");
            }

            if (!format.Info.CanWrite)
            {
                throw new UnsupportedFormatException($"格式 {format.Info.Name} 不支持写入");
            }

            if (format is SingleFileCodecFormat && (options.Sources.Count > 1 || options.Sources.Any(Directory.Exists)))
            {
                throw new UnsupportedFormatException($"格式 {format.Info.Name} 为单文件压缩，仅支持选择一个文件");
            }

            ArchiveChanged?.Invoke(options.ArchivePath, 1, 1);

            if (options.AppendIfExists && File.Exists(options.ArchivePath))
            {
                foreach (var source in options.Sources)
                {
                    global::GeneralZip.GeneralZip.Append(options.ArchivePath, source, o => ApplyWrite(o, options), ct);
                }
            }
            else
            {
                using var writer = GeneralZipWriter.CreateNew(options.ArchivePath, o => ApplyWrite(o, options));
                foreach (var source in options.Sources)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Directory.Exists(source))
                    {
                        // 文件夹名作为根前缀（与资源管理器压缩行为一致）
                        var prefix = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        await writer.AddDirectoryAsync(source, string.IsNullOrEmpty(prefix) ? null : prefix, null, ct)
                            .ConfigureAwait(false);
                    }
                    else if (File.Exists(source))
                    {
                        await writer.AddFileAsync(source, null, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        throw new FileNotFoundException("源不存在", source);
                    }
                }

                await writer.FinishAsync(ct).ConfigureAwait(false);
            }

            if (options.DeleteSourceAfter)
            {
                DeleteSources(options.Sources, result);
            }
        }
        catch (OperationCanceledException)
        {
            result.Cancelled = true;
            TryDeletePartialArchive(options.ArchivePath);
        }
        catch (Exception ex)
        {
            result.Failures.Add(new JobFailure(options.ArchivePath, null, ex.Message));
            if (options.DeleteSourceAfter)
            {
                // 出错时源保留（未确认全部写入成功）
            }
        }

        return result;
    }

    /// <summary>解压：多归档顺序解压；口令/覆盖走交互委托，错误按 SkipAll 收集。</summary>
    public async Task<ShellJobResult> RunExtractAsync(ExtractOptions options, CancellationToken ct)
    {
        var result = new ShellJobResult();
        var total = options.Archives.Count;
        for (var i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var archive = options.Archives[i];
            ArchiveChanged?.Invoke(archive, i + 1, total);
            try
            {
                var failures = await ExtractOneAsync(archive, options, ct).ConfigureAwait(false);
                result.Failures.AddRange(failures);
            }
            catch (OperationCanceledException)
            {
                result.Cancelled = true;
                return result;
            }
            catch (Exception ex)
            {
                result.Failures.Add(new JobFailure(archive, null, ex.Message));
            }
        }

        return result;
    }

    /// <summary>解压单个归档，返回条目级失败列表；整归档级异常直接抛出。</summary>
    private async Task<List<JobFailure>> ExtractOneAsync(string archive, ExtractOptions options, CancellationToken ct)
    {
        var destination = options.DestinationOf(archive);
        Directory.CreateDirectory(destination);

        var extraction = new ExtractionOptions
        {
            OverwritePolicy = options.Overwrite switch
            {
                OverwritePolicyChoice.Overwrite => OverwritePolicy.Overwrite,
                OverwritePolicyChoice.Skip => OverwritePolicy.Skip,
                OverwritePolicyChoice.Rename => OverwritePolicy.Rename,
                _ => OverwritePolicy.Ask,
            },
            ErrorPolicy = ErrorPolicy.SkipAll,
            PreserveUnixAttributes = true,
            Filter = options.EntryFilter is null ? null : new Predicate<IArchiveEntry>(options.EntryFilter),
        };

        using var reader = GeneralZipReader.Open(
            archive,
            configure: o =>
            {
                if (!string.IsNullOrEmpty(options.Password))
                {
                    o.Password = options.Password;
                }
            },
            initialize: r =>
            {
                // 整包加密格式在 Open 期间即询问口令，必须经 initialize 钩子订阅
                r.PasswordRequired += OnPasswordRequired;
            });

        bool yesToAll = false, noToAll = false;
        reader.OverwriteQuery += (_, e) =>
        {
            if (yesToAll)
            {
                e.Action = OverwriteAction.Overwrite;
                return;
            }

            if (noToAll)
            {
                e.Action = OverwriteAction.Skip;
                return;
            }

            var resolver = _interactions.ResolveOverwriteAsync;
            if (resolver == null)
            {
                e.Action = OverwriteAction.Skip;
                return;
            }

            var decision = resolver(e.EntryName, e.TargetPath, e.Size, e.LastWriteTime).GetAwaiter().GetResult();
            if (decision == null)
            {
                e.Action = OverwriteAction.Skip;
                return;
            }
            if (decision.ApplyToAll && decision.Action is OverwriteAction.Overwrite or OverwriteAction.Skip)
            {
                yesToAll = decision.Action == OverwriteAction.Overwrite;
                noToAll = decision.Action == OverwriteAction.Skip;
            }

            e.Action = decision.Action;
        };
        reader.OverallProgress += (_, e) => Progress?.Invoke(e);

        var archiveResult = await Task.Run(
                () => reader.ExtractToDirectory(destination, extraction, ct),
                ct)
            .ConfigureAwait(false);

        return archiveResult.Failures
            .Select(f => new JobFailure(archive, f.EntryName, f.Exception.Message))
            .ToList();
    }

    private void OnPasswordRequired(object? sender, PasswordRequiredEventArgs e)
    {
        var resolver = _interactions.ResolvePasswordAsync;
        if (resolver == null)
        {
            e.Cancel = true;
            return;
        }

        var password = resolver(e.EntryName, e.Attempt).GetAwaiter().GetResult();
        if (string.IsNullOrEmpty(password))
        {
            e.Cancel = true;
            return;
        }

        e.Password = password;
    }

    private static void ApplyWrite(ArchiveWriteOptions o, CompressOptions options)
    {
        o.Level = options.Level;
        o.ZipCompressionMethod = options.Method;
        o.MaxDegreeOfParallelism = options.Threads;
        o.VolumeSize = options.VolumeBytes;
        if (!string.IsNullOrEmpty(options.Password))
        {
            o.Password = options.Password;
            o.EncryptionAlgorithm = options.EncryptionAlgorithm;
            if (options.EncryptionAlgorithm == "ZipCrypto")
            {
                o.AllowWeakZipCrypto = true;
            }
        }
    }

    private void DeleteSources(IReadOnlyList<string> sources, ShellJobResult result)
    {
        foreach (var source in sources)
        {
            try
            {
                if (Directory.Exists(source))
                {
                    Directory.Delete(source, recursive: true);
                }
                else if (File.Exists(source))
                {
                    File.Delete(source);
                }
            }
            catch (Exception ex)
            {
                result.Failures.Add(new JobFailure(source, null, $"删除源失败: {ex.Message}"));
            }
        }
    }

    private static void TryDeletePartialArchive(string archivePath)
    {
        try
        {
            if (File.Exists(archivePath))
            {
                File.Delete(archivePath);
            }
        }
        catch
        {
            // 取消清理失败不影响流程
        }
    }
}

/// <summary>ShellJob 执行结果。</summary>
public sealed class ShellJobResult
{
    public bool Cancelled { get; set; }

    public List<JobFailure> Failures { get; } = [];

    public bool Success => !Cancelled && Failures.Count == 0;
}

/// <summary>单条失败记录。</summary>
public sealed record JobFailure(string Archive, string? Entry, string Message);
