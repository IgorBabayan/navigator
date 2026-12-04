using System.Buffers;

namespace Navigator.Core.Archives.BZip2;

/// <summary>
/// Compresses one bzip2 block: Burrows–Wheeler transform, move-to-front with zero-run coding, then up to six Huffman
/// tables switched every 50 symbols. Blocks are independent, so <see cref="BZip2Stream"/> runs several at once.
/// The input is the block after the first run-length stage (done while the data is written).
/// </summary>
internal static class BZip2BlockEncoder
{
    private const int TableIterations = 4;

    /// <summary>Comparison work allowed per block byte before the rotation sort falls back to the linear algorithm.</summary>
    private const int WorkFactor = 12;

    /// <summary>The block's bits (not byte aligned), from the block magic to the last Huffman code.</summary>
    public static BZip2BitWriter Encode(byte[] block, int length, uint blockCrc)
    {
        var output = new BZip2BitWriter(length + (length >> 3) + 1024);
        WriteMagic(output, BZip2Format.BlockMagic);
        output.WriteBits(32, blockCrc);
        output.WriteBit(false); // never randomised

        var sorted = ArrayPool<int>.Shared.Rent(length);
        var symbols = ArrayPool<ushort>.Shared.Rent(length + 1);
        try
        {
            var origin = SortRotations(block, length, sorted);
            output.WriteBits(24, (uint)origin);

            Span<bool> inUse = stackalloc bool[256];
            for (var i = 0; i < length; i++)
                inUse[block[i]] = true;
            WriteSymbolMap(output, inUse);

            Span<byte> unseqToSeq = stackalloc byte[256];
            var inUseCount = 0;
            for (var i = 0; i < 256; i++)
            {
                if (inUse[i])
                    unseqToSeq[i] = (byte)inUseCount++;
            }

            var alphaSize = inUseCount + 2;
            var frequencies = new int[BZip2Format.MaxAlphaSize];
            var symbolCount = MoveToFront(block, length, sorted, unseqToSeq, inUseCount, symbols, frequencies);
            WriteHuffmanCoded(output, symbols.AsSpan(0, symbolCount), alphaSize, frequencies);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(sorted);
            ArrayPool<ushort>.Shared.Return(symbols);
        }

        output.Seal();
        return output;
    }

    internal static void WriteMagic(BZip2BitWriter output, ulong magic)
    {
        output.WriteBits(24, (uint)(magic >> 24));
        output.WriteBits(24, (uint)(magic & 0xFF_FFFF));
    }

    /// <summary>
    /// Sorts the cyclic rotations of <paramref name="block"/> into <paramref name="sorted"/> (rotation start offsets)
    /// and returns the row of the original string. Like the reference encoder: a fast comparison sort with a work
    /// budget first (typical data is ordered after a few bytes), and a worst-case-linear fallback for repetitive
    /// blocks (<see cref="SuffixArray"/> over s+s, whose first n suffixes are ordered as the rotations of s).
    /// </summary>
    internal static int SortRotations(byte[] block, int n, int[] sorted)
    {
        if (n == 1)
        {
            sorted[0] = 0;
            return 0;
        }

        if (!RotationSorter.TrySort(block, n, sorted, (long)n * WorkFactor))
            SortRotationsLinear(block, n, sorted);

        for (var i = 0; i < n; i++)
        {
            if (sorted[i] == 0)
                return i;
        }

        return 0;
    }

