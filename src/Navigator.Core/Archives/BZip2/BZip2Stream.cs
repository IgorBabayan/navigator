using System.Buffers;
using System.IO.Compression;

namespace Navigator.Core.Archives.BZip2;

/// <summary>
/// bzip2 compression and decompression with the base class library only (the BCL has none), used like
/// <see cref="GZipStream"/>.
/// <para>
/// Performance: blocks are independent, so compression encodes up to <c>maxDegreeOfParallelism</c> blocks at once and
/// still writes one standard stream (readable by bzip2, 7-Zip, libarchive…). Decompression parses the next block on a
/// worker while the current one is being read, so Huffman decoding overlaps the inverse transform and the caller's I/O.
/// </para>
/// </summary>
public sealed class BZip2Stream : Stream
{
    /// <summary>Block size used when no level is given: 900 kB, the best ratio and bzip2's own default.</summary>
    public const int DefaultBlockSize = 9;

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly CompressionMode _mode;
    private bool _disposed;

    // Decompression.
    private readonly BZip2BlockDecoder? _decoder;
    private readonly bool _prefetch;
    private BZip2ParsedBlock? _current;
    private BZip2ParsedBlock? _spare;
    private Task<bool>? _nextParse;
    private bool _started;
    private bool _finished;
    private int _position;
    private int _remaining;
    private int _lastByte;
    private int _runCount;
    private int _repeat;
    private uint _readCrc;

    // Compression.
    private readonly int _blockLimit;
    private readonly int _parallelism;
    private readonly BZip2BitWriter? _writer;
    private readonly Queue<Task<BZip2BitWriter>> _pending = new();
    private byte[]? _block;
    private int _blockLength;
    private uint _blockCrc = uint.MaxValue;
    private int _runByte = -1;
    private int _runLength;
    private uint _combinedCrc;

    /// <summary>Decompresses (<see cref="CompressionMode.Decompress"/>) or compresses at <see cref="DefaultBlockSize"/>.</summary>
    public BZip2Stream(Stream stream, CompressionMode mode, bool leaveOpen = false)
        : this(stream, mode, DefaultBlockSize, leaveOpen, 0)
    {
    }

    /// <summary>Compresses with blocks of <paramref name="blockSize"/> × 100 kB (1–9).</summary>
    /// <param name="maxDegreeOfParallelism">Blocks encoded at once; 0 picks from the processor count, 1 encodes on the calling thread.</param>
    public BZip2Stream(Stream stream, int blockSize, bool leaveOpen = false, int maxDegreeOfParallelism = 0)
        : this(stream, CompressionMode.Compress, blockSize, leaveOpen, maxDegreeOfParallelism)
    {
    }

    private BZip2Stream(Stream stream, CompressionMode mode, int blockSize, bool leaveOpen, int maxDegreeOfParallelism)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(blockSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(blockSize, 9);
        ArgumentOutOfRangeException.ThrowIfNegative(maxDegreeOfParallelism);
        _stream = stream;
        _mode = mode;
        _leaveOpen = leaveOpen;

        if (mode == CompressionMode.Decompress)
        {
            if (!stream.CanRead)
                throw new ArgumentException("The stream must be readable.", nameof(stream));
            _decoder = new BZip2BlockDecoder(stream);
            _prefetch = Environment.ProcessorCount > 1;
            return;
        }

        if (mode != CompressionMode.Compress)
            throw new ArgumentOutOfRangeException(nameof(mode), mode, null);
        if (!stream.CanWrite)
            throw new ArgumentException("The stream must be writable.", nameof(stream));

        // The reference encoder's limit: room for the last run (at most 5 bytes) below the block size the header promises.
        _blockLimit = BZip2Format.BlockCapacity(blockSize) - 19;
        _parallelism = maxDegreeOfParallelism > 0 ? maxDegreeOfParallelism : DefaultParallelism();
        _writer = new BZip2BitWriter(64 * 1024);
        _writer.WriteBits(24, 0x425A68); // "BZh"
        _writer.WriteBits(8, (uint)('0' + blockSize));
        _block = RentBlock();
    }

    /// <summary>bzip2 block size (1–9) for a <see cref="CompressionLevel"/>: smaller blocks are a little faster and use less memory.</summary>
    public static int BlockSizeFor(CompressionLevel level) => level switch
    {
        CompressionLevel.NoCompression or CompressionLevel.Fastest => 1,
        _ => DefaultBlockSize,
    };

