using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using GeneralZip;
using GeneralZip.Abstractions;

namespace GeneralZip.Formats.Cab;

/// <summary>
/// CAB（Microsoft Cabinet）读取，纯 C# 自研，只读。
/// 支持存储方式 NONE（typeCompress=0）、MSZIP（typeCompress=1，块内 raw deflate + 共享 32 KiB 历史窗口）
/// 与 LZX（typeCompress=3，窗口 32 KiB..2 MiB，含 verbatim/aligned/uncompressed 块与 Intel E8 还原）。
/// 支持 arbitrary-entry-offset、正向 Seek 与回退重解；多卷 CAB 与 Quantum（typeCompress=2）不支持。
/// 写入不支持。
/// </summary>
public sealed class CabFormat : IArchiveFormat
{
    private const string FormatDescription =
        "Microsoft Cabinet, read-only (NONE/MSZIP/LZX folders; Quantum unsupported)";

    public ArchiveFormatInfo Info { get; } = new(
        "CAB", new[] { ".cab" },
        FormatCapabilities.Read | FormatCapabilities.SeekableRead,
        FormatDescription);

    public bool MatchesSignature(Stream stream)
    {
        long restorePos = -1;
        if (stream.CanSeek) restorePos = stream.Position;

        try
        {
            var buf = new byte[4];
            var total = 0;
            while (total < buf.Length)
            {
                var n = stream.Read(buf, total, buf.Length - total);
                if (n <= 0) return false;
                total += n;
            }

            return buf[0] == (byte)'M' && buf[1] == (byte)'S' && buf[2] == (byte)'C' && buf[3] == (byte)'F';
        }
        finally
        {
            if (restorePos >= 0) stream.Position = restorePos;
        }
    }

    public bool MatchesExtension(string extension)
        => extension.Equals(".cab", StringComparison.OrdinalIgnoreCase);

    public IArchiveReader OpenRead(Stream stream, ArchiveOpenOptions options)
    {
        if (!stream.CanSeek)
        {
            throw new NotSupportedException("CAB reading requires a seekable stream");
        }

        return new CabReader(stream, ownsStream: false);
    }

    public IArchiveWriter OpenWrite(Stream stream, ArchiveWriteOptions options)
        => throw new UnsupportedFormatException("CAB writing is not supported (read-only format)");

    internal sealed class CabReader : IArchiveReader
    {
        private const int MaxBlockSize = 32768;
        private const int CompressionNone = 0;
        private const int CompressionMsZip = 1;
        private const int CompressionQuantum = 2;
        private const int CompressionLzx = 3;

        private readonly Stream _stream;
        private readonly bool _ownsStream;
        private readonly long _streamLength;
        private readonly object _ioLock = new();
        private readonly List<(CabFolder folder, IArchiveEntry entry)> _entries = new();

        private sealed class CabDataBlock
        {
            public long PayloadOffset;
            public int PayloadLength;
            public int UncompressedLength;
            public long VirtualOffset;
        }

        private sealed class CabFolder
        {
            public long DataOffset;
            public ushort CompressionType;
            public long UncompressedLength;
            public List<CabDataBlock> Blocks { get; } = new();

            public int Method => CompressionType & 0x000F;
            public int WindowBits => (CompressionType >> 8) & 0x1F;

            public int FindBlock(long virtualOffset)
            {
                var lo = 0;
                var hi = Blocks.Count - 1;
                while (lo <= hi)
                {
                    var mid = (lo + hi) >> 1;
                    var block = Blocks[mid];
                    if (virtualOffset < block.VirtualOffset)
                    {
                        hi = mid - 1;
                    }
                    else if (virtualOffset >= block.VirtualOffset + block.UncompressedLength)
                    {
                        lo = mid + 1;
                    }
                    else
                    {
                        return mid;
                    }
                }

                return -1;
            }
        }

