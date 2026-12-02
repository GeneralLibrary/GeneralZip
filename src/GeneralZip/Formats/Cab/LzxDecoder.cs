using System;

namespace GeneralZip.Formats.Cab;

/// <summary>
/// LZX 解码器的输入字节供给。CAB 中一个 folder 的压缩数据分散在多个 CFDATA 块里，
/// 去掉块头后的 payload 在逻辑上是一条连续的 LZX 位流；实现方按块顺序连续供给即可。
/// </summary>
internal interface ILzxInput
{
    /// <summary>读取最多 <paramref name="count"/> 字节；返回 0 表示输入结束。</summary>
    int Read(byte[] buffer, int offset, int count);
}

/// <summary>
/// 纯托管 LZX 解码器（CAB 专用，窗口 32 KiB ~ 2 MiB）。
/// 算法参考 MS-CAB 规范与 libmspack 的 lzxd.c，支持三种块：
/// VERBATIM（1）、ALIGNED（2）、UNCOMPRESSED（3），跨 CFDATA 保持解码状态，
/// 按 32 KiB 帧输出并在帧边界对齐位流，同时执行 Intel E8 预处理还原。
/// 不依赖任何第三方库或原生代码。
/// </summary>
/// <remarks>
/// 与 libmspack 的不同点：输出长度必须事先给出（CAB 的 CFDATA 未压缩长度之和），
/// 因此解码器可以精确判断最后一帧的大小；E8 变换只在首个 1 GiB（32768 帧）内进行。
/// 位流损坏时抛出 <see cref="ArchiveCorruptedException"/>，而不是静默输出错误数据。
/// </remarks>
internal sealed class LzxDecoder
{
    private const int FrameSize = 32768;
    private const int NumChars = 256;
    private const int MinMatch = 2;
    private const int NumPrimaryLengths = 7;
    private const int NumSecondaryLengths = 249;
    private const int PreTreeNumElements = 20;
    private const int AlignedNumElements = 8;
    private const int MaxHuffBits = 16;

    private const int BlockTypeVerbatim = 1;
    private const int BlockTypeAligned = 2;
    private const int BlockTypeUncompressed = 3;

    private const int PreTreeTableBits = 6;
    private const int MainTreeTableBits = 12;
    private const int LengthTableBits = 12;
    private const int AlignedTableBits = 7;

    // LZX 主树（literal + 位置槽）的最大符号数：256 + 290 * 8
    private const int MainTreeMaxSymbols = NumChars + 290 * 8;
    private const int LengthMaxSymbols = NumSecondaryLengths + 1;
    private const int LengthTableSize = (1 << LengthTableBits) + LengthMaxSymbols * 2;
    private const int MainTreeTableSize = MainTreeMaxSymbols * 4;
    private const int PreTreeTableSize = (1 << PreTreeTableBits) + PreTreeNumElements * 2;
    private const int AlignedTableSize = (1 << AlignedTableBits) + AlignedNumElements * 2;

    // LZX 位置槽：窗口位数 15..21 对应的槽数（最后几个用于 LZX DELTA 的超大窗口，留作参考）
    private static readonly int[] PositionSlots = { 30, 32, 34, 36, 38, 42, 50, 66, 98, 162, 290 };

    // 每个位置槽对应的额外位数与基址（由算法生成，避免手写 290 项表出错）
    private static readonly byte[] ExtraBits = BuildExtraBits();
    private static readonly int[] PositionBase = BuildPositionBase();

    private readonly ILzxInput _input;
    private readonly int _windowSize;
    private readonly long _outputLength;
    private readonly int _numOffsets;
    private readonly byte[] _window;
    private readonly byte[] _frameBuffer = new byte[FrameSize];

    // 输入字节缓冲与位缓冲
    private readonly byte[] _inBuffer = new byte[4096];
    private int _inPos;
    private int _inEnd;
    private bool _inputEnded;
    private uint _bitBuffer;
    private int _bitsLeft;

