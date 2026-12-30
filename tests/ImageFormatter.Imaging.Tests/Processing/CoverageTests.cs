using ImageFormatter.Imaging.Processing;

namespace ImageFormatter.Imaging.Tests.Processing;

[TestClass]
public sealed class CoverageTests
{
    [TestMethod]
    [DataRow(31, 57, 57, 109)]
    [DataRow(240, 160, 160, 107)]
    [DataRow(17, 93, 177, 42)]
    [DataRow(5, 151, 275, 1)]
    [DataRow(7, 9, 15, 21)]
    [DataRow(67, 3, 37, 12)]
    [DataRow(66, 26, 33, 13)]
    [DataRow(98, 70, 32, 24)]
    [DataRow(400, 280, 60, 42)]
    [DataRow(129, 100, 8, 8)]
    [DataRow(131, 95, 4, 3)]
    [DataRow(600, 83, 4, 5)]
    [DataRow(96, 72, 64, 48)]
    [DataRow(240, 160, 60, 40)]
    [DataRow(317, 131, 47, 21)]
    [DataRow(2000, 157, 31, 16)]
    [DataRow(103, 191, 44, 37)]
    [DataRow(65535, 1, 1, 1)]
    [DataRow(1, 65535, 1, 1)]
    public void Full_precision_reference(int width, int height, int w, int h)
    {
        var random = new Random(792);
        using var source = new PlanarImage(width, height, ColorModel.Rgb,
            [new(width, height), new(width, height), new(width, height)], new(width, height));
        for (int y = 0; y < height; y++)
        {
            random.NextBytes(source.Alpha!.Row(y));
            foreach (var plane in source.ColorPlanes) { random.NextBytes(plane.Row(y)); }
        }
        using var accelerated = Composition.Scale(source, false, w, h, long.MaxValue, default);
        using var scalar = Composition.Scale(source, false, w, h, long.MaxValue, default, vectorize: false);
        bool transpose = (long)w * height > (long)h * width;
        var first = transpose ? new Axis(height, h) : new Axis(width, w);
        var second = transpose ? new Axis(width, w) : new Axis(height, h);
        for (int c = 0; c < 3; c++)
        {
            for (int y = 0; y < h; y++)
            {
                Assert.IsTrue(accelerated.ColorPlanes[c].Row(y).SequenceEqual(scalar.ColorPlanes[c].Row(y)));
                Assert.IsTrue(accelerated.Alpha!.Row(y).SequenceEqual(scalar.Alpha!.Row(y)));
                for (int x = 0; x < w; x++)
                {
                    var inner = first.Windows[transpose ? y : x];
                    var outer = second.Windows[transpose ? x : y];
                    double sum = 0, coverage = 0;
                    for (int j = 0; j < outer.Count; j++)
                    {
                        double row = 0, weight = 0;
                        for (int i = 0; i < inner.Count; i++)
                        {
                            int u = inner.First + i, v = outer.First + j;
                            if (transpose) { (u, v) = (v, u); }
                            double a = source.Alpha!.Row(v)[u] * (double)first.Weights[inner.Offset + i];
                            weight += a;
                            row += source.ColorPlanes[c].Row(v)[u] * a;
                        }
                        double factor = second.Weights[outer.Offset + j];
                        sum += (float)(row / Axis.Unit) * factor;
                        coverage += (float)(weight / Axis.Unit) * factor;
                    }
                    Assert.AreEqual(Round(coverage / Axis.Unit), accelerated.Alpha.Row(y)[x]);
                    Assert.AreEqual(coverage <= 0 ? (byte)0 : Round(sum / coverage), accelerated.ColorPlanes[c].Row(y)[x]);
                }
            }
        }
    }

    private static byte Round(double value) => (byte)Math.Clamp(value + .5, 0, 255);