        private sealed class CabFileData
        {
            public string Name = string.Empty;
            public long Size;
            public long OffsetInFolder;
            public DateTimeOffset MTime;
            public CabFolder Folder = null!;
            public bool IsDirectory => (Attribs & 0x10) != 0; // A_NAME_IS_DIRECTORY
            public ushort Attribs;
        }

        public CabReader(Stream stream, bool ownsStream)
        {
            _stream = stream;
            _ownsStream = ownsStream;
            _streamLength = stream.Length;

            if (_streamLength < 36)
            {
                throw new ArchiveCorruptedException("CAB: truncated header");
            }

            stream.Position = 0;

            // CFHEADER（固定 36 字节）
            var signature = new byte[4];
            ReadExactly(stream, signature, 0, 4);
            if (signature[0] != (byte)'M' || signature[1] != (byte)'S' ||
                signature[2] != (byte)'C' || signature[3] != (byte)'F')
            {
                throw new ArchiveCorruptedException("CAB: bad signature");
            }

            stream.Position = 4;
            _ = ReadU32(stream); // reserved1
            _ = ReadU32(stream); // cbCabinet（仅作参考；个别写入器给出的值略大于实际文件长度）
            _ = ReadU32(stream); // reserved2
            var coffFiles = ReadU32(stream);
            _ = ReadU32(stream); // reserved3
            var verMinor = ReadByteOrCorrupt(stream);
            var verMajor = ReadByteOrCorrupt(stream);
            var cFolders = ReadU16(stream);
            var cFiles = ReadU16(stream);
            var flags = ReadU16(stream);
            _ = ReadU16(stream); // setID
            _ = ReadU16(stream); // iCabinet

            if (verMajor < 1 || verMajor > 3)
            {
                throw new UnsupportedFormatException($"CAB: unsupported version {verMajor}.{verMinor}");
            }

            // 可选保留区（RESERVE 标志）：cbCFHeader(2) + cbCFFolder(1) + cbCFData(1) + 保留头
            int headerReserve = 0;
            int folderReserve = 0;
            int dataReserve = 0;
            if ((flags & 0x0004) != 0)
            {
                headerReserve = ReadU16(stream);
                folderReserve = ReadByteOrCorrupt(stream);
                dataReserve = ReadByteOrCorrupt(stream);
                SkipBytes(stream, headerReserve, "header reserve");
            }

            // 多卷 CAB 的前/后卷字符串（本读取器不支持跨卷，仅跳过）
            if ((flags & 0x0001) != 0) // prev cabinet
            {
                SkipCString(stream);
                SkipCString(stream);
            }

            if ((flags & 0x0002) != 0) // next cabinet
            {
                SkipCString(stream);
                SkipCString(stream);
            }

            // CFFOLDER × cFolders
            var folders = new CabFolder[cFolders];
            for (var i = 0; i < cFolders; i++)
            {
                var dataStart = ReadU32(stream);
                var cDataBlocks = ReadU16(stream);
                var typeCompress = ReadU16(stream);

                if (folderReserve > 0)
                {
                    SkipBytes(stream, folderReserve, "folder reserve");
                }

                var method = typeCompress & 0x000F;
                if (method == CompressionQuantum)
                {
                    throw new UnsupportedFormatException(
                        "CAB: Quantum compression (method 2) is not supported; " +
                        "only NONE/MSZIP/LZX folders can be read.");
                }

                if (method != CompressionNone && method != CompressionMsZip && method != CompressionLzx)
                {
                    throw new UnsupportedFormatException(
                        $"CAB: unsupported compression method {method} (expected NONE/MSZIP/LZX)");
                }

                if (method == CompressionLzx)
                {
                    var windowBits = (typeCompress >> 8) & 0x1F;
                    if (windowBits < 15 || windowBits > 21)
                    {
                        throw new UnsupportedFormatException(
                            $"CAB: LZX window of {windowBits} bits is not supported (expected 15..21)");
                    }
                }

                var folder = new CabFolder
                {
                    DataOffset = dataStart,
                    CompressionType = typeCompress,
                };

                if (cDataBlocks > 0)
                {
                    if (dataStart >= _streamLength)
                    {
                        throw new ArchiveCorruptedException("CAB: folder data offset is beyond the stream");
                    }

                    ReadFolderBlocks(folder, cDataBlocks, dataReserve);
                }

                folders[i] = folder;
            }

            // CFFILE × cFiles（自 coffFiles 顺序排列）
            if (cFiles > 0)
            {
                if (coffFiles >= _streamLength)
                {
                    throw new ArchiveCorruptedException("CAB: file table offset is beyond the stream");
                }

                stream.Position = coffFiles;
                for (var i = 0; i < cFiles; i++)
                {
                    var size = ReadU32(stream);
                    var offsetInFolder = ReadU32(stream);
                    var folderIndex = ReadU16(stream);
                    var date = ReadU16(stream);
                    var time = ReadU16(stream);
                    var attribs = ReadU16(stream);

                    var name = ReadCString(stream);

                    // 跨卷 continuation 文件：本卷不完整，跳过（多卷 CAB 不支持）
                    if (folderIndex == 0xFFFD || folderIndex == 0xFFFE || folderIndex == 0xFFFF)
                    {
                        continue;
                    }

                    if (folderIndex >= folders.Length)
                    {
                        throw new ArchiveCorruptedException($"CAB: folder index {folderIndex} out of range");
                    }

                    var folder = folders[folderIndex];
                    var data = new CabFileData
                    {
                        Name = name,
                        Size = size,
                        OffsetInFolder = offsetInFolder,
                        Attribs = attribs,
                        Folder = folder,
                        MTime = DecodeDosDateTime(date, time),
                    };
                    _entries.Add((folder, new CabEntryView(data)));
                }
            }
        }

