using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using GeneralZip.Abstractions;
using GeneralZip.Internal;

namespace GeneralZip.Formats.Cpio;

/// <summary>
/// CPIO 归档格式（纯 C# 自研，无第三方依赖）。
/// 读取：SVR4 newc（"070701"）、CRC 变体（"070702"）、odc 旧 ASCII（"070707"）、portable binary（0x71C7）；
/// 写入：newc / odc / portable binary 三种变体，由
/// <see cref="ArchiveWriteOptions.CpioVariant"/> 选择（默认 newc，GNU cpio -H newc 互通）。
/// 符号链接以数据段承载目标路径（S_IFLNK）。
/// </summary>
public sealed class CpioFormat : IArchiveFormat
{
    private const string MagicNewc = "070701";
    private const string MagicCrc = "070702";
    private const string MagicOdc = "070707";
    private const string TrailerName = "TRAILER!!!";

    private const uint SIfmt = 0xF000u;
    private const uint SIfReg = 0x8000u;
    private const uint SIfDir = 0x4000u;
    private const uint SIfLnk = 0xA000u;

    public ArchiveFormatInfo Info { get; } = new(
        "CPIO", new[] { ".cpio" },
        FormatCapabilities.Read | FormatCapabilities.Write | FormatCapabilities.SeekableRead,
        "cpio: newc/odc/binary read+write");

    public bool MatchesSignature(Stream stream)
    {
        long restorePos = -1;
        if (stream.CanSeek) restorePos = stream.Position;

        try
        {
            var prefix = new byte[6];
            var total = 0;
            while (total < prefix.Length)
            {
                var n = stream.Read(prefix, total, prefix.Length - total);
                if (n <= 0) break;
                total += n;
            }

            if (total < 6) return total == 2 && IsBinaryMagic(prefix);

            var magic = System.Text.Encoding.ASCII.GetString(prefix, 0, 6);
            return magic == MagicNewc || magic == MagicCrc || magic == MagicOdc
                   || IsBinaryMagic(prefix);
        }
        finally
        {
            if (restorePos >= 0) stream.Position = restorePos;
        }
    }

    private static bool IsBinaryMagic(byte[] prefix)
        => prefix[0] == 0x71 && prefix[1] == 0xC7
           || prefix[0] == 0xC7 && prefix[1] == 0x71;

    public bool MatchesExtension(string extension)
        => extension.Equals(".cpio", StringComparison.OrdinalIgnoreCase);

    public IArchiveReader OpenRead(Stream stream, ArchiveOpenOptions options)
    {
        if (!stream.CanSeek)
        {
            throw new NotSupportedException("CPIO reading requires a seekable stream");
        }

        return new CpioReader(stream, ownsStream: false);
    }

    public IArchiveWriter OpenWrite(Stream stream, ArchiveWriteOptions options)
        => new CpioWriter(stream, ownsStream: false, options);

    // ---------- newc 头解析/序列化 ----------

    internal sealed class CpioEntryData
    {
        public string Name = string.Empty;
        public uint Mode;
        public long Size;
        public DateTimeOffset MTime;
        public long DataOffset;
        public bool IsDirectory => (Mode & SIfmt) == SIfDir;
        public bool IsSymlink => (Mode & SIfmt) == SIfLnk;
    }

    private static readonly char[] HexTrim = { ' ' };