    [TestMethod]
    public void Low_coverage_preserves_saturation()
    {
        using var image = new PlanarImage(192, 128, ColorModel.Rgb,
            [new(192, 128), new(192, 128), new(192, 128)], new(192, 128));
        for (byte a = 1; a <= 8; a++)
        {
            for (int y = 0; y < image.Height; y++)
            {
                image.ColorPlanes[0].Row(y).Fill(255);
                image.ColorPlanes[1].Row(y).Fill(3);
                image.ColorPlanes[2].Row(y).Fill(191);
                image.Alpha!.Row(y).Fill(a);
            }
            foreach (int width in new[] { 20, 48, 96, 144, 256 })
            {
                using var result = Composition.Scale(image, false, width, width, 16 << 20, default);
                for (int y = 0; y < width; y++)
                {
                    Assert.IsFalse(result.Alpha!.Row(y).ContainsAnyExcept(a));
                    Assert.IsFalse(result.ColorPlanes[0].Row(y).ContainsAnyExcept((byte)255));
                    Assert.IsFalse(result.ColorPlanes[1].Row(y).ContainsAnyExcept((byte)3));
                    Assert.IsFalse(result.ColorPlanes[2].Row(y).ContainsAnyExcept((byte)191));
                }
            }
        }
    }

    [TestMethod]
    public void Hidden_green_never_tints_faint_magenta()
    {
        using var image = new PlanarImage(192, 128, ColorModel.Rgb,
            [new(192, 128), new(192, 128), new(192, 128)], new(192, 128));
        for (int y = 0; y < 128; y++)
        {
            for (int x = 0; x < 192; x++)
            {
                bool hidden = (x + y) % 3 == 0;
                image.ColorPlanes[0].Row(y)[x] = image.ColorPlanes[2].Row(y)[x] = hidden ? (byte)0 : byte.MaxValue;
                image.ColorPlanes[1].Row(y)[x] = hidden ? byte.MaxValue : (byte)0;
                image.Alpha!.Row(y)[x] = hidden ? (byte)0 : (byte)(1 + (x + 3 * y) % 8);
            }
        }
        foreach (var (w, h) in new[] { (32, 24), (128, 86), (288, 96), (384, 256) })
        {
            using var imageOut = Composition.Scale(image, false, w, h, 16 << 20, default);
            for (int y = 0; y < h; y++)
            {
                Assert.IsFalse(imageOut.ColorPlanes[1].Row(y).ContainsAnyExcept((byte)0));
                for (int x = 0; x < w; x++)
                {
                    if (imageOut.Alpha!.Row(y)[x] != 0)
                    {
                        Assert.AreEqual(byte.MaxValue, imageOut.ColorPlanes[0].Row(y)[x]);
                        Assert.AreEqual(byte.MaxValue, imageOut.ColorPlanes[2].Row(y)[x]);
                    }
                }
            }
        }
    }

    [TestMethod]
    public void Range_and_matte_match_every_input_byte()
    {
        using var scratch = new Plane(256, 5);
        var samples = scratch.Row(0);
        var alpha = scratch.Row(1);
        var expected = scratch.Row(2);
        var actual = scratch.Row(3);
        for (int i = 0; i < 256; i++) { samples[i] = (byte)i; }
        foreach (int range in new[] { 219, 224 })
        {
            samples.CopyTo(actual);
            samples.CopyTo(expected);
            SampleRows.FullRange(actual, range, true);
            SampleRows.FullRange(expected, range, false);
            Assert.IsTrue(actual.SequenceEqual(expected));
        }
        for (int i = 0; i < 256; i++)
        {
            alpha.Fill((byte)i);
            for (int matte = 0; matte < 256; matte++)
            {
                SampleRows.Flatten(samples, alpha, actual, (byte)matte, true);
                SampleRows.Flatten(samples, alpha, expected, (byte)matte, false);
                Assert.IsTrue(actual.SequenceEqual(expected));
            }
        }
    }

