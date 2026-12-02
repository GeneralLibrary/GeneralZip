using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using GeneralZip;
using GeneralZip.Abstractions;

namespace GeneralZip.Native;

/// <summary>
/// 7z 格式提供者（经 Rust 原生核心）。读写均支持；加密为 7z 标准 AES-256。
/// </summary>
public sealed class SevenZipNativeFormat : IArchiveFormat, IPasswordOnlyEncryptionFormat
{
    internal SevenZipNativeFormat() { }

    public ArchiveFormatInfo Info { get; } = new(
        "7Z",
        new[] { ".7z" },
        FormatCapabilities.Read | FormatCapabilities.Write | FormatCapabilities.EncryptedRead |
        FormatCapabilities.EncryptedWrite | FormatCapabilities.SeekableRead,
        "7z (Rust native core: LZMA2 + AES-256)");

    public bool MatchesSignature(Stream stream)
    {
        long restore = -1;
        if (stream.CanSeek) restore = stream.Position;
        try
        {
            var arr = new byte[6];
            var total = 0;
            while (total < 6)
            {
                var n = stream.Read(arr, total, 6 - total);
                if (n <= 0) break;
                total += n;
            }

            return total >= 6
                && arr[0] == 0x37 && arr[1] == 0x7A && arr[2] == 0xBC
                && arr[3] == 0xAF && arr[4] == 0x27 && arr[5] == 0x1C;
        }
        finally
        {
            if (restore >= 0) stream.Position = restore;
        }
    }

    public bool MatchesExtension(string extension) =>
        extension.Equals(".7z", StringComparison.OrdinalIgnoreCase);

    public IArchiveReader OpenRead(Stream stream, ArchiveOpenOptions options)
    {
        NativeCoreLoader.EnsureLoaded();
        return new SevenZipNativeReader(stream, options);
    }

    public IArchiveWriter OpenWrite(Stream stream, ArchiveWriteOptions options)
    {
        NativeCoreLoader.EnsureLoaded();
        return new SevenZipNativeWriter(stream, options);
    }
}

/// <summary>7z 读取器：列表经 gzp_7z_list_json；条目解压经拉式 FFI 直接流式读取（无临时文件）。</summary>
internal sealed class SevenZipNativeReader : IArchiveReader
{
    private readonly Stream _stream;
    private readonly ArchiveOpenOptions _options;
    private readonly string? _tempPath;
    private List<NativeEntryView>? _entries;

    public SevenZipNativeReader(Stream stream, ArchiveOpenOptions options)
    {
        _stream = stream;
        _options = options;
        _tempPath = ResolveTempSourcePath(stream);
        if (_tempPath == null)
        {
            throw new NotSupportedException("7z reading requires a seekable stream or a file-path source (the native core opens archives by path)");
        }
    }

    public ArchiveFormatInfo Format { get; } = new(
        "7Z", new[] { ".7z" },
        FormatCapabilities.Read | FormatCapabilities.EncryptedRead | FormatCapabilities.SeekableRead,
        "7z (native core)");

    public IReadOnlyList<IArchiveEntry> Entries => EnsureEntries();

    public bool IsEncrypted { get; private set; }

    private List<NativeEntryView> EnsureEntries()
    {
        if (_entries != null) return _entries;

        var password = PasswordResolver.Resolve(_options, null);
        var json = NativeCall.ListJson(rar: false, _tempPath!, password);
        _entries = NativeEntryView.Parse(json);
        IsEncrypted = false; // 内容级加密在解压时才暴露；头加密会在列表阶段失败并被上层处理
        return _entries;
    }

    internal static string ListJson(string path, byte[]? password)
    {
        return NativeCall.ListJson(rar: false, path, password);
    }

