using System.Buffers;

namespace Navigator.Core.Archives.BZip2;

/// <summary>
/// Fast path of the rotation sort: radix sort on the first two bytes, then three-way (multikey) quicksort inside each
/// bucket, comparing one byte per level, with insertion sort and vectorised prefix comparison for small groups.
/// Everything is iterative. Gives up (false) once the comparison work passes the budget: such blocks are long
/// repeats, which the linear-time fallback handles better.
/// </summary>
internal static class RotationSorter
{
    private const int SmallGroup = 16;

    public static bool TrySort(byte[] block, int n, int[] sorted, long budget)
    {
        var doubledArray = ArrayPool<byte>.Shared.Rent(n * 2);
        var counts = ArrayPool<int>.Shared.Rent(65_537);
        var stack = ArrayPool<int>.Shared.Rent(3 * 1024);
        try
        {
            var doubled = doubledArray.AsSpan(0, n * 2);
            block.AsSpan(0, n).CopyTo(doubled);
            block.AsSpan(0, n).CopyTo(doubled[n..]);

            Array.Clear(counts, 0, 65_537);
            for (var i = 0; i < n; i++)
                counts[((doubled[i] << 8) | doubled[i + 1]) + 1]++;
            for (var k = 1; k <= 65_536; k++)
                counts[k] += counts[k - 1];
            for (var i = 0; i < n; i++)
                sorted[counts[(doubled[i] << 8) | doubled[i + 1]]++] = i;

            // counts[k] is now the end of bucket k (and the start of bucket k + 1).
            var bucketStart = 0;
            for (var k = 0; k < 65_536; k++)
            {
                var bucketEnd = counts[k];
                if (bucketEnd - bucketStart > 1 && !SortGroup(doubled, n, sorted, bucketStart, bucketEnd, ref budget, ref stack))
                    return false;
                bucketStart = bucketEnd;
            }

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(doubledArray);
            ArrayPool<int>.Shared.Return(counts);
            ArrayPool<int>.Shared.Return(stack);
        }
    }

    /// <summary>Sorts sorted[low..high), whose rotations agree on their first two bytes.</summary>
    private static bool SortGroup(ReadOnlySpan<byte> doubled, int n, int[] sorted, int low, int high, ref long budget, ref int[] stack)
    {
        var top = 0;
        Push(ref stack, ref top, low, high, 2);
        while (top > 0)
        {
            top -= 3;
            var lo = stack[top];
            var hi = stack[top + 1];
            var depth = stack[top + 2];
            var size = hi - lo;
            if (size < 2 || depth >= n)
                continue; // identical rotations (a periodic block): any order is valid

            if (size <= SmallGroup)
            {
                if (!InsertionSort(doubled, n, sorted, lo, hi, depth, ref budget))
                    return false;
                continue;
            }

            budget -= size;
            if (budget < 0)
                return false;

            var pivot = MedianOfThree(doubled[sorted[lo] + depth], doubled[sorted[lo + (size >> 1)] + depth], doubled[sorted[hi - 1] + depth]);
            int lt = lo, i = lo, gt = hi - 1;
            while (i <= gt)
            {
                var value = doubled[sorted[i] + depth];
                if (value < pivot)
                {
                    (sorted[lt], sorted[i]) = (sorted[i], sorted[lt]);
                    lt++;
                    i++;
                }
                else if (value > pivot)
                {
                    (sorted[gt], sorted[i]) = (sorted[i], sorted[gt]);
                    gt--;
                }
                else
                {
                    i++;
                }
            }

            Push(ref stack, ref top, lo, lt, depth);
            Push(ref stack, ref top, gt + 1, hi, depth);
            Push(ref stack, ref top, lt, gt + 1, depth + 1);
        }

        return true;
    }

    private static bool InsertionSort(ReadOnlySpan<byte> doubled, int n, int[] sorted, int lo, int hi, int depth, ref long budget)
    {
        var length = n - depth;
        for (var i = lo + 1; i < hi; i++)
        {
            var current = sorted[i];
            var currentTail = doubled.Slice(current + depth, length);
            var j = i - 1;
            while (j >= lo)
            {
                var other = doubled.Slice(sorted[j] + depth, length);
                var common = other.CommonPrefixLength(currentTail);
                budget -= (common >> 4) + 1;
                if (common == length || other[common] < currentTail[common])
                    break;
                sorted[j + 1] = sorted[j];
                j--;
            }

            sorted[j + 1] = current;
            if (budget < 0)
                return false;
        }

        return true;
    }

    private static byte MedianOfThree(byte a, byte b, byte c)
    {
        if (a > b)
            (a, b) = (b, a);
        if (b > c)
            b = c;
        return a > b ? a : b;
    }

    private static void Push(ref int[] stack, ref int top, int lo, int hi, int depth)
    {
        if (hi - lo < 2)
            return;
        if (top + 3 > stack.Length)
        {
            var larger = ArrayPool<int>.Shared.Rent(stack.Length * 2);
            stack.AsSpan(0, top).CopyTo(larger);
            ArrayPool<int>.Shared.Return(stack);
            stack = larger;
        }

        stack[top] = lo;
        stack[top + 1] = hi;
        stack[top + 2] = depth;
        top += 3;
    }
}
