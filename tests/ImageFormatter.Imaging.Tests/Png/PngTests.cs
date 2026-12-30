using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using ImageFormatter.Imaging.Png;

namespace ImageFormatter.Imaging.Tests.Png;

[TestClass]
public sealed class PngTests
{
    private static readonly DecodeLimits Limits = new(10000, 1000000, 1);
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "fixtures", "png");

    private static byte[] Load(string name) => File.ReadAllBytes(Path.Combine(Root, name + ".png"));

    private static byte[] Encode(PlanarImage image, CompressionLevel compression)
    {
        var writer = new ArrayBufferWriter<byte>();
        PngEncoder.Encode(image, compression, writer);
        return writer.WrittenSpan.ToArray();
    }

    [TestMethod]
    public void Preset_dictionary_errors_follow_chunk_recovery_rules()
    {
        Assert.ThrowsExactly<InvalidImageException>(() => PngDecoder.Decode(Load("dictionary-data"), Limits));
        using var profile = PngDecoder.Decode(Load("dictionary-profile"), Limits, 4096, out var metadata);
        Assert.IsNull(metadata.IccProfile);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 255 }, Rgba(profile));
        using var frame = PngDecoder.Decode(Load("dictionary-frame"), Limits);
        CollectionAssert.AreEqual(new byte[] { 7, 8, 9, 255 }, Rgba(frame));
    }

    [TestMethod]
    public void Large_output_is_split_into_bounded_chunks()
    {
        using var image = new PlanarImage(512, 300, ColorModel.Gray, [new Plane(512, 300)]);
        var random = new Random(7);
        for (int y = 0; y < image.Height; y++)
        {
            random.NextBytes(image.ColorPlanes[0].Row(y));
        }
        var encoded = Encode(image, CompressionLevel.NoCompression);
        int chunks = 0;
        for (int pos = 33; pos < encoded.Length - 12;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(encoded.AsSpan(pos));
            Assert.IsTrue(encoded.AsSpan(pos + 4, 4).SequenceEqual("IDAT"u8));
            Assert.IsTrue(length is > 0 and <= 65536);
            pos += length + 12;
            chunks++;
        }
        Assert.IsTrue(chunks >= 3);
        using var decoded = PngDecoder.Decode(encoded, new(512 * 300, 200000, 1));
        CollectionAssert.AreEqual(Rgba(image), Rgba(decoded));
    }

    [TestMethod]
    public void Checksum_observes_cancellation()
    {
        var data = new byte[65536];
        Assert.ThrowsExactly<OperationCanceledException>(() => PngChunk.Crc(data, new CancellationToken(true)));
    }

    [TestMethod]
    public void All_formats_match_independent_rgba()
    {
        var files = Directory.GetFiles(Root, "matrix-*.png");
        Assert.AreEqual(30, files.Length);
        foreach (var file in files)
        {
            var bytes = File.ReadAllBytes(file);
            var expected = File.ReadAllBytes(Path.ChangeExtension(file, ".rgba"));
            var header = PngDecoder.ReadHeader(bytes.AsSpan(0, 33));
            using var image = PngDecoder.Decode(bytes, Limits);
            Assert.AreEqual(header.ColorType is 0 or 4 ? ColorModel.Gray : ColorModel.Rgb, image.ColorModel);
            Assert.AreEqual(header.ColorType is 3 or 4 or 6, image.Alpha is not null);
            CollectionAssert.AreEqual(expected, Rgba(image), file);
            var encoded = Encode(image, CompressionLevel.Optimal);
            using var decoded = PngDecoder.Decode(encoded, Limits);
            CollectionAssert.AreEqual(expected, Rgba(decoded), file);
        }
    }

    private static byte[] Rgba(PlanarImage image)
    {
        var bytes = new byte[image.Width * image.Height * 4];
        int i = 0;
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                for (int c = 0; c < 3; c++)
                {
                    bytes[i++] = image.ColorPlanes[c % image.ColorPlanes.Length].Row(y)[x];
                }
                bytes[i++] = image.Alpha is null ? (byte)255 : image.Alpha.Row(y)[x];
            }
        }
        return bytes;
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(6)]
    public void Chooses_smallest_representation(int type)
    {
        using var image = new PlanarImage(257, 2, ColorModel.Rgb,
            [new Plane(257, 2), new Plane(257, 2), new Plane(257, 2)], new Plane(257, 2));
        for (int y = 0; y < 2; y++)
        {
            for (int x = 0; x < 257; x++)
            {
                image.ColorPlanes[0].Row(y)[x] = (byte)x;
                image.ColorPlanes[1].Row(y)[x] = type is 0 or 4 ? (byte)x : (byte)1;
                image.ColorPlanes[2].Row(y)[x] = type is 2 or 6 ? (byte)(x >> 8) : (byte)x;
                image.Alpha!.Row(y)[x] = type is 0 or 2 ? (byte)255 : (byte)x;
            }
        }
        var encoded = Encode(image, CompressionLevel.Fastest);
        Assert.AreEqual(type, PngDecoder.ReadHeader(encoded).ColorType);
        using var decoded = PngDecoder.Decode(encoded, Limits);
        CollectionAssert.AreEqual(Rgba(image), Rgba(decoded));
    }

    [TestMethod]
    public void Transparency_uses_original_samples()
    {
        using var gray = PngDecoder.Decode(Load("gray"), Limits);
        CollectionAssert.AreEqual(new byte[] { 1, 1, 1, 0, 1, 1, 1, 255 }, Rgba(gray));
        using var rgb = PngDecoder.Decode(Load("rgb"), Limits);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 0 }, Rgba(rgb));
        using var index = PngDecoder.Decode(Load("index"), Limits);
        CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 255 }, Rgba(index));
        using var fallback = PngDecoder.Decode(Load("fallback"), Limits);
        CollectionAssert.AreEqual(new byte[] { 7, 8, 9, 255 }, Rgba(fallback));
        using var animated = PngDecoder.Decode(Load("animated"), Limits);
        CollectionAssert.AreEqual(new byte[] { 4, 5, 6, 255 }, Rgba(animated));
    }

    [TestMethod]
    public void Metadata_is_bounded_and_recoverable()
    {
        var bytes = Load("meta");
        using var image = PngDecoder.Decode(bytes, Limits, 0, out var metadata);
        Assert.IsTrue(metadata.IsSrgb);
        Assert.AreEqual(45455u, metadata.Gamma);
        Assert.AreEqual(7u, metadata.Chromaticities![7]);
        Assert.AreEqual(8, metadata.Exif.Length);
        bytes[41] ^= 1;
        using var recovered = PngDecoder.Decode(bytes, Limits, 0, out var damaged);
        Assert.IsNull(damaged.Gamma);
        using var exact = PngDecoder.Decode(Load("profile"), Limits, 1024, out var profile);
        CollectionAssert.AreEqual(Enumerable.Repeat("abcd"u8.ToArray(), 256).SelectMany(b => b).ToArray(), profile.IccProfile);
        using var limited = PngDecoder.Decode(Load("profile"), Limits, 1023, out var ignored);
        Assert.IsNull(ignored.IccProfile);
    }

    [TestMethod]
    public void Rejects_truncation_and_damage()
    {
        var bytes = Load("small");
        for (int i = 0; i < bytes.Length; i++)
        {
            Assert.ThrowsExactly<InvalidImageException>(() => PngDecoder.Decode(bytes.AsMemory(0, i), Limits));
            bytes[i] ^= 1;
            Assert.ThrowsExactly<InvalidImageException>(() => PngDecoder.Decode(bytes, Limits));
            bytes[i] ^= 1;
        }
        foreach (var name in new[] { "filter", "extra", "broken", "missing", "critical", "baddepth", "short1", "short2", "short3", "short4", "short5", "short6" })
        {
            Assert.ThrowsExactly<InvalidImageException>(() => PngDecoder.Decode(Load(name), Limits), name);
        }
    }

    [TestMethod]
    public void Enforces_limits_and_cancellation()
    {
        var bytes = Load("small");
        Assert.ThrowsExactly<InvalidImageException>(() => PngDecoder.Decode(Load("huge"), new(long.MaxValue, long.MaxValue, 1)));
        using var exact = PngDecoder.Decode(bytes, new(1, 320, 1));
        Assert.ThrowsExactly<InvalidImageException>(() => PngDecoder.Decode(bytes, new(1, 319, 1)));
        Assert.ThrowsExactly<InvalidImageException>(() => PngDecoder.Decode(bytes, new(0, 320, 1)));
        Assert.ThrowsExactly<OperationCanceledException>(() => PngDecoder.Decode(bytes, Limits, new CancellationToken(true)));
    }

    [TestMethod]
    public void Vector_filters_match_scalar_and_invert()
    {
        var random = new Random(123);
        for (int length = 1; length <= 150; length++)
        {
            var row = new byte[length];
            var above = new byte[length];
            random.NextBytes(row);
            random.NextBytes(above);
            for (int step = 1; step <= Math.Min(8, length); step++)
            {
                for (int f = 0; f <= 4; f++)
                {
                    var scalar = row.ToArray();
                    var vector = row.ToArray();
                    PngFilter.Apply(f, scalar, above, step, false, false);
                    PngFilter.Apply(f, vector, above, step, false);
                    CollectionAssert.AreEqual(scalar, vector);
                    PngFilter.Apply(f, scalar, above, step, true, false);
                    PngFilter.Apply(f, vector, above, step, true);
                    CollectionAssert.AreEqual(scalar, vector);
                    CollectionAssert.AreEqual(row, vector);
                }
            }
        }
    }

    [TestMethod]
    public void Split_matches_scalar_for_partial_blocks_and_all_sample_values()
    {
        var random = new Random(248);
        foreach (bool wide in new[] { false, true })
        {
            for (int channels = 1; channels <= 4; channels++)
            {
                for (int width = 1; width <= 65; width++)
                {
                    var bytes = new byte[width * channels * (wide ? 2 : 1)];
                    random.NextBytes(bytes);
                    var expected = new byte[4 * width];
                    var actual = new byte[4 * width];
                    PngSamples.Split(bytes, channels, wide, expected.AsSpan(0, width), expected.AsSpan(width, width),
                        expected.AsSpan(width * 2, width), expected.AsSpan(width * 3), false);
                    PngSamples.Split(bytes, channels, wide, actual.AsSpan(0, width), actual.AsSpan(width, width),
                        actual.AsSpan(width * 2, width), actual.AsSpan(width * 3));
                    CollectionAssert.AreEqual(expected, actual);
                }
            }
        }

        var samples = new byte[65536 * 2];
        var scaled = new byte[65536];
        for (int i = 0; i < scaled.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(samples.AsSpan(2 * i), (ushort)i);
        }
        PngSamples.Split(samples, 1, true, scaled, [], [], []);
        for (int i = 0; i < scaled.Length; i++)
        {
            Assert.AreEqual((byte)((i * 255 + 32767) / 65535), scaled[i]);
        }
    }

    [TestMethod]
    public void Vector_scores_match_scalar_across_accumulator_boundaries()
    {
        var random = new Random(325);
        foreach (int length in new[] { 1, 15, 16, 495, 496, 497, 512, 7200 })
        {
            var bytes = new byte[length];
            random.NextBytes(bytes);
            Assert.AreEqual(PngEncoder.Score(bytes, false), PngEncoder.Score(bytes));
            Array.Fill(bytes, (byte)128);
            Assert.AreEqual(128L * length, PngEncoder.Score(bytes));
        }
    }

}