    /// <summary>流式枚举 newc/odc/binary 头部（供读取器与探测共用）。返回 null = 归档结束。</summary>
    internal static CpioEntryData? ReadHeader(Stream stream, BinaryReader reader, out string? formatKind)
    {
        formatKind = null;
        var head = reader.ReadBytes(6);
        if (head.Length < 6)
        {
            return null;
        }

        var magic = System.Text.Encoding.ASCII.GetString(head);
        if (magic == MagicNewc || magic == MagicCrc)
        {
            formatKind = "newc";
            // 13 个 8 位十六进制字段：ino mode uid gid nlink mtime filesize devmaj devmin rmaj rmin namesize check
            var fields = new string[13];
            for (var i = 0; i < fields.Length; i++)
            {
                fields[i] = System.Text.Encoding.ASCII.GetString(reader.ReadBytes(8));
            }

            var mode = ParseHex(fields[1]);
            var mtime = ParseHex(fields[5]);
            var fileSize = ParseHex(fields[6]);
            var nameSize = ParseHex(fields[11]);

            var nameBytes = reader.ReadBytes(CheckedNameSize(nameSize));
            var name = System.Text.Encoding.UTF8.GetString(nameBytes, 0, nameBytes.Length).TrimEnd('\0');
            AlignTo4(stream);

            if (name == TrailerName || name.Length == 0)
            {
                AlignTo4(stream);
                return null;
            }

            var offset = stream.Position;
            stream.Seek(fileSize, SeekOrigin.Current);
            AlignTo4(stream);

            return new CpioEntryData
            {
                Name = name,
                Mode = mode,
                Size = fileSize,
                MTime = UnixTimeOrEpoch(mtime),
                DataOffset = offset,
            };
        }

        if (magic == MagicOdc)
        {
            formatKind = "odc";
            // dev, ino, mode, uid, gid, nlink, rdev, mtime, namesize, filesize
            var widths = new[] { 6, 6, 6, 6, 6, 6, 6, 11, 6, 11 };
            var fields = new string[widths.Length];
            for (var i = 0; i < fields.Length; i++)
            {
                var bytes = reader.ReadBytes(widths[i]);
                if (bytes.Length != widths[i]) throw new ArchiveCorruptedException("Truncated CPIO odc header");
                fields[i] = System.Text.Encoding.ASCII.GetString(bytes);
            }

            var mode = ParseOctal(fields[2]);
            var mtime = ParseOctal(fields[7]);
            var nameSize = ParseOctal(fields[8]);
            var fileSize = ParseOctal(fields[9]);

            var nameBytes = reader.ReadBytes(CheckedNameSize(nameSize));
            var name = System.Text.Encoding.UTF8.GetString(nameBytes, 0, nameBytes.Length).TrimEnd('\0');

            if (name == TrailerName || name.Length == 0)
            {
                return null;
            }

            var offset = stream.Position;
            stream.Seek(fileSize, SeekOrigin.Current);

            return new CpioEntryData
            {
                Name = name,
                Mode = mode,
                Size = fileSize,
                MTime = UnixTimeOrEpoch(mtime),
                DataOffset = offset,
            };
        }

        // portable binary（LE 0x71C7；BE 魔数为 0xC771）
        stream.Position -= 6;
        var b0 = reader.ReadByte();
        var b1 = reader.ReadByte();
        if (b0 == 0x71 && b1 == 0xC7 || b0 == 0xC7 && b1 == 0x71)
        {
            formatKind = "binary";
            var little = b0 == 0xC7;
            ushort ReadU16()
            {
                var lo = reader.ReadByte();
                var hi = reader.ReadByte();
                return little ? (ushort)(lo | (hi << 8)) : (ushort)((lo << 8) | hi);
            }

            _ = ReadU16(); // c_dev
            var ino = ReadU16();
            var mode = ReadU16();
            var uid = ReadU16();
            var gid = ReadU16();
            var nlink = ReadU16();
            _ = ReadU16(); // c_rdev
            var mtimeHi = (uint)ReadU16() << 16;
            var mtimeLo = ReadU16();
            var nameSize = ReadU16();
            var fileSizeHi = (uint)ReadU16() << 16;
            var fileSizeLo = ReadU16();

            var nameBytes = reader.ReadBytes(nameSize);
            if (nameBytes.Length != nameSize) throw new ArchiveCorruptedException("Truncated CPIO binary name");
            var name = System.Text.Encoding.UTF8.GetString(nameBytes, 0, nameBytes.Length).TrimEnd('\0');
            AlignTo2(stream);

            if (name == TrailerName || name.Length == 0)
            {
                return null;
            }

            var fileSize = fileSizeHi | fileSizeLo;
            var offset = stream.Position;
            stream.Seek(fileSize, SeekOrigin.Current);
            AlignTo2(stream);

            return new CpioEntryData
            {
                Name = name,
                Mode = mode,
                Size = fileSize,
                MTime = UnixTimeOrEpoch(mtimeHi | mtimeLo),
                DataOffset = offset,
            };
        }

        throw new ArchiveCorruptedException($"Invalid CPIO magic: {magic}");
    }

