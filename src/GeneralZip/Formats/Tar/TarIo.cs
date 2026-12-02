using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace GeneralZip.Formats.Tar;

/// <summary>tar 条目头信息（ustar 解析结果）。</summary>
internal sealed class TarHeaderInfo
{
    public string Name { get; set; } = string.Empty;

    public long Size { get; set; }

    public bool IsDirectory { get; set; }

    public DateTimeOffset ModTime { get; set; } = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public int Mode { get; set; } = 420; // 0644

    public byte TypeFlag { get; set; }

    /// <summary>符号链接目标（typeflag '2'；硬链接/设备等其它类型为空）。</summary>
    public string? LinkName { get; set; }
}

/// <summary>ustar 魔数辅助。</summary>
internal static class TarIo
{
    /// <summary>检查前部缓冲偏移 257 处的 "ustar" 魔数（需 ≥262 字节）。</summary>
    public static bool HasUstarMagic(byte[] buf, int len)
    {
        if (len < 262) return false;
        return buf[257] == (byte)'u' && buf[258] == (byte)'s' && buf[259] == (byte)'t'
               && buf[260] == (byte)'a' && buf[261] == (byte)'r';
    }
}

/// <summary>
/// ustar/GNU tar 流式读取器（本组件自研实现，无第三方依赖）。
/// 支持：普通文件 / 目录、ustar prefix 字段、GNU 'L' 长名称与 'K' 长链接名扩展、
/// PAX 扩展头（typeflag 'x'：path/linkpath/size 覆盖）与全局头（'g'，跳过）、
/// 硬链接（'1'，数据段为空）、符号链接（'2'）、卷头（'V'，跳过）、
/// `cat` 拼接的后续归档（跳过结束零填充后继续解析）。
/// 稀疏条目（GNU 'S' 与 PAX GNU.sparse.* 键）以明确的
/// <see cref="UnsupportedFormatException"/> 拒绝，避免静默错位。
/// 游标语义：GetNextEntry 自动跳过上一条目数据；当前条目数据经
/// <see cref="ReadCurrentEntryData"/> 顺序读取，完成后调用 <see cref="FinishCurrentEntry"/>。
/// </summary>
internal sealed class TarStreamReader : IDisposable
{
    private readonly Stream _stream;
    private readonly Encoding _encoding;
    private string? _pendingLongName;
    private string? _pendingLongLinkName;
    private string? _pendingPaxPath;
    private string? _pendingPaxLinkPath;
    private long _pendingPaxSize = -1;
    private bool _eof;
    private bool _haveCurrent;
    private long _dataRemaining;
    private long _padRemaining;
    private readonly byte[] _skipBuffer = new byte[512];

