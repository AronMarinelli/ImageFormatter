using System.Buffers;
using System.Buffers.Binary;
using ImageFormatter.Imaging.WebP;
using ImageFormatter.Imaging.WebP.Lossless;

namespace ImageFormatter.Imaging.Tests.WebP.Lossless;

[TestClass]
public sealed class WebPLosslessTests
{
    [TestMethod]
    public void RepeatedColourSequencesKeepGraphicsSearchEvenWhenEveryNeighbourDiffers()
    {
        using var buffer = new Plane(256 * 128 * 4, 1);
        var pixels = buffer.Row(0);
        for (var i = 0; i < pixels.Length / 4; i++)
        {
            var shade = (byte)(i * 47);
            pixels.Set(i, unchecked((int)0xff000000) | shade * 0x010101);
        }
        Assert.IsFalse(Transforms.IsTextured(pixels));
        new Random(753).NextBytes(pixels);
        Assert.IsTrue(Transforms.IsTextured(pixels));
    }

    [TestMethod]
    public void NoiseInAFewColoursCannotFillTheSearch()
    {
        const int side = 512;
        using var buffer = new Plane(side * side * 4, 1);
        var pixels = buffer.Row(0);
        var random = new Random(41);
        for (var i = 0; i < side * side; i++)
        {
            pixels.Set(i, unchecked((int)0xff000000) | random.Next(3) * 0x404040);
        }
        Entropy.Parse(pixels, side, 512, default, out var noise);
        Assert.IsLessThan(2L * Entropy.EffortPerPixel * (side * side + 16384), noise);

        // A long repeated passage right after the noise still finds its source far back.
        pixels[..(side * 64 * 4)].CopyTo(pixels[(side * 448 * 4)..]);
        var matches = Entropy.Parse(pixels, side, 512, default, out _);
        Assert.IsGreaterThan(1000, matches[(side * 448)..].Max(match => match.Length));
    }

    [TestMethod]
    public void VectorResidualsEqualScalarIncludingTails()
    {
        var random = new Random(2711);
        const int stride = 256;
        using var source = new Plane(stride * 2, 1);
        using var first = new Plane(stride * 2, 1);
        using var second = new Plane(stride * 2, 1);
        var data = source.Row(0);
        var scalar = first.Row(0);
        var vector = second.Row(0);
        Span<int> a = stackalloc int[4];
        Span<int> b = stackalloc int[4];
        a.Clear();
        b.Clear();
        for (var length = 4; length < stride; length += 4)
        {
            random.NextBytes(data);
            var start = stride + 4;
            Residual.Score(data, start, start + length, stride, a, false);
            Residual.Score(data, start, start + length, stride, b, true);
            Assert.IsTrue(a.SequenceEqual(b));
            foreach (var mode in new[] { 1, 2, 7, 12 })
            {
                Residual.Predict(data, scalar, start, start + length, stride, mode, false);
                Residual.Predict(data, vector, start, start + length, stride, mode, true);
                Assert.IsTrue(scalar.SequenceEqual(vector));
            }
            var red = random.Next(-128, 128);
            var blue = random.Next(-128, 128);
            Residual.Color(scalar.Slice(start, length), red, blue, false);
            Residual.Color(vector.Slice(start, length), red, blue, true);
            Assert.IsTrue(scalar.SequenceEqual(vector));
        }
    }

    [TestMethod]
    public void TexturedRowsRoundTripWithTransparentSamples()
    {
        const int width = 191;
        const int height = 131;
        using var source = new PlanarImage(width, height, ColorModel.Rgb,
            [new(width, height), new(width, height), new(width, height)], new(width, height));
        var random = new Random(955);
        for (var y = 0; y < height; y++)
        {
            foreach (var plane in source.ColorPlanes)
            {
                var row = plane.Row(y);
                random.NextBytes(row);
                row[..48].Fill((byte)y);
            }
            random.NextBytes(source.Alpha!.Row(y));
        }
        foreach (var effort in new[] { WebPEffort.Fast, WebPEffort.Thorough })
        {
            using var decoded = WebPDecoder.Decode(Encode(source, true, effort), new(width * height, 16_000_000, 1));
            for (var y = 0; y < height; y++)
            {
                for (var channel = 0; channel < 3; channel++)
                {
                    Assert.IsTrue(source.ColorPlanes[channel].Row(y).SequenceEqual(decoded.ColorPlanes[channel].Row(y)));
                }
                Assert.IsTrue(source.Alpha!.Row(y).SequenceEqual(decoded.Alpha!.Row(y)));
            }
        }
    }