        /// <summary>
        /// 顺序读取一个 folder 的 CFDATA 块头，记录各块 payload 的物理位置与未压缩长度。
        /// </summary>
        private void ReadFolderBlocks(CabFolder folder, ushort cDataBlocks, int dataReserve)
        {
            _stream.Position = folder.DataOffset;
            long uncompressedTotal = 0;
            for (var i = 0; i < cDataBlocks; i++)
            {
                var csum = ReadU32(_stream);
                var cbData = ReadU16(_stream);
                var cbUncomp = ReadU16(_stream);
                _ = csum; // 校验和可选；读取器不做强校验（与既往行为一致）

                if (cbUncomp > MaxBlockSize)
                {
                    throw new ArchiveCorruptedException(
                        $"CAB: CFDATA uncompressed size {cbUncomp} exceeds 32 KiB");
                }

                if (dataReserve > 0)
                {
                    SkipBytes(_stream, dataReserve, "data reserve");
                }

                var payloadOffset = _stream.Position;
                if (cbData > 0 && payloadOffset + cbData > _streamLength)
                {
                    throw new ArchiveCorruptedException("CAB: CFDATA payload exceeds the stream length");
                }

                if (folder.Method == CompressionNone && cbUncomp > cbData)
                {
                    throw new ArchiveCorruptedException(
                        "CAB: stored CFDATA block is shorter than its declared uncompressed size");
                }

                folder.Blocks.Add(new CabDataBlock
                {
                    PayloadOffset = payloadOffset,
                    PayloadLength = cbData,
                    UncompressedLength = cbUncomp,
                    VirtualOffset = uncompressedTotal,
                });
                uncompressedTotal += cbUncomp;
                _stream.Position = payloadOffset + cbData;
            }

            folder.UncompressedLength = uncompressedTotal;
        }

        /// <summary>读取一个 CFDATA 块 payload 到指定缓冲区。</summary>
        private void ReadBlockPayload(CabDataBlock block, byte[] buffer)
        {
            lock (_ioLock)
            {
                _stream.Position = block.PayloadOffset;
                ReadExactly(_stream, buffer, 0, block.PayloadLength);
            }
        }

        private static ushort ReadU16(Stream s)
        {
            var lo = s.ReadByte();
            var hi = s.ReadByte();
            if (hi < 0)
            {
                throw new ArchiveCorruptedException("CAB: unexpected end of stream");
            }

            return (ushort)(lo | (hi << 8));
        }

