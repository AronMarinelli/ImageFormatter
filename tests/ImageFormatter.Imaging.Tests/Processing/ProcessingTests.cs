using ImageFormatter.Imaging.Processing;

namespace ImageFormatter.Imaging.Tests.Processing;

[TestClass]
public sealed class ProcessingTests
{
    [TestMethod]
    [DataRow(1, 1, 5000, 3)]
    [DataRow(5000, 7, 1, 1)]
    [DataRow(7, 5000, 3, 1)]
    [DataRow(3, 1, 1, 5000)]
    [DataRow(16384, 1, 1, 16384)]
    [DataRow(127, 49, 314, 17)]
    public void Flat_planes_remain_exact(int w, int h, int width, int height)
    {
        using var source = new Plane(w, h);
        using var result = new Plane(width, height);
        for (int y = 0; y < h; y++)
        {
            source.Row(y).Fill(173);
        }
        PlaneResizer.Resize(source, result, default);
        for (int y = 0; y < height; y++)
        {
            Assert.IsFalse(result.Row(y).ContainsAnyExcept((byte)173));
        }
    }

    [TestMethod]
    [DataRow(109)]
    [DataRow(631)]
    public void Vector_and_scalar_results_match_for_every_tail(int sourceWidth)
    {
        var random = new Random(17);
        using var source = new Plane(sourceWidth, 41);
        for (int y = 0; y < source.Height; y++)
        {
            random.NextBytes(source.Row(y));
        }
        for (int width = 1; width <= 130; width++)
        {
            using var result = new Plane(width, 23);
            using var scalar = new Plane(width, 23);
            PlaneResizer.Resize(source, result, default);
            PlaneResizer.ResizeCore(source, scalar, 0, 0, width, 23, false, default);
            for (int y = 0; y < 23; y++)
            {
                Assert.IsTrue(result.Row(y).SequenceEqual(scalar.Row(y)));
            }
        }
    }

    [TestMethod]
    [DataRow(16384, 1)]
    [DataRow(5000, 7)]
    [DataRow(17, 5000)]
    [DataRow(16383, 16381)]
    public void Weights_are_normalized_and_symmetric(int source, int destination)
    {
        var axis = new Axis(source, destination);
        for (int i = 0; i < destination; i++)
        {
            var window = axis.Windows[i];
            var mirror = axis.Windows[destination - i - 1];
            int total = 0, magnitude = 0;
            for (int j = 0; j < window.Count; j++)
            {
                int weight = axis.Weights[window.Offset + j];
                Assert.AreEqual(weight, axis.Weights[mirror.Offset + window.Count - j - 1]);
                magnitude += Math.Abs(weight);
                total += weight;
            }
            Assert.AreEqual(Axis.Unit, total);
            Assert.IsLessThan(2 * Axis.Unit, magnitude);
        }
    }

    [TestMethod]
    public void Reduction_suppresses_alternating_lines_inside_padding()
    {
        using var source = new Plane(5000, 131);
        using var result = new Plane(7, 5);
        for (int y = 0; y < source.Height; y++)
        {
            var row = source.Row(y);
            for (int x = 1; x < row.Length; x += 2)
            {
                row[x] = 255;
            }
        }
        PlaneResizer.Resize(source, result, 2, 1, 3, 2, default);
        for (int y = 0; y < result.Height; y++)
        {
            for (int x = 0; x < result.Width; x++)
            {
                double expected = x is >= 2 and <= 4 && y is 1 or 2 ? 127.5 : 0;
                Assert.AreEqual(expected, result.Row(y)[x], .5);
            }
        }
    }

    [TestMethod]
    [DataRow(111)]
    [DataRow(377)]
    public void Ramp_is_linear_and_mirrored(int width)
    {
        using var source = new Plane(256, 1);
        using var result = new Plane(width, 1);
        using var mirror = new Plane(width, 1);
        for (int i = 0; i < 256; i++)
        {
            source.Row(0)[i] = (byte)i;
        }
        PlaneResizer.Resize(source, result, default);
        source.Row(0).Reverse();
        PlaneResizer.Resize(source, mirror, default);
        for (int x = 0; x < width; x++)
        {
            double expected = (x + .5) * 256 / width - .5;
            Assert.AreEqual(expected, result.Row(0)[x], 1);
            Assert.AreEqual(result.Row(0)[x], mirror.Row(0)[width - x - 1]);
        }
    }

    [TestMethod]
    [DataRow(32, 64)]
    [DataRow(64, 32)]
    public void Dot_centroid_follows_sample_centers(int input, int output)
    {
        using var source = new Plane(input, 1);
        using var result = new Plane(output, 1);
        source.Row(0).Fill(128);
        source.Row(0)[11] = 240;
        PlaneResizer.Resize(source, result, default);
        double moment = 0, mass = 0;
        for (int i = 0; i < output; i++)
        {
            int value = result.Row(0)[i] - 128;
            mass += value;
            moment += (i + .5) * value;
        }
        Assert.AreEqual(11.5 * output / input, moment / mass, .03);
    }