    /// <summary>True when <paramref name="header"/> starts like a bzip2 stream ("BZh1"…"BZh9").</summary>
    public static bool HasSignature(ReadOnlySpan<byte> header)
        => header.Length >= 4 && header[0] == (byte)'B' && header[1] == (byte)'Z' && header[2] == (byte)'h' && header[3] is >= (byte)'1' and <= (byte)'9';

    public override bool CanRead => !_disposed && _mode == CompressionMode.Decompress;

    public override bool CanWrite => !_disposed && _mode == CompressionMode.Compress;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    // ---- Decompression -------------------------------------------------------------------------------------------

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int ReadByte()
    {
        Span<byte> one = stackalloc byte[1];
        return Read(one) == 1 ? one[0] : -1;
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_decoder is null)
            throw new NotSupportedException("The stream is open for compression.");

        var written = 0;
        while (written < buffer.Length)
        {
            if (_repeat > 0)
            {
                var take = Math.Min(_repeat, buffer.Length - written);
                var value = (byte)_lastByte;
                buffer.Slice(written, take).Fill(value);
                _readCrc = BZip2Crc.UpdateRun(_readCrc, value, take);
                _repeat -= take;
                written += take;
                continue;
            }

            if (_remaining == 0)
            {
                if (!NextBlock())
                    break;
                continue;
            }

            written = Walk(buffer, written);
        }