    // Huffman 码长表与解码表（码长数组尾部留出越界安全区，读取码长时仍会显式校验）
    private readonly byte[] _preTreeLen = new byte[PreTreeNumElements + 64];
    private readonly ushort[] _preTreeTable = new ushort[PreTreeTableSize];
    private readonly byte[] _mainTreeLen = new byte[MainTreeMaxSymbols + 64];
    private readonly ushort[] _mainTreeTable = new ushort[MainTreeTableSize];
    private readonly byte[] _lengthLen = new byte[LengthMaxSymbols + 64];
    private readonly ushort[] _lengthTable = new ushort[LengthTableSize];
    private readonly byte[] _alignedLen = new byte[AlignedNumElements + 64];
    private readonly ushort[] _alignedTable = new ushort[AlignedTableSize];
    private bool _lengthTreeEmpty;
    private bool _alignedTreeEmpty;

    // 解码状态
    private uint _r0 = 1;
    private uint _r1 = 1;
    private uint _r2 = 1;
    private int _blockType;
    private int _blockLength;
    private int _blockRemaining;
    private bool _headerRead;
    private int _intelFileSize;
    private bool _intelStarted;
    private int _frameIndex;
    private long _decoded;          // 已解码（= 已交付）的字节数，帧解码开始时即帧起点
    private int _framePosn;         // 当前帧在窗口中的起点
    private int _windowPosn;        // 当前写入位置
    private int _pendingPos;
    private int _pendingLen;

    public LzxDecoder(ILzxInput input, int windowBits, long outputLength)
    {
        if (input == null) throw new ArgumentNullException(nameof(input));
        if (windowBits < 15 || windowBits > 21)
        {
            throw new ArgumentOutOfRangeException(nameof(windowBits), "LZX window bits must be 15..21");
        }

        if (outputLength < 0) throw new ArgumentOutOfRangeException(nameof(outputLength));

        _input = input;
        _windowSize = 1 << windowBits;
        _outputLength = outputLength;
        _numOffsets = PositionSlots[windowBits - 15] << 3;
        _window = new byte[_windowSize];
    }