    public TarStreamReader(Stream stream, Encoding encoding)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _encoding = encoding ?? throw new ArgumentNullException(nameof(encoding));
    }

    /// <summary>顺序模式下已返回的条目数（供顺序定位游标使用）。</summary>
    public int EntriesReturned { get; private set; }

    /// <summary>读取下一个条目头；流结束返回 null。</summary>
    public TarHeaderInfo? GetNextEntry()
    {
        if (_eof) return null;

        if (_haveCurrent)
        {
            SkipFully(_dataRemaining);
            SkipFully(_padRemaining);
            _haveCurrent = false;
        }

        var header = ReadHeaderBlock();
        if (header == null)
        {
            _eof = true;
            return null;
        }

        switch ((char)header.TypeFlag)
        {
            case 'L': // GNU 长名称：数据段为下一条目真实名称
                var longNameBytes = ReadDataBytes(header.Size);
                _pendingLongName = _encoding.GetString(longNameBytes).TrimEnd('\0');
                return GetNextEntry();
            case 'K': // GNU 长链接名：数据段为下一条目的 linkname
                var longLinkBytes = ReadDataBytes(header.Size);
                _pendingLongLinkName = _encoding.GetString(longLinkBytes).TrimEnd('\0');
                return GetNextEntry();
            case 'x': // PAX 扩展头：数据段为 "len key=value\n" 记录，作用于下一条目
                ParsePaxRecords(ReadDataBytes(header.Size), perFile: true);
                return GetNextEntry();
            case 'g': // PAX 全局头：本实现无消费的默认值，跳过
                ParsePaxRecords(ReadDataBytes(header.Size), perFile: false);
                return GetNextEntry();
            case 'V': // ANSI vol1 卷头：纯元数据，跳过
                SkipFully(header.Size);
                SkipFully((512 - (header.Size % 512)) % 512);
                return GetNextEntry();
            case 'M': // GNU 多卷续卷条目：跨卷数据布局不同，拒绝而非错位
                throw new UnsupportedFormatException(
                    "GNU multi-volume TAR continuation entries ('M') are not supported");
            case 'D': // GNU dumpdir 条目：增量备份布局，拒绝而非错位
                throw new UnsupportedFormatException(
                    "GNU dumpdir TAR entries ('D') are not supported");
        }

        var pendingName = _pendingLongName;
        _pendingLongName = null;
        var pendingLinkName = _pendingLongLinkName;
        _pendingLongLinkName = null;
        var paxPath = _pendingPaxPath;
        _pendingPaxPath = null;
        var paxLinkPath = _pendingPaxLinkPath;
        _pendingPaxLinkPath = null;
        var paxSize = _pendingPaxSize;
        _pendingPaxSize = -1;

        if (pendingName != null)
        {
            header.Name = pendingName;
        }

        if (pendingLinkName != null)
        {
            header.LinkName = pendingLinkName;
        }

        // PAX 覆盖优先级高于头部字段（与 bsdtar 一致）；GNU 'L' 名称最低。
        if (paxPath != null)
        {
            header.Name = paxPath;
        }

        if (paxLinkPath != null)
        {
            header.LinkName = paxLinkPath;
        }

        if (paxSize >= 0 && !header.IsDirectory)
        {
            header.Size = paxSize;
        }

        if (header.IsDirectory && !header.Name.EndsWith("/", StringComparison.Ordinal))
        {
            header.Name += "/";
        }

        _haveCurrent = true;
        _dataRemaining = header.Size;
        _padRemaining = (512 - (header.Size % 512)) % 512;
        EntriesReturned++;
        return header;
    }

    /// <summary>从当前条目数据段顺序读取（须紧跟 GetNextEntry 之后）。</summary>
    public int ReadCurrentEntryData(byte[] buffer, int offset, int count)
    {
        if (!_haveCurrent)
        {
            throw new InvalidOperationException("No active entry");
        }

        var toRead = (int)Math.Min(count, _dataRemaining);
        if (toRead <= 0) return 0;

        var total = 0;
        while (total < toRead)
        {
            var n = _stream.Read(buffer, offset + total, toRead - total);
            if (n <= 0)
            {
                throw new ArchiveCorruptedException("TAR entry data unexpectedly truncated");
            }

            total += n;
        }

        _dataRemaining -= total;
        return total;
    }

    /// <summary>结束当前条目：跳过剩余数据与对齐填充。</summary>
    public void FinishCurrentEntry()
    {
        if (!_haveCurrent) return;
        SkipFully(_dataRemaining);
        SkipFully(_padRemaining);
        _dataRemaining = 0;
        _padRemaining = 0;
        _haveCurrent = false;
    }

    /// <summary>顺序模式下跳过指定条目的数据（按头中记录的大小）。</summary>
    public void SkipCurrentEntryData(long size) => SkipFully(size);

    private void SkipFully(long count)
    {
        var remaining = count;
        while (remaining > 0)
        {
            var n = _stream.Read(_skipBuffer, 0, (int)Math.Min(_skipBuffer.Length, remaining));
            if (n <= 0)
            {
                throw new ArchiveCorruptedException("TAR data unexpectedly truncated");
            }

            remaining -= n;
        }
    }

    private byte[] ReadDataBytes(long size)
    {
        var data = new byte[size];
        var total = 0;
        while (total < size)
        {
            var n = _stream.Read(data, total, (int)Math.Min(size - total, int.MaxValue));
            if (n <= 0)
            {
                throw new ArchiveCorruptedException("TAR entry data unexpectedly truncated");
            }

            total += n;
        }

        SkipFully((512 - (size % 512)) % 512);
        return data;
    }

    private TarHeaderInfo? ReadHeaderBlock()
    {
        var header = new byte[512];
        var initialRead = ReadExactly(header);
        if (initialRead == 0)
        {
            return null; // 流自然结束
        }

        if (initialRead < 512)
        {
            throw new ArchiveCorruptedException("TAR archive truncated mid-block");
        }

        // 全零块 = 当前归档结束标记。GNU tar 会把结束填充补齐到 blocking factor
        //（20 块 = 10240 字节）；`cat a.tar b.tar` 拼接时后续归档紧跟填充之后，
        // 因此跳过全部零块——零块后干净到尾才算结束，紧跟的非零块视为下一归档的头。
        if (IsZeroBlock(header))
        {
            while (true)
            {
                var got = ReadExactly(header);
                if (got == 0)
                {
                    _eof = true;
                    return null;
                }

                if (got < 512)
                {
                    throw new ArchiveCorruptedException("TAR archive truncated mid-block");
                }

                if (!IsZeroBlock(header)) break;
            }
        }

        if (header[257] != (byte)'u' || header[258] != (byte)'s' || header[259] != (byte)'t'
            || header[260] != (byte)'a' || header[261] != (byte)'r')
        {
            throw new ArchiveCorruptedException("Invalid TAR header magic (not ustar format)");
        }

        var info = new TarHeaderInfo
        {
            Name = ReadName(header),
            Mode = (int)ParseOctal(header, 100, 8, 420), // 0644 默认
            Size = ParseOctal(header, 124, 12, 0),
            TypeFlag = header[156],
            LinkName = ReadField(header, 157, 100),
        };

        var mtime = ParseOctal(header, 136, 12, 0);
        info.ModTime = DateTimeOffset.FromUnixTimeSeconds((long)mtime);

        var typeFlag = header[156];
        if (typeFlag == 0 || typeFlag == (byte)'0')
        {
            info.IsDirectory = info.Name.EndsWith("/", StringComparison.Ordinal);
            // GNU 稀疏 v1.0 以 PAX 头承载（'0' + GNU.sparse.* 键），在 ParsePaxRecords 拒绝；
            // 此处额外识别老式头部内嵌稀疏标记，避免按普通文件错位读数据。
            if (IsOldGnuSparseHeader(header))
            {
                throw new UnsupportedFormatException(
                    "GNU sparse TAR entries are not supported");
            }
        }
        else if (typeFlag == (byte)'5')
        {
            info.IsDirectory = true;
        }
        else if (typeFlag == (byte)'2')
        {
            // 符号链接：目标在 linkname 字段，数据段通常为空
            info.IsDirectory = false;
        }
        else if (typeFlag == (byte)'1')
        {
            // 硬链接：目标在 linkname 字段，数据段为空；内容由解压层从链接目标复制
            info.IsDirectory = false;
            info.Size = 0;
        }
        else if (typeFlag == (byte)'S')
        {
            // GNU 稀疏成员：数据段为 稀疏映射+分段数据 的自有布局，按普通文件读必错位
            throw new UnsupportedFormatException(
                "GNU sparse TAR entries ('S') are not supported");
        }
        else if (typeFlag is (byte)'3' or (byte)'4' or (byte)'6')
        {
            throw new UnsupportedFormatException($"Unsupported TAR entry type '{(char)typeFlag}' (device file/FIFO)");
        }

        // 校验和：头 148 字节 + 8 空格 + 后 356 字节
        var storedChecksum = ParseOctal(header, 148, 8, -1);
        var computed = 0L;
        for (var i = 0; i < 512; i++)
        {
            computed += i >= 148 && i < 156 ? 32 : header[i];
        }

        if (storedChecksum >= 0 && storedChecksum != computed)
        {
            throw new ArchiveCorruptedException($"TAR header checksum mismatch (stored {storedChecksum}, computed {computed})");
        }

        return info;
    }

    /// <summary>
    /// 解析 PAX 扩展记录（"len key=value\n" 序列）。perFile 时 path/linkpath/size
    /// 作用于下一条目；遇到 GNU.sparse.* 键（稀疏 v1.0/0.1）直接拒绝，避免静默错位。
    /// </summary>
    private void ParsePaxRecords(byte[] data, bool perFile)
    {
        var pos = 0;
        while (pos + 1 < data.Length)
        {
            // 记录长度字段（含自身）以空格结尾
            var space = Array.IndexOf(data, (byte)' ', pos);
            if (space < 0) break;

            var lenText = Encoding.ASCII.GetString(data, pos, space - pos);
            if (!int.TryParse(lenText, out var recordLen) || recordLen <= 0 || pos + recordLen > data.Length)
            {
                break;
            }

            var record = _encoding.GetString(data, pos + lenText.Length + 1, recordLen - lenText.Length - 1);
            var eq = record.IndexOf('=');
            if (eq >= 0)
            {
                var key = record.Substring(0, eq);
                // 尾部 \n 属记录分隔符；容忍粗糙写端遗留的尾部 \0
                var value = record.Substring(eq + 1).TrimEnd('\n', '\0');

                if (key.StartsWith("GNU.sparse.", StringComparison.Ordinal))
                {
                    throw new UnsupportedFormatException(
                        "GNU sparse TAR entries (PAX GNU.sparse.* keys) are not supported");
                }

                if (perFile)
                {
                    switch (key)
                    {
                        case "path": _pendingPaxPath = value; break;
                        case "linkpath": _pendingPaxLinkPath = value; break;
                        case "size" when long.TryParse(value, out var size): _pendingPaxSize = size; break;
                    }
                }
            }

            pos += recordLen;
        }
    }

    /// <summary>老式 GNU 稀疏标记：头部 magic 后缀 "ustar  \0"（GNU）且 linkname 区含稀疏映射特征。</summary>
    private static bool IsOldGnuSparseHeader(byte[] header)
    {
        // GNU 稀疏老格式（--format=gnu）把稀疏映射塞进 linkname/size 头部区域，
        // 特征是 magic 8 字节为 "ustar  \0"（GNU tar 而非 POSIX ustar\0 00）。
        // POSIX ustar 魔数后两位是 "00"；GNU 是两个空格。
        return header[263] == (byte)' ' && header[264] == (byte)' '
               && header[345] != 0 && LooksLikeSparseMap(header, 157);
    }

    private static bool LooksLikeSparseMap(byte[] header, int offset)
    {
        // 稀疏映射形如 "offset/size," 序列：以十进制数字开头
        var b = header[offset];
        return b >= (byte)'0' && b <= (byte)'9';
    }

    private static bool IsZeroBlock(byte[] block)
    {
        foreach (var b in block)
        {
            if (b != 0) return false;
        }

        return true;
    }

    private string ReadName(byte[] header)
    {
        var name = ReadField(header, 0, 100);
        var prefix = ReadField(header, 345, 155);

        var combined = prefix.Length > 0 ? prefix + "/" + name : name;
        return combined.Replace('\\', '/');
    }

    private string ReadField(byte[] header, int offset, int length)
    {
        var end = offset;
        var limit = offset + length;
        while (end < limit && header[end] != 0)
        {
            end++;
        }

        return _encoding.GetString(header, offset, end - offset);
    }

    private static long ParseOctal(byte[] header, int offset, int length, long fallback)
    {
        // GNU base-256（高位 0x80）大数值编码
        if ((header[offset] & 0x80) != 0)
        {
            long raw = header[offset] & 0x7F;
            for (var i = 1; i < length; i++)
            {
                raw = (raw << 8) | header[offset + i];
            }

            return raw;
        }

        var text = Encoding.ASCII.GetString(header, offset, length).Trim('\0', ' ');
        if (text.Length == 0)
        {
            return fallback;
        }

        // TAR 数值字段为八进制 ASCII
        try
        {
            return Convert.ToInt64(text, 8);
        }
        catch (FormatException)
        {
            return fallback;
        }
    }

    /// <summary>
    /// 精确读满 buffer。返回实际读到的字节数：512 = 完整块；0 = 干净到流尾（自然结束）；
    /// 不足 512 = 归档截断（调用方按损坏处理）。绝不以"读到 0 字节"冒充"读到完整块"。
    /// </summary>
    private int ReadExactly(byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = _stream.Read(buffer, total, buffer.Length - total);
            if (n <= 0)
            {
                return total; // 到流尾：返回已读量（0 = 自然结束）
            }

            total += n;
        }

        return total;
    }

    public void Dispose()
    {
    }
}

