using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using GeneralZip;
using GeneralZip.Abstractions;

namespace GeneralZip.Formats.Codecs;

/// <summary>
/// 原生编解码路由辅助：单文件编解码格式（BZ2/XZ/ZSTD/LZ4/BROTLI）与 ZIP 扩展压缩方法
/// 经 Rust 原生核心的流式回调接口实现（零临时文件转码）；核心缺失时抛出带部署指引的异常。
/// </summary>
internal static class NativeCodecRouter
{
    public static void EnsureCore()
    {
        // 通过桥接委托间接访问原生核心，保持编解码实现与 P/Invoke 细节的边界：
        // NativeBridge 的实现由隐式引导注入（Default 注册表装配时自动调用 Bootstrap）。
        if (!NativeBridgeProbe.IsAvailableSafe())
        {
            // 兜底：默认注册表未被触碰时（自定义注册表场景）桥接尚未注入，显式拉起一次。
            global::GeneralZip.Native.GeneralZipNative.EnsureBridge();
            if (!NativeBridgeProbe.IsAvailableSafe())
            {
                throw new NativeCoreMissingException(
                    "This codec format requires the Rust native core (generalzip_native), which was not found next to the application. " +
                    "Place generalzip_native.dll/.so/.dylib in the app directory or under runtimes/<RID>/native/, " +
                    "or re-save the archive as ZIP/TAR.GZ or another pure-managed format.");
            }
        }
    }

    internal static bool IsCoreAvailable()
    {
        global::GeneralZip.Native.GeneralZipNative.EnsureBridge();
        return NativeBridgeProbe.IsAvailableSafe();
    }

    internal static void Compress(string codec, string source, string destination)
    {
        var handler = NativeBridge.Compress;
        if (handler == null || !handler(codec, source, destination))
        {
            throw new NativeCoreMissingException(
                $"The native core does not support {codec} encoding or is not loaded. Place generalzip_native.dll/.so/.dylib next to the app or under runtimes/<RID>/native/.");
        }
    }

    internal static void Decompress(string codec, string source, string destination)
    {
        var handler = NativeBridge.Decompress;
        if (handler == null || !handler(codec, source, destination))
        {
            throw new NativeCoreMissingException(
                $"The native core does not support {codec} decoding or is not loaded. Place generalzip_native.dll/.so/.dylib next to the app or under runtimes/<RID>/native/.");
        }
    }

    // ---------- 流式（回调推拉）路径 ----------

    /// <summary>回调共享上下文：源/目标流 + 取消 + 异常传递。</summary>
    private sealed class TranscodeContext
    {
        public TranscodeContext(Stream source, Stream destination, CancellationToken cancellationToken, Action<long>? progress)
        {
            Source = source;
            Destination = destination;
            CancellationToken = cancellationToken;
            Progress = progress;
            Buffer = new byte[65536];
        }

        public Stream Source { get; }
        public Stream Destination { get; }
        public CancellationToken CancellationToken { get; }
        public Action<long>? Progress { get; }
        public byte[] Buffer { get; }
        public Exception? Error { get; set; }
    }

    /// <summary>流式压缩：Rust 经回调拉明文、推密文。level 0 = 编解码器默认。</summary>
    internal static void CompressStream(Stream source, Stream destination, string codec, int level, CancellationToken cancellationToken, Action<long>? progress = null)
    {
        EnsureCore();
        RunTranscode(codec, compress: true, source, destination, (uint)level, progress, cancellationToken);
    }

    /// <summary>流式解压：Rust 经回调拉密文、推明文。</summary>
    internal static void DecompressStream(Stream source, Stream destination, string codec, CancellationToken cancellationToken, Action<long>? progress = null)
    {
        EnsureCore();
        RunTranscode(codec, compress: false, source, destination, 0, progress, cancellationToken);
    }