        private static uint ReadU32(Stream s)
        {
            var b0 = s.ReadByte();
            var b1 = s.ReadByte();
            var b2 = s.ReadByte();
            var b3 = s.ReadByte();
            if (b3 < 0)
            {
                throw new ArchiveCorruptedException("CAB: unexpected end of stream");
            }

            return (uint)(b0 | (b1 << 8) | (b2 << 16) | (b3 << 24));
        }

        private static int ReadByteOrCorrupt(Stream s)
        {
            var b = s.ReadByte();
            if (b < 0) throw new ArchiveCorruptedException("CAB: unexpected end of stream");
            return b;
        }

        private static void ReadExactly(Stream s, byte[] buffer, int offset, int count)
        {
            var total = 0;
            while (total < count)
            {
                var n = s.Read(buffer, offset + total, count - total);
                if (n <= 0)
                {
                    throw new ArchiveCorruptedException("CAB: unexpected end of stream");
                }

                total += n;
            }
        }

        private static void SkipBytes(Stream s, int count, string what)
        {
            if (count <= 0) return;
            if (s.Position + count > s.Length)
            {
                throw new ArchiveCorruptedException($"CAB: truncated {what}");
            }

            s.Position += count;
        }

        private static string ReadCString(Stream stream)
        {
            var bytes = new List<byte>();
            while (true)
            {
                var b = stream.ReadByte();
                if (b == 0) break;
                if (b < 0) throw new ArchiveCorruptedException("CAB: unterminated string");
                bytes.Add((byte)b);
                if (bytes.Count > 65535)
                {
                    throw new ArchiveCorruptedException("CAB: unterminated string");
                }
            }

            return Encoding.UTF8.GetString(bytes.ToArray());
        }

        private static void SkipCString(Stream stream)
        {
            var length = 0;
            while (true)
            {
                var b = stream.ReadByte();
                if (b == 0) return;
                if (b < 0) throw new ArchiveCorruptedException("CAB: unterminated string");
                if (++length > 65535)
                {
                    throw new ArchiveCorruptedException("CAB: unterminated string");
                }
            }
        }

        private static DateTimeOffset DecodeDosDateTime(ushort date, ushort time)
        {
            try
            {
                var year = 1980 + (date >> 9);
                var month = (date >> 5) & 0xF;
                var day = date & 0x1F;
                var hour = time >> 11;
                var minute = (time >> 5) & 0x3F;
                var second = (time & 0x1F) * 2;
                return new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.Zero);
            }
            catch (ArgumentOutOfRangeException)
            {
                return new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
            }
        }

        public ArchiveFormatInfo Format { get; } = new(
            "CAB", new[] { ".cab" },
            FormatCapabilities.Read | FormatCapabilities.SeekableRead,
            FormatDescription);

        public IReadOnlyList<IArchiveEntry> Entries => _entries.ConvertAll(e => e.entry);

        public bool IsEncrypted => false;