    [TestMethod]
    [DataRow(1, 1, 1)]
    [DataRow(101, 79, 2)]
    [DataRow(83, 95, 16)]
    [DataRow(101, 57, 256)]
    [DataRow(101, 57, 257)]
    [DataRow(1, 16383, 1000)]
    [DataRow(16383, 1, 256)]
    public void DimensionsAndTransparentColorsAreDeterministic(int width, int height, int colors)
    {
        using var image = new PlanarImage(width, height, ColorModel.Rgb,
            [new(width, height), new(width, height), new(width, height)], new(width, height));
        var random = new Random(139);
        for (var y = 0; y < height; y++)
        {
            var red = image.ColorPlanes[0].Row(y);
            var blue = image.ColorPlanes[2].Row(y);
            for (var x = 0; x < width; x++)
            {
                var value = random.Next(colors) + 1;
                red[x] = (byte)value;
                blue[x] = (byte)(value >> 8);
            }
        }
        foreach (var effort in new[] { WebPEffort.Fast, WebPEffort.Thorough })
        {
            var bytes = Encode(image, true, effort);
            using var decoded = WebPDecoder.Decode(bytes, new(width * height, 16_000_000, 1));
            for (var y = 0; y < height; y++)
            {
                for (var channel = 0; channel < 3; channel++)
                {
                    Assert.IsTrue(image.ColorPlanes[channel].Row(y).SequenceEqual(decoded.ColorPlanes[channel].Row(y)));
                }
            }
            CollectionAssert.AreEqual(bytes, Encode(image, true, effort));
            CollectionAssert.AreNotEqual(bytes, Encode(image, false, effort));
            Assert.IsTrue(bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8));
            Assert.AreEqual(bytes.Length - 8, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)));
            Assert.IsTrue(bytes.AsSpan(8, 8).SequenceEqual("WEBPVP8L"u8));
            var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16));
            Assert.AreEqual(bytes.Length, 20 + length + (length & 1));
            Assert.AreEqual(47, bytes[20]);
            Assert.AreEqual(width - 1 | (height - 1) << 14 | 1 << 28,
                BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(21)));
        }
    }

    [TestMethod]
    [DataRow(1, 1, 38)]
    [DataRow(12, 12, 38)]
    [DataRow(31, 47, 38)]
    [DataRow(800, 600, 64)]
    public void FlatFillStaysWithinTwoBytesOfReference(int width, int height, int reference)
    {
        using var image = new PlanarImage(width, height, ColorModel.Rgb,
            [new(width, height), new(width, height), new(width, height)], new(width, height));
        for (var y = 0; y < height; y++)
        {
            image.ColorPlanes[0].Row(y).Fill(65);
            image.ColorPlanes[1].Row(y).Fill(87);
            image.ColorPlanes[2].Row(y).Fill(155);
            image.Alpha!.Row(y).Fill(218);
        }
        foreach (var effort in new[] { WebPEffort.Fast, WebPEffort.Thorough })
        {
            var writer = new ArrayBufferWriter<byte>();
            WebPLossless.Encode(image, true, effort, 64_000_000, writer, default);
            Assert.IsLessThanOrEqualTo(reference + 2, writer.WrittenCount);
        }
    }

    [TestMethod]
    public void SingleGrayPixelUsesFiveSingleSymbolTrees()
    {
        using var image = new PlanarImage(1, 1, ColorModel.Gray, [new(1, 1)]);
        var encoded = Encode(image, true, WebPEffort.Fast);
        var position = 25 * 8;
        int Read(int n)
        {
            var value = 0;
            for (var i = 0; i < n; i++, position++)
            {
                value |= ((encoded[position / 8] >> (position % 8)) & 1) << i;
            }
            return value;
        }
        Assert.AreEqual(0, Read(3));
        foreach (var symbol in new[] { 0, 0, 0, 255, 0 })
        {
            Assert.AreEqual(1, Read(2));
            Assert.AreEqual(symbol, Read(Read(1) == 0 ? 1 : 8));
        }
    }

    [TestMethod]
    public void AlphaUsesRawOrCompressedPayload()
    {
        using var alpha = new Plane(1, 1);
        alpha.Row(0)[0] = 126;
        CollectionAssert.AreEqual(new byte[] { 0, 126 }, WebPLossless.EncodeAlpha(alpha, WebPEffort.Fast, 4_000_000, default));
        using var flat = new Plane(99, 101);
        var compressed = WebPLossless.EncodeAlpha(flat, WebPEffort.Thorough, 4_000_000, default);
        Assert.AreEqual(1, compressed[0] & 3);
        Assert.IsLessThan(99 * 101 + 1, compressed.Length);
        Assert.ThrowsExactly<InvalidImageException>(() => WebPLossless.WriteExtended([], flat, WebPEffort.Fast,
            4_000_000, new ArrayBufferWriter<byte>(), default));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public void AlphaSlopesSelectFilterAndReconstructEverySample(int filter)
    {
        var frame = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "webp-lossless", "slopes.vp8"));
        using var alpha = new Plane(97, 73);
        for (var y = 0; y < alpha.Height; y++)
        {
            var row = alpha.Row(y);
            for (var x = 0; x < row.Length; x++)
            {
                row[x] = (byte)(filter switch
                {
                    0 => ((x * x * y) + (x * y * y) + (7 * x)) % 101 % 40 * 6,
                    1 => x * (y % 7 + 1),
                    2 => y * (x % 7 + 1),
                    _ => Math.Min(255, 2 * x + y)
                });
            }
        }
        var writer = new ArrayBufferWriter<byte>();
        WebPLossless.WriteExtended(frame, alpha, WebPEffort.Thorough, 4_000_000, writer, default);
        Assert.IsTrue(writer.WrittenSpan[30..34].SequenceEqual("ALPH"u8));
        Assert.AreEqual(1 + filter * 4, writer.WrittenSpan[38]);
        using var decoded = WebPDecoder.Decode(writer.WrittenSpan, new(97 * 73, 4_000_000, 1));
        for (var y = 0; y < alpha.Height; y++)
        {
            Assert.IsTrue(alpha.Row(y).SequenceEqual(decoded.Alpha!.Row(y)));
        }
    }

    private static Plane Alpha(int width, int height, Func<int, int, int> sample)
    {
        var alpha = new Plane(width, height);
        for (int y = 0; y < height; y++)
        {
            var row = alpha.Row(y);
            for (int x = 0; x < width; x++) { row[x] = (byte)sample(x, y); }
        }
        return alpha;
    }

    private static byte[] AssertAlphaSurvives(Plane alpha, WebPEffort effort)
    {
        int width = alpha.Width, height = alpha.Height;
        using var black = new PlanarImage(width, height, ColorModel.YCbCrVideoRange,
            [new(width, height), new((width + 1) / 2, (height + 1) / 2), new((width + 1) / 2, (height + 1) / 2)]);
        var frame = new ArrayBufferWriter<byte>();
        WebPEncoder.Encode(black, 0, WebPEffort.Fast, frame, true, null, WebPEncoder.RetryAt, default, frameOnly: true);
        var writer = new ArrayBufferWriter<byte>();
        WebPLossless.WriteExtended(frame.WrittenSpan, alpha, effort, long.MaxValue, writer, default);
        using var decoded = WebPDecoder.Decode(writer.WrittenSpan, new(long.MaxValue, long.MaxValue, 1));
        for (int y = 0; y < height; y++)
        {
            Assert.IsTrue(alpha.Row(y).SequenceEqual(decoded.Alpha!.Row(y)), $"{width}x{height} {effort} row {y}");
        }
        return WebPLossless.EncodeAlpha(alpha, effort, long.MaxValue, default);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(5)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(17)]
    [DataRow(300)]
    public void AlphaOfEveryShapeSurvives(int width)
    {
        foreach (int height in new[] { 1, 2, 7, 150 })
        {
            foreach (int levels in new[] { 1, 2, 3, 4, 5, 16, 17, 256 })
            {
                var random = new Random(levels);
                using var noise = Alpha(width, height, (_, _) => random.Next(levels) * 255 / Math.Max(1, levels - 1));
                using var slope = Alpha(width, height, (x, y) => (x + y) % levels * 255 / Math.Max(1, levels - 1));
                foreach (var effort in new[] { WebPEffort.Fast, WebPEffort.Thorough })
                {
                    AssertAlphaSurvives(noise, effort);
                    AssertAlphaSurvives(slope, effort);
                }
            }
        }
    }

    [TestMethod]
    public void AlphaMatchesReachTheEndOfTheWindowAndNoFurther()
    {
        const int window = (1 << 20) - 120;
        byte[] noise = new byte[window + 1];
        new Random(8).NextBytes(noise);
        foreach (int period in new[] { window, window + 1 })
        {
            using var alpha = Alpha(1100, 1100, (x, y) => noise[((y * 1100) + x) % period]);
            byte[] encoded = AssertAlphaSurvives(alpha, WebPEffort.Fast);
            Assert.AreEqual(period == window ? 1 : 0, encoded[0]);
        }
    }

    [TestMethod]
    public void LongRunsOfAlphaSplitIntoMatches()
    {
        using var alpha = Alpha(5000, 5, (x, y) => y < 2 ? 255 : x * 256 / 5000);
        Assert.IsLessThan(600, AssertAlphaSurvives(alpha, WebPEffort.Fast).Length);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AlphaStaysWithinItsWorkingBytes(bool thorough)
    {
        var effort = thorough ? WebPEffort.Thorough : WebPEffort.Fast;
        var random = new Random(4);
        using var noise = Alpha(1500, 1000, (_, _) => random.Next(256));
        using var levels = Alpha(1500, 1000, (_, _) => random.Next(3) * 100);
        using var soft = Alpha(1500, 1000, (x, y) => (int)Math.Min(255, Math.Sqrt((x * x) + (y * y)) / 5));
        foreach (var alpha in new[] { noise, levels, soft })
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            WebPLossless.EncodeAlpha(alpha, effort, long.MaxValue, default);
            Assert.IsLessThan(AlphaEncoder.WorkingBytes(1500, 1000), GC.GetAllocatedBytesForCurrentThread() - before + (1500 * 1000));
        }
    }

    [TestMethod]
    public void ThoroughAlphaIsNeverLargerThanFast()
    {
        var random = new Random(12);
        int value = 128;
        using var walk = Alpha(700, 500, (_, _) => value = Math.Clamp(value + random.Next(-2, 3), 0, 255));
        using var sparse = Alpha(700, 500, (_, _) => random.Next(12) switch { 0 => 90, 1 => 200, _ => 0 });
        using var phrases = Alpha(700, 500, (x, y) => (((y * 700) + x) / 4 * 7919 % 13 * 19) + (x % 4 * random.Next(2)));
        foreach (var alpha in new[] { walk, sparse, phrases })
        {
            int fast = AssertAlphaSurvives(alpha, WebPEffort.Fast).Length;
            Assert.IsLessThanOrEqualTo(fast, AssertAlphaSurvives(alpha, WebPEffort.Thorough).Length);
        }
    }

    [TestMethod]
    public void DecodingBeyondTheBudgetIsNotCalledDamage()
    {
        using var image = new PlanarImage(200, 150, ColorModel.Rgb, [new(200, 150), new(200, 150), new(200, 150)]);
        for (int y = 0; y < 150; y++)
        {
            for (int x = 0; x < 200; x++) { image.ColorPlanes[0].Row(y)[x] = (byte)((x / 7 + y / 5) % 8 * 30); }
        }
        byte[] encoded = Encode(image, true, WebPEffort.Fast);
        int refused = 0;
        for (long budget = 0; budget < 1_000_000; budget += 2_503)
        {
            try
            {
                WebPDecoder.Decode(encoded, new(long.MaxValue, budget, 1)).Dispose();
            }
            catch (InvalidImageException ex)
            {
                Assert.AreEqual(ImageProblem.Memory, ex.Problem, $"{budget}");
                refused++;
            }
        }
        Assert.IsInRange(50, 390, refused);
    }

    [TestMethod]
    public void AlphaBeyondItsBudgetIsNotCalledDamage()
    {
        using var alpha = new Plane(100, 100);
        long needed = AlphaEncoder.WorkingBytes(100, 100);
        Assert.IsNotNull(WebPLossless.EncodeAlpha(alpha, WebPEffort.Fast, needed, default));
        var exception = Assert.ThrowsExactly<InvalidImageException>(() => WebPLossless.EncodeAlpha(alpha, WebPEffort.Fast, needed - 1, default));
        Assert.AreEqual(ImageProblem.Memory, exception.Problem);
        Assert.ThrowsExactly<OperationCanceledException>(() => WebPLossless.EncodeAlpha(alpha, WebPEffort.Fast, needed, new(true)));
    }

    [TestMethod]
    public void ExtendedContainerPadsBothOddPayloads()
    {
        using var alpha = new Plane(2, 1);
        alpha.Row(0)[1] = 128;
        var writer = new ArrayBufferWriter<byte>();
        byte[] frame = [16, 0, 0, 157, 1, 42, 2, 0, 1, 0, 19];
        WebPLossless.WriteExtended(frame, alpha, WebPEffort.Fast, 4_000_000, writer, default);
        var bytes = writer.WrittenSpan;
        Assert.AreEqual(62, bytes.Length);
        Assert.AreEqual(54, BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]));
        Assert.IsTrue(bytes[12..16].SequenceEqual("VP8X"u8));
        Assert.AreEqual(16, bytes[20]);
        Assert.AreEqual(1, bytes[24]);
        Assert.IsTrue(bytes[30..34].SequenceEqual("ALPH"u8));
        Assert.AreEqual(3, BinaryPrimitives.ReadInt32LittleEndian(bytes[34..]));
        Assert.AreEqual(128, bytes[40]);
        Assert.AreEqual(0, bytes[41]);
        Assert.IsTrue(bytes[42..46].SequenceEqual("VP8 "u8));
        Assert.IsTrue(bytes[50..61].SequenceEqual(frame));
        Assert.AreEqual(0, bytes[61]);
    }

    [TestMethod]
    public void CancellationDuringPayloadStopsBeforeAnotherPage()
    {
        using var cancellation = new CancellationTokenSource();
        using var image = new PlanarImage(257, 257, ColorModel.Rgb,
            [new(257, 257), new(257, 257), new(257, 257)]);
        var noise = new Random(753);
        foreach (var plane in image.ColorPlanes)
        {
            for (var y = 0; y < image.Height; y++) { noise.NextBytes(plane.Row(y)); }
        }
        var writer = new CancellingWriter(cancellation);
        Assert.ThrowsExactly<OperationCanceledException>(() => WebPLossless.Encode(
            image, true, WebPEffort.Fast, 12_000_000, writer, cancellation.Token));
        Assert.IsTrue(cancellation.IsCancellationRequested);
        Assert.IsLessThanOrEqualTo(65536, writer.MaximumWrite);
        Assert.AreEqual(1, writer.PayloadWrites);
    }

    private sealed class CancellingWriter(CancellationTokenSource cancellation) : IBufferWriter<byte>
    {
        private readonly ArrayBufferWriter<byte> _writer = new();
        public int MaximumWrite { get; private set; }
        public int PayloadWrites { get; private set; }
        public Memory<byte> GetMemory(int sizeHint = 0) => _writer.GetMemory(sizeHint);
        public Span<byte> GetSpan(int sizeHint = 0) => _writer.GetSpan(sizeHint);
        public void Advance(int count)
        {
            _writer.Advance(count);
            MaximumWrite = Math.Max(MaximumWrite, count);
            if (_writer.WrittenCount > 1024)
            {
                PayloadWrites++;
                cancellation.Cancel();
            }
        }
    }

    [TestMethod]
    public void RejectsExcessiveWorkAndCancellationBeforeOutput()
    {
        using var image = new PlanarImage(101, 79, ColorModel.Gray, [new(101, 79)]);
        var writer = new ArrayBufferWriter<byte>();
        Assert.ThrowsExactly<InvalidImageException>(() => WebPLossless.Encode(image, false, WebPEffort.Fast,
            1024, writer, default));
        Assert.ThrowsExactly<OperationCanceledException>(() => WebPLossless.Encode(image, false, WebPEffort.Fast,
            4_000_000, writer, new CancellationToken(true)));
        Assert.AreEqual(0, writer.WrittenCount);
    }

    private static byte[] Encode(PlanarImage image, bool exact, WebPEffort effort)
    {
        var writer = new ArrayBufferWriter<byte>();
        WebPLossless.Encode(image, exact, effort, 8_000_000, writer, default);
        return writer.WrittenSpan.ToArray();
    }
}
