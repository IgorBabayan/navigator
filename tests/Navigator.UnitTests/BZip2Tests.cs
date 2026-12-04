using System.IO.Compression;
using System.Text;
using Navigator.Core.Archives;
using Navigator.Core.Archives.BZip2;

namespace Navigator.UnitTests;

[TestClass]
public sealed class BZip2StreamTests
{
    // Produced by the reference bzip2 1.0.8 ("bzip2 -9" / "bzip2 -1"), so the decoder is checked against it, not itself.
    private const string HelloWorldLevel9 = "425a68393141592653594eece83600000251800010400006449080200031064c4101a7a9a580bb9431f8bb9229c28482776741b0";
    private const string NavigatorLevel1 = "425a683131415926535919d492cc0000000580000120a09500200022069a7a10c086b7802a0bb9229c28480cea496600";
    private const string TwoThousandZ = "425a6839314159265359eff6fc520000038082801008000008200020a93d4198b6a078bb9229c284877fb7e290";

    [TestMethod]
    public void Decompress_ReferenceStreams()
    {
        Assert.AreEqual("hello world\n", Encoding.ASCII.GetString(Decompress(Convert.FromHexString(HelloWorldLevel9))));
        Assert.AreEqual("Navigator", Encoding.ASCII.GetString(Decompress(Convert.FromHexString(NavigatorLevel1))));
        Assert.AreEqual(new string('z', 2000), Encoding.ASCII.GetString(Decompress(Convert.FromHexString(TwoThousandZ))));
    }

    [TestMethod]
    public void Decompress_ConcatenatedStreamsReadAsOne()
    {
        // pbzip2 / lbzip2 write one stream per chunk; "cat a.bz2 b.bz2" does the same.
        var joined = Convert.FromHexString(HelloWorldLevel9).Concat(Convert.FromHexString(NavigatorLevel1)).ToArray();
        Assert.AreEqual("hello world\nNavigator", Encoding.ASCII.GetString(Decompress(joined)));
    }

    [TestMethod]
    public void Empty_IsTheReferenceEmptyStream()
    {
        var compressed = Compress([], 9, 1);
        CollectionAssert.AreEqual(Convert.FromHexString("425a683917724538509000000000"), compressed);
        Assert.AreEqual(0, Decompress(compressed).Length);
    }

    [TestMethod]
    [DataRow(1, 1)]
    [DataRow(9, 1)]
    [DataRow(1, 4)]
    [DataRow(9, 4)]
    public void RoundTrip_EdgeCases(int blockSize, int parallelism)
    {
        foreach (var data in Samples())
        {
            var compressed = Compress(data, blockSize, parallelism);
            Assert.IsTrue(BZip2Stream.HasSignature(compressed));
            CollectionAssert.AreEqual(data, Decompress(compressed), $"{data.Length} bytes at -{blockSize}, {parallelism} worker(s)");
        }
    }

    [TestMethod]
    public void RoundTrip_ManyBlocksMatchSingleThreadedOutput()
    {
        // Over 100 kB blocks: the parallel encoder must still write one stream, bit for bit the same as one worker.
        var data = new byte[750_000];
        var random = new Random(7);
        for (var i = 0; i < data.Length; i++)
            data[i] = (byte)(random.Next(4) == 0 ? random.Next(256) : 'a' + (i % 23));

        var serial = Compress(data, 1, 1);
        var parallel = Compress(data, 1, 4);
        CollectionAssert.AreEqual(serial, parallel);
        CollectionAssert.AreEqual(data, Decompress(parallel));
    }

