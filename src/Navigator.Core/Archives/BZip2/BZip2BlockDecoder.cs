using System.Runtime.CompilerServices;

namespace Navigator.Core.Archives.BZip2;

/// <summary>
/// One parsed bzip2 block, ready for the inverse Burrows–Wheeler walk: <see cref="Links"/> holds each byte in its low
/// 8 bits and the next position in the upper 24.
/// </summary>
internal sealed class BZip2ParsedBlock
{
    public int[] Links = [];

    public int Length;

    public int Start;

    public uint ExpectedCrc;
}

/// <summary>
/// Reads bzip2 streams block by block: header, Huffman tables, move-to-front and zero-run decoding, then the
/// inverse-transform links. Concatenated streams (pbzip2, lbzip2, "cat a.bz2 b.bz2") are read as one.
/// Every malformed input ends in <see cref="InvalidDataException"/>; no length or index is trusted unchecked.
/// </summary>
internal sealed class BZip2BlockDecoder
{
    private const int LookupBits = 10;
    private const int LookupSize = 1 << LookupBits;
    private const int LengthSlots = BZip2Format.MaxCodeLength + 1;

    private readonly Stream _input;
    private readonly byte[] _buffer = new byte[64 * 1024];
    private int _bufferPosition;
    private int _bufferLength;
    private ulong _bits;
    private int _bitCount;
    private bool _inputEnded;

    private bool _inStream;
    private bool _anyStream;
    private int _capacity;
    private uint _combinedCrc;

    // Huffman decoding tables, one slice per group.
    private readonly int[] _lookup = new int[BZip2Format.MaxGroups * LookupSize];
    private readonly int[] _limit = new int[BZip2Format.MaxGroups * LengthSlots];
    private readonly int[] _firstCode = new int[BZip2Format.MaxGroups * LengthSlots];
    private readonly int[] _offset = new int[BZip2Format.MaxGroups * LengthSlots];
    private readonly int[] _permutation = new int[BZip2Format.MaxGroups * BZip2Format.MaxAlphaSize];
    private readonly int[] _minLength = new int[BZip2Format.MaxGroups];
    private readonly int[] _maxLength = new int[BZip2Format.MaxGroups];
    private readonly byte[] _selectors = new byte[32_768];
    private readonly byte[] _lengths = new byte[BZip2Format.MaxAlphaSize];

    public BZip2BlockDecoder(Stream input) => _input = input;

    /// <summary>Parses the next block into <paramref name="block"/>; false at the end of the data.</summary>
    public bool ReadBlock(BZip2ParsedBlock block)
    {
        while (true)
        {
            if (!_inStream && !StartStream())
                return false;

            var magic = ((ulong)ReadBits(24) << 24) | ReadBits(24);
            if (magic == BZip2Format.EndMagic)
            {
                var stored = ReadBits(32);
                if (stored != _combinedCrc)
                    throw Corrupt("stream CRC mismatch");
                _inStream = false;
                DropToByteBoundary();
                continue;
            }

            if (magic != BZip2Format.BlockMagic)
                throw Corrupt("bad block header");

            block.ExpectedCrc = ReadBits(32);
            if (ReadBits(1) != 0)
                throw Corrupt("randomised blocks (bzip2 0.9.0 and older) are not supported");
            var origin = (int)ReadBits(24);
            ParseBlock(block, origin);
            _combinedCrc = BZip2Crc.Combine(_combinedCrc, block.ExpectedCrc);
            return true;
        }
    }

    private bool StartStream()
    {
        Fill();
        if (_anyStream && _bitCount == 0)
            return false;
        if (_bitCount < 32)
        {
            if (_anyStream)
                return false; // a few trailing bytes that are not a stream: ignored, like bzip2 does
            throw Corrupt("not a bzip2 stream");
        }

        var header = (uint)(_bits >> 32);
        var level = (int)(header & 0xFF) - '0';
        if ((header >> 8) != 0x425A68 /* "BZh" */ || level is < 1 or > 9)
        {
            if (_anyStream)
                return false;
            throw Corrupt("not a bzip2 stream");
        }

        SkipBits(32);
        _capacity = BZip2Format.BlockCapacity(level);
        _combinedCrc = 0;
        _inStream = true;
        _anyStream = true;
        return true;
    }