    [TestMethod]
    public void Partial_chroma_pairs_match_for_every_tail()
    {
        var random = new Random(79);
        using var scratch = new Plane(257, 6);
        for (int y = 0; y < 4; y++) { random.NextBytes(scratch.Row(y)); }
        for (int width = 1; width <= 257; width++)
        {
            for (int mode = 0; mode < 3; mode++)
            {
                var top = scratch.Row(0)[..width];
                var bottom = scratch.Row(1)[..width];
                var a = mode == 0 ? default : scratch.Row(2)[..width];
                var b = mode == 0 ? default : scratch.Row(3)[..width];
                if (mode == 2) { a[..Math.Min(width, 10)].Clear(); b[..Math.Min(width, 10)].Clear(); }
                var expected = scratch.Row(4)[..((width + 1) / 2)];
                var actual = scratch.Row(5)[..expected.Length];
                SampleRows.Half(top, bottom, a, b, expected, false);
                SampleRows.Half(top, bottom, a, b, actual, true);
                Assert.IsTrue(expected.SequenceEqual(actual));
            }
        }
    }

    [TestMethod]
    [DataRow(40, 30)]
    [DataRow(70, 20)]
    [DataRow(3, 3)]
    [DataRow(96, 95)]
    public void Reconstructing_chroma_rows_matches_full_expansion(int w, int h)
    {
        const int Width = 71, Height = 53;
        using var source = new PlanarImage(Width, Height, ColorModel.YCbCrVideoRange,
            [new(Width, Height), new(36, 27), new(36, 27)], new(Width, Height),
            [new(Width, Height), new(35.5, 26.5), new(35.5, 26.5)]);
        var random = new Random(91);
        foreach (var plane in source.ColorPlanes)
        {
            for (int y = 0; y < plane.Height; y++) { random.NextBytes(plane.Row(y)); }
        }
        for (int y = 0; y < Height; y++) { random.NextBytes(source.Alpha!.Row(y)); }
        using var full = new PlanarImage(Width, Height, source.ColorModel,
            [new(Width, Height), new(Width, Height), new(Width, Height)], new(Width, Height));
        PlaneResizer.Resize(source.Alpha!, full.Alpha!, default);
        for (int i = 0; i < 3; i++)
        {
            PlaneResizer.Resize(source.ColorPlanes[i], source.ColorExtents[i], full.ColorPlanes[i], new(Width, Height), default);
        }
        using var expected = Composition.Scale(full, false, w, h, long.MaxValue, default, vectorize: false);
        using var result = Composition.Scale(source, false, w, h, long.MaxValue, default);
        for (int y = 0; y < h; y++)
        {
            Assert.IsTrue(result.Alpha!.Row(y).SequenceEqual(expected.Alpha!.Row(y)));
            for (int i = 0; i < 3; i++)
            {
                Assert.IsTrue(result.ColorPlanes[i].Row(y).SequenceEqual(expected.ColorPlanes[i].Row(y)));
            }
        }
    }

    [TestMethod]
    [DataRow(65535, 1)]
    [DataRow(65535, 492)]
    [DataRow(800, 149)]
    [DataRow(51, 120)]
    [DataRow(200, 150)]
    public void Full_scale_extrema_and_signed_lobes_match_scalar(int width, int target)
    {
        var axis = new Axis(width, target);
        using var source = new Plane(width, 3);
        using var actual = new Plane(target, 3);
        using var expected = new Plane(target, 3);
        var window = axis.Windows[target / 2];
        for (int j = 0; j < window.Count; j++)
        {
            int row = axis.Weights[window.Offset + j] < 0 ? 1 : 0;
            source.Row(row)[window.First + j] = byte.MaxValue;
        }
        source.Row(2).Fill(255);
        PlaneResizer.Resize(source, actual, default);
        PlaneResizer.ResizeCore(source, expected, 0, 0, target, 3, false, default);
        for (int y = 0; y < 3; y++) { Assert.IsTrue(expected.Row(y).SequenceEqual(actual.Row(y))); }
        Assert.IsFalse(actual.Row(2).ContainsAnyExcept(byte.MaxValue));
    }
}