    private static void RunTranscode(string codec, bool compress, Stream source, Stream destination, uint level, Action<long>? progress, CancellationToken cancellationToken)
    {
        var context = new TranscodeContext(source, destination, cancellationToken, progress);
        var handle = GCHandle.Alloc(context);
        try
        {
            global::GeneralZip.Native.GzpNative.GzpCodecReadCallback readCb = OnReadCallback;
            global::GeneralZip.Native.GzpNative.GzpCodecWriteCallback writeCb = OnWriteCallback;

            var status = compress
                ? global::GeneralZip.Native.GzpNative.gzp_codec_crun(codec, level, readCb, writeCb, GCHandle.ToIntPtr(handle))
                : global::GeneralZip.Native.GzpNative.gzp_codec_drun(codec, readCb, writeCb, GCHandle.ToIntPtr(handle));

            if (context.Error != null)
            {
                // 回调里捕获的异常（含 OperationCanceledException）优先透传；
                // 经 EDI 重抛以保留回调内的原始堆栈（裸 throw ex 会重置堆栈）
                ExceptionDispatchInfo.Capture(context.Error).Throw();
            }

            if (status != global::GeneralZip.Native.GzpNative.GzpOk)
            {
                var lastError = global::GeneralZip.Native.GzpNative.LastError();
                throw global::GeneralZip.Native.NativeCall.ToException(
                    status,
                    $"Native codec stream failed ({codec}, {(compress ? "compress" : "decompress")}): {lastError}");
            }
        }
        finally
        {
            handle.Free();
        }
    }

    private static int OnReadCallback(IntPtr buffer, uint capacity, IntPtr userData)
    {
        var context = (TranscodeContext?)GCHandle.FromIntPtr(userData).Target;
        if (context == null)
        {
            return -1;
        }

        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var want = (int)Math.Min(capacity, (uint)context.Buffer.Length);
            var read = context.Source.Read(context.Buffer, 0, want);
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

    private static int OnWriteCallback(IntPtr buffer, uint length, IntPtr userData)
    {
        var context = (TranscodeContext?)GCHandle.FromIntPtr(userData).Target;
        if (context == null)
        {
            return -1;
        }

        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            // Rust 侧单次 write 可能超过固定缓冲（如编码器整块输出），按长度循环消费
            var remaining = (int)length;
            var offset = 0;
            while (remaining > 0)
            {
                var chunk = Math.Min(remaining, context.Buffer.Length);
                Marshal.Copy(IntPtr.Add(buffer, offset), context.Buffer, 0, chunk);
                context.Destination.Write(context.Buffer, 0, chunk);
                context.Progress?.Invoke(chunk);
                remaining -= chunk;
                offset += chunk;
            }

            return 0;
        }
        catch (Exception ex)
        {
            context.Error ??= ex;
            return -1;
        }
    }
}

/// <summary>
/// 原生核心桥接点：隐式引导（GeneralZipNative.Bootstrap）注入实现。
/// 核心包经此间接使用原生能力，保持"核心零 P/Invoke"的架构边界。
/// </summary>
public static class NativeBridge
{
    /// <summary>原生核心是否已加载。隐式引导注入。</summary>
    public static Func<bool>? IsAvailable { get; set; }

    /// <summary>整文件编解码：codec ∈ {bzip2, xz, zstd, lz4}。返回是否成功（false = 不支持该 codec）。</summary>
    public static Func<string, string, string, bool>? Compress { get; set; }

    /// <summary>整文件解码。返回是否成功。</summary>
    public static Func<string, string, string, bool>? Decompress { get; set; }
}

/// <summary>原生核心可用性（桥接未注入时视为不可用）。</summary>
public static class NativeBridgeProbe
{
    public static bool IsAvailableSafe() => NativeBridge.IsAvailable?.Invoke() ?? false;
}

/// <summary>
/// 多 member gzip 解压流。GZipStream 在第一个 member 结束即停止读取，而
/// <c>cat a.gz b.gz</c> 拼接的多 member .gz 是 gzip 规范定义的合法形态；
/// 本流在每个 member 结束后检查源流是否仍有 gzip 头并继续解码。
/// member 间 CRC/长度校验仍由 GZipStream 逐 member 执行；member 间出现
/// 非 gzip 数据时与 gzip(1) 行为一致——忽略尾随内容并按流结束处理。
/// 恒为不可寻址流：.NET 解压模式的 GZipStream 本身不支持寻址（CanSeek=false，
/// 与底层流是否可寻址无关），本流与该平台行为保持一致；条目大小按 -1 报告。
/// </summary>
internal sealed class MultiMemberGZipStream : Stream
{
    private readonly Stream _input;
    private System.IO.Compression.GZipStream? _member;

    public MultiMemberGZipStream(Stream source)
    {
#if NET8_0_OR_GREATER
        _input = source ?? throw new ArgumentNullException(nameof(source));
#else
        _input = new SingleByteReadStream(source ?? throw new ArgumentNullException(nameof(source)));
#endif
        _member = new System.IO.Compression.GZipStream(
            _input, System.IO.Compression.CompressionMode.Decompress, leaveOpen: true);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count == 0)
        {
            _ = _member?.Read(buffer, offset, count);
            return 0;
        }