        public Stream OpenEntryStream(IArchiveEntry entry)
        {
            foreach (var (_, view) in _entries)
            {
                if (!ReferenceEquals(view, entry))
                {
                    continue;
                }

                var data = ((CabEntryView)view).Data;
                if (data.IsDirectory)
                {
                    return Stream.Null;
                }

                if (data.OffsetInFolder < 0 ||
                    data.Size < 0 ||
                    data.OffsetInFolder + data.Size > data.Folder.UncompressedLength)
                {
                    throw new ArchiveCorruptedException(
                        $"CAB: entry '{data.Name}' lies outside its folder data");
                }

                return new CabinetFolderStream(this, data.Folder, data.OffsetInFolder, data.Size);
            }

            throw new ArgumentException("Entry does not belong to this archive", nameof(entry));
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

        public void Dispose()
        {
            if (_ownsStream) _stream.Dispose();
        }

        /// <summary>
        /// folder 数据流：把条目的虚拟偏移（拼接后的未压缩数据）翻译为 NONE 的物理偏移，
        /// 或驱动 MSZIP/LZX 顺序解压。支持正向 Seek（丢弃输出）与回退（从块 0 重启解码器）。
        /// </summary>
        private sealed class CabinetFolderStream : Stream
        {
            private readonly CabReader _owner;
            private readonly CabFolder _folder;
            private readonly long _start;   // 条目在 folder 虚拟空间中的起点
            private readonly long _length;
            private long _position;

            // MSZIP 状态
            private int _msZipBlockIndex;
            private int _msZipHistoryLength;
            private int _msZipOutputPos;
            private int _msZipOutputLength;
            private byte[] _msZipPayload = Array.Empty<byte>();
            private byte[] _msZipInput = Array.Empty<byte>();
            private readonly byte[] _msZipHistory = new byte[MaxBlockSize];
            private readonly byte[] _msZipOutput = new byte[MaxBlockSize * 2];

            // LZX 状态
            private CabPayloadReader? _lzxInput;
            private LzxDecoder? _lzx;

            // 解码器当前所在的 folder 虚拟位置
            private long _decoderPosition;

            public CabinetFolderStream(CabReader owner, CabFolder folder, long virtualStart, long length)
            {
                _owner = owner;
                _folder = folder;
                _start = virtualStart;
                _length = length;

                if (folder.Method == CompressionLzx)
                {
                    _lzxInput = new CabPayloadReader(owner, folder);
                    _lzx = new LzxDecoder(_lzxInput, folder.WindowBits, folder.UncompressedLength);
                }
            }

            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => _length;

            public override long Position
            {
                get => _position;
                set
                {
                    if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
                    _position = value;
                }
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (count <= 0) return 0;
                var remaining = _length - _position;
                if (remaining <= 0) return 0;

                var want = (int)Math.Min(count, remaining);
                int read;
                if (_folder.Method == CompressionNone)
                {
                    read = ReadStored(buffer, offset, want);
                }
                else
                {
                    EnsureDecoderPosition(_start + _position);
                    read = _folder.Method == CompressionMsZip
                        ? ReadMsZip(buffer, offset, want)
                        : _lzx!.Read(buffer, offset, want);
                }

                if (read <= 0 && want > 0)
                {
                    throw new ArchiveCorruptedException("CAB: compressed folder data ended unexpectedly");
                }

                _position += read;
                _decoderPosition += read;
                return read;
            }

            /// <summary>NONE：按块映射虚拟偏移到物理偏移后直接读取。</summary>
            private int ReadStored(byte[] buffer, int offset, int count)
            {
                var total = 0;
                while (total < count)
                {
                    var virtualOffset = _start + _position + total;
                    var index = _folder.FindBlock(virtualOffset);
                    if (index < 0)
                    {
                        throw new ArchiveCorruptedException("CAB: virtual offset beyond folder data");
                    }

                    var block = _folder.Blocks[index];
                    var inBlock = (int)(virtualOffset - block.VirtualOffset);
                    var available = Math.Min(block.UncompressedLength - inBlock, count - total);
                    if (available <= 0)
                    {
                        throw new ArchiveCorruptedException("CAB: invalid stored block layout");
                    }

                    lock (_owner._ioLock)
                    {
                        _owner._stream.Position = block.PayloadOffset + inBlock;
                        var n = _owner._stream.Read(buffer, offset + total, available);
                        if (n <= 0)
                        {
                            throw new ArchiveCorruptedException("CAB: truncated stored block");
                        }

                        total += n;
                    }
                }

                return total;
            }

            /// <summary>把解码器推进（或回退重启）到指定 folder 虚拟位置。</summary>
            private void EnsureDecoderPosition(long target)
            {
                if (target < _decoderPosition)
                {
                    ResetDecoder();
                }

                var skip = target - _decoderPosition;
                if (skip <= 0) return;

                var scratch = new byte[8192];
                while (skip > 0)
                {
                    var want = (int)Math.Min(skip, scratch.Length);
                    var n = _folder.Method == CompressionMsZip
                        ? ReadMsZip(scratch, 0, want)
                        : _lzx!.Read(scratch, 0, want);
                    if (n <= 0)
                    {
                        throw new ArchiveCorruptedException("CAB: folder data ended before the entry offset");
                    }

                    _decoderPosition += n;
                    skip -= n;
                }
            }

            private void ResetDecoder()
            {
                _decoderPosition = 0;
                if (_folder.Method == CompressionMsZip)
                {
                    _msZipBlockIndex = 0;
                    _msZipHistoryLength = 0;
                    _msZipOutputPos = 0;
                    _msZipOutputLength = 0;
                }
                else if (_folder.Method == CompressionLzx)
                {
                    _lzxInput!.Reset();
                    _lzx = new LzxDecoder(_lzxInput, _folder.WindowBits, _folder.UncompressedLength);
                }
            }

            /// <summary>
            /// MSZIP：每个 CFDATA 块的 payload 以 ASCII "CK" 开头，其后是一条完整的 raw deflate 流。
            /// 解压前拼一个 stored deflate 块来注入之前的 32 KiB 历史窗口，解压后丢弃注入部分。
            /// </summary>
            private int ReadMsZip(byte[] buffer, int offset, int count)
            {
                var total = 0;
                while (total < count)
                {
                    if (_msZipOutputPos == _msZipOutputLength)
                    {
                        if (_msZipBlockIndex >= _folder.Blocks.Count)
                        {
                            break;
                        }

                        DecodeMsZipBlock();
                    }

                    var n = Math.Min(count - total, _msZipOutputLength - _msZipOutputPos);
                    Buffer.BlockCopy(_msZipOutput, _msZipOutputPos, buffer, offset + total, n);
                    _msZipOutputPos += n;
                    total += n;
                }

                return total;
            }

            private void DecodeMsZipBlock()
            {
                var block = _folder.Blocks[_msZipBlockIndex++];
                if (block.PayloadLength < 2)
                {
                    throw new ArchiveCorruptedException("CAB MSZIP: CFDATA block is too short for the CK signature");
                }

                if (block.UncompressedLength == 0)
                {
                    throw new UnsupportedFormatException(
                        "CAB MSZIP: split CFDATA blocks (multi-volume cabinets) are not supported");
                }

                if (_msZipPayload.Length < block.PayloadLength)
                {
                    _msZipPayload = new byte[block.PayloadLength];
                }

                _owner.ReadBlockPayload(block, _msZipPayload);
                if (_msZipPayload[0] != (byte)'C' || _msZipPayload[1] != (byte)'K')
                {
                    throw new ArchiveCorruptedException("CAB MSZIP: missing CK signature in CFDATA block");
                }

                var historyLength = _msZipHistoryLength;
                var deflateLength = block.PayloadLength - 2;
                var inputLength = 5 + historyLength + deflateLength;
                if (_msZipInput.Length < inputLength)
                {
                    _msZipInput = new byte[inputLength];
                }

                // 合成 stored deflate 块：BFINAL=0、BTYPE=00、LEN/NLEN + 历史字节
                var p = 0;
                _msZipInput[p++] = 0;
                _msZipInput[p++] = (byte)(historyLength & 0xFF);
                _msZipInput[p++] = (byte)(historyLength >> 8);
                var inverse = ~historyLength & 0xFFFF;
                _msZipInput[p++] = (byte)(inverse & 0xFF);
                _msZipInput[p++] = (byte)(inverse >> 8);
                Buffer.BlockCopy(_msZipHistory, 0, _msZipInput, p, historyLength);
                p += historyLength;
                Buffer.BlockCopy(_msZipPayload, 2, _msZipInput, p, deflateLength);
                p += deflateLength;

                var expected = historyLength + block.UncompressedLength;
                var produced = 0;
                try
                {
                    using var input = new MemoryStream(_msZipInput, 0, p, writable: false);
                    using var deflate = new DeflateStream(input, CompressionMode.Decompress);
                    while (produced < expected)
                    {
                        var n = deflate.Read(_msZipOutput, produced, expected - produced);
                        if (n <= 0) break;
                        produced += n;
                    }
                }
                catch (InvalidDataException ex)
                {
                    throw new ArchiveCorruptedException("CAB MSZIP: invalid deflate stream", null, ex);
                }

                if (produced != expected)
                {
                    throw new ArchiveCorruptedException(
                        $"CAB MSZIP: block decompressed to {produced} bytes, expected {expected}");
                }

                // 保留最近 32 KiB 输出作为下一块的历史窗口
                var blockOutput = historyLength;
                var producedBlockBytes = block.UncompressedLength;
                if (producedBlockBytes >= MaxBlockSize)
                {
                    Buffer.BlockCopy(_msZipOutput, blockOutput + producedBlockBytes - MaxBlockSize,
                        _msZipHistory, 0, MaxBlockSize);
                    _msZipHistoryLength = MaxBlockSize;
                }
                else
                {
                    var keep = Math.Min(_msZipHistoryLength, MaxBlockSize - producedBlockBytes);
                    var drop = _msZipHistoryLength - keep;
                    if (drop > 0)
                    {
                        Buffer.BlockCopy(_msZipHistory, drop, _msZipHistory, 0, keep);
                    }

                    Buffer.BlockCopy(_msZipOutput, blockOutput, _msZipHistory, keep, producedBlockBytes);
                    _msZipHistoryLength = keep + producedBlockBytes;
                }

                _msZipOutputPos = blockOutput;
                _msZipOutputLength = blockOutput + producedBlockBytes;
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                var target = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => _position + offset,
                    SeekOrigin.End => _length + offset,
                    _ => throw new ArgumentOutOfRangeException(nameof(origin)),
                };

                if (target < 0)
                {
                    throw new IOException("Cannot seek before the beginning of the CAB entry stream.");
                }

                _position = target;
                return _position;
            }

            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
            }
        }

        /// <summary>把 folder 中所有 CFDATA payload 当成一条连续的字节流供给 LZX 解码器。</summary>
        private sealed class CabPayloadReader : ILzxInput
        {
            private readonly CabReader _owner;
            private readonly CabFolder _folder;
            private int _blockIndex;
            private byte[] _buffer = Array.Empty<byte>();
            private int _position;
            private int _length;

            public CabPayloadReader(CabReader owner, CabFolder folder)
            {
                _owner = owner;
                _folder = folder;
            }

            public void Reset()
            {
                _blockIndex = 0;
                _position = 0;
                _length = 0;
            }

            public int Read(byte[] buffer, int offset, int count)
            {
                var total = 0;
                while (total < count)
                {
                    if (_position == _length)
                    {
                        if (_blockIndex >= _folder.Blocks.Count)
                        {
                            break;
                        }

                        var block = _folder.Blocks[_blockIndex++];
                        if (_buffer.Length < block.PayloadLength)
                        {
                            _buffer = new byte[block.PayloadLength];
                        }

                        _owner.ReadBlockPayload(block, _buffer);
                        _position = 0;
                        _length = block.PayloadLength;
                        if (_length == 0) continue;
                    }

                    var n = Math.Min(count - total, _length - _position);
                    Buffer.BlockCopy(_buffer, _position, buffer, offset + total, n);
                    _position += n;
                    total += n;
                }

                return total;
            }
        }

        private sealed class CabEntryView : IArchiveEntry
        {
            public CabEntryView(CabFileData data)
            {
                Data = data;
            }

            public CabFileData Data { get; }

            public string FullName => Data.Name;
            public string Name => Data.Name;
            public long Size => Data.Size;
            public long CompressedSize => Data.Size;
            public DateTimeOffset? LastWriteTime => Data.MTime;
            public bool IsDirectory => Data.IsDirectory;
            public bool IsEncrypted => false;
            public string? EncryptionAlgorithm => null;
            public uint? Crc32 => null;
            public string? Comment => null;
        }
    }
}
