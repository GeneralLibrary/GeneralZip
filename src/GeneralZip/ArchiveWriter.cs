using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GeneralZip.Abstractions;
using GeneralZip.Internal;

namespace GeneralZip;

/// <summary>
/// 归档写入门面。负责事件与进度；格式细节由 IArchiveWriter 实现。
/// Dispose 时自动 Finish（未显式 Finish 的情况下），确保 using 语法得到完整归档。
/// 本类型非线程安全。
/// </summary>
public sealed class GeneralZipWriter : IDisposable, IAsyncDisposable
{
    private readonly IArchiveWriter _inner;
    private readonly ArchiveWriteOptions _options;
    private readonly ProgressAggregator _progress;
    private long _entriesStarted;
    private bool _finished;

    private GeneralZipWriter(IArchiveWriter inner, ArchiveWriteOptions options)
    {
        _inner = inner;
        _options = options;
        _progress = new ProgressAggregator(ArchivePhase.Compressing, options.Progress, () => OverallProgress);
    }

    // ---------- 创建 ----------

    /// <summary>按扩展名选择格式，创建归档文件。</summary>
    /// <param name="archivePath">归档输出路径（扩展名决定格式，如 .zip/.tar.gz）。</param>
    /// <param name="configure">写入选项。</param>
    /// <param name="formatName">显式指定格式名；给定时忽略扩展名推断。</param>
    /// <param name="registry">自定义格式注册表。</param>
    public static GeneralZipWriter CreateNew(
        string archivePath,
        Action<ArchiveWriteOptions>? configure = null,
        string? formatName = null,
        GeneralZipFormatRegistry? registry = null)
    {
        if (archivePath == null) throw new ArgumentNullException(nameof(archivePath));

        var options = new ArchiveWriteOptions();
        configure?.Invoke(options);

        var reg = registry ?? GeneralZipFormatRegistry.Default;
        var format = formatName != null
            ? reg.FindByName(formatName) ?? throw new UnsupportedFormatException($"Unregistered format: {formatName}")
            : reg.DetectByExtension(archivePath)
              ?? throw new UnsupportedFormatException(
                  $"Cannot detect format from extension: {archivePath}. Specify it explicitly via formatName, or register a custom format.");

        if (!format.Info.CanWrite)
        {
            throw new UnsupportedFormatException($"Format {format.Info.Name} does not support creating archives");
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(archivePath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var volumeSize = options.VolumeSize;
        Stream stream = volumeSize > 0
            ? new global::GeneralZip.Internal.VolumeSplitStream(archivePath, volumeSize)
            : new FileStream(archivePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: false);
        try
        {
            var writer = OpenOnStreamCore(stream, format, options);
            writer._ownsStream = stream;
            return writer;
        }
        catch
        {
            var volumes = stream is global::GeneralZip.Internal.VolumeSplitStream splitStream
                ? splitStream.WrittenVolumes
                : null;
            stream.Dispose();

            // 创建阶段失败（例如加密选项被格式拒绝）不留下半成品：删除刚创建的归档/分卷。
            if (volumes != null)
            {
                foreach (var volume in volumes)
                {
                    TryDeleteFile(volume);
                }
            }

            TryDeleteFile(archivePath);
            throw;
        }
    }

    /// <summary>写入到流。formatName 必填（流无法从扩展名推断）。</summary>
    public static GeneralZipWriter CreateNew(
        Stream output,
        string formatName,
        Action<ArchiveWriteOptions>? configure = null,
        GeneralZipFormatRegistry? registry = null)
    {
        if (output == null) throw new ArgumentNullException(nameof(output));
        if (formatName == null) throw new ArgumentNullException(nameof(formatName));

        var options = new ArchiveWriteOptions();
        configure?.Invoke(options);

        var reg = registry ?? GeneralZipFormatRegistry.Default;
        var format = reg.FindByName(formatName)
                     ?? throw new UnsupportedFormatException($"Unregistered format: {formatName}");

        if (!format.Info.CanWrite)
        {
            throw new UnsupportedFormatException($"Format {format.Info.Name} does not support creating archives");
        }

        return OpenOnStreamCore(output, format, options);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 清理失败不遮蔽原始异常
        }
    }

    private static GeneralZipWriter OpenOnStreamCore(Stream stream, IArchiveFormat format, ArchiveWriteOptions options)
    {
        var effective = options.CloneForFormat();

        // 加密请求前置校验：格式规范本身没有加密字段（TAR/CPIO/GZ/BZ2/XZ/ZST/LZ4/BROTLI/ISO/CAB…）时，
        // 静默产出未加密归档是最危险的失败模式（用户以为已加密）。此处直接拒绝，而不是忽略选项。
        if (options.EncryptionAlgorithm != null || options.EncryptionProvider != null)
        {
            if (!format.Info.CanWriteEncrypted)
            {
                throw new UnsupportedFormatException(
                    $"Format {format.Info.Name} does not support encrypted archives: its specification has no encryption field. " +
                    "Use ZIP or 7z for encryption, or remove EncryptionAlgorithm/EncryptionProvider from the write options.");
            }
        }

        // 只给口令、不给算法同样属于静默失效：没有任何加密会被执行。
        // 例外：7z 这类"口令即加密"的格式（IPasswordOnlyEncryptionFormat）没有算法标识。
        if (options.EncryptionAlgorithm == null && options.EncryptionProvider == null && options.Password != null
            && format is not IPasswordOnlyEncryptionFormat)
        {
            throw new ArgumentException(
                "A password was supplied but no encryption algorithm was selected, so nothing would be encrypted. " +
                "Set EncryptionAlgorithm (for example \"SM4-GM\" or \"WinZipAES256\") or EncryptionProvider, or remove the password.",
                nameof(options));
        }

        effective.EncryptionProvider = options.ResolveProvider(GeneralZipEncryptionRegistry.Default);
        var inner = format.OpenWrite(stream, effective);
        return new GeneralZipWriter(inner, options);
    }

    // ---------- 实例 API ----------

    /// <summary>格式信息。</summary>
    public ArchiveFormatInfo Format => _inner.Info;

    private Stream? _ownsStream;

    public event EventHandler<EntryEventArgs>? EntryStarted;
    public event EventHandler<EntryProgressEventArgs>? EntryProgress;
    public event EventHandler<EntryEventArgs>? EntryCompleted;
    public event EventHandler<EntryFailedEventArgs>? EntryFailed;
    public event EventHandler<ArchiveProgress>? OverallProgress;

    /// <summary>添加文件。entryName 缺省为文件名。</summary>
    public void AddFile(string filePath, string? entryName = null)
    {
        using var content = OpenSourceFile(filePath, entryName, out var name, out var size, out var mtime);
        var meta = new ArchiveEntryMetadata
        {
            Size = size,
            LastWriteTime = mtime,
            UnixMode = ProbeUnixMode(filePath),
        };
        AddEntryCore(name, content, size, mtime, CancellationToken.None, meta);
    }

    /// <summary>异步添加文件。</summary>
    public async Task AddFileAsync(string filePath, string? entryName = null, CancellationToken cancellationToken = default)
    {
        using var content = OpenSourceFile(filePath, entryName, out var name, out var size, out var mtime);
        var meta = new ArchiveEntryMetadata
        {
            Size = size,
            LastWriteTime = mtime,
            UnixMode = ProbeUnixMode(filePath),
        };
        await AddEntryCoreAsync(name, content, size, mtime, cancellationToken, meta).ConfigureAwait(false);
    }

    /// <summary>
    /// 递归添加目录。子目录结构映射为条目前缀；目录本身以占位条目记录（格式支持时）。
    /// </summary>
    /// <param name="directoryPath">源目录。</param>
    /// <param name="entryPrefix">条目前缀（如 "data"）；null 为根。</param>
    /// <param name="filter">文件路径过滤器；null = 全部。</param>
    public void AddDirectory(string directoryPath, string? entryPrefix = null, Predicate<string>? filter = null)
        => AddDirectoryCore(directoryPath, entryPrefix, filter, async: false, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>异步递归添加目录。</summary>
    public Task AddDirectoryAsync(string directoryPath, string? entryPrefix = null, Predicate<string>? filter = null, CancellationToken cancellationToken = default)
        => AddDirectoryCore(directoryPath, entryPrefix, filter, async: true, cancellationToken);

    /// <summary>添加流内容为条目（size 已知时进度更准确）。</summary>
    public void AddStream(string entryName, Stream content, long? size = null, DateTimeOffset? lastWriteTime = null)
    {
        if (entryName == null) throw new ArgumentNullException(nameof(entryName));
        if (content == null) throw new ArgumentNullException(nameof(content));
        AddEntryCore(entryName, content, size, lastWriteTime, CancellationToken.None);
    }

    /// <summary>
    /// 添加流内容为条目（完整元数据版）：条目名/大小/时间戳/注释由 metadata 提供。
    /// 用于重打包等需要忠实保留原条目元数据的场景。
    /// </summary>
    public void AddStream(string entryName, Stream content, ArchiveEntryMetadata metadata)
    {
        if (entryName == null) throw new ArgumentNullException(nameof(entryName));
        if (content == null) throw new ArgumentNullException(nameof(content));
        if (metadata == null) throw new ArgumentNullException(nameof(metadata));

        var meta = metadata.Clone();
        meta.Size = meta.Size < 0 ? -1 : meta.Size;
        AddEntryCore(entryName, content, meta.Size >= 0 ? meta.Size : null, meta.LastWriteTime, CancellationToken.None, meta);
    }

    public Task AddStreamAsync(
        string entryName,
        Stream content,
        long? size = null,
        DateTimeOffset? lastWriteTime = null,
        CancellationToken cancellationToken = default)
    {
        if (entryName == null) throw new ArgumentNullException(nameof(entryName));
        if (content == null) throw new ArgumentNullException(nameof(content));
        return Task.Run(
            () => AddEntryCore(entryName, content, size, lastWriteTime, cancellationToken),
            cancellationToken);
    }

    internal Task AddStreamAsync(
        string entryName,
        Stream content,
        ArchiveEntryMetadata metadata,
        CancellationToken cancellationToken)
    {
        if (metadata == null) throw new ArgumentNullException(nameof(metadata));
        var meta = metadata.Clone();
        return Task.Run(
            () => AddEntryCore(entryName, content, meta.Size >= 0 ? meta.Size : null, meta.LastWriteTime, cancellationToken, meta),
            cancellationToken);
    }

    /// <summary>
    /// 写入一个目录占位条目（格式支持时；不支持目录概念的格式会忽略）。
    /// </summary>
    public void AddDirectoryEntry(string entryName, DateTimeOffset? lastWriteTime = null)
        => AddDirectoryEntry(entryName, new ArchiveEntryMetadata
        {
            LastWriteTime = lastWriteTime ?? _options.DefaultLastWriteTime ?? DateTimeOffset.Now,
        });

    internal void AddDirectoryEntry(string entryName, ArchiveEntryMetadata metadata)
    {
        if (entryName == null) throw new ArgumentNullException(nameof(entryName));
        if (metadata == null) throw new ArgumentNullException(nameof(metadata));
        _inner.AddDirectoryEntry(entryName, metadata);
    }

    /// <summary>
    /// 写入符号链接条目。格式需支持符号链接（ZIP / TAR 实现；其它格式抛 NotSupportedException）。
    /// </summary>
    /// <param name="entryName">条目名。</param>
    /// <param name="target">链接目标路径（原样写入归档，不做解析）。</param>
    /// <param name="lastWriteTime">时间戳。</param>
    public void AddSymlink(string entryName, string target, DateTimeOffset? lastWriteTime = null)
        => AddSymlink(entryName, target, new ArchiveEntryMetadata
        {
            LastWriteTime = lastWriteTime ?? _options.DefaultLastWriteTime ?? DateTimeOffset.Now,
        });

    internal void AddSymlink(string entryName, string target, ArchiveEntryMetadata metadata)
    {
        if (entryName == null) throw new ArgumentNullException(nameof(entryName));
        if (target == null) throw new ArgumentNullException(nameof(target));
        if (metadata == null) throw new ArgumentNullException(nameof(metadata));

        if (_inner is not IArchiveSymlinkWriter symlinkWriter)
        {
            throw new NotSupportedException($"Format {_inner.Info.Name} does not support symbolic link entries");
        }

        symlinkWriter.AddSymlink(entryName, target, metadata);
    }

    /// <summary>完成归档（写中央目录/索引）。Dispose 未 Finish 时会自动调用。</summary>
    public void Finish(CancellationToken cancellationToken = default)
    {
        if (_finished) return;
        _finished = true;
        _progress.SwitchPhase(ArchivePhase.Finalizing);
        _inner.Finish(cancellationToken);
        if (_ownsStream is global::GeneralZip.Internal.VolumeSplitStream split)
        {
            split.Complete();
        }
        _progress.Finalize();
    }

    /// <summary>异步完成归档。</summary>
    public async Task FinishAsync(CancellationToken cancellationToken = default)
    {
        if (_finished) return;
        _finished = true;
        _progress.SwitchPhase(ArchivePhase.Finalizing);
        await _inner.FinishAsync(cancellationToken).ConfigureAwait(false);
        if (_ownsStream is global::GeneralZip.Internal.VolumeSplitStream split)
        {
            split.Complete();
        }
        _progress.Finalize();
    }

    // ---------- 内部 ----------

    private static FileStream OpenSourceFile(string filePath, string? entryName, out string name, out long size, out DateTimeOffset? mtime)
    {
        if (filePath == null) throw new ArgumentNullException(nameof(filePath));
        if (!File.Exists(filePath)) throw new FileNotFoundException("Source file does not exist", filePath);

        var fi = new FileInfo(filePath);
        name = EntryPathResolver.NormalizeEntryName(entryName ?? fi.Name);
        size = fi.Length;
        mtime = fi.LastWriteTimeUtc;
        return new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
    }

    /// <summary>Unix 平台读取源文件的权限位（AddFile 时随条目写入）；Windows/失败返回 null。</summary>
    private static uint? ProbeUnixMode(string filePath)
    {
#if NET8_0_OR_GREATER
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return null;
        }

        try
        {
            var mode = File.GetUnixFileMode(filePath);
            var bits = (uint)mode & 0xFFFu;
            // 文件类型位：目录/文件按源路径判断（AddFile 只走常规文件）
            return 0x8000u | bits; // S_IFREG
        }
        catch (Exception)
        {
            return null;
        }
#else
        _ = filePath;
        return null;
#endif
    }

    private async Task AddDirectoryCore(string directoryPath, string? entryPrefix, Predicate<string>? filter, bool async, CancellationToken ct)
    {
        if (directoryPath == null) throw new ArgumentNullException(nameof(directoryPath));
        if (!Directory.Exists(directoryPath)) throw new DirectoryNotFoundException($"Source directory does not exist: {directoryPath}");

        var root = Path.GetFullPath(directoryPath);
        var prefix = entryPrefix == null ? string.Empty : EntryPathResolver.NormalizeEntryName(entryPrefix).TrimEnd('/');
        if (prefix.Length > 0) prefix += "/";

        foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetFullPath(dir).Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var entryDirName = prefix + EntryPathResolver.NormalizeEntryName(rel) + "/";
            _inner.AddDirectoryEntry(entryDirName, new ArchiveEntryMetadata { LastWriteTime = Directory.GetLastWriteTimeUtc(dir) });
        }

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            if (filter != null && !filter(file)) continue;

            var rel = Path.GetFullPath(file).Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var entryName = prefix + EntryPathResolver.NormalizeEntryName(rel);
            if (async)
            {
                await AddFileAsync(file, entryName, ct).ConfigureAwait(false);
            }
            else
            {
                AddFile(file, entryName);
            }
        }
    }

    private void AddEntryCore(string entryName, Stream content, long? size, DateTimeOffset? mtime, CancellationToken ct, ArchiveEntryMetadata? metadata = null)
    {
        var meta = metadata ?? new ArchiveEntryMetadata
        {
            Size = size ?? -1,
            LastWriteTime = mtime ?? _options.DefaultLastWriteTime ?? DateTimeOffset.Now,
        };

        var relay = new Relay(this, entryName, size);
        RaiseEntryStarted(entryName, size);
        _progress.BeginEntry(entryName, size);
        _entriesStarted++;

        try
        {
            using var counted = new CountingStream(content, relay);
            _inner.AddEntry(entryName, counted, meta, ct);
            RaiseEntryCompleted(entryName);
            _progress.CompleteEntry(relay.Bytes);
        }
        catch (Exception ex)
        {
            RaiseEntryFailed(entryName, ex);
            throw;
        }
    }

    private async Task AddEntryCoreAsync(string entryName, Stream content, long? size, DateTimeOffset? mtime, CancellationToken ct, ArchiveEntryMetadata? metadata = null)
    {
        var meta = metadata ?? new ArchiveEntryMetadata
        {
            Size = size ?? -1,
            LastWriteTime = mtime ?? _options.DefaultLastWriteTime ?? DateTimeOffset.Now,
        };

        var relay = new Relay(this, entryName, size);
        RaiseEntryStarted(entryName, size);
        _progress.BeginEntry(entryName, size);
        _entriesStarted++;

        try
        {
            using var counted = new CountingStream(content, relay);
            // 格式层 AddEntry 当前为同步管道（缓冲复制）；此处让出线程以保持异步签名语义
            await Task.Run(() => _inner.AddEntry(entryName, counted, meta, ct), ct).ConfigureAwait(false);
            RaiseEntryCompleted(entryName);
            _progress.CompleteEntry(relay.Bytes);
        }
        catch (Exception ex)
        {
            RaiseEntryFailed(entryName, ex);
            throw;
        }
    }

    private void RaiseEntryStarted(string name, long? size) =>
        EntryStarted?.Invoke(this, new EntryEventArgs(new EntryView(name, size)));

    private void RaiseEntryCompleted(string name) =>
        EntryCompleted?.Invoke(this, new EntryEventArgs(new EntryView(name, null)));

    private void RaiseEntryFailed(string name, Exception ex) =>
        EntryFailed?.Invoke(this, new EntryFailedEventArgs(new EntryView(name, null), ex));

    /// <summary>写入侧的轻量条目视图（源文件尚未进入归档，仅有名称与大小）。</summary>
    private sealed class EntryView : IArchiveEntry
    {
        public EntryView(string fullName, long? size)
        {
            FullName = fullName;
            Size = size ?? -1;
        }

        public string FullName { get; }
        public string Name
        {
            get
            {
                var idx = FullName.LastIndexOf('/');
                return idx >= 0 ? FullName.Substring(idx + 1) : FullName;
            }
        }

        public long Size { get; }
        public long CompressedSize => -1;
        public DateTimeOffset? LastWriteTime => null;
        public bool IsDirectory => FullName.EndsWith("/", StringComparison.Ordinal);
        public bool IsEncrypted => false;
        public string? EncryptionAlgorithm => null;
        public uint? Crc32 => null;
        public string? Comment => null;
    }

    private sealed class Relay
    {
        private readonly GeneralZipWriter _owner;
        private readonly string _name;
        private readonly long? _size;
        private long _lastEventBytes;

        public Relay(GeneralZipWriter owner, string name, long? size)
        {
            _owner = owner;
            _name = name;
            _size = size;
        }

        public long Bytes { get; private set; }

        public void Report(long delta)
        {
            if (delta <= 0) return;
            Bytes += delta;
            _owner._progress.ReportEntryBytes(delta);
            if (Bytes - _lastEventBytes >= 65536)
            {
                _lastEventBytes = Bytes;
                _owner.EntryProgress?.Invoke(_owner, new EntryProgressEventArgs(
                    new EntryView(_name, _size), Bytes, _size));
            }
        }
    }

    private sealed class CountingStream : Stream
    {
        private readonly Stream _inner;
        private readonly Relay _relay;

        public CountingStream(Stream inner, Relay relay)
        {
            _inner = inner;
            _relay = relay;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = _inner.Read(buffer, offset, count);
            if (n > 0) _relay.Report(n);
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public void Dispose()
    {
        if (!_finished)
        {
            try
            {
                Finish(CancellationToken.None);
            }
            catch
            {
                // Dispose 内自动收尾失败不吞掉用户显式 Finish 的异常路径；此处保持静默以不遮蔽主异常
            }
        }

        _inner.Dispose();
        _ownsStream?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_finished)
        {
            try
            {
                await FinishAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // 同步 Dispose 的理由
            }
        }

        _inner.Dispose();
        _ownsStream?.Dispose();
    }
}