        while (_member != null)
        {
            var n = _member.Read(buffer, offset, count);
            if (n > 0) return n;

            // 当前 member 结束（CRC/长度已由 GZipStream 校验）：探测下一个 member 头
            var b0 = _input.ReadByte();
            var b1 = b0 >= 0 ? _input.ReadByte() : -1;
            if (b0 == 0x1F && b1 == 0x8B)
            {
                // 已消费的两个头字节需回放给新 member 的 GZipStream
                _member.Dispose();
                _member = new System.IO.Compression.GZipStream(
                    new TwoBytePrefixStream(_input, (byte)b0, (byte)b1),
                    System.IO.Compression.CompressionMode.Decompress, leaveOpen: false);
                continue;
            }

            // 流真正结束：保留 member（其 Read 持续返回 0），不销毁——
            // 以免 CanSeek/Position 随 EOF 失效而改变既有寻址语义
            return 0;
        }

        return 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _member?.Dispose();
            _member = null;
        }

        base.Dispose(disposing);
    }

    private sealed class SingleByteReadStream : Stream
    {
        private readonly Stream _inner;

        public SingleByteReadStream(Stream inner) => _inner = inner;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
            => count == 0 ? 0 : _inner.Read(buffer, offset, 1);

        protected override void Dispose(bool disposing) => base.Dispose(disposing);
    }

    /// <summary>先回放两个前缀字节再透传源流的只读包装（Dispose 不关闭源流）。</summary>
    private sealed class TwoBytePrefixStream : Stream
    {
        private readonly Stream _inner;
        private readonly byte[] _prefix;
        private int _prefixPos;

        public TwoBytePrefixStream(Stream inner, byte first, byte second)
        {
            _inner = inner;
            _prefix = new[] { first, second };
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count <= 0) return 0;

            var total = 0;
            while (_prefixPos < _prefix.Length && total < count)
            {
                buffer[offset + total++] = _prefix[_prefixPos++];
            }

            if (total >= count) return total;

            var n = _inner.Read(buffer, offset + total, count - total);
            return total + (n > 0 ? n : 0);
        }

        protected override void Dispose(bool disposing)
        {
            // 源流所有权归 MultiMemberGZipStream 的调用方，此处不关闭
            base.Dispose(disposing);
        }
    }
}

/// <summary>gzip 单文件格式（.gz）。读/写使用 .NET 内置 GZipStream（微软官方，零第三方依赖）。</summary>
public sealed class GZipFormat : SingleFileCodecFormat
{
    public GZipFormat()
        : base("GZIP", new[] { ".gz", ".gzip" }, "gzip single-file compression", supportsWrite: true)
    {
    }

    protected override Stream OpenDecompress(Stream source) => new MultiMemberGZipStream(source);

    protected override Stream OpenCompress(Stream destination) =>
        new System.IO.Compression.GZipStream(destination, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true);

    protected override Stream OpenCompress(Stream destination, CompressionLevelChoice level) =>
        new System.IO.Compression.GZipStream(destination, MapLevel(level), leaveOpen: true);

    private static System.IO.Compression.CompressionLevel MapLevel(CompressionLevelChoice level) => level switch
    {
        CompressionLevelChoice.NoCompression => System.IO.Compression.CompressionLevel.NoCompression,
        CompressionLevelChoice.Fastest => System.IO.Compression.CompressionLevel.Fastest,
#if NET8_0_OR_GREATER
        CompressionLevelChoice.SmallestSize => System.IO.Compression.CompressionLevel.SmallestSize,
#endif
        _ => System.IO.Compression.CompressionLevel.Optimal,
    };

    protected override bool MatchesPrefix(byte[] prefix, int length)
        => length >= 2 && prefix[0] == 0x1F && prefix[1] == 0x8B;

    protected override string? NativeCodecId => null;
}

/// <summary>
/// bzip2 单文件格式（.bz2）。编解码经 Rust 原生核心（libbz2-rs 纯 Rust 实现）；核心缺失时不可用。
/// </summary>
public sealed class BZip2Format : SingleFileCodecFormat
{
    public BZip2Format()
        : base("BZIP2", new[] { ".bz2", ".bzip2" }, "bzip2 single-file compression (native core)", supportsWrite: true)
    {
    }

    protected override Stream OpenDecompress(Stream source) => WrapWithNative("bzip2", source, decompress: true);