    private void ParseBlock(BZip2ParsedBlock block, int origin)
    {
        // Symbol map: which byte values occur.
        Span<byte> seqToUnseq = stackalloc byte[256];
        var inUseCount = 0;
        var ranges = ReadBits(16);
        for (var range = 0; range < 16; range++)
        {
            if ((ranges & (0x8000u >> range)) == 0)
                continue;
            var bits = ReadBits(16);
            for (var j = 0; j < 16; j++)
            {
                if ((bits & (0x8000u >> j)) != 0)
                    seqToUnseq[inUseCount++] = (byte)((range << 4) + j);
            }
        }

        if (inUseCount == 0)
            throw Corrupt("empty symbol map");
        var alphaSize = inUseCount + 2;

        var groups = (int)ReadBits(3);
        if (groups is < BZip2Format.MinGroups or > BZip2Format.MaxGroups)
            throw Corrupt("bad table count");
        var selectorCount = (int)ReadBits(15);
        if (selectorCount < 1)
            throw Corrupt("no selectors");

        Span<byte> order = stackalloc byte[BZip2Format.MaxGroups];
        for (var t = 0; t < groups; t++)
            order[t] = (byte)t;
        for (var i = 0; i < selectorCount; i++)
        {
            var position = 0;
            while (ReadBits(1) != 0)
            {
                if (++position >= groups)
                    throw Corrupt("bad selector");
            }

            var selected = order[position];
            for (var k = position; k > 0; k--)
                order[k] = order[k - 1];
            order[0] = selected;
            _selectors[i] = selected;
        }

        for (var t = 0; t < groups; t++)
        {
            var current = (int)ReadBits(5);
            for (var v = 0; v < alphaSize; v++)
            {
                while (true)
                {
                    if (current is < 1 or > BZip2Format.MaxCodeLength)
                        throw Corrupt("bad code length");
                    if (ReadBits(1) == 0)
                        break;
                    current += ReadBits(1) == 0 ? 1 : -1;
                }

                _lengths[v] = (byte)current;
            }

            BuildTable(t, alphaSize);
        }

        DecodeSymbols(block, seqToUnseq[..inUseCount], alphaSize, selectorCount);

        if (origin >= block.Length)
            throw Corrupt("bad origin pointer");
        block.Start = block.Links[origin] >> 8;
    }

