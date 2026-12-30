using System.Buffers;
using ImageFormatter.Imaging.Gif;

namespace ImageFormatter.Imaging.Tests.Gif;

[TestClass]
public sealed class GifPaletteTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void Flat_regions_keep_their_distinct_values(bool dither, bool clear)
    {
        var output = new ArrayBufferWriter<byte>();
        using var encoder = new GifEncoder(output, 5, 128, dither);
        using var picture = new PlanarImage(32, 32, ColorModel.Rgb,
            [new(32, 32), new(32, 32), new(32, 32)], new(32, 32));
        for (int y = 0; y < 32; y++)
        {
            picture.Alpha!.Row(y).Fill(255);
            if (y < 16)
            {
                foreach (var channel in picture.ColorPlanes)
                {
                    channel.Row(y)[16..].Fill(7);
                }
                continue;
            }
            for (int x = 0; x < 32; x++)
            {
                int i = 32 * (y - 16) + x;
                picture.ColorPlanes[0].Row(y)[x] = (byte)i;
                picture.ColorPlanes[1].Row(y)[x] = (byte)(i / 256);
                picture.ColorPlanes[2].Row(y)[x] = 255;
            }
        }
        encoder.AddFrame(picture, 0);
        for (int y = 16; y < 32; y++)
        {
            foreach (var channel in picture.ColorPlanes)
            {
                channel.Row(y).Fill(255);
            }
            picture.Alpha!.Row(y).Fill(clear ? (byte)0 : (byte)255);
        }
        encoder.AddFrame(picture, 1);
        encoder.Finish();
        using var reader = new GifDecoder(output.WrittenMemory, new(2048, 32768, 8192, 2));
        for (int i = 0; i < 2; i++)
        {
            Assert.IsTrue(reader.MoveNext());
            for (int y = 0; y < 16; y++)
            {
                foreach (var plane in reader.Current.ColorPlanes)
                {
                    Assert.IsFalse(plane.Row(y)[..16].ContainsAnyExcept((byte)0));
                    Assert.IsFalse(plane.Row(y)[16..].ContainsAnyExcept((byte)7));
                }
            }
        }
        for (int y = 16; y < 32; y++)
        {
            if (clear)
            {
                Assert.IsFalse(reader.Current.Alpha!.Row(y).ContainsAnyExcept((byte)0));
            }
            else
            {
                foreach (var plane in reader.Current.ColorPlanes)
                {
                    Assert.IsFalse(plane.Row(y).ContainsAnyExcept(byte.MaxValue));
                }
            }
        }
    }

    [TestMethod]
    public void A_colour_that_becomes_frequent_replaces_earlier_approximations()
    {
        var output = new ArrayBufferWriter<byte>();
        using var encoder = new GifEncoder(output, null, 128, false);
        using var picture = new PlanarImage(100, 100, ColorModel.Rgb, [new(100, 100), new(100, 100), new(100, 100)]);
        for (int y = 0; y < 100; y++)
        {
            for (int x = 0; x < 100; x++)
            {
                picture.ColorPlanes[0].Row(y)[x] = (byte)(x * 2);
                picture.ColorPlanes[1].Row(y)[x] = (byte)(y * 2);
                picture.ColorPlanes[2].Row(y)[x] = 32;
            }
        }
        encoder.AddFrame(picture, 1);
        picture.ColorPlanes[0].Row(0).Fill(72);
        picture.ColorPlanes[1].Row(0).Fill(66);
        encoder.AddFrame(picture, 1);
        encoder.Finish();

        using var reader = new GifDecoder(output.WrittenMemory, new(20000, 100000, 60000, 2));
        Assert.IsTrue(reader.MoveNext());
        Assert.IsTrue(reader.MoveNext());
        for (int c = 0; c < 3; c++)
        {
            var actual = reader.Current.ColorPlanes[c];
            var source = picture.ColorPlanes[c];
            Assert.IsTrue(actual.Row(0).SequenceEqual(source.Row(0)));
            Assert.AreEqual(source.Row(33)[36], actual.Row(33)[36]);
        }
    }

    [TestMethod]
    public void Reused_palette_equals_a_fresh_fit_for_the_same_histogram()
    {
        var accelerated = new GifPalette();
        var fresh = new GifPalette();
        var frequencies = new GifFrequentColors();
        using var samples = new PlanarImage(96, 96, ColorModel.Rgb,
            [new(96, 96), new(96, 96), new(96, 96)], new(96, 96));
        accelerated.Reset(false);
        fresh.Reset(true);
        for (int y = 0; y < samples.Height; y++)
        {
            samples.Alpha!.Row(y).Fill(255);
            for (int x = 0; x < samples.Width; x++)
            {
                int r = x * 2, g = y * 2, b = (x + y) & 255;
                samples.ColorPlanes[0].Row(y)[x] = (byte)r;
                samples.ColorPlanes[1].Row(y)[x] = (byte)g;
                samples.ColorPlanes[2].Row(y)[x] = (byte)b;
                accelerated.Add(r << 16 | g << 8 | b, 1);
                fresh.Add(r << 16 | g << 8 | b, 1);
            }
        }
        Assert.IsFalse(frequencies.Collect(samples, default));
        accelerated.Build(default, frequencies.Changes);
        Assert.IsTrue(accelerated.TryReuse(frequencies.Changes));
        fresh.Build(default);
        Assert.AreEqual(fresh.Count, accelerated.Count);
        for (int i = 0; i < fresh.Count; i++)
        {
            Assert.AreEqual(fresh[i], accelerated[i]);
        }
    }

    [TestMethod]
    public void Accelerated_lookup_matches_exhaustive_search()
    {
        var random = new Random(531);
        var palette = new GifPalette();
        using var sample = new PlanarImage(128, 64, ColorModel.Rgb,
            [new(128, 64), new(128, 64), new(128, 64)], new(128, 64));
        var frequencies = new GifFrequentColors();
        foreach (bool transparent in new[] { false, true })
        {
            palette.Reset(transparent);
            int start = transparent ? 1 : 0;
            for (int y = 0; y < sample.Height; y++)
            {
                sample.Alpha!.Row(y).Fill(255);
                foreach (var channel in sample.ColorPlanes)
                {
                    random.NextBytes(channel.Row(y));
                }
                for (int x = 0; x < sample.Width; x++)
                {
                    int color = sample.ColorPlanes[0].Row(y)[x] << 16 |
                        sample.ColorPlanes[1].Row(y)[x] << 8 | sample.ColorPlanes[2].Row(y)[x];
                    palette.Add(color, 1);
                }
            }
            if (transparent)
            {
                Assert.IsFalse(frequencies.Collect(sample, default));
                palette.Build(default, frequencies.Changes);
            }
            else
            {
                palette.Build(default);
            }
            Assert.AreEqual(256, palette.Count);
            for (int i = 0; i < 16384; i++)
            {
                int color = random.Next(1 << 24);
                if (i % 2 == 0)
                {
                    color = (color & 0xfcfcfc) | (i % 4 == 0 ? 0x030303 : 0);
                }
                int best = int.MaxValue;
                int winner = -1;
                for (int slot = start; slot < 256; slot++)
                {
                    int r = (color >> 16) - (palette[slot] >> 16);
                    int g = (color >> 8 & 255) - (palette[slot] >> 8 & 255);
                    int b = (color & 255) - (palette[slot] & 255);
                    int distance = r * r + g * g + b * b;
                    if (distance < best)
                    {
                        best = distance;
                        winner = slot;
                    }
                }
                Assert.AreEqual(winner, (int)palette.Nearest(color));
                Assert.AreEqual(winner, (int)palette.Nearest(color));
            }
        }
    }

    [TestMethod]
    public void Panning_antialiased_drawing_has_low_squared_error()
    {
        var output = new ArrayBufferWriter<byte>();
        using var encoder = new GifEncoder(output, null, 128, false);
        using var picture = new PlanarImage(192, 128, ColorModel.Rgb,
            [new(192, 128), new(192, 128), new(192, 128)]);
        for (int i = 0; i < 4; i++)
        {
            Draw(picture, i);
            encoder.AddFrame(picture, 3);
        }
        encoder.Finish();
        using var reader = new GifDecoder(output.WrittenMemory, new(100000, 200000, 300000, 4));
        for (int i = 0; i < 4; i++)
        {
            Assert.IsTrue(reader.MoveNext());
            Draw(picture, i);
            long error = 0;
            for (int y = 0; y < picture.Height; y++)
            {
                for (int c = 0; c < 3; c++)
                {
                    var expected = picture.ColorPlanes[c].Row(y);
                    var actual = reader.Current.ColorPlanes[c].Row(y);
                    for (int x = 0; x < picture.Width; x++)
                    {
                        int difference = expected[x] - actual[x];
                        error += difference * difference;
                    }
                }
            }
            double mse = (double)error / (3 * picture.Width * picture.Height);
            Assert.IsTrue(mse < 5, $"Frame {i} has RGB MSE {mse}");
        }
    }

    private static void Draw(PlanarImage picture, int frame)
    {
        for (int y = 0; y < picture.Height; y++)
        {
            for (int x = 0; x < picture.Width; x++)
            {
                int u = (x + frame * 4) % picture.Width;
                int tile = u / 24 + 8 * (y / 32);
                int dx = (u % 24) * 8 - 92 + tile % 7;
                int dy = (y % 32) * 8 - 124 + tile % 5;
                int coverage = Math.Clamp((90 * 90 - dx * dx - dy * dy) / 6 + 128, 0, 255);
                for (int c = 0; c < 3; c++)
                {
                    int ink = (tile * (73 + 14 * c) + 71 * c) & 255;
                    picture.ColorPlanes[c].Row(y)[x] = (byte)(255 - (255 - ink) * coverage / 255);
                }
            }
        }
    }
}
