using ImageFormatter.Imaging.Drawing;

namespace ImageFormatter.Imaging.Tests.Drawing;

[TestClass]
public sealed class PlaceholderTests
{
    private static readonly string Letters = string.Concat(Enumerable.Range(33, 94).Concat(Enumerable.Range(161, 95)).Select(i => (char)i))
        + "€ŠšŽžŒœŸ‘’‚“”„‹›–—…";
    private static readonly DecodeLimits Limits = new(long.MaxValue, long.MaxValue, 0);
    private static readonly Rgba White = new(255, 255, 255, 255);
    private static readonly Rgba Black = new(0, 0, 0, 255);

    private static PlanarImage Render(int width, int height, string text) =>
        Placeholder.Draw(width, height, text, Black, White, Limits, default);

    private static byte[] Pixels(PlanarImage image) => Enumerable.Range(0, image.Height)
        .SelectMany(y => image.ColorPlanes[0].Row(y).ToArray()).ToArray();

    [TestMethod]
    [DataRow(64, 84)]
    [DataRow(320, 320)]
    public void All_printing_characters_are_distinct(int width, int height)
    {
        HashSet<string> shapes = [];
        foreach (char c in Letters)
        {
            using var image = Render(width, height, c.ToString());
            byte[] pixels = Pixels(image);
            Assert.IsTrue(pixels.Any(p => p < 255), $"Empty {c}");
            if (width == 320)
            {
                Assert.IsTrue(pixels.Contains((byte)0), $"Missing full coverage for {c}");
            }

            Assert.IsTrue(shapes.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels))), $"Duplicate {c}");
        }
    }

    [TestMethod]
    public void Validation_names_first_unsupported_scalar()
    {
        Placeholder.ValidateText(" \u00a0\r\n" + Letters);
        var error = Assert.ThrowsExactly<ArgumentException>(() => Placeholder.ValidateText("à😀★"));
        Assert.Contains("U+1F600", error.Message);
        Assert.ThrowsExactly<ArgumentException>(() => Placeholder.ValidateText(new string('a', Placeholder.MaximumLength + 1)));
    }

    [TestMethod]
    public void Words_wrap_and_shrink_without_splitting()
    {
        using var wrapped = Render(120, 180, "Wide Wide Wide");
        using var forced = Render(120, 180, "Wide Wide\r\nWide");
        CollectionAssert.AreEqual(Pixels(forced), Pixels(wrapped));
        using var single = Render(120, 180, "WideWideWide");
        Assert.IsTrue(Pixels(single).Count(p => p < 128) < Pixels(wrapped).Count(p => p < 128));
        Assert.IsTrue(Pixels(single).Contains((byte)0));
        using var unbroken = Render(120, 180, "Wide\u00a0Wide\u00a0Wide");
        Assert.IsTrue(unbroken.ColorPlanes[0].Row(90).Contains((byte)0));
    }

    [TestMethod]
    [DataRow(1, 1, "A")]
    [DataRow(10000, 1, "A")]
    [DataRow(1, 10000, "A")]
    [DataRow(100, 100, "")]
    [DataRow(100, 100, " \n ")]
    [DataRow(100, 100, "WWWWWWWWWWWWWW")]
    public void Blank_or_unreadable_text_leaves_background(int width, int height, string text)
    {
        using var image = Render(width, height, text);
        Assert.IsNull(image.Alpha);
        Assert.IsTrue(Pixels(image).All(p => p == 255));
    }

    [TestMethod]
    public void Composites_straight_alpha_once_at_crossings()
    {
        Rgba red = new(255, 0, 0, 128);
        Rgba blue = new(0, 0, 255, 128);
        using var image = Placeholder.Draw(400, 400, "+", red, blue, Limits, default);
        Assert.AreEqual(192, image.Alpha!.Row(200)[200]);
        Assert.AreEqual(170, image.ColorPlanes[0].Row(200)[200]);
        Assert.AreEqual(85, image.ColorPlanes[2].Row(200)[200]);
        using var opaque = Placeholder.Draw(400, 400, "+", red, White, Limits, default);
        Assert.IsNull(opaque.Alpha);
        Assert.AreEqual(127, opaque.ColorPlanes[1].Row(200)[200]);
    }

    [TestMethod]
    public void Enforces_padded_memory_and_pixel_limits_and_cancellation()
    {
        using var exact = Placeholder.Draw(65, 1, "", Black, White, new(65, 384, 0), default);
        Assert.ThrowsExactly<InvalidImageException>(() => Placeholder.Draw(65, 1, "", Black, White, new(65, 383, 0), default));
        Assert.ThrowsExactly<InvalidImageException>(() => Placeholder.Draw(65, 1, "", Black, default, new(65, 511, 0), default));
        Assert.ThrowsExactly<InvalidImageException>(() => Placeholder.Draw(65, 1, "", Black, White, new(64, 384, 0), default));
        Assert.ThrowsExactly<InvalidImageException>(() => Render(int.MaxValue, int.MaxValue, ""));
        Assert.ThrowsExactly<OperationCanceledException>(() => Placeholder.Draw(65, 1, "", Black, White, Limits, new(true)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Stroke_coverage_matches_dense_area_samples(bool arc)
    {
        Stroke stroke = arc ? Glyph.Arc(0, 0, 3, 2, 2) : Glyph.L(-3, 0, 3, 0);
        Band[] bands = Stroke.Union([stroke]).Select(b => b.Place(0, 0, 5)).ToArray();
        double total = 0, peak = 0;
        const int samples = 64;
        for (int j = -20; j < 20; j++)
        {
            for (int i = -20; i < 20; i++)
            {
                double actual = bands.Sum(b => b.Area(i, j));
                int hits = 0;
                for (int v = 0; v < samples; v++)
                {
                    for (int u = 0; u < samples; u++)
                    {
                        double x = Math.Abs(i + (u + .5) / samples);
                        double y = j + (v + .5) / samples;
                        bool inside = arc
                            ? y < 0 && x * x + y * y is >= 11.9 * 11.9 and <= 18.1 * 18.1
                            : x <= 15 && Math.Abs(y) <= 3.05;
                        if (inside)
                        {
                            hits++;
                        }
                    }
                }

                double difference = Math.Abs(actual - (double)hits / (samples * samples));
                total += difference;
                peak = Math.Max(peak, difference);
            }
        }

        Assert.IsLessThan(.02, peak);
        Assert.IsLessThan(.001, total / 1600);
    }

    [TestMethod]
    [DataRow(320, 180, 18)]
    [DataRow(200, 400, 20)]
    [DataRow(64, 64, 9)]
    public void Capitals_are_centered_and_capped_by_the_short_side(int width, int height, int cap)
    {
        using var image = Render(width, height, "HI");
        var rows = Enumerable.Range(0, height).Where(y => image.ColorPlanes[0].Row(y).ContainsAnyExcept((byte)255)).ToArray();
        Assert.AreEqual((height - cap) / 2, rows.First());
        Assert.AreEqual(height - 1 - rows.First(), rows.Last());
    }

    [TestMethod]
    public void Short_labels_stay_on_one_line_at_preferred_size()
    {
        using var image = Render(320, 180, "Image Not Found");
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Pixels(image)));
        Assert.AreEqual("B19AAC5CA49182B3B7476BB5756BB881686B92C1D4F9E8F38B8F921DF6EC3529", digest);
    }

    [TestMethod]
    public void Counter_of_six_and_nine_remains_open()
    {
        using var six = Render(200, 200, "6");
        using var nine = Render(200, 200, "9");
        Assert.AreEqual(255, six.ColorPlanes[0].Row(104)[100]);
        Assert.AreEqual(255, nine.ColorPlanes[0].Row(96)[100]);
    }

    [TestMethod]
    [DataRow("TWO", 280, 140)]
    [DataRow("EXTRA", 280, 140)]
    [DataRow("ATTA", 280, 140)]
    [DataRow("ATTA", 400, 200)]
    [DataRow("WWW", 180, 90)]
    [DataRow("WW", 180, 90)]
    public void Adjacent_capitals_stay_separate(string text, int width, int height)
    {
        using var image = Render(width, height, text);
        Assert.AreEqual(text.Length, CountShapes(image.ColorPlanes[0], height == 90 ? 192 : 255));
    }

    [TestMethod]
    [DataRow(280)]
    [DataRow(281)]
    public void Every_capital_pair_has_a_clear_gap_at_fourteen_pixels(int width)
    {
        for (char a = 'A'; a <= 'Z'; a++)
        {
            for (char b = 'A'; b <= 'Z'; b++)
            {
                string pair = $"{a}{b}";
                using var image = Render(width, 140, pair);
                Assert.AreEqual(2, CountShapes(image.ColorPlanes[0], 255), pair);
            }
        }
    }

    private static int CountShapes(Plane plane, int threshold)
    {
        Stack<(int X, int Y)> pending = [];
        int shapes = 0;
        for (int y = 0; y < plane.Height; y++)
        {
            Span<byte> row = plane.Row(y);
            for (int x = 0; x < row.Length; x++)
            {
                if (row[x] >= threshold)
                {
                    continue;
                }

                shapes++;
                pending.Push((x, y));
                row[x] = 255;
                while (pending.TryPop(out var point))
                {
                    for (int j = Math.Max(0, point.Y - 1); j <= Math.Min(plane.Height - 1, point.Y + 1); j++)
                    {
                        Span<byte> adjacent = plane.Row(j);
                        for (int i = Math.Max(0, point.X - 1); i <= Math.Min(plane.Width - 1, point.X + 1); i++)
                        {
                            if (adjacent[i] < threshold)
                            {
                                pending.Push((i, j));
                                adjacent[i] = 255;
                            }
                        }
                    }
                }
            }
        }

        return shapes;
    }
}