        return written;
    }

    /// <summary>CPU-bound: the caller's thread does the work, as a synchronous read would.</summary>
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<int>(cancellationToken);
        try
        {
            return ValueTask.FromResult(Read(buffer.Span));
        }
        catch (Exception ex)
        {
            return ValueTask.FromException<int>(ex);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <summary>Inverse transform walk plus the final run-length stage, until the buffer is full or the block ends.</summary>
    private int Walk(Span<byte> buffer, int written)
    {
        var links = _current!.Links;
        var position = _position;
        var remaining = _remaining;
        var last = _lastByte;
        var run = _runCount;
        var crc = _readCrc;
        var table = BZip2Crc.Table;

        while (written < buffer.Length && remaining > 0)
        {
            var link = links[position];
            var value = (byte)link;
            position = link >>> 8;
            remaining--;

            if (run == 4)
            {
                // After four equal bytes comes how many more copies follow.
                run = 0;
                if (value > 0)
                {
                    _repeat = value;
                    break;
                }

                continue;
            }

            if (value == last)
            {
                run++;
            }
            else
            {
                run = 1;
                last = value;
            }

            buffer[written++] = value;
            crc = (crc << 8) ^ table[(crc >> 24) ^ value];
        }

        _position = position;
        _remaining = remaining;
        _lastByte = last;
        _runCount = run;
        _readCrc = crc;
        return written;
    }

    private bool NextBlock()
    {
        if (_finished)
            return false;

        if (_current is not null && ~_readCrc != _current.ExpectedCrc)
            throw new InvalidDataException("The bzip2 data is corrupt: block CRC mismatch.");

        BZip2ParsedBlock? next;
        if (!_started)
        {
            _started = true;
            next = new BZip2ParsedBlock();
            if (!_decoder!.ReadBlock(next))
                next = null;
        }
        else if (_nextParse is { } parse)
        {
            _nextParse = null;
            next = parse.GetAwaiter().GetResult() ? _spare : null;
            _spare = _current;
        }
        else
        {
            next = _spare ?? new BZip2ParsedBlock();
            _spare = _current;
            if (!_decoder!.ReadBlock(next))
                next = null;
        }

        if (next is null)
        {
            _finished = true;
            _current = null;
            return false;
        }

        _current = next;
        _position = next.Start;
        _remaining = next.Length;
        _lastByte = -1;
        _runCount = 0;
        _repeat = 0;
        _readCrc = uint.MaxValue;

        if (_prefetch)
        {
            // The block after this one is parsed while this one is being read.
            var target = _spare ??= new BZip2ParsedBlock();
            var decoder = _decoder!;
            _nextParse = Task.Run(() => decoder.ReadBlock(target));
        }

        return true;
    }

    // ---- Compression ---------------------------------------------------------------------------------------------

    public override void Write(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        Write(buffer.AsSpan(offset, count));
    }

    public override void WriteByte(byte value) => Write([value]);

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_writer is null)
            throw new NotSupportedException("The stream is open for decompression.");

        // First run-length stage inline: runs of 4–255 equal bytes become 4 bytes and a count.
        var table = BZip2Crc.Table;
        var block = _block!;
        var length = _blockLength;
        var crc = _blockCrc;
        var runByte = _runByte;
        var runLength = _runLength;
        var limit = _blockLimit;

        foreach (var value in buffer)
        {
            if (value == runByte && runLength < 255)
            {
                runLength++;
            }
            else
            {
                if (runLength > 0)
                {
                    length = AppendRun(block, length, (byte)runByte, runLength);
                    if (length >= limit)
                    {
                        _blockLength = length;
                        _blockCrc = crc;
                        SubmitBlock();
                        block = _block!;
                        length = 0;
                        crc = uint.MaxValue;
                    }
                }

                runByte = value;
                runLength = 1;
            }

            crc = (crc << 8) ^ table[(crc >> 24) ^ value];
        }

        _blockLength = length;
        _blockCrc = crc;
        _runByte = runByte;
        _runLength = runLength;
    }

    /// <summary>CPU-bound: encoding runs on worker threads already, the caller only feeds them.</summary>
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled(cancellationToken);
        try
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
        catch (Exception ex)
        {
            return ValueTask.FromException(ex);
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <summary>Writes the blocks finished so far. A bzip2 block cannot be cut short, so buffered input stays buffered.</summary>
    public override void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_writer is null)
            return;
        _writer.FlushBytes(_stream);
        _stream.Flush();
    }

    private static int AppendRun(byte[] block, int length, byte value, int run)
    {
        if (run < 4)
        {
            for (var i = 0; i < run; i++)
                block[length++] = value;
            return length;
        }

        block[length] = value;
        block[length + 1] = value;
        block[length + 2] = value;
        block[length + 3] = value;
        block[length + 4] = (byte)(run - 4);
        return length + 5;
    }

    private byte[] RentBlock() => ArrayPool<byte>.Shared.Rent(_blockLimit + 5);

    /// <summary>Hands the current block to an encoder and starts a new one.</summary>
    private void SubmitBlock()
    {
        var block = _block!;
        var length = _blockLength;
        var crc = ~_blockCrc;
        _combinedCrc = BZip2Crc.Combine(_combinedCrc, crc);
        _block = RentBlock();
        _blockLength = 0;
        _blockCrc = uint.MaxValue;

        if (_parallelism <= 1)
        {
            try
            {
                AppendEncoded(BZip2BlockEncoder.Encode(block, length, crc));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(block);
            }

            return;
        }

        while (_pending.Count >= _parallelism)
            AppendEncoded(_pending.Dequeue().GetAwaiter().GetResult());

        _pending.Enqueue(Task.Run(() =>
        {
            try
            {
                return BZip2BlockEncoder.Encode(block, length, crc);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(block);
            }
        }));
    }

    private void AppendEncoded(BZip2BitWriter encoded)
    {
        var writer = _writer!;
        writer.Append(encoded.Buffer, encoded.BitCount);
        writer.FlushBytes(_stream);
    }

    /// <summary>Last block, every pending block in order, then the end-of-stream marker and the stream CRC.</summary>
    private void Finish()
    {
        if (_runLength > 0)
        {
            _blockLength = AppendRun(_block!, _blockLength, (byte)_runByte, _runLength);
            _runLength = 0;
        }

        if (_blockLength > 0)
            SubmitBlock();

        while (_pending.Count > 0)
            AppendEncoded(_pending.Dequeue().GetAwaiter().GetResult());

        var writer = _writer!;
        BZip2BlockEncoder.WriteMagic(writer, BZip2Format.EndMagic);
        writer.WriteBits(32, _combinedCrc);
        writer.AlignToByte();
        writer.FlushBytes(_stream);
        _stream.Flush();
    }

    protected override void Dispose(bool disposing)
    {
        if (_disposed)
        {
            base.Dispose(disposing);
            return;
        }

        _disposed = true;
        try
        {
            if (disposing)
            {
                if (_writer is not null)
                    Finish();
            }
        }
        finally
        {
            if (disposing)
            {
                // A parse or encode still running must not touch the stream after it is closed.
                WaitQuietly(_nextParse);
                foreach (var pending in _pending)
                    WaitQuietly(pending);
                _pending.Clear();
                if (_block is { } block)
                {
                    _block = null;
                    ArrayPool<byte>.Shared.Return(block);
                }

                if (!_leaveOpen)
                    _stream.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private static void WaitQuietly(Task? task)
    {
        if (task is null)
            return;
        try
        {
            task.Wait();
        }
        catch (AggregateException)
        {
            // Already reported, or no longer relevant once the stream is closed.
        }
    }

    private static int DefaultParallelism() => Math.Clamp(Environment.ProcessorCount, 1, 4);
}