    protected override Stream OpenCompress(Stream destination) => WrapWithNative("bzip2", destination, decompress: false);

    protected override bool MatchesPrefix(byte[] prefix, int length)
        => length >= 3 && prefix[0] == (byte)'B' && prefix[1] == (byte)'Z' && prefix[2] == (byte)'h';

    protected override string? NativeCodecId => "bzip2";

    /// <summary>供 TAR.BZ2 包装：解压为临时解码流；压缩为缓冲编码流（Dispose 时落盘）。</summary>
    internal static Stream WrapWithNative(string codec, Stream stream, bool decompress, int level = 0)
        => NativeCodecStreams.Wrap(codec, stream, decompress, level);
}

/// <summary>
/// xz 单文件格式（.xz）。编解码经 Rust 原生核心（LZMA2）；核心缺失时不可用。
/// </summary>
public sealed class XzFormat : SingleFileCodecFormat
{
    public XzFormat()
        : base("XZ", new[] { ".xz" }, "xz (LZMA2) single-file compression (native core)", supportsWrite: true)
    {
    }

    protected override Stream OpenDecompress(Stream source) => BZip2Format.WrapWithNative("xz", source, decompress: true);

    protected override Stream OpenCompress(Stream destination) => BZip2Format.WrapWithNative("xz", destination, decompress: false);

    protected override bool MatchesPrefix(byte[] prefix, int length)
        => length >= 6 && prefix[0] == 0xFD && prefix[1] == 0x37 && prefix[2] == 0x7A
           && prefix[3] == 0x58 && prefix[4] == 0x5A && prefix[5] == 0x00;

    protected override string? NativeCodecId => "xz";
}

/// <summary>
/// Zstandard 单文件格式（.zst）。编解码经 Rust 原生核心（纯 Rust 实现）；核心缺失时不可用。
/// </summary>
public sealed class ZstdFormat : SingleFileCodecFormat
{
    public ZstdFormat()
        : base("ZSTD", new[] { ".zst", ".zstd" }, "Zstandard single-file compression (native core)", supportsWrite: true)
    {
    }

    protected override Stream OpenDecompress(Stream source) => BZip2Format.WrapWithNative("zstd", source, decompress: true);

    protected override Stream OpenCompress(Stream destination) => BZip2Format.WrapWithNative("zstd", destination, decompress: false);

    protected override bool MatchesPrefix(byte[] prefix, int length)
        => length >= 4 && prefix[0] == 0x28 && prefix[1] == 0xB5 && prefix[2] == 0x2F && prefix[3] == 0xFD;

    protected override string? NativeCodecId => "zstd";
}

/// <summary>
/// LZ4 帧格式（.lz4）。编解码经 Rust 原生核心（lz4_flex 纯 Rust 实现）；核心缺失时不可用。
/// </summary>
public sealed class Lz4Format : SingleFileCodecFormat
{
    public Lz4Format()
        : base("LZ4", new[] { ".lz4" }, "LZ4 frame single-file compression (native core)", supportsWrite: true)
    {
    }

    protected override Stream OpenDecompress(Stream source) => BZip2Format.WrapWithNative("lz4", source, decompress: true);

    protected override Stream OpenCompress(Stream destination) => BZip2Format.WrapWithNative("lz4", destination, decompress: false);

    protected override bool MatchesPrefix(byte[] prefix, int length)
        => length >= 4 && prefix[0] == 0x04 && prefix[1] == 0x22 && prefix[2] == 0x4D && prefix[3] == 0x18;

    protected override string? NativeCodecId => "lz4";
}

/// <summary>
/// Brotli 单文件格式（.br）。编解码经 Rust 原生核心（brotli 纯 Rust 实现）；核心缺失时不可用。
/// Brotli 无魔数（流首即位流），仅支持扩展名识别。
/// </summary>
public sealed class BrotliFormat : SingleFileCodecFormat
{
    public BrotliFormat()
        : base("BROTLI", new[] { ".br" }, "Brotli single-file compression (native core)", supportsWrite: true)
    {
    }

    protected override Stream OpenDecompress(Stream source) => BZip2Format.WrapWithNative("brotli", source, decompress: true);

    protected override Stream OpenCompress(Stream destination) => BZip2Format.WrapWithNative("brotli", destination, decompress: false);

    protected override bool MatchesPrefix(byte[] prefix, int length) => false; // 无魔数：仅扩展名识别

    protected override string? NativeCodecId => "brotli";
}