/// <summary>ustar 流式写入器（本组件自研实现，无第三方依赖）。</summary>
internal sealed class TarStreamWriter : IDisposable
{
    private readonly Stream _stream;
    private readonly Encoding _encoding;
    private long _entrySize;
    private long _remaining;
    private bool _entryOpen;
    private bool _finished;

    private static readonly byte[] ZeroBlock = new byte[512];

    public TarStreamWriter(Stream stream, Encoding encoding)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _encoding = encoding ?? throw new ArgumentNullException(nameof(encoding));
    }

    /// <summary>写入条目头。size 为随后写入的数据字节数（目录/符号链接为 0）。</summary>
    public void PutNextEntry(string name, long size, DateTimeOffset modTime, int mode, bool isDirectory, string? linkName = null)
    {
        if (_entryOpen)
        {
            throw new InvalidOperationException("Previous entry is still open (CloseEntry)");
        }

        var header = BuildHeader(name, size, modTime, mode, linkName != null ? (byte)'2' : isDirectory ? (byte)'5' : (byte)'0', linkName);
        _stream.Write(header, 0, header.Length);
        _entrySize = size;
        _remaining = size;
        _entryOpen = true;
    }

    public void Write(byte[] buffer, int offset, int count)
    {
        if (!_entryOpen)
        {
            throw new InvalidOperationException("No open entry");
        }

        _stream.Write(buffer, offset, count);
        _remaining -= count;
    }

    public void CloseEntry()
    {
        if (!_entryOpen) return;
        _entryOpen = false;

        // 填充按条目声明的原始大小计算（写入后 _remaining 已归零）
        var padding = (512 - (_entrySize % 512)) % 512;
        if (padding > 0)
        {
            _stream.Write(ZeroBlock, 0, (int)padding);
        }

        _remaining = 0;
    }

    /// <summary>写两个全零结束块并刷新。</summary>
    public void Finish()
    {
        if (_finished) return;
        _finished = true;

        if (_entryOpen)
        {
            CloseEntry();
        }

        _stream.Write(ZeroBlock, 0, 512);
        _stream.Write(ZeroBlock, 0, 512);
        _stream.Flush();
    }

    internal byte[] BuildHeader(string name, long size, DateTimeOffset modTime, int mode, byte typeFlag, string? linkName = null)
    {
        var header = new byte[512];
        var finalName = name.Replace('\\', '/').TrimStart('/');
        var prefix = string.Empty;

        var nameBytes = _encoding.GetBytes(finalName);
        if (nameBytes.Length > 100)
        {
            // ustar prefix 拆分：在 '/' 处分割，prefix ≤155 且剩余 ≤100
            var split = finalName.LastIndexOf('/', Math.Min(finalName.Length - 2, 154));
            if (split < 1 || finalName.Length - split - 1 > 100)
            {
                throw new NotSupportedException("Entry name too long and cannot be split into a ustar prefix (>255 bytes)");
            }

            prefix = finalName.Substring(0, split);
            finalName = finalName.Substring(split + 1);
        }

        // ustar 名称字段为原始字节（UTF-8 等多字节名称经 prefix 拆分后按字节写入，
        // 不能用 ASCII 转写，否则非 ASCII 名称损坏且长度错位）
        WriteNameBytes(header, 0, 100, finalName, _encoding);
        WriteOctal(header, 100, 8, mode);
        WriteOctal(header, 108, 8, 0); // uid
        WriteOctal(header, 116, 8, 0); // gid
        WriteOctal(header, 124, 12, size);
        WriteOctal(header, 136, 12, (long)modTime.ToUnixTimeSeconds());

        // 校验和字段先填空格
        for (var i = 148; i < 156; i++)
        {
            header[i] = 0x20;
        }

        header[156] = typeFlag;
        if (linkName != null)
        {
            WriteNameBytes(header, 157, 100, linkName, _encoding);
        }

        WriteField(header, 257, 6, "ustar");
        WriteField(header, 263, 2, "00");
        WriteField(header, 265, 32, "GeneralZip");
        WriteField(header, 297, 32, "GeneralZip");
        if (prefix.Length > 0)
        {
            WriteNameBytes(header, 345, 155, prefix, _encoding);
        }

        var checksum = 0L;
        for (var i = 0; i < 512; i++)
        {
            checksum += header[i];
        }

        WriteOctal(header, 148, 7, checksum);
        header[155] = 0x20; // 校验和字段末字节规范为空格

        return header;
    }

    /// <summary>名称/prefix 字段按指定编码写入原始字节（超长抛出，由调用方先做 prefix 拆分）。</summary>
    private void WriteNameBytes(byte[] header, int offset, int length, string value, Encoding encoding)
    {
        var bytes = encoding.GetBytes(value);
        if (bytes.Length > length)
        {
            throw new ArgumentException($"TAR name field too long ({bytes.Length} > {length})");
        }

        Buffer.BlockCopy(bytes, 0, header, offset, bytes.Length);
    }

    /// <summary>写入 ASCII 元数据字段（uname/gname/magic/version 等）。</summary>
    private static void WriteField(byte[] header, int offset, int length, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        if (bytes.Length > length)
        {
            throw new ArgumentException($"TAR field too long ({bytes.Length} > {length})");
        }

        Buffer.BlockCopy(bytes, 0, header, offset, bytes.Length);
    }

    /// <summary>写入八进制数值字段（length 含结尾 NUL）。</summary>
    private static void WriteOctal(byte[] header, int offset, int length, long value)
    {
        // 长度含结尾 NUL：有效数字位数 = length - 1
        var text = Convert.ToString(value, 8);
        if (text.Length > length - 1)
        {
            throw new ArgumentException($"TAR octal field overflow ({value} exceeds {length} bytes)");
        }

        var pad = length - 1 - text.Length;
        for (var i = 0; i < pad; i++)
        {
            header[offset + i] = (byte)'0';
        }

        for (var i = 0; i < text.Length; i++)
        {
            header[offset + pad + i] = (byte)text[i];
        }

        header[offset + length - 1] = 0;
    }

    public void Dispose()
    {
        if (!_finished)
        {
            try
            {
                Finish();
            }
            catch
            {
                // 收尾失败不遮蔽主异常
            }
        }
    }
}