    public Stream OpenEntryStream(IArchiveEntry entry)
    {
        if (entry is not NativeEntryView view || !TryIndexOf(entry, out var index))
        {
            throw new ArgumentException("Entry does not belong to this archive", nameof(entry));
        }

        var password = PasswordResolver.Resolve(_options, entry.FullName);
        var passwordLength = password != null ? (uint)(password.Length - 1) : 0;

        var status = GzpNative.gzp_7z_entry_open(
            GzpNative.Utf8Z(_tempPath!), password, passwordLength, (ulong)index, out var handle);

        if (status != GzpNative.GzpOk)
        {
            throw NativeCall.ToException(status, "7z entry extraction failed", entry.FullName);
        }

        return new SevenZipNativeEntryStream(handle, entry.FullName);
    }

    public void CopyEntryTo(IArchiveEntry entry, Stream destination, CancellationToken cancellationToken)
    {
        using var source = OpenEntryStream(entry);
        var buffer = new byte[81920];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            destination.Write(buffer, 0, read);
        }
    }

    private bool TryIndexOf(IArchiveEntry entry, out long index)
    {
        var entries = EnsureEntries();
        for (var i = 0; i < entries.Count; i++)
        {
            if (ReferenceEquals(entries[i], entry))
            {
                index = i;
                return true;
            }
        }

        index = -1;
        return false;
    }

    private static string? ResolveTempSourcePath(Stream stream)
    {
        if (stream is FileStream fs)
        {
            return fs.Name;
        }

        // 非文件流：落到临时文件（按路径打开的 FFI 设计所致；v1 的取舍）
        var temp = Path.Combine(Path.GetTempPath(), $"gzp-{Guid.NewGuid():N}.7z");
        try
        {
            using (var target = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                if (stream.CanSeek) stream.Position = 0;
                stream.CopyTo(target, 65536);
            }

            return temp;
        }
        catch
        {
            TryDelete(temp);
            return null;
        }
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* 清理失败忽略 */ }
    }

    public void Dispose()
    {
        if (_tempPath != null && _tempPath.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
        {
            // 文件流来源不删；临时拷贝来源删除
            if (!(_stream is FileStream))
            {
                TryDelete(_tempPath);
            }
        }
    }
}

/// <summary>
/// 7z 条目只读流：底层为 Rust 拉式句柄，按需解压，不落任何临时文件。
/// 不支持 Seek；Dispose 关闭句柄并等待解码线程退出（可安全早于 EOF）。
/// </summary>
internal sealed class SevenZipNativeEntryStream : Stream
{
    private const int BufferSize = 65536;

    private IntPtr _handle;
    private IntPtr _buffer;
    private readonly string _entryName;
    private bool _disposed;

    public SevenZipNativeEntryStream(IntPtr handle, string entryName)
    {
        _handle = handle;
        _entryName = entryName;
        _buffer = Marshal.AllocHGlobal(BufferSize);
    }

    public override bool CanRead => !_disposed;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (buffer == null) throw new ArgumentNullException(nameof(buffer));
        if (offset < 0 || count < 0 || offset + count > buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        if (_disposed) throw new ObjectDisposedException(nameof(SevenZipNativeEntryStream));
        if (count == 0) return 0;

        var want = (uint)Math.Min(count, BufferSize);
        var status = GzpNative.gzp_7z_entry_read(_handle, _buffer, want, out var read);
        if (status != GzpNative.GzpOk)
        {
            throw NativeCall.ToException(status, "7z entry read failed", _entryName);
        }

        if (read > 0)
        {
            Marshal.Copy(_buffer, buffer, offset, (int)read);
        }

        return (int)read;
    }