    [TestMethod]
    public void Read_InSmallPiecesMatchesOneRead()
    {
        var data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 5000).Select(i => $"{i % 7}{new string('x', i % 300)}\n")));
        var compressed = Compress(data, 1, 1);
        using var stream = new BZip2Stream(new MemoryStream(compressed), CompressionMode.Decompress);
        var output = new MemoryStream();
        var piece = new byte[3];
        int read;
        while ((read = stream.Read(piece, 0, piece.Length)) > 0)
            output.Write(piece, 0, read);
        CollectionAssert.AreEqual(data, output.ToArray());
        Assert.AreEqual(-1, stream.ReadByte());
    }

    [TestMethod]
    public async Task AsyncReadAndWrite_RoundTrip()
    {
        var data = Encoding.UTF8.GetBytes(string.Join(',', Enumerable.Range(0, 40_000)));
        var target = new MemoryStream();
        await using (var compressor = new BZip2Stream(target, 3, leaveOpen: true))
        {
            await compressor.WriteAsync(data.AsMemory(0, 1000));
            await compressor.WriteAsync(data.AsMemory(1000));
        }

        target.Position = 0;
        await using var decompressor = new BZip2Stream(target, CompressionMode.Decompress);
        var output = new MemoryStream();
        await decompressor.CopyToAsync(output);
        CollectionAssert.AreEqual(data, output.ToArray());
    }

    [TestMethod]
    public void Corruption_IsReportedAsInvalidData()
    {
        var data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("The quick brown fox. ", 4000)));
        var compressed = Compress(data, 9, 1);

        var flipped = (byte[])compressed.Clone();
        flipped[flipped.Length / 2] ^= 0x10;
        Assert.ThrowsExactly<InvalidDataException>(() => Decompress(flipped));
        Assert.ThrowsExactly<InvalidDataException>(() => Decompress(compressed.AsSpan(0, compressed.Length / 2).ToArray()));
        Assert.ThrowsExactly<InvalidDataException>(() => Decompress("PK\u0003\u0004 not bzip2"u8.ToArray()));
        Assert.ThrowsExactly<InvalidDataException>(() => Decompress([]));
    }

    [TestMethod]
    public void Corruption_RandomBitFlipsNeverEscapeAsOtherExceptions()
    {
        var data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 3000).Select(i => $"row {i % 97};")));
        var compressed = Compress(data, 1, 1);
        var random = new Random(11);
        for (var round = 0; round < 300; round++)
        {
            var damaged = (byte[])compressed.Clone();
            damaged[4 + random.Next(damaged.Length - 4)] ^= (byte)(1 << random.Next(8));
            try
            {
                Decompress(damaged);
            }
            catch (InvalidDataException)
            {
                // Expected: every malformed input ends here.
            }
        }
    }

    [TestMethod]
    public void Modes_AreEnforcedAndLeaveOpenIsHonoured()
    {
        var target = new MemoryStream();
        using (var compressor = new BZip2Stream(target, CompressionMode.Compress, leaveOpen: true))
        {
            Assert.IsTrue(compressor.CanWrite);
            Assert.IsFalse(compressor.CanRead);
            Assert.IsFalse(compressor.CanSeek);
            Assert.ThrowsExactly<NotSupportedException>(() => compressor.Read(new byte[1], 0, 1));
            compressor.WriteByte(42);
        }

        Assert.IsTrue(target.CanRead, "leaveOpen keeps the target usable");
        target.Position = 0;
        var decompressor = new BZip2Stream(target, CompressionMode.Decompress);
        Assert.ThrowsExactly<NotSupportedException>(() => decompressor.Write([1], 0, 1));
        Assert.AreEqual(42, decompressor.ReadByte());
        decompressor.Dispose();
        Assert.IsFalse(target.CanRead, "the source is closed without leaveOpen");
        Assert.ThrowsExactly<ObjectDisposedException>(() => decompressor.ReadByte());
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new BZip2Stream(new MemoryStream(), 10));
    }

    [TestMethod]
    public void Levels_MapToBlockSizes()
    {
        Assert.AreEqual(1, BZip2Stream.BlockSizeFor(CompressionLevel.Fastest));
        Assert.AreEqual(1, BZip2Stream.BlockSizeFor(CompressionLevel.NoCompression));
        Assert.AreEqual(9, BZip2Stream.BlockSizeFor(CompressionLevel.Optimal));
        Assert.AreEqual(9, BZip2Stream.BlockSizeFor(CompressionLevel.SmallestSize));
        Assert.IsTrue(BZip2Stream.HasSignature("BZh5"u8));
        Assert.IsFalse(BZip2Stream.HasSignature("BZh0"u8));
        Assert.IsFalse(BZip2Stream.HasSignature("BZ"u8));
    }

    internal static byte[] Compress(byte[] data, int blockSize, int parallelism)
    {
        var target = new MemoryStream();
        using (var compressor = new BZip2Stream(target, blockSize, leaveOpen: true, parallelism))
        {
            // Uneven writes cross run and block boundaries at arbitrary places.
            var random = new Random(data.Length);
            for (var offset = 0; offset < data.Length;)
            {
                var count = Math.Min(random.Next(1, 40_000), data.Length - offset);
                compressor.Write(data, offset, count);
                offset += count;
            }
        }

        return target.ToArray();
    }

    internal static byte[] Decompress(byte[] data)
    {
        using var stream = new BZip2Stream(new MemoryStream(data), CompressionMode.Decompress);
        var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    }

    private static IEnumerable<byte[]> Samples()
    {
        yield return [7];
        yield return [7, 7];
        foreach (var run in new[] { 3, 4, 5, 255, 256, 259, 260, 1000 })
            yield return [.. Enumerable.Repeat((byte)'r', run), (byte)'!'];
        yield return [.. Enumerable.Range(0, 256).Select(i => (byte)i)];
        yield return new byte[250_000];

        var random = new byte[260_000];
        new Random(3).NextBytes(random);
        yield return random;

        var periodic = new byte[230_000];
        for (var i = 0; i < periodic.Length; i++)
            periodic[i] = (byte)(i % 3 == 0 ? 'a' : 'b');
        yield return periodic;

        yield return Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 20_000).Select(i => $"line {i % 977}: fox {i * i % 1013}\n")));
    }
}