    private void DecodeSymbols(BZip2ParsedBlock block, ReadOnlySpan<byte> seqToUnseq, int alphaSize, int selectorCount)
    {
        if (block.Links.Length < _capacity)
            block.Links = new int[_capacity];
        var links = block.Links;
        var capacity = _capacity;
        var endOfBlock = alphaSize - 1;

        Span<byte> mtf = stackalloc byte[256];
        seqToUnseq.CopyTo(mtf);
        Span<int> counts = stackalloc int[256];
        counts.Clear();

        var length = 0;
        var selector = 0;
        var groupRemaining = 0;
        var table = 0;
        var run = 0;
        var weight = 1;

        while (true)
        {
            if (groupRemaining == 0)
            {
                if (selector >= selectorCount)
                    throw Corrupt("selectors exhausted");
                table = _selectors[selector++];
                groupRemaining = BZip2Format.GroupSize;
            }

            groupRemaining--;
            var symbol = DecodeSymbol(table);

            if (symbol <= BZip2Format.RunB)
            {
                run += (symbol + 1) * weight;
                weight <<= 1;
                if (run > capacity)
                    throw Corrupt("run exceeds block size");
                continue;
            }

            if (run > 0)
            {
                if (length + run > capacity)
                    throw Corrupt("block too large");
                var value = mtf[0];
                links.AsSpan(length, run).Fill(value);
                counts[value] += run;
                length += run;
                run = 0;
                weight = 1;
            }

            if (symbol == endOfBlock)
                break;

            if (length >= capacity)
                throw Corrupt("block too large");

            var position = symbol - 1;
            var moved = mtf[position];
            if (position < 16)
            {
                for (var k = position; k > 0; k--)
                    mtf[k] = mtf[k - 1];
            }
            else
            {
                mtf[..position].CopyTo(mtf[1..]);
            }

            mtf[0] = moved;
            links[length++] = moved;
            counts[moved]++;
        }

        if (length == 0)
            throw Corrupt("empty block");
        block.Length = length;

        // Counts become the first position of each byte value in the sorted (first) column.
        var sum = 0;
        for (var i = 0; i < 256; i++)
        {
            var c = counts[i];
            counts[i] = sum;
            sum += c;
        }

        for (var i = 0; i < length; i++)
        {
            var value = links[i] & 0xFF;
            links[counts[value]++] |= i << 8;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int DecodeSymbol(int table)
    {
        if (_bitCount < BZip2Format.MaxCodeLength)
            Fill();
        var entry = _lookup[(table << LookupBits) + (int)(_bits >> (64 - LookupBits))];
        if (entry != 0)
        {
            var length = entry & 31;
            if (length > _bitCount)
                throw Truncated();
            _bits <<= length;
            _bitCount -= length;
            return entry >> 5;
        }

        return DecodeLongSymbol(table);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int DecodeLongSymbol(int table)
    {
        var maximum = _maxLength[table];
        var peek = (int)(_bits >> (64 - maximum));
        var slot = table * LengthSlots;
        for (var length = Math.Max(LookupBits + 1, _minLength[table]); length <= maximum; length++)
        {
            var code = peek >> (maximum - length);
            if (code < _limit[slot + length])
            {
                if (length > _bitCount)
                    throw Truncated();
                _bits <<= length;
                _bitCount -= length;
                return _permutation[(table * BZip2Format.MaxAlphaSize) + _offset[slot + length] + code - _firstCode[slot + length]];
            }
        }

        throw Corrupt("bad Huffman code");
    }

    private void BuildTable(int table, int alphaSize)
    {
        Span<int> count = stackalloc int[LengthSlots];
        count.Clear();
        int minimum = BZip2Format.MaxCodeLength, maximum = 0;
        for (var v = 0; v < alphaSize; v++)
        {
            int length = _lengths[v];
            count[length]++;
            minimum = Math.Min(minimum, length);
            maximum = Math.Max(maximum, length);
        }

        _minLength[table] = minimum;
        _maxLength[table] = maximum;

        var slot = table * LengthSlots;
        var code = 0;
        var offset = 0;
        for (var length = 1; length <= BZip2Format.MaxCodeLength; length++)
        {
            _firstCode[slot + length] = code;
            _offset[slot + length] = offset;
            _limit[slot + length] = code + count[length];
            if (code + count[length] > 1 << length)
                throw Corrupt("oversubscribed Huffman table");
            offset += count[length];
            code = (code + count[length]) << 1;
        }

        // Symbols in canonical order, and the direct lookup for codes up to LookupBits long.
        var permutation = _permutation.AsSpan(table * BZip2Format.MaxAlphaSize, BZip2Format.MaxAlphaSize);
        var lookup = _lookup.AsSpan(table << LookupBits, LookupSize);
        lookup.Clear();
        Span<int> next = stackalloc int[LengthSlots];
        for (var length = 1; length <= BZip2Format.MaxCodeLength; length++)
            next[length] = _offset[slot + length];
        for (var v = 0; v < alphaSize; v++)
        {
            int length = _lengths[v];
            var index = next[length]++;
            permutation[index] = v;
            if (length > LookupBits)
                continue;
            var canonical = _firstCode[slot + length] + index - _offset[slot + length];
            var fill = LookupBits - length;
            lookup.Slice(canonical << fill, 1 << fill).Fill((v << 5) | length);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ReadBits(int count)
    {
        if (_bitCount < count)
        {
            Fill();
            if (_bitCount < count)
                throw Truncated();
        }

        var value = (uint)(_bits >> (64 - count));
        _bits <<= count;
        _bitCount -= count;
        return value;
    }

    private void SkipBits(int count)
    {
        _bits <<= count;
        _bitCount -= count;
    }

    private void DropToByteBoundary() => SkipBits(_bitCount & 7);

    /// <summary>Tops the bit buffer up to at least 57 bits, unless the input has ended.</summary>
    private void Fill()
    {
        while (_bitCount <= 56)
        {
            if (_bufferPosition == _bufferLength)
            {
                if (_inputEnded)
                    return;
                _bufferLength = _input.Read(_buffer, 0, _buffer.Length);
                _bufferPosition = 0;
                if (_bufferLength == 0)
                {
                    _inputEnded = true;
                    return;
                }
            }

            _bits |= (ulong)_buffer[_bufferPosition++] << (56 - _bitCount);
            _bitCount += 8;
        }
    }

    private static InvalidDataException Corrupt(string reason) => new($"The bzip2 data is corrupt: {reason}.");

    private static InvalidDataException Truncated() => new("The bzip2 data ends unexpectedly.");
}