    public override void Flush()
    {
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            var handle = _handle;
            _handle = IntPtr.Zero;
            if (handle != IntPtr.Zero)
            {
                GzpNative.gzp_7z_entry_close(handle);
            }

            if (_buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_buffer);
                _buffer = IntPtr.Zero;
            }
        }

        base.Dispose(disposing);
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// 7z 写入器：条目经原生写入器生命周期增量编码（Rust 直接经回调拉取 C# 源流），
/// 不再建立逐条目镜像暂存目录；成品先落单个临时 .7z（sevenz-rust2 需要可寻址目标），
/// Finish 时回拷到调用方输出流。
/// </summary>
internal sealed class SevenZipNativeWriter : IArchiveWriter
{
    private static readonly GzpNative.Gzp7zReadCallback EntryReadCallback = OnEntryRead;
    private static readonly DateTimeOffset UnixEpoch = new(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly Stream _output;
    private readonly ArchiveWriteOptions _options;
    private readonly string _tempPath;
    private readonly HashSet<string> _entryNames = new(StringComparer.Ordinal);
    private IntPtr _handle;
    private long _entryCount;
    private bool _finished;
    private bool _failed;

    public SevenZipNativeWriter(Stream output, ArchiveWriteOptions options)
    {
        _output = output;
        _options = options;
        _tempPath = Path.Combine(Path.GetTempPath(), $"gzp-7z-{Guid.NewGuid():N}.tmp");

        var password = GzpNative.PasswordBytes(options.Password);
        var status = GzpNative.gzp_7z_writer_open(
            GzpNative.Utf8Z(_tempPath), password, password != null ? (uint)(password.Length - 1) : 0,
            options.EncryptSevenZipHeader ? 1 : 0, out _handle);

        if (status != GzpNative.GzpOk)
        {
            _handle = IntPtr.Zero;
            TryDelete(_tempPath);
            throw NativeCall.ToException(status, "7z writer creation failed");
        }
    }

    public ArchiveFormatInfo Info { get; } = new(
        "7Z", new[] { ".7z" },
        FormatCapabilities.Write | FormatCapabilities.EncryptedWrite | FormatCapabilities.SeekableRead,
        "7z (native core)");

    public ArchiveWriteOptions Options => _options;

    public void AddDirectoryEntry(string entryName, ArchiveEntryMetadata metadata)
    {
        var name = Normalize(entryName).TrimEnd('/') + "/";
        AddParentDirectories(name);
        EnsureDirectoryEntry(name, ToUnixSeconds(metadata.LastWriteTime));
    }

    public void AddEntry(string entryName, Stream content, ArchiveEntryMetadata metadata, CancellationToken cancellationToken)
    {
        if (content == null) throw new ArgumentNullException(nameof(content));
        cancellationToken.ThrowIfCancellationRequested();
        EnsureOpen();

        var name = Normalize(entryName);
        if (name.EndsWith("/", StringComparison.Ordinal))
        {
            AddDirectoryEntry(name, metadata);
            return;
        }

        AddParentDirectories(name);

        var mtime = ToUnixSeconds(metadata.LastWriteTime);
        var context = new EntryReadContext(content, cancellationToken);
        var gcHandle = GCHandle.Alloc(context);
        try
        {
            var status = GzpNative.gzp_7z_writer_add(
                _handle, GzpNative.Utf8Z(name), 0, mtime.unixSeconds, mtime.hasValue ? 1 : 0,
                EntryReadCallback, GCHandle.ToIntPtr(gcHandle));

            if (context.Error != null)
            {
                _failed = true;
                ExceptionDispatchInfo.Capture(context.Error).Throw();
            }

            if (status != GzpNative.GzpOk)
            {
                _failed = true;
                throw NativeCall.ToException(status, $"7z entry write failed: {name}", name);
            }

            _entryCount++;
            _entryNames.Add(name);
        }
        finally
        {
            gcHandle.Free();
        }
    }

    public void Finish(CancellationToken cancellationToken)
    {
        if (_finished) return;
        _finished = true;

        if (_failed)
        {
            CloseHandle();
            TryDelete(_tempPath);
            throw new ArchiveException("7z writer is in a failed state; the archive was discarded");
        }

        if (_entryCount == 0)
        {
            CloseHandle();
            TryDelete(_tempPath);
            throw new InvalidOperationException("A 7z archive requires at least one entry");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var status = GzpNative.gzp_7z_writer_finish(_handle);
        CloseHandle();

        if (status != GzpNative.GzpOk)
        {
            TryDelete(_tempPath);
            throw NativeCall.ToException(status, "7z compression failed");
        }

        try
        {
            if (_output.CanSeek)
            {
                _output.Position = 0;
            }

            using (var produced = File.OpenRead(_tempPath))
            {
                produced.CopyTo(_output, 65536);
                if (_output.CanSeek)
                {
                    _output.SetLength(produced.Length);
                }
            }

            _output.Flush();
        }
        finally
        {
            TryDelete(_tempPath);
        }
    }

    public Task FinishAsync(CancellationToken cancellationToken)
    {
        Finish(cancellationToken);
        return Task.CompletedTask;
    }

    /// <summary>补齐缺失的父目录占位条目（与旧镜像暂存目录经核心展开得到的结果一致）。</summary>
    private void AddParentDirectories(string normalizedName)
    {
        var trimmed = normalizedName.TrimEnd('/');
        if (trimmed.Length == 0) return;

        var parts = trimmed.Split('/');
        var prefix = string.Empty;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            prefix += parts[i] + "/";
            EnsureDirectoryEntry(prefix, ToUnixSeconds(DateTimeOffset.Now));
        }
    }

    private void EnsureDirectoryEntry(string name, (long unixSeconds, bool hasValue) mtime)
    {
        if (_entryNames.Contains(name)) return;
        EnsureOpen();

        var status = GzpNative.gzp_7z_writer_add(
            _handle, GzpNative.Utf8Z(name), 1, mtime.unixSeconds, mtime.hasValue ? 1 : 0, null, IntPtr.Zero);

        if (status != GzpNative.GzpOk)
        {
            _failed = true;
            throw NativeCall.ToException(status, $"7z directory entry write failed: {name}", name);
        }

        _entryCount++;
        _entryNames.Add(name);
    }

    private void EnsureOpen()
    {
        if (_handle == IntPtr.Zero)
        {
            throw new ObjectDisposedException(nameof(SevenZipNativeWriter));
        }

        if (_failed)
        {
            throw new ArchiveException("7z writer is in a failed state; the archive was discarded");
        }
    }

    private void CloseHandle()
    {
        var handle = _handle;
        _handle = IntPtr.Zero;
        if (handle != IntPtr.Zero)
        {
            GzpNative.gzp_7z_writer_close(handle);
        }
    }

    private static (long unixSeconds, bool hasValue) ToUnixSeconds(DateTimeOffset? value)
    {
        if (value == null) return (0, false);
        var seconds = (long)Math.Floor((value.Value.ToUniversalTime() - UnixEpoch).TotalSeconds);
        return (seconds, true);
    }

    private static string Normalize(string name)
    {
        var n = name.Replace('\\', '/').TrimStart('/');
        while (n.Contains("//")) n = n.Replace("//", "/");
        if (n.Length == 0) throw new ArgumentException("Entry name is empty");
        return n;
    }

    private static int OnEntryRead(IntPtr buffer, uint capacity, IntPtr userData)
    {
        var context = (EntryReadContext?)GCHandle.FromIntPtr(userData).Target;
        if (context == null) return -1;

        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var want = (int)Math.Min(capacity, (uint)context.Buffer.Length);
            var read = context.Content.Read(context.Buffer, 0, want);
            if (read > 0)
            {
                Marshal.Copy(context.Buffer, 0, buffer, read);
            }

            return read;
        }
        catch (Exception ex)
        {
            context.Error ??= ex;
            return -1;
        }
    }

    private sealed class EntryReadContext
    {
        public EntryReadContext(Stream content, CancellationToken cancellationToken)
        {
            Content = content;
            CancellationToken = cancellationToken;
            Buffer = new byte[65536];
        }

        public Stream Content { get; }

        public CancellationToken CancellationToken { get; }

        public byte[] Buffer { get; }

        public Exception? Error { get; set; }
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* 清理失败忽略 */ }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return default;
    }

    public void Dispose()
    {
        CloseHandle();
        TryDelete(_tempPath);
    }
}