    internal static void SortRotationsLinear(byte[] block, int n, int[] sorted)
    {
        var doubled = n * 2;
        var text = ArrayPool<int>.Shared.Rent(doubled);
        var suffixes = ArrayPool<int>.Shared.Rent(doubled);
        try
        {
            for (var i = 0; i < n; i++)
            {
                text[i] = block[i];
                text[i + n] = block[i];
            }

            SuffixArray.Build(text.AsSpan(0, doubled), 255, suffixes.AsSpan(0, doubled));

            var row = 0;
            for (var i = 0; i < doubled; i++)
            {
                var start = suffixes[i];
                if (start < n)
                    sorted[row++] = start;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(text);
            ArrayPool<int>.Shared.Return(suffixes);
        }
    }

    private static void WriteSymbolMap(BZip2BitWriter output, ReadOnlySpan<bool> inUse)
    {
        uint ranges = 0;
        for (var range = 0; range < 16; range++)
        {
            for (var j = 0; j < 16; j++)
            {
                if (inUse[(range << 4) + j])
                {
                    ranges |= 1u << (15 - range);
                    break;
                }
            }
        }

        output.WriteBits(16, ranges);
        for (var range = 0; range < 16; range++)
        {
            if ((ranges & (1u << (15 - range))) == 0)
                continue;
            uint bits = 0;
            for (var j = 0; j < 16; j++)
            {
                if (inUse[(range << 4) + j])
                    bits |= 1u << (15 - j);
            }

            output.WriteBits(16, bits);
        }
    }

    /// <summary>
    /// Move-to-front over the transform's last column, zero runs written in bijective base 2 (RUNA/RUNB), closed by
    /// the end-of-block symbol. Returns the symbol count.
    /// </summary>
    private static int MoveToFront(byte[] block, int n, int[] sorted, ReadOnlySpan<byte> unseqToSeq, int inUseCount, ushort[] symbols, int[] frequencies)
    {
        Span<byte> order = stackalloc byte[256];
        for (var i = 0; i < inUseCount; i++)
            order[i] = (byte)i;
        order[inUseCount..].Clear();

        var count = 0;
        var zeroRun = 0;
        for (var i = 0; i < n; i++)
        {
            var start = sorted[i] - 1;
            var symbol = unseqToSeq[block[start < 0 ? start + n : start]];
            if (order[0] == symbol)
            {
                zeroRun++;
                continue;
            }

            if (zeroRun > 0)
            {
                count = WriteZeroRun(zeroRun, symbols, count, frequencies);
                zeroRun = 0;
            }

            // Vectorised search and shift: on high-entropy data the symbol is ~100 places down the list.
            var position = order.IndexOf(symbol);
            order[..position].CopyTo(order[1..]);
            order[0] = symbol;
            symbols[count++] = (ushort)(position + 1);
            frequencies[position + 1]++;
        }

        if (zeroRun > 0)
            count = WriteZeroRun(zeroRun, symbols, count, frequencies);

        var endOfBlock = inUseCount + 1;
        symbols[count++] = (ushort)endOfBlock;
        frequencies[endOfBlock]++;
        return count;
    }

    private static int WriteZeroRun(int run, ushort[] symbols, int count, int[] frequencies)
    {
        run--;
        while (true)
        {
            var symbol = (run & 1) != 0 ? BZip2Format.RunB : BZip2Format.RunA;
            symbols[count++] = (ushort)symbol;
            frequencies[symbol]++;
            if (run < 2)
                return count;
            run = (run - 2) >> 1;
        }
    }

    private static void WriteHuffmanCoded(BZip2BitWriter output, ReadOnlySpan<ushort> symbols, int alphaSize, int[] frequencies)
    {
        var symbolCount = symbols.Length;
        var groups = symbolCount switch
        {
            < 200 => 2,
            < 600 => 3,
            < 1200 => 4,
            < 2400 => 5,
            _ => 6,
        };

        var lengths = new byte[groups][];
        for (var t = 0; t < groups; t++)
            lengths[t] = new byte[alphaSize];

        // Initial tables: each favours a contiguous slice of the alphabet holding about 1/groups of the symbols.
        var remaining = symbolCount;
        var first = 0;
        for (var part = groups; part > 0; part--)
        {
            var target = remaining / part;
            var last = first - 1;
            var accumulated = 0;
            while (accumulated < target && last < alphaSize - 1)
            {
                last++;
                accumulated += frequencies[last];
            }

            if (last > first && part != groups && part != 1 && ((groups - part) & 1) == 1)
            {
                accumulated -= frequencies[last];
                last--;
            }

            var table = lengths[part - 1];
            for (var v = 0; v < alphaSize; v++)
                table[v] = (byte)(v >= first && v <= last ? 0 : 15);
            first = last + 1;
            remaining -= accumulated;
        }

        var selectorCount = (symbolCount + BZip2Format.GroupSize - 1) / BZip2Format.GroupSize;
        var selectors = new byte[selectorCount];
        var tableFrequencies = new int[groups][];
        for (var t = 0; t < groups; t++)
            tableFrequencies[t] = new int[alphaSize];
        Span<int> cost = stackalloc int[BZip2Format.MaxGroups];
        Span<ulong> packedLow = stackalloc ulong[BZip2Format.MaxAlphaSize];
        Span<ulong> packedHigh = stackalloc ulong[BZip2Format.MaxAlphaSize];

        for (var iteration = 0; iteration < TableIterations; iteration++)
        {
            for (var t = 0; t < groups; t++)
                Array.Clear(tableFrequencies[t]);
            for (var v = 0; v < alphaSize; v++)
            {
                ulong lowLanes = 0, highLanes = 0;
                for (var t = 0; t < groups; t++)
                {
                    if (t < 4)
                        lowLanes |= (ulong)lengths[t][v] << (16 * t);
                    else
                        highLanes |= (ulong)lengths[t][v] << (16 * (t - 4));
                }

                packedLow[v] = lowLanes;
                packedHigh[v] = highLanes;
            }

            for (int start = 0, selector = 0; start < symbolCount; start += BZip2Format.GroupSize, selector++)
            {
                var end = Math.Min(start + BZip2Format.GroupSize, symbolCount);
                // Costs of all tables at once in 16-bit lanes (at most 50 × 17, no lane overflows).
                ulong low = 0, high = 0;
                for (var i = start; i < end; i++)
                {
                    var symbol = symbols[i];
                    low += packedLow[symbol];
                    high += packedHigh[symbol];
                }

                cost[0] = (int)(low & 0xFFFF);
                cost[1] = (int)((low >> 16) & 0xFFFF);
                cost[2] = (int)((low >> 32) & 0xFFFF);
                cost[3] = (int)(low >> 48);
                cost[4] = (int)(high & 0xFFFF);
                cost[5] = (int)(high >> 16);

                var best = 0;
                for (var t = 1; t < groups; t++)
                {
                    if (cost[t] < cost[best])
                        best = t;
                }

                selectors[selector] = (byte)best;
                var bestFrequencies = tableFrequencies[best];
                for (var i = start; i < end; i++)
                    bestFrequencies[symbols[i]]++;
            }

            for (var t = 0; t < groups; t++)
                BuildCodeLengths(tableFrequencies[t], lengths[t], alphaSize, BZip2Format.MaxEncodeCodeLength);
        }

        output.WriteBits(3, (uint)groups);
        output.WriteBits(15, (uint)selectorCount);

        Span<byte> order = stackalloc byte[BZip2Format.MaxGroups];
        for (var t = 0; t < groups; t++)
            order[t] = (byte)t;
        foreach (var selector in selectors)
        {
            var position = 0;
            while (order[position] != selector)
                position++;
            for (var k = position; k > 0; k--)
                order[k] = order[k - 1];
            order[0] = selector;
            for (var k = 0; k < position; k++)
                output.WriteBit(true);
            output.WriteBit(false);
        }

        var codes = new uint[groups][];
        for (var t = 0; t < groups; t++)
        {
            var table = lengths[t];
            int current = table[0];
            output.WriteBits(5, (uint)current);
            for (var v = 0; v < alphaSize; v++)
            {
                while (current < table[v])
                {
                    output.WriteBits(2, 2);
                    current++;
                }

                while (current > table[v])
                {
                    output.WriteBits(2, 3);
                    current--;
                }

                output.WriteBit(false);
            }

            codes[t] = AssignCodes(table, alphaSize);
        }

        for (int start = 0, selector = 0; start < symbolCount; start += BZip2Format.GroupSize, selector++)
        {
            var end = Math.Min(start + BZip2Format.GroupSize, symbolCount);
            var table = lengths[selectors[selector]];
            var tableCodes = codes[selectors[selector]];
            for (var i = start; i < end; i++)
            {
                var symbol = symbols[i];
                output.WriteBits(table[symbol], tableCodes[symbol]);
            }
        }
    }

    /// <summary>Canonical codes: shorter codes first, equal lengths in symbol order (what every decoder rebuilds).</summary>
    internal static uint[] AssignCodes(byte[] lengths, int alphaSize)
    {
        var codes = new uint[alphaSize];
        int minimum = 32, maximum = 0;
        for (var v = 0; v < alphaSize; v++)
        {
            minimum = Math.Min(minimum, lengths[v]);
            maximum = Math.Max(maximum, lengths[v]);
        }

        uint code = 0;
        for (var length = minimum; length <= maximum; length++)
        {
            for (var v = 0; v < alphaSize; v++)
            {
                if (lengths[v] == length)
                    codes[v] = code++;
            }

            code <<= 1;
        }

        return codes;
    }

    /// <summary>
    /// Huffman code lengths no longer than <paramref name="maxLength"/>. Unused symbols still get a code (bzip2 needs a
    /// complete table). When the tree is too deep the weights are flattened and the tree rebuilt, as the reference does.
    /// </summary>
    internal static void BuildCodeLengths(int[] frequencies, byte[] lengths, int alphaSize, int maxLength)
    {
        Span<int> weights = stackalloc int[BZip2Format.MaxAlphaSize];
        for (var v = 0; v < alphaSize; v++)
            weights[v] = Math.Max(1, frequencies[v]);

        Span<int> leaves = stackalloc int[BZip2Format.MaxAlphaSize];
        Span<long> nodeWeight = stackalloc long[BZip2Format.MaxAlphaSize * 2];
        Span<int> parent = stackalloc int[BZip2Format.MaxAlphaSize * 2];
        Span<int> depth = stackalloc int[BZip2Format.MaxAlphaSize * 2];
        Span<long> sortKeys = stackalloc long[BZip2Format.MaxAlphaSize];

        while (true)
        {
            // Leaves sorted by weight (ties by symbol, so the result is deterministic).
            for (var v = 0; v < alphaSize; v++)
                sortKeys[v] = ((long)weights[v] << 16) | (uint)v;
            sortKeys[..alphaSize].Sort();
            for (var i = 0; i < alphaSize; i++)
            {
                leaves[i] = (int)(sortKeys[i] & 0xFFFF);
                nodeWeight[i] = weights[leaves[i]];
            }

            // Two-queue construction: leaves 0..alphaSize-1 (sorted), internal nodes alphaSize.. (created in weight order).
            var nextLeaf = 0;
            var nextInternal = alphaSize;
            var created = alphaSize;
            for (var merge = 0; merge < alphaSize - 1; merge++)
            {
                var a = TakeSmallest(nodeWeight, ref nextLeaf, alphaSize, ref nextInternal, created);
                var b = TakeSmallest(nodeWeight, ref nextLeaf, alphaSize, ref nextInternal, created);
                nodeWeight[created] = nodeWeight[a] + nodeWeight[b];
                parent[a] = created;
                parent[b] = created;
                created++;
            }

            var root = created - 1;
            depth[root] = 0;
            var tooDeep = false;
            for (var node = root - 1; node >= 0; node--)
            {
                depth[node] = depth[parent[node]] + 1;
                if (node < alphaSize && depth[node] > maxLength)
                    tooDeep = true;
            }

            if (!tooDeep)
            {
                for (var i = 0; i < alphaSize; i++)
                    lengths[leaves[i]] = (byte)depth[i];
                return;
            }

            for (var v = 0; v < alphaSize; v++)
                weights[v] = 1 + (weights[v] >> 1);
        }
    }

    private static int TakeSmallest(Span<long> weights, ref int nextLeaf, int leafCount, ref int nextInternal, int created)
    {
        if (nextLeaf < leafCount && (nextInternal >= created || weights[nextLeaf] <= weights[nextInternal]))
            return nextLeaf++;
        return nextInternal++;
    }
}
