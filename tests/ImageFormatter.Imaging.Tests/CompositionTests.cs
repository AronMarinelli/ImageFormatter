using System.Buffers;
using System.Globalization;
using ImageFormatter.Imaging.Jpeg;
using ImageFormatter.Imaging.Processing;
using ImageFormatter.Imaging.WebP;

namespace ImageFormatter.Imaging.Tests;

[TestClass]
public sealed class CompositionTests
{
    private static readonly Composition.Limits Limits = new(1_000_000, new(100_000, 1_000_000, 100), 200, 200, default);

    private static PlanarImage Prepare(ReadOnlySpan<byte> jpeg, int width, int height, Composition.Limits limits,
        Composition.FullRangeColor background, decimal decodeRatio, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThan(decodeRatio, 1m);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, Math.Min(16383, limits.OutputWidth));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, Math.Min(16383, limits.OutputHeight));
        if (jpeg.Length > limits.SourceBytes)
        {
            throw new InvalidImageException("JPEG exceeds the byte limit.");
        }

        var header = JpegDecoder.ReadHeader(jpeg, cancellationToken);
        bool fitWidth = (long)width * header.Height <= (long)height * header.Width;
        int w = fitWidth ? width : Math.Max(1, (height * header.Width + header.Height / 2) / header.Height);
        int h = fitWidth ? Math.Max(1, (width * header.Height + header.Width / 2) / header.Width) : height;
        int minWidth = Composition.Minimum(w, decodeRatio);
        int minHeight = Composition.Minimum(h, decodeRatio);
        using var decoded = JpegDecoder.Decode(jpeg, minWidth, minHeight, limits.Decode, cancellationToken);
        return Contain(decoded, width, height, w, h, background, limits.Decode.MaximumWorkingBytes, cancellationToken);
    }

    private static PlanarImage Contain(PlanarImage decoded, int width, int height, int w, int h,
        Composition.FullRangeColor background, long budget, CancellationToken cancellationToken)
    {
        using var converted = decoded.ColorModel switch
        {
            ColorModel.Gray or ColorModel.YCbCrFullRange => null,
            ColorModel.Rgb => Composition.Scale(decoded, true, decoded.Width, decoded.Height, budget, cancellationToken, convertRgb: true),
            _ => throw new InvalidImageException("Unsupported JPEG colour model.")
        };
        using var full = Composition.Resize(converted ?? decoded, new(width, height, (width - w + 1) / 4 * 2, (height - h + 1) / 4 * 2, w, h), background, cancellationToken);
        return ColorRange.FullToVideo(full, cancellationToken);
    }

    private static byte[] Read(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "jpeg", name + ".jpg"));

    [TestMethod]
    [DataRow("420")]
    [DataRow("422")]
    [DataRow("440")]
    [DataRow("444")]
    [DataRow("fractional")]
    [DataRow("progressive")]
    [DataRow("gray33")]
    [DataRow("rgb")]
    public void Produces_video_range_420_with_partial_edge_samples(string name)
    {
        var jpeg = Read(name);
        using var image = Prepare(jpeg, 35, 33, Limits, new(255, 128, 128), 1, default);
        Assert.AreEqual(ColorModel.YCbCrVideoRange, image.ColorModel);
        Assert.AreEqual(new PlaneExtent(35, 33), image.ColorExtents[0]);
        for (int i = 1; i < 3; i++)
        {
            Assert.AreEqual(new PlaneExtent(17.5, 16.5), image.ColorExtents[i]);
            Assert.AreEqual(18, image.ColorPlanes[i].Width);
            Assert.AreEqual(17, image.ColorPlanes[i].Height);
        }
        var result = new ArrayBufferWriter<byte>();
        Composition.Encode(jpeg, new(9, 9, 0, 0, 9, 9), new(255, 255, 255, 255), new(FileFormat.WebP, 75, false, WebPEffort.Fast), Limits, result, default);
        Assert.IsTrue(result.WrittenSpan[8..].StartsWith("WEBPVP8 "u8));
    }

    [TestMethod]
    [DataRow("1", 21, 18)]
    [DataRow("1.5", 32, 27)]
    [DataRow("3", 63, 54)]
    [DataRow("79228162514264337593543950335", 101, 85)]
    public void Decode_ratio_uses_fractional_source_and_destination_extents(string ratio, int width, int height)
    {
        var jpeg = Read("alignment");
        using var source = JpegDecoder.Decode(jpeg, width, height, Limits.Decode, default);
        using var image = Prepare(jpeg, 21, 24, Limits, new(255, 128, 128),
            decimal.Parse(ratio, CultureInfo.InvariantCulture), default);
        for (int i = 0; i < 3; i++)
        {
            int step = i == 0 ? 1 : 2;
            using var expected = new Plane((21 + step - 1) / step, 18 / step);
            PlaneResizer.Resize(source.ColorPlanes[i], source.ColorExtents[i], expected,
                new(21.0 / step, 18.0 / step), default);
            for (int y = 0; y < expected.Height; y++)
            {
                var row = image.ColorPlanes[i].Row(y + 2 / step);
                for (int x = 0; x < row.Length; x++)
                {
                    int excursion = i == 0 ? 219 : 224;
                    Assert.AreEqual(16 + (expected.Row(y)[x] * excursion + 127) / 255, (int)row[x]);
                }
            }
        }
    }

    // T.81 Annexes B, C and F. One-bit codes for zero DC difference and end of block.
    private static byte[] GrayJpeg(int width, int height)
    {
        int blocks = ((width + 7) / 8) * ((height + 7) / 8);
        var entropy = new byte[(blocks * 2 + 7) / 8];
        entropy[^1] = (byte)((1 << (entropy.Length * 8 - blocks * 2)) - 1);
        return [
            255, 216,
            255, 219, 0, 67, 0, .. Enumerable.Repeat((byte)1, 64),
            255, 192, 0, 11, 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 1, 1, 17, 0,
            255, 196, 0, 38, 0, 1, .. new byte[16], 16, 1, .. new byte[16],
            255, 218, 0, 8, 1, 1, 0, 0, 63, 0, .. entropy, 255, 217
        ];
    }

    [TestMethod]
    public void Decimal_ratio_at_half_resolution_does_not_round_up_to_full()
    {
        var jpeg = GrayJpeg(440, 440);
        var limits = Limits with { Decode = new(440 * 440, 256 * 220, 1) };
        using var image = Prepare(jpeg, 200, 200, limits, default, 1.1m, default);
        Assert.AreEqual(200, image.Width);
        Assert.ThrowsExactly<InvalidImageException>(() =>
            Prepare(jpeg, 200, 200, limits, default, 1.100001m, default));
    }

    [TestMethod]
    public void Width_alone_requires_full_resolution_when_half_height_is_enough()
    {
        var jpeg = GrayJpeg(257, 128);
        var limits = Limits with { Decode = new(257 * 128, 192 * 64, 1) };
        using var image = Prepare(jpeg, 65, 65, limits, default, 1.98m, default);
        Assert.AreEqual(65, image.Width);
        Assert.ThrowsExactly<InvalidImageException>(() =>
            Prepare(jpeg, 65, 65, limits, default, 2m, default));
    }

    [TestMethod]
    [DataRow(513, 200, 691200)]
    [DataRow(257, 100, 524800)]
    public void Rgb_budget_counts_live_decoded_and_converted_strides(int width, int height, int bytes)
    {
        using var source = new PlanarImage(513, 200, ColorModel.Rgb,
            [new Plane(513, 200), new Plane(width, height), new Plane(width, height)]);
        using var image = Contain(source, 10, 4, 10, 4, default, bytes, default);
        Assert.AreEqual(10, image.Width);
        Assert.ThrowsExactly<InvalidImageException>(() =>
            Contain(source, 10, 4, 10, 4, default, bytes - 1, default));
    }

    [TestMethod]
    public void Rgb_primaries_and_neutrals_match_in_both_paths()
    {
        foreach (bool vectorize in new[] { false, true })
        {
            byte[] r = new byte[133], g = new byte[133], b = new byte[133];
            for (int i = 0; i < r.Length; i++)
            {
                r[i] = i % 5 is 0 or 3 ? (byte)255 : (byte)0;
                g[i] = i % 5 is 1 or 3 ? (byte)255 : (byte)0;
                b[i] = i % 5 is 2 or 3 ? (byte)255 : (byte)0;
            }
            Composition.ConvertRow(r, g, b, vectorize);
            byte[] luma = [76, 150, 29, 255, 0];
            byte[] cb = [85, 44, 255, 128, 128];
            byte[] cr = [255, 21, 107, 128, 128];
            for (int i = 0; i < r.Length; i++)
            {
                Assert.AreEqual(luma[i % 5], r[i]);
                Assert.AreEqual(cb[i % 5], g[i]);
                Assert.AreEqual(cr[i % 5], b[i]);
            }
        }
    }

    [TestMethod]
    public void Vector_and_scalar_agree_for_mixed_colors_and_tail()
    {
        var random = new Random(87);
        byte[] r = new byte[4099], g = new byte[4099], b = new byte[4099];
        random.NextBytes(r);
        random.NextBytes(g);
        random.NextBytes(b);
        byte[] y = [.. r], cb = [.. g], cr = [.. b];
        Composition.ConvertRow(r, g, b, false);
        Composition.ConvertRow(y, cb, cr, true);
        CollectionAssert.AreEqual(r, y);
        CollectionAssert.AreEqual(g, cb);
        CollectionAssert.AreEqual(b, cr);
    }

    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(1, 0)]
    [DataRow(2, 0)]
    [DataRow(3, 2)]
    [DataRow(4, 2)]
    [DataRow(5, 2)]
    [DataRow(6, 2)]
    [DataRow(7, 4)]
    public void Red_square_has_exact_origin_and_weighted_chroma(int padding, int origin)
    {
        using var red = new PlanarImage(1, 1, ColorModel.Rgb,
            [new Plane(1, 1), new Plane(1, 1), new Plane(1, 1)]);
        red.ColorPlanes[0].Row(0)[0] = 255;
        red.ColorPlanes[1].Row(0)[0] = 0;
        red.ColorPlanes[2].Row(0)[0] = 0;
        byte[] fullRange = [76, 85, 255];
        foreach (int side in new[] { 7, 8 })
        {
            foreach (bool horizontal in new[] { false, true })
            {
                foreach (byte background in new byte[] { 0, 255 })
                {
                    int width = horizontal ? side + padding : side;
                    int height = horizontal ? side : side + padding;
                    using var image = Contain(red, width, height, side, side, new(background, 128, 128),
                        Limits.Decode.MaximumWorkingBytes, default);
                    for (int i = 0; i < 3; i++)
                    {
                        var plane = image.ColorPlanes[i];
                        int step = i == 0 ? 1 : 2;
                        for (int y = 0; y < plane.Height; y++)
                        {
                            for (int x = 0; x < plane.Width; x++)
                            {
                                int start = (horizontal ? x : y) * step;
                                int end = Math.Min(start + step, side + padding);
                                int covered = Math.Max(0, Math.Min(end, origin + side) - Math.Max(start, origin));
                                int fill = i == 0 ? background : 128;
                                int sum = covered * fullRange[i] + (end - start - covered) * fill;
                                int sample = (sum + (end - start) / 2) / (end - start);
                                int expected = 16 + (sample * (i == 0 ? 219 : 224) + 127) / 255;
                                Assert.AreEqual(expected, (int)plane.Row(y)[x]);
                            }
                        }
                    }
                }
            }
        }
    }

    [TestMethod]
    public void Gray_has_neutral_chroma_inside_even_origin_and_colored_padding_outside()
    {
        using var image = Prepare(Read("gray1"), 17, 7, Limits, new(255, 0, 255), 1, default);
        Assert.AreEqual((byte)235, image.ColorPlanes[0].Row(0)[3]);
        for (int i = 1; i <= 2; i++)
        {
            var row = image.ColorPlanes[i].Row(3);
            byte background = i == 1 ? (byte)16 : (byte)240;
            Assert.AreEqual(background, row[1]);
            Assert.IsFalse(row[2..5].ContainsAnyExcept((byte)128));
            Assert.AreEqual(i == 1 ? (byte)72 : (byte)185, row[5]);
            Assert.AreEqual(background, row[6]);
        }
    }

    [TestMethod]
    public void Rejects_limits_bad_input_and_cancellation()
    {
        var jpeg = Read("420");
        using var unknown = new PlanarImage(1, 1, ColorModel.Cmyk,
            [new Plane(1, 1), new Plane(1, 1), new Plane(1, 1), new Plane(1, 1)]);
        Assert.ThrowsExactly<InvalidImageException>(() =>
            Contain(unknown, 1, 1, 1, 1, default, Limits.Decode.MaximumWorkingBytes, default));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            Prepare(jpeg, 1, 1, Limits, default, 0m, default));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            Prepare(jpeg, 1, 1, Limits, default, 0.99m, default));
        Assert.ThrowsExactly<InvalidImageException>(() => Prepare([], 1, 1, Limits, default, 1, default));
        Assert.ThrowsExactly<InvalidImageException>(() =>
            Prepare(jpeg, 1, 1, Limits with { SourceBytes = 1 }, default, 1, default));
        Assert.ThrowsExactly<InvalidImageException>(() =>
            Prepare(jpeg, 1, 1, Limits with { Decode = new(10, 1000, 1) }, default, 1, default));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            Prepare(jpeg, 201, 1, Limits, default, 1, default));
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            Prepare(jpeg, 1, 1, Limits, default, 1, new(true)));
    }
}
