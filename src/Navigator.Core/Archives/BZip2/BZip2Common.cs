using System.Runtime.CompilerServices;

namespace Navigator.Core.Archives.BZip2;

/// <summary>Constants of the bzip2 file format (bzip2 1.0.x, the only version in use).</summary>
internal static class BZip2Format
{
    public const int GroupSize = 50;
    public const int MaxGroups = 6;
    public const int MinGroups = 2;
    public const int MaxAlphaSize = 258;
    public const int MaxCodeLength = 20;
    public const int MaxEncodeCodeLength = 17;
    public const int MaxSelectors = 18002;
    public const int RunA = 0;
    public const int RunB = 1;

    public const ulong BlockMagic = 0x314159265359UL;
    public const ulong EndMagic = 0x177245385090UL;

    /// <summary>Largest block (after the first run-length stage) a level-<paramref name="level"/> stream may hold.</summary>
    public static int BlockCapacity(int level) => level * 100_000;
}

/// <summary>The CRC-32 bzip2 uses: polynomial 0x04C11DB7, most significant bit first (not the zip/gzip CRC).</summary>
internal static class BZip2Crc
{
    public static readonly uint[] Table = CreateTable();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Update(uint crc, byte value) => (crc << 8) ^ Table[(crc >> 24) ^ value];

    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        var table = Table;
        foreach (var value in data)
            crc = (crc << 8) ^ table[(crc >> 24) ^ value];
        return crc;
    }

    /// <summary>A run of <paramref name="count"/> copies of <paramref name="value"/>.</summary>
    public static uint UpdateRun(uint crc, byte value, int count)
    {
        var table = Table;
        for (var i = 0; i < count; i++)
            crc = (crc << 8) ^ table[(crc >> 24) ^ value];
        return crc;
    }

    /// <summary>The stream CRC folds every block CRC in, in order.</summary>
    public static uint Combine(uint combined, uint blockCrc) => ((combined << 1) | (combined >> 31)) ^ blockCrc;

    private static uint[] CreateTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i << 24;
            for (var bit = 0; bit < 8; bit++)
                c = (c & 0x8000_0000) != 0 ? (c << 1) ^ 0x04C1_1DB7 : c << 1;
            table[i] = c;
        }

        return table;
    }
}

/// <summary>Most-significant-bit-first bit writer into a growable buffer (bzip2 blocks are not byte aligned).</summary>
internal sealed class BZip2BitWriter
{
    private byte[] _buffer;
    private int _position;
    private ulong _pending;
    private int _pendingBits;

    public BZip2BitWriter(int capacity) => _buffer = new byte[Math.Max(64, capacity)];

    /// <summary>Whole bytes written so far.</summary>
    public int ByteCount => _position;

    /// <summary>Every bit written so far, including those not yet forming a whole byte.</summary>
    public long BitCount => (long)_position * 8 + _pendingBits;

    public byte[] Buffer => _buffer;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteBits(int count, uint value)
    {
        // At most 7 bits stay pending between calls, so 32 more always fit in the 64-bit accumulator.
        _pending = (_pending << count) | (value & (uint)((1UL << count) - 1));
        _pendingBits += count;
        if (_pendingBits >= 8)
            Drain();
    }

    public void WriteBit(bool value) => WriteBits(1, value ? 1u : 0u);

    /// <summary>Bits produced by another writer (an encoded, sealed block), appended at the current bit position.</summary>
    public void Append(byte[] bytes, long bitCount)
    {
        var whole = (int)(bitCount >> 3);
        if (_pendingBits == 0)
        {
            EnsureCapacity(whole);
            bytes.AsSpan(0, whole).CopyTo(_buffer.AsSpan(_position));
            _position += whole;
        }
        else
        {
            EnsureCapacity(whole + 1);
            var shift = _pendingBits;
            var carry = (int)(_pending & ((1UL << shift) - 1));
            var buffer = _buffer;
            var position = _position;
            for (var i = 0; i < whole; i++)
            {
                var b = bytes[i];
                buffer[position++] = (byte)((carry << (8 - shift)) | (b >> shift));
                carry = b & ((1 << shift) - 1);
            }

            _position = position;
            _pending = (ulong)carry;
        }

        var rest = (int)(bitCount & 7);
        if (rest > 0)
            WriteBits(rest, (uint)(bytes[whole] >> (8 - rest)));
    }

    /// <summary>
    /// Stores the unfinished last byte (left aligned) after the whole bytes without counting it, so <see cref="Buffer"/>
    /// holds every bit of <see cref="BitCount"/> for <see cref="Append"/>. Call once writing is done.
    /// </summary>
    public void Seal()
    {
        if (_pendingBits == 0)
            return;
        EnsureCapacity(1);
        _buffer[_position] = (byte)(_pending << (8 - _pendingBits));
    }

    /// <summary>Pads the last byte with zero bits.</summary>
    public void AlignToByte()
    {
        if (_pendingBits > 0)
            WriteBits(8 - _pendingBits, 0);
    }

    /// <summary>Writes the whole bytes to <paramref name="stream"/> and keeps the unfinished one.</summary>
    public void FlushBytes(Stream stream)
    {
        if (_position == 0)
            return;
        stream.Write(_buffer, 0, _position);
        _position = 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Drain()
    {
        EnsureCapacity(8);
        while (_pendingBits >= 8)
        {
            _pendingBits -= 8;
            _buffer[_position++] = (byte)(_pending >> _pendingBits);
        }

        _pending &= (1UL << _pendingBits) - 1;
    }

    private void EnsureCapacity(int extra)
    {
        if (_position + extra <= _buffer.Length)
            return;
        Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _position + extra));
    }
}