    /// <summary>newc 对齐：把当前流位置补齐到 4 字节边界（GNU cpio 语义为绝对位置对齐）。</summary>
    private static void AlignTo4(Stream stream)
    {
        var pad = (4 - (stream.Position % 4)) % 4;
        if (pad > 0)
        {
            stream.Seek(pad, SeekOrigin.Current);
        }
    }

    private static void AlignTo2(Stream stream)
    {
        if ((stream.Position & 1) != 0) stream.Seek(1, SeekOrigin.Current);
    }

    private static uint ParseHex(string s)
    {
        if (!uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
        {
            throw new ArchiveCorruptedException($"Invalid CPIO newc header field (hex): '{Sanitize(s)}'");
        }

        return value;
    }

    /// <summary>odc 的八进制字段（10 个字段，容忍首尾空白；非法字符视为损坏输入）。</summary>
    private static uint ParseOctal(string s)
    {
        var text = s.Trim();
        if (text.Length == 0)
        {
            return 0;
        }

        uint value = 0;
        foreach (var c in text)
        {
            if (c < '0' || c > '7')
            {
                throw new ArchiveCorruptedException($"Invalid CPIO odc header field (octal): '{Sanitize(s)}'");
            }

            value = (value << 3) + (uint)(c - '0');
        }

        return value;
    }

    /// <summary>名称长度合理性校验（损坏输入不允许触发超大分配）。</summary>
    private static int CheckedNameSize(uint nameSize)
    {
        if (nameSize == 0 || nameSize > 65536)
        {
            throw new ArchiveCorruptedException($"CPIO entry name size out of range: {nameSize}");
        }

        return (int)nameSize;
    }

    /// <summary>时间戳越界（损坏输入）退化为 epoch，而不是抛异常。</summary>
    private static DateTimeOffset UnixTimeOrEpoch(uint seconds)
        => seconds <= 253_402_300_799
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static string Sanitize(string value)
    {
        var text = value.TrimEnd('\0', ' ');
        return text.Length <= 32 ? text : text.Substring(0, 32) + "…";
    }

    // ---------- 读取器 ----------

    private sealed class CpioReader : IArchiveReader
    {
        private readonly Stream _stream;
        private readonly bool _ownsStream;
        private readonly List<(CpioEntryData data, IArchiveEntry entry)> _entries = new();

        public CpioReader(Stream stream, bool ownsStream)
        {
            _stream = stream;
            _ownsStream = ownsStream;

            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            string? kind = null;
            while (true)
            {
                CpioEntryData? data;
                try
                {
                    data = ReadHeader(stream, reader, out var k);
                    kind ??= k;
                }
                catch (EndOfStreamException)
                {
                    break;
                }

                if (data == null)
                {
                    break;
                }

                var entry = new CpioEntryView(data, Format);
                _entries.Add((data, entry));
            }
        }

        public ArchiveFormatInfo Format { get; } = new(
            "CPIO", new[] { ".cpio" },
            FormatCapabilities.Read | FormatCapabilities.Write | FormatCapabilities.SeekableRead,
            "cpio: newc/odc/binary read+write");

        public IReadOnlyList<IArchiveEntry> Entries => _entries.ConvertAll(e => e.entry);

        public bool IsEncrypted => false;

        public Stream OpenEntryStream(IArchiveEntry entry)
        {
            var data = Find(entry);
            return new PartialStream(_stream, data.DataOffset, data.Size);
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

        private CpioEntryData Find(IArchiveEntry entry)
        {
            foreach (var (data, view) in _entries)
            {
                if (ReferenceEquals(view, entry))
                {
                    return data;
                }
            }

            throw new ArgumentException("Entry does not belong to this archive", nameof(entry));
        }

        public void Dispose()
        {
            if (_ownsStream) _stream.Dispose();
        }
    }

    private sealed class CpioEntryView : IArchiveEntry, IUnixEntry
    {
        private readonly CpioEntryData _data;

        public CpioEntryView(CpioEntryData data, ArchiveFormatInfo format)
        {
            _data = data;
        }

        public string FullName => _data.Name;
        public string Name
        {
            get
            {
                var idx = _data.Name.LastIndexOf('/');
                return idx >= 0 ? _data.Name.Substring(idx + 1) : _data.Name;
            }
        }

        public long Size => _data.IsSymlink || _data.IsDirectory ? _data.Size : _data.Size;
        public long CompressedSize => _data.Size;
        public DateTimeOffset? LastWriteTime => _data.MTime;
        public bool IsDirectory => _data.IsDirectory;
        public bool IsEncrypted => false;
        public string? EncryptionAlgorithm => null;
        public uint? Crc32 => null;
        public string? Comment => null;
        public uint? UnixMode => _data.Mode;

        /// <summary>符号链接目标在数据段中；此处只报告判定，目标内容经 OpenEntryStream 读取。</summary>
        public string? SymlinkTarget => null;
    }

    // ---------- 写入器（newc / odc / binary） ----------

    private sealed class CpioWriter : IArchiveWriter, IArchiveSymlinkWriter
    {
        private readonly Stream _output;
        private readonly bool _ownsStream;
        private readonly CpioWriteVariant _variant;
        private uint _ino;
        private long _bytesWritten;  // 绝对写位置（newc 4 字节 / binary 2 字节对齐均按绝对位置计算）
        private bool _finished;

        public CpioWriter(Stream output, bool ownsStream, ArchiveWriteOptions options)
        {
            _output = output;
            _ownsStream = ownsStream;
            Options = options ?? new ArchiveWriteOptions();
            _variant = Options.CpioVariant;
            // newc 保持既有 i-node 起点；odc 的 c_ino 仅 6 位八进制、binary 的 c_ino 仅 16 位，
            // 必须以小起点开始，否则第一条记录就会溢出。
            _ino = _variant == CpioWriteVariant.Newc ? 300_000u : 1u;
        }

        public ArchiveFormatInfo Info { get; } = new(
            "CPIO", new[] { ".cpio" },
            FormatCapabilities.Read | FormatCapabilities.Write | FormatCapabilities.SeekableRead,
            "cpio: newc/odc/binary read+write");

        public ArchiveWriteOptions Options { get; }

        public void AddDirectoryEntry(string entryName, ArchiveEntryMetadata metadata)
            => WriteHeader(Normalize(entryName), SIfDir | 0x1EDu /*0755*/, 0, metadata);

        public void AddSymlink(string entryName, string target, ArchiveEntryMetadata metadata)
        {
            var targetBytes = System.Text.Encoding.UTF8.GetBytes(target);
            WriteHeader(Normalize(entryName), SIfLnk | 0x1FFu /*0777*/, targetBytes.Length, metadata);
            WriteData(targetBytes);
        }

        public void AddEntry(string entryName, Stream content, ArchiveEntryMetadata metadata, CancellationToken cancellationToken)
        {
            var name = Normalize(entryName);
            var mode = SIfReg | 0x1A4u; // 0644 默认
            if (metadata.UnixMode is { } um)
            {
                mode = (um & SIfmt) == SIfReg ? um : SIfReg | (um & 0xFFF);
            }

            if (metadata.Size >= 0)
            {
                WriteHeader(name, mode, metadata.Size, metadata);
                CopyData(content, metadata.Size, cancellationToken);
            }
            else
            {
                // 未知大小：缓冲到内存（cpio 头部必须前置声明 filesize）
                using var ms = new MemoryStream();
                content.CopyTo(ms, 81920);
                WriteHeader(name, mode, ms.Length, metadata);
                WriteData(ms.ToArray());
            }
        }

        private void WriteHeader(string name, uint mode, long size, ArchiveEntryMetadata metadata)
            => WriteHeader(name, mode, size, (metadata.LastWriteTime ?? DateTimeOffset.Now).ToUnixTimeSeconds());

        /// <summary>按所选变体写出一条记录头 + 名称，并完成头部/名称之后的对齐。</summary>
        private void WriteHeader(string name, uint mode, long size, long mtime)
        {
            var nameBytes = System.Text.Encoding.UTF8.GetBytes(name.Length == 0 ? "\0" : name + "\0");

            switch (_variant)
            {
                case CpioWriteVariant.Odc:
                {
                    // "070707" + dev(6) ino(6) mode(6) uid(6) gid(6) nlink(6) rdev(6)
                    //            mtime(11) namesize(6) filesize(11)
                    var header = new System.Text.StringBuilder();
                    header.Append(MagicOdc);
                    header.Append(FormatOctal(0, 6));                 // c_dev
                    header.Append(FormatOctal(_ino++, 6));            // c_ino
                    header.Append(FormatOctal(mode, 6));              // c_mode
                    header.Append(FormatOctal(0, 6));                 // c_uid
                    header.Append(FormatOctal(0, 6));                 // c_gid
                    header.Append(FormatOctal(1, 6));                 // c_nlink
                    header.Append(FormatOctal(0, 6));                 // c_rdev
                    header.Append(FormatOctal(mtime, 11));            // c_mtime
                    header.Append(FormatOctal(nameBytes.Length, 6));  // c_namesize
                    header.Append(FormatOctal(size, 11));             // c_filesize
                    WriteRaw(System.Text.Encoding.ASCII.GetBytes(header.ToString()));
                    WriteRaw(nameBytes);
                    // odc 无对齐要求：名称后紧接数据，数据后紧接下一记录头。
                    return;
                }

                case CpioWriteVariant.Binary:
                {
                    // 小端魔数 0x71C7 → 字节 0xC7,0x71；随后 12 个 u16 小端字段。
                    var header = new byte[26];
                    header[0] = 0xC7;
                    header[1] = 0x71;
                    WriteU16(header, 2, 0);                           // c_dev
                    WriteU16(header, 4, (ushort)_ino++);              // c_ino
                    WriteU16(header, 6, (ushort)mode);                // c_mode
                    WriteU16(header, 8, 0);                           // c_uid
                    WriteU16(header, 10, 0);                          // c_gid
                    WriteU16(header, 12, 1);                          // c_nlink
                    WriteU16(header, 14, 0);                          // c_rdev
                    var mtime32 = ToUInt32Field(mtime, "mtime");
                    WriteU16(header, 16, (ushort)(mtime32 >> 16));    // c_mtime 高 16 位
                    WriteU16(header, 18, (ushort)(mtime32 & 0xFFFF)); // c_mtime 低 16 位
                    WriteU16(header, 20, ToUInt16Field(nameBytes.Length, "namesize")); // c_namesize
                    var size32 = ToUInt32Field(size, "filesize");
                    WriteU16(header, 22, (ushort)(size32 >> 16));     // c_filesize 高 16 位
                    WriteU16(header, 24, (ushort)(size32 & 0xFFFF));  // c_filesize 低 16 位
                    WriteRaw(header);
                    WriteRaw(nameBytes);
                    // 与读取器一致：名称后把绝对位置对齐到 2 字节。
                    Pad2();
                    return;
                }

                default:
                {
                    var header = new System.Text.StringBuilder();
                    header.Append(MagicNewc);
                    foreach (var value in new long[]
                    {
                        _ino++, mode, 0 /*uid*/, 0 /*gid*/, 1 /*nlink*/, mtime, size,
                        0 /*devmajor*/, 0, 0, 0, nameBytes.Length, 0 /*check*/,
                    })
                    {
                        header.Append(value.ToString("X8", CultureInfo.InvariantCulture));
                    }

                    WriteRaw(System.Text.Encoding.ASCII.GetBytes(header.ToString()));
                    WriteRaw(nameBytes);
                    // newc 对齐：header+name 后按绝对位置补齐 4 字节。
                    Pad4();
                    return;
                }
            }
        }

        private void WriteRaw(byte[] bytes)
        {
            _output.Write(bytes, 0, bytes.Length);
            _bytesWritten += bytes.Length;
        }

        private void CopyData(Stream content, long size, CancellationToken ct)
        {
            var buffer = new byte[81920];
            long written = 0;
            int read;
            while (written < size && (read = content.Read(buffer, 0, (int)Math.Min(buffer.Length, size - written))) > 0)
            {
                ct.ThrowIfCancellationRequested();
                _output.Write(buffer, 0, read);
                written += read;
            }

            if (written != size)
            {
                throw new IOException($"CPIO: source stream ran short for declared size {size} (got {written})");
            }

            _bytesWritten += written;
            PadForVariant();
        }

        private void WriteData(byte[] bytes)
        {
            WriteRaw(bytes);
            PadForVariant();
        }

        /// <summary>数据后的对齐：newc 4 字节、binary 2 字节、odc 无填充。</summary>
        private void PadForVariant()
        {
            switch (_variant)
            {
                case CpioWriteVariant.Odc:
                    return;
                case CpioWriteVariant.Binary:
                    Pad2();
                    return;
                default:
                    Pad4();
                    return;
            }
        }

        /// <summary>newc 对齐：按绝对写位置补齐 4 字节边界。</summary>
        private void Pad4()
        {
            var pad = (int)((4 - (_bytesWritten % 4)) % 4);
            for (var i = 0; i < pad; i++)
            {
                _output.WriteByte(0);
            }

            _bytesWritten += pad;
        }

        /// <summary>portable binary 对齐：按绝对写位置补齐 2 字节边界（与读取器 AlignTo2 一致）。</summary>
        private void Pad2()
        {
            if ((_bytesWritten & 1) == 0) return;
            _output.WriteByte(0);
            _bytesWritten++;
        }

        private static void WriteU16(byte[] buffer, int offset, ushort value)
        {
            buffer[offset] = (byte)(value & 0xFF);
            buffer[offset + 1] = (byte)(value >> 8);
        }

        private static ushort ToUInt16Field(long value, string field)
        {
            if (value < 0 || value > ushort.MaxValue)
            {
                throw new IOException($"CPIO binary field {field} out of range: {value}");
            }

            return (ushort)value;
        }

        private static uint ToUInt32Field(long value, string field)
        {
            if (value < 0 || value > uint.MaxValue)
            {
                throw new IOException($"CPIO binary field {field} out of range: {value}");
            }

            return (uint)value;
        }

        /// <summary>odc 八进制字段：定宽、零填充；溢出时为明确错误而不是写出错位头。</summary>
        private static string FormatOctal(long value, int width)
        {
            if (value < 0)
            {
                throw new IOException($"CPIO odc field cannot be negative: {value}");
            }

            var digits = Convert.ToString(value, 8);
            if (digits.Length > width)
            {
                throw new IOException(
                    $"CPIO odc field overflow: value {value} needs {digits.Length} octal digits (field width {width})");
            }

            return digits.PadLeft(width, '0');
        }

        private static string Normalize(string name)
        {
            var n = name.Replace('\\', '/').TrimStart('/');
            while (n.Contains("//"))
            {
                n = n.Replace("//", "/");
            }

            return n;
        }

        public void Finish(CancellationToken cancellationToken)
        {
            if (_finished) return;
            _finished = true;

            // trailer 记录（名称 TRAILER!!!，无数据）+ 512 字节块对齐（GNU cpio 惯例）
            WriteHeader(TrailerName, 0, 0, 0L);
            PadForVariant();

            var blockPad = (int)((512 - (_bytesWritten % 512)) % 512);
            for (var i = 0; i < blockPad; i++)
            {
                _output.WriteByte(0);
            }

            _bytesWritten += blockPad;
            _output.Flush();
        }

        public Task FinishAsync(CancellationToken cancellationToken)
        {
            Finish(cancellationToken);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }

        public void Dispose()
        {
            if (!_finished)
            {
                try { Finish(CancellationToken.None); } catch { /* 不遮蔽主异常 */ }
            }

            if (_ownsStream)
            {
                _output.Dispose();
            }
        }
    }
}