    [TestMethod]
    public void Rectangle_preserves_padding_and_identity()
    {
        using var source = new Plane(8, 3);
        using var result = new Plane(16, 8);
        for (int y = 0; y < 3; y++)
        {
            new Random(y).NextBytes(source.Row(y));
        }
        PlaneResizer.Resize(source, result, 2, 4, 8, 3, default);
        for (int y = 0; y < result.Height; y++)
        {
            for (int x = 0; x < result.Stride; x++)
            {
                byte expected = x is >= 2 and < 10 && y is >= 4 and < 7 ? source.Row(y - 4)[x - 2] : (byte)0;
                Assert.AreEqual(expected, result.PaddedRow(y)[x]);
            }
        }
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            PlaneResizer.Resize(source, result, int.MaxValue, 0, 8, 3, default));
        Assert.ThrowsExactly<ArgumentException>(() => PlaneResizer.Resize(source, source, 0, 0, 2, 2, default));
        Assert.ThrowsExactly<OperationCanceledException>(() => PlaneResizer.Resize(source, result, new CancellationToken(true)));
    }

    [TestMethod]
    public void Video_levels_preserve_neutral_and_independent_ownership()
    {
        using var source = new PlanarImage(6, 1, ColorModel.YCbCrFullRange,
            [new Plane(6, 1), new Plane(3, 1), new Plane(3, 1)], new Plane(6, 1),
            [new(6, 1), new(2.5, .5), new(2.5, .5)]);
        source.Alpha!.Row(0).Fill(249);
        foreach (var plane in source.ColorPlanes)
        {
            new byte[] { 0, 128, 255 }.CopyTo(plane.Row(0));
        }
        Assert.ThrowsExactly<OperationCanceledException>(() => ColorRange.FullToVideo(source, new CancellationToken(true)));
        using var result = ColorRange.FullToVideo(source, default);
        Assert.IsTrue(result.ColorExtents.SequenceEqual(source.ColorExtents));
        source.Dispose();
        Assert.AreEqual(ColorModel.YCbCrVideoRange, result.ColorModel);
        Assert.IsTrue(result.ColorPlanes[0].Row(0)[..3].SequenceEqual(new byte[] { 16, 126, 235 }));
        foreach (var plane in result.ColorPlanes[1..])
        {
            Assert.IsTrue(plane.Row(0).SequenceEqual(new byte[] { 16, 128, 240 }));
        }
        Assert.AreEqual(249, result.Alpha!.Row(0)[0]);
        Assert.ThrowsExactly<ArgumentException>(() => ColorRange.FullToVideo(result, default));
    }

    [TestMethod]
    [DataRow(101, 80, 2)]
    [DataRow(101, 81, 2)]
    [DataRow(100, 81, 2)]
    [DataRow(99, 200, 2)]
    [DataRow(101, 81, 4)]
    public void Luma_and_chroma_centroids_agree(int input, int output, int divisor)
    {
        double luma = DotCenter(input, output, 1, 1, false);
        double chroma = DotCenter(input, output, divisor, 2, false);
        double vertical = DotCenter(input, output, divisor, 2, true);
        Assert.IsLessThan(.05, Math.Abs(luma - chroma));
        Assert.IsLessThan(.05, Math.Abs(luma - vertical));
    }

    private static double DotCenter(int input, int output, int divisor, int step, bool vertical)
    {
        double from = (double)input / divisor;
        double to = (double)output / step;
        int length = (int)Math.Ceiling(from);
        int target = (int)Math.Ceiling(to);
        using var source = vertical ? new Plane(1, length) : new Plane(length, 1);
        using var result = vertical ? new Plane(3, target + 2) : new Plane(target, 1);
        for (int i = 0; i < length; i++)
        {
            double distance = ((i + .5) * divisor - 72) / 5;
            source.Row(vertical ? i : 0)[vertical ? 0 : i] = (byte)Math.Round(240 * Math.Exp(-.5 * distance * distance));
        }
        if (vertical)
        {
            PlaneResizer.Resize(source, new(1, from), result, new(1, to), 1, 1, 1, target, default);
        }
        else
        {
            PlaneResizer.Resize(source, new(from, 1), result, new(to, 1), default);
        }
        double moment = 0, mass = 0;
        for (int i = 0; i < target; i++)
        {
            byte value = vertical ? result.Row(i + 1)[1] : result.Row(0)[i];
            moment += (i + .5) * step * value;
            mass += value;
        }
        return moment / mass;
    }

    [TestMethod]
    public void Long_rows_can_be_copied_and_reduced()
    {
        using var source = new Plane(65535, 1);
        using var copy = new Plane(source.Width, 1);
        using var reduced = new Plane(1, 1);
        source.Row(0).Fill(137);
        PlaneResizer.Resize(source, copy, default);
        Assert.IsTrue(source.Row(0).SequenceEqual(copy.Row(0)));
        PlaneResizer.Resize(copy, reduced, default);
        Assert.AreEqual(137, reduced.Row(0)[0]);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            PlaneResizer.Resize(source, new(double.NaN, 1), copy, PlaneExtent.Of(copy), default));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            PlaneResizer.Resize(source, PlaneExtent.Of(source), copy, new(65534, 1), default));
    }

    [TestMethod]
    public void Landscape_matches_independent_filters()
    {
        using var stream = Fixtures.Open("processing/landscape.bin");
        using var source = new Plane(360, 240);
        using var result = new Plane(137, 91);
        var differences = new List<(int Maximum, int Total)>();
        for (int component = 0; component < 3; component++)
        {
            for (int y = 0; y < source.Height; y++)
            {
                stream.ReadExactly(source.Row(y));
            }
            PlaneResizer.Resize(source, result, default);
            for (int filter = 0; filter < 2; filter++)
            {
                int maximum = 0, total = 0;
                for (int y = 0; y < result.Height; y++)
                {
                    foreach (byte value in result.Row(y))
                    {
                        int difference = Math.Abs(value - stream.ReadByte());
                        total += difference;
                        maximum = Math.Max(maximum, difference);
                    }
                }
                differences.Add((maximum, total));
            }
        }
        (int Maximum, int Total)[] expected = [(7, 5260), (0, 0), (3, 1767), (0, 0), (7, 3108), (1, 1)];
        CollectionAssert.AreEqual(expected, differences);
    }
}
