using System.Buffers;

namespace Navigator.Core.Archives.BZip2;

/// <summary>
/// Suffix array construction by induced sorting (SA-IS, Nong–Zhang–Chan 2009): linear time whatever the input, so
/// highly repetitive blocks (binaries, logs, padding) cost no more than text. Scratch memory comes from the array pool.
/// A shorter suffix sorts before a longer one it prefixes (an implicit smallest end marker).
/// </summary>
internal static class SuffixArray
{
    private const int NaiveThreshold = 16;

    /// <param name="text">Symbols in 0..<paramref name="upper"/>.</param>
    /// <param name="suffixes">Receives the start of every suffix in sorted order; as long as <paramref name="text"/>.</param>
    public static void Build(ReadOnlySpan<int> text, int upper, Span<int> suffixes)
    {
        var n = text.Length;
        switch (n)
        {
            case 0:
                return;
            case 1:
                suffixes[0] = 0;
                return;
            case 2:
                suffixes[0] = text[0] < text[1] ? 0 : 1;
                suffixes[1] = 1 - suffixes[0];
                return;
            case < NaiveThreshold:
                Naive(text, suffixes);
                return;
        }

        var sTypeArray = ArrayPool<bool>.Shared.Rent(n);
        var sumLArray = ArrayPool<int>.Shared.Rent(upper + 2);
        var sumSArray = ArrayPool<int>.Shared.Rent(upper + 2);
        var bucketArray = ArrayPool<int>.Shared.Rent(upper + 2);
        var lmsMapArray = ArrayPool<int>.Shared.Rent(n + 1);
        var lmsArray = ArrayPool<int>.Shared.Rent((n / 2) + 1);
        try
        {
            var sType = sTypeArray.AsSpan(0, n);
            var sumL = sumLArray.AsSpan(0, upper + 2);
            var sumS = sumSArray.AsSpan(0, upper + 2);
            var bucket = bucketArray.AsSpan(0, upper + 2);
            var lmsMap = lmsMapArray.AsSpan(0, n + 1);
            sumL.Clear();
            sumS.Clear();

            sType[n - 1] = false;
            for (var i = n - 2; i >= 0; i--)
                sType[i] = text[i] == text[i + 1] ? sType[i + 1] : text[i] < text[i + 1];

            for (var i = 0; i < n; i++)
            {
                if (!sType[i])
                    sumS[text[i]]++;
                else
                    sumL[text[i] + 1]++;
            }

            for (var i = 0; i <= upper; i++)
            {
                sumS[i] += sumL[i];
                if (i < upper)
                    sumL[i + 1] += sumS[i];
            }

            var m = 0;
            lmsMap[0] = -1;
            lmsMap[n] = -1;
            for (var i = 1; i < n; i++)
            {
                if (!sType[i - 1] && sType[i])
                {
                    lmsMap[i] = m;
                    lmsArray[m++] = i;
                }
                else
                {
                    lmsMap[i] = -1;
                }
            }

            var lms = lmsArray.AsSpan(0, m);
            Induce(text, suffixes, sType, sumS, sumL, bucket, lms);
            if (m == 0)
                return;

            // Name the sorted LMS substrings, sort their names recursively, then induce the final order from them.
            var sortedArray = ArrayPool<int>.Shared.Rent(m);
            var reducedArray = ArrayPool<int>.Shared.Rent(m);
            var reducedSuffixesArray = ArrayPool<int>.Shared.Rent(m);
            try
            {
                var sortedLms = sortedArray.AsSpan(0, m);
                var count = 0;
                foreach (var v in suffixes)
                {
                    if (lmsMap[v] != -1)
                        sortedLms[count++] = v;
                }

                var reduced = reducedArray.AsSpan(0, m);
                var reducedUpper = 0;
                reduced[lmsMap[sortedLms[0]]] = 0;
                for (var i = 1; i < m; i++)
                {
                    var left = sortedLms[i - 1];
                    var right = sortedLms[i];
                    var endLeft = lmsMap[left] + 1 < m ? lms[lmsMap[left] + 1] : n;
                    var endRight = lmsMap[right] + 1 < m ? lms[lmsMap[right] + 1] : n;
                    var same = true;
                    if (endLeft - left != endRight - right)
                    {
                        same = false;
                    }
                    else
                    {
                        while (left < endLeft && text[left] == text[right])
                        {
                            left++;
                            right++;
                        }

                        if (left == n || text[left] != text[right])
                            same = false;
                    }

                    if (!same)
                        reducedUpper++;
                    reduced[lmsMap[sortedLms[i]]] = reducedUpper;
                }

                var reducedSuffixes = reducedSuffixesArray.AsSpan(0, m);
                Build(reduced, reducedUpper, reducedSuffixes);
                for (var i = 0; i < m; i++)
                    sortedLms[i] = lms[reducedSuffixes[i]];
                Induce(text, suffixes, sType, sumS, sumL, bucket, sortedLms);
            }
            finally
            {
                ArrayPool<int>.Shared.Return(sortedArray);
                ArrayPool<int>.Shared.Return(reducedArray);
                ArrayPool<int>.Shared.Return(reducedSuffixesArray);
            }
        }
        finally
        {
            ArrayPool<bool>.Shared.Return(sTypeArray);
            ArrayPool<int>.Shared.Return(sumLArray);
            ArrayPool<int>.Shared.Return(sumSArray);
            ArrayPool<int>.Shared.Return(bucketArray);
            ArrayPool<int>.Shared.Return(lmsMapArray);
            ArrayPool<int>.Shared.Return(lmsArray);
        }
    }

    private static void Induce(ReadOnlySpan<int> text, Span<int> suffixes, ReadOnlySpan<bool> sType, ReadOnlySpan<int> sumS, ReadOnlySpan<int> sumL, Span<int> bucket, ReadOnlySpan<int> lms)
    {
        var n = text.Length;
        suffixes.Fill(-1);

        sumS.CopyTo(bucket);
        foreach (var d in lms)
        {
            if (d != n)
                suffixes[bucket[text[d]]++] = d;
        }

        // L-type suffixes, left to right.
        sumL.CopyTo(bucket);
        suffixes[bucket[text[n - 1]]++] = n - 1;
        for (var i = 0; i < n; i++)
        {
            var v = suffixes[i];
            if (v >= 1 && !sType[v - 1])
                suffixes[bucket[text[v - 1]]++] = v - 1;
        }

        // S-type suffixes, right to left (filled from each bucket's end).
        sumL.CopyTo(bucket);
        for (var i = n - 1; i >= 0; i--)
        {
            var v = suffixes[i];
            if (v >= 1 && sType[v - 1])
                suffixes[--bucket[text[v - 1] + 1]] = v - 1;
        }
    }

    private static void Naive(ReadOnlySpan<int> text, Span<int> suffixes)
    {
        var n = text.Length;
        for (var i = 0; i < n; i++)
            suffixes[i] = i;

        // Insertion sort: only used below NaiveThreshold symbols.
        for (var i = 1; i < n; i++)
        {
            var current = suffixes[i];
            var j = i - 1;
            while (j >= 0 && Compare(text, suffixes[j], current) > 0)
            {
                suffixes[j + 1] = suffixes[j];
                j--;
            }

            suffixes[j + 1] = current;
        }
    }

    private static int Compare(ReadOnlySpan<int> text, int a, int b) => text[a..].SequenceCompareTo(text[b..]);
}