[TestClass]
public sealed class BZip2InternalsTests
{
    [TestMethod]
    public void Crc_MatchesTheBZip2Polynomial()
    {
        // CRC-32/BZIP2 check value of "123456789".
        var crc = ~BZip2Crc.Update(uint.MaxValue, "123456789"u8);
        Assert.AreEqual(0xFC891918u, crc);
    }

    [TestMethod]
    public void SuffixArray_MatchesNaiveOrder()
    {
        var random = new Random(5);
        for (var round = 0; round < 200; round++)
        {
            var length = random.Next(1, 400);
            var alphabet = random.Next(1, 5);
            var text = Enumerable.Range(0, length).Select(_ => random.Next(alphabet)).ToArray();
            var expected = Enumerable.Range(0, length).OrderBy(i => i, Comparer<int>.Create((a, b) => text.AsSpan(a).SequenceCompareTo(text.AsSpan(b)))).ToArray();
            var actual = new int[length];
            SuffixArray.Build(text, alphabet, actual);
            CollectionAssert.AreEqual(expected, actual, $"round {round}");
        }
    }

    [TestMethod]
    public void RotationSort_FastAndLinearPathsAgree()
    {
        var random = new Random(9);
        foreach (var length in new[] { 2, 17, 1000, 50_000 })
        {
            // One unique byte makes every rotation distinct, so the sorted order is unique too.
            var block = Enumerable.Range(0, length).Select(_ => (byte)random.Next(3)).ToArray();
            block[length / 2] = 9;
            var fast = new int[length];
            var linear = new int[length];
            Assert.IsTrue(RotationSorter.TrySort(block, length, fast, long.MaxValue));
            BZip2BlockEncoder.SortRotationsLinear(block, length, linear);
            CollectionAssert.AreEqual(linear, fast, $"{length} bytes");
        }
    }

    [TestMethod]
    public void RotationSort_RepetitiveBlockExhaustsTheBudgetAndStillSorts()
    {
        var block = new byte[12_000];
        for (var i = 0; i < block.Length; i++)
            block[i] = (byte)(i % 300 == 0 ? 1 : 0); // forty copies of one long rotation
        var sorted = new int[block.Length];
        Assert.IsFalse(RotationSorter.TrySort(block, block.Length, sorted, block.Length));

        var origin = BZip2BlockEncoder.SortRotations(block, block.Length, sorted);
        Assert.AreEqual(0, sorted[origin]);
        for (var i = 1; i < sorted.Length; i++)
            Assert.IsTrue(Rotation(block, sorted[i - 1]).SequenceCompareTo(Rotation(block, sorted[i])) <= 0, $"row {i}");
    }

    [TestMethod]
    public void HuffmanLengths_AreLimitedAndComplete()
    {
        // Fibonacci frequencies give the deepest possible tree: far past 17 levels without the length limit.
        var frequencies = new int[40];
        frequencies[0] = frequencies[1] = 1;
        for (var i = 2; i < frequencies.Length; i++)
            frequencies[i] = frequencies[i - 1] + frequencies[i - 2];
        var lengths = new byte[frequencies.Length];
        BZip2BlockEncoder.BuildCodeLengths(frequencies, lengths, frequencies.Length, 17);

        Assert.IsTrue(lengths.All(l => l is >= 1 and <= 17));
        var kraft = lengths.Sum(l => Math.Pow(2, -l));
        Assert.AreEqual(1.0, kraft, 1e-12, "a complete prefix code");
        Assert.IsTrue(lengths[^1] <= lengths[0], "frequent symbols get the shorter codes");
    }

    private static byte[] Rotation(byte[] block, int start) => [.. block.AsSpan(start), .. block.AsSpan(0, start)];
}

[TestClass]
public sealed class TarBz2FormatTests
{
    [TestMethod]
    [DataRow("/a/backup.tar.bz2")]
    [DataRow("/a/backup.TAR.BZ2")]
    [DataRow("/a/backup.tbz2")]
    [DataRow("/a/backup.tbz")]
    [DataRow("/a/backup.tb2")]
    public void Formats_TarBz2IsDetected(string path)
    {
        Assert.AreEqual(ArchiveFormat.TarBz2, ArchiveService.DetectFormat(path));
        Assert.IsTrue(ArchiveService.IsSupportedArchive(path));
        Assert.AreEqual("backup", ArchiveService.ArchiveStem(path));
    }

    [TestMethod]
    public void Formats_TarBz2CanBeCreatedEverywhere()
    {
        Assert.AreEqual(".tar.bz2", ArchiveCreation.Suffix(ArchiveFormat.TarBz2));
        CollectionAssert.Contains(ArchiveCreation.Creatable().ToList(), ArchiveFormat.TarBz2);
        Assert.AreEqual(ArchiveFormat.Unknown, ArchiveService.DetectFormat("/a/notes.bz2"), "a lone .bz2 is not a tar");
    }
}