    /// <summary>
    /// 顺序读取解压后的字节，最多 <paramref name="count"/> 个；返回 0 表示 folder 数据已结束。
    /// </summary>
    public int Read(byte[] buffer, int offset, int count)
    {
        if (buffer == null) throw new ArgumentNullException(nameof(buffer));
        if (offset < 0 || count < 0 || offset + count > buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        var total = 0;
        while (total < count)
        {
            if (_pendingPos == _pendingLen)
            {
                if (_decoded >= _outputLength)
                {
                    break;
                }

                DecodeFrame();
            }

            var n = Math.Min(count - total, _pendingLen - _pendingPos);
            Buffer.BlockCopy(_frameBuffer, _pendingPos, buffer, offset + total, n);
            _pendingPos += n;
            total += n;
        }

        return total;
    }

    /// <summary>解码一个完整的 LZX 帧（最后一帧可能不足 32 KiB）。</summary>
    private void DecodeFrame()
    {
        var remaining = _outputLength - _decoded;
        if (remaining <= 0) return;
        var frameSize = (int)Math.Min(FrameSize, remaining);

        // LZX 流头（仅一次）：1 位标志 + 可选的 32 位 Intel 文件大小
        if (!_headerRead)
        {
            _headerRead = true;
            if (ReadBits(1) != 0)
            {
                var hi = ReadBits(16);
                var lo = ReadBits(16);
                _intelFileSize = (hi << 16) | lo;
            }
        }

        var frameStart = _framePosn;
        var bytesTodo = frameSize;
        while (bytesTodo > 0)
        {
            if (_blockRemaining == 0)
            {
                ReadBlockHeader();
            }

            var thisRun = Math.Min(_blockRemaining, bytesTodo);
            bytesTodo -= thisRun;
            _blockRemaining -= thisRun;

            switch (_blockType)
            {
                case BlockTypeVerbatim:
                case BlockTypeAligned:
                    DecodeCompressedBlock(thisRun);
                    break;
                case BlockTypeUncompressed:
                    DecodeUncompressedBlock(thisRun);
                    break;
                default:
                    throw Corrupt("invalid LZX block type");
            }
        }

        // 帧必须恰好填满（CAB 保证匹配不跨 32 KiB 帧边界）
        if (_windowPosn - frameStart != frameSize)
        {
            throw Corrupt("LZX frame size mismatch");
        }

        // 帧边界重新对齐位流（CAB 的 LZX 位流在 32 KiB 输出帧边界上对齐）
        if (_bitsLeft > 0)
        {
            EnsureBits(16);
        }

        var align = _bitsLeft & 15;
        if (align != 0)
        {
            RemoveBits(align);
        }

        // 取出该帧并做 Intel E8 还原
        Buffer.BlockCopy(_window, frameStart, _frameBuffer, 0, frameSize);
        ApplyIntelE8(frameSize);

        _pendingPos = 0;
        _pendingLen = frameSize;
        _decoded += frameSize;
        _frameIndex++;

        // 推进窗口位置：整帧解码后 windowPosn 一定落在帧边界（可能是窗口末尾）
        if (_windowPosn == _windowSize)
        {
            _windowPosn = 0;
        }

        _framePosn = _windowPosn;
    }

    private void ReadBlockHeader()
    {
        // 上一块是奇数长度的 UNCOMPRESSED 块时，跳过 1 字节填充
        if (_blockType == BlockTypeUncompressed && (_blockLength & 1) != 0)
        {
            ReadRawByte();
        }

        _blockType = ReadBits(3);
        var hi = ReadBits(16);
        var lo = ReadBits(8);
        _blockLength = (hi << 8) | lo;
        _blockRemaining = _blockLength;

        if (_blockLength <= 0)
        {
            throw Corrupt("LZX block has zero length");
        }

        switch (_blockType)
        {
            case BlockTypeAligned:
                for (var i = 0; i < AlignedNumElements; i++)
                {
                    _alignedLen[i] = (byte)ReadBits(3);
                }

                _alignedTreeEmpty = false;
                if (!MakeDecodeTable(AlignedNumElements, AlignedTableBits, _alignedLen, _alignedTable))
                {
                    for (var i = 0; i < AlignedNumElements; i++)
                    {
                        if (_alignedLen[i] != 0)
                        {
                            throw Corrupt("invalid LZX aligned offset tree");
                        }
                    }

                    _alignedTreeEmpty = true;
                }

                ReadVerbatimHeader();
                break;

            case BlockTypeVerbatim:
                ReadVerbatimHeader();
                break;

            case BlockTypeUncompressed:
                _intelStarted = true;

                // 读 1..16 位零填充，把位缓冲对齐到 16 位边界
                if (_bitsLeft == 0)
                {
                    EnsureBits(16);
                }

                _bitsLeft = 0;
                _bitBuffer = 0;

                _r0 = ReadRawUInt32();
                _r1 = ReadRawUInt32();
                _r2 = ReadRawUInt32();
                if (_r0 >= _windowSize || _r1 >= _windowSize || _r2 >= _windowSize)
                {
                    throw Corrupt("LZX uncompressed block has overlong R0/R1/R2");
                }

                break;

            default:
                throw Corrupt("invalid LZX block type");
        }
    }

    private void ReadVerbatimHeader()
    {
        ReadLengths(_mainTreeLen, 0, NumChars);
        ReadLengths(_mainTreeLen, NumChars, NumChars + _numOffsets);
        if (!MakeDecodeTable(MainTreeMaxSymbols, MainTreeTableBits, _mainTreeLen, _mainTreeTable))
        {
            throw Corrupt("invalid LZX main tree");
        }

        // 主树包含字面量 0xE8 时，需要执行 E8 还原
        if (_mainTreeLen[0xE8] != 0)
        {
            _intelStarted = true;
        }

        ReadLengths(_lengthLen, 0, NumSecondaryLengths);
        _lengthTreeEmpty = false;
        if (!MakeDecodeTable(LengthMaxSymbols, LengthTableBits, _lengthLen, _lengthTable))
        {
            // 有些 CAB 的 length 树完全为空（没有任何匹配），这是合法的
            for (var i = 0; i < LengthMaxSymbols; i++)
            {
                if (_lengthLen[i] != 0)
                {
                    throw Corrupt("invalid LZX length tree");
                }
            }

            _lengthTreeEmpty = true;
        }
    }

    private void DecodeCompressedBlock(int thisRun)
    {
        while (thisRun > 0)
        {
            var mainElement = ReadHuffSym(_mainTreeTable, _mainTreeLen, MainTreeMaxSymbols, MainTreeTableBits);
            if (mainElement < NumChars)
            {
                _window[_windowPosn++] = (byte)mainElement;
                thisRun--;
                continue;
            }

            mainElement -= NumChars;
            var matchLength = mainElement & NumPrimaryLengths;
            if (matchLength == NumPrimaryLengths)
            {
                if (_lengthTreeEmpty)
                {
                    throw Corrupt("LZX length symbol required but the length tree is empty");
                }

                matchLength += ReadHuffSym(_lengthTable, _lengthLen, LengthMaxSymbols, LengthTableBits);
            }

            matchLength += MinMatch;

            var slot = mainElement >> 3;
            uint matchOffset;
            switch (slot)
            {
                case 0:
                    matchOffset = _r0;
                    break;
                case 1:
                    matchOffset = _r1;
                    _r1 = _r0;
                    _r0 = matchOffset;
                    break;
                case 2:
                    matchOffset = _r2;
                    _r2 = _r0;
                    _r0 = matchOffset;
                    break;
                default:
                    var extra = ExtraBitCount(slot);
                    matchOffset = (uint)(PositionBase[slot] - 2);
                    if (extra >= 3 && _blockType == BlockTypeAligned)
                    {
                        if (extra > 3)
                        {
                            matchOffset += (uint)(ReadBits(extra - 3) << 3);
                        }

                        if (_alignedTreeEmpty)
                        {
                            throw Corrupt("LZX aligned symbol required but the aligned tree is empty");
                        }

                        matchOffset += (uint)ReadHuffSym(_alignedTable, _alignedLen, AlignedNumElements, AlignedTableBits);
                    }
                    else if (extra > 0)
                    {
                        matchOffset += (uint)ReadBits(extra);
                    }

                    _r2 = _r1;
                    _r1 = _r0;
                    _r0 = matchOffset;
                    break;
            }

            if (matchOffset == 0 || matchOffset > _windowSize)
            {
                throw Corrupt("LZX match offset out of window");
            }

            var absolutePosition = _decoded + (_windowPosn - _framePosn);
            if (matchOffset > absolutePosition)
            {
                throw Corrupt("LZX match offset before start of stream");
            }

            if (matchLength > thisRun)
            {
                throw Corrupt("LZX match crosses a block or frame boundary");
            }

            if (_windowPosn + matchLength > _windowSize)
            {
                throw Corrupt("LZX match runs over the window");
            }

            var dest = _windowPosn;
            var src = dest - (int)matchOffset;
            if (src < 0)
            {
                src += _windowSize;
            }

            for (var i = 0; i < matchLength; i++)
            {
                _window[dest] = _window[src];
                dest++;
                src++;
                if (dest == _windowSize) dest = 0;
                if (src == _windowSize) src = 0;
            }

            _windowPosn = dest;
            thisRun -= matchLength;
        }
    }

    private void DecodeUncompressedBlock(int thisRun)
    {
        while (thisRun > 0)
        {
            EnsureInputByte();
            var available = _inEnd - _inPos;
            var n = Math.Min(thisRun, available);
            Buffer.BlockCopy(_inBuffer, _inPos, _window, _windowPosn, n);
            _inPos += n;
            _windowPosn += n;
            thisRun -= n;
        }
    }

    /// <summary>读取 Huffman 码长表：先用 20 个符号的预置树描述，再做游程编码。</summary>
    private void ReadLengths(byte[] lens, int first, int last)
    {
        for (var i = 0; i < PreTreeNumElements; i++)
        {
            _preTreeLen[i] = (byte)ReadBits(4);
        }

        if (!MakeDecodeTable(PreTreeNumElements, PreTreeTableBits, _preTreeLen, _preTreeTable))
        {
            throw Corrupt("invalid LZX pretree");
        }

        var x = first;
        while (x < last)
        {
            var z = ReadHuffSym(_preTreeTable, _preTreeLen, PreTreeNumElements, PreTreeTableBits);
            if (z == 17)
            {
                var run = ReadBits(4) + 4;
                if (x + run > last) throw Corrupt("LZX code length run overruns table");
                while (run-- > 0) lens[x++] = 0;
            }
            else if (z == 18)
            {
                var run = ReadBits(5) + 20;
                if (x + run > last) throw Corrupt("LZX code length run overruns table");
                while (run-- > 0) lens[x++] = 0;
            }
            else if (z == 19)
            {
                var run = ReadBits(1) + 4;
                var value = ReadHuffSym(_preTreeTable, _preTreeLen, PreTreeNumElements, PreTreeTableBits);
                if (value >= 17) throw Corrupt("invalid LZX code length symbol");
                if (x + run > last) throw Corrupt("LZX code length run overruns table");
                var delta = lens[x] - value;
                if (delta < 0) delta += 17;
                while (run-- > 0) lens[x++] = (byte)delta;
            }
            else
            {
                var delta = lens[x] - z;
                if (delta < 0) delta += 17;
                lens[x++] = (byte)delta;
            }
        }
    }

    private int ReadHuffSym(ushort[] table, byte[] lens, int maxSymbols, int tableBits)
    {
        EnsureBits(MaxHuffBits);
        var sym = table[PeekBits(tableBits)];
        if (sym >= maxSymbols)
        {
            var index = 1 << (32 - tableBits);
            do
            {
                index >>= 1;
                if (index == 0)
                {
                    throw Corrupt("invalid LZX huffman code");
                }

                var next = (sym << 1) | (((_bitBuffer & (uint)index) != 0) ? 1 : 0);
                if ((uint)next >= (uint)table.Length)
                {
                    throw Corrupt("invalid LZX huffman code");
                }

                sym = table[next];
            } while (sym >= maxSymbols);
        }

        var length = lens[sym];
        if (length == 0)
        {
            throw Corrupt("LZX huffman symbol with zero code length");
        }

        RemoveBits(length);
        return sym;
    }

    private int ReadBits(int nbits)
    {
        if (nbits <= 0) return 0;
        EnsureBits(nbits);
        var value = (int)(_bitBuffer >> (32 - nbits));
        RemoveBits(nbits);
        return value;
    }

    private void EnsureBits(int nbits)
    {
        while (_bitsLeft < nbits)
        {
            ReadBitChunk();
        }
    }

    /// <summary>从输入读取 2 字节（小端 16 位）注入 MSB 位缓冲。</summary>
    private void ReadBitChunk()
    {
        EnsureInputByte();
        var b0 = _inBuffer[_inPos++];
        EnsureInputByte();
        var b1 = _inBuffer[_inPos++];
        var chunk = (uint)((b1 << 8) | b0);
        _bitBuffer |= chunk << (16 - _bitsLeft);
        _bitsLeft += 16;
    }

    private int PeekBits(int nbits) => (int)(_bitBuffer >> (32 - nbits));

    private void RemoveBits(int nbits)
    {
        _bitBuffer <<= nbits;
        _bitsLeft -= nbits;
    }

    /// <summary>读取原始字节（用于 UNCOMPRESSED 块头与数据），必要时填充输入缓冲。</summary>
    private byte ReadRawByte()
    {
        EnsureInputByte();
        return _inBuffer[_inPos++];
    }

    private uint ReadRawUInt32()
        => (uint)(ReadRawByte() | (ReadRawByte() << 8) | (ReadRawByte() << 16) | (ReadRawByte() << 24));

    private void EnsureInputByte()
    {
        if (_inPos < _inEnd) return;

        if (_inputEnded)
        {
            throw Corrupt("unexpected end of LZX input");
        }

        var read = _input.Read(_inBuffer, 0, _inBuffer.Length);
        if (read <= 0)
        {
            // 与 libmspack 一致：允许 16 位预读越界 2 字节，但只允许一次
            _inputEnded = true;
            _inBuffer[0] = 0;
            _inBuffer[1] = 0;
            _inPos = 0;
            _inEnd = 2;
            return;
        }

        _inPos = 0;
        _inEnd = read;
    }

    /// <summary>Intel E8 调用地址还原（仅对已标记 Intel 的 LZX 流）。</summary>
    private void ApplyIntelE8(int frameSize)
    {
        if (!_intelStarted || _intelFileSize == 0 || _frameIndex >= 32768 || frameSize <= 10)
        {
            return;
        }

        var curpos = (int)_decoded;
        var fileSize = _intelFileSize;
        var dataEnd = frameSize - 10;
        var i = 0;
        while (i < dataEnd)
        {
            if (_frameBuffer[i] != 0xE8)
            {
                i++;
                curpos++;
                continue;
            }

            var absolute = _frameBuffer[i + 1]
                | (_frameBuffer[i + 2] << 8)
                | (_frameBuffer[i + 3] << 16)
                | (_frameBuffer[i + 4] << 24);

            if (absolute >= -curpos && absolute < fileSize)
            {
                var relative = absolute >= 0 ? absolute - curpos : absolute + fileSize;
                _frameBuffer[i + 1] = (byte)relative;
                _frameBuffer[i + 2] = (byte)(relative >> 8);
                _frameBuffer[i + 3] = (byte)(relative >> 16);
                _frameBuffer[i + 4] = (byte)(relative >> 24);
            }

            i += 5;
            curpos += 5;
        }
    }

    private static int ExtraBitCount(int slot)
    {
        if (slot < 4) return 0;
        if (slot < 36) return (slot / 2) - 1;
        return 17;
    }

    private static byte[] BuildExtraBits()
    {
        var table = new byte[36];
        for (var i = 0; i < table.Length; i++)
        {
            table[i] = (byte)ExtraBitCount(i);
        }

        return table;
    }

    private static int[] BuildPositionBase()
    {
        var table = new int[290];
        table[0] = 0;
        for (var i = 1; i < table.Length; i++)
        {
            table[i] = table[i - 1] + (1 << (i - 1 < 36 ? ExtraBits[i - 1] : 17));
        }

        return table;
    }

    /// <summary>
    /// 由码长表构建 MSB 顺序的快速 Huffman 解码表（移植自 libmspack 的 make_decode_table）。
    /// 返回 false 表示码长表非法或为空树（调用方若允许空树需自行检验码长全零）。
    /// </summary>
    private static bool MakeDecodeTable(int nsyms, int nbits, byte[] length, ushort[] table)
    {
        uint pos = 0;
        var tableMask = 1u << nbits;
        var bitMask = tableMask >> 1;

        for (var bitNum = 1; bitNum <= nbits; bitNum++)
        {
            for (var sym = 0; sym < nsyms; sym++)
            {
                if (length[sym] != bitNum) continue;

                var leaf = pos;
                pos += bitMask;
                if (pos > tableMask) return false;

                for (var fill = bitMask; fill > 0; fill--)
                {
                    table[(int)leaf++] = (ushort)sym;
                }
            }

            bitMask >>= 1;
        }

        if (pos == tableMask) return true;

        for (var sym = pos; sym < tableMask; sym++)
        {
            table[(int)sym] = 0xFFFF;
        }

        var nextSymbol = (tableMask >> 1) < nsyms ? (uint)nsyms : (tableMask >> 1);
        var end = nextSymbol + (uint)nsyms;
        pos <<= 16;
        tableMask <<= 16;
        bitMask = 1u << 15;

        for (var bitNum = nbits + 1; bitNum <= MaxHuffBits; bitNum++)
        {
            for (var sym = 0; sym < nsyms; sym++)
            {
                if (length[sym] != bitNum) continue;

                if (pos >= tableMask) return false;

                var leaf = pos >> 16;
                for (var fill = 0; fill < bitNum - nbits; fill++)
                {
                    if (table[(int)leaf] == 0xFFFF)
                    {
                        if (nextSymbol >= end) return false;
                        table[(int)(nextSymbol << 1)] = 0xFFFF;
                        table[(int)((nextSymbol << 1) + 1)] = 0xFFFF;
                        table[(int)leaf] = (ushort)nextSymbol++;
                    }

                    leaf = (uint)(table[(int)leaf] << 1);
                    if (((pos >> (15 - fill)) & 1) != 0) leaf++;
                }

                table[(int)leaf] = (ushort)sym;
                pos += bitMask;
            }

            bitMask >>= 1;
        }

        return pos == tableMask;
    }

    private static ArchiveCorruptedException Corrupt(string message)
        => new("CAB LZX: " + message);
}
