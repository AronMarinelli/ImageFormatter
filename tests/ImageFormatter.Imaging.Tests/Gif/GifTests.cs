using System.Buffers;
using ImageFormatter.Imaging.Gif;

namespace ImageFormatter.Imaging.Tests.Gif;

[TestClass]
public sealed class GifTests
{
    private static readonly GifLimits Limits = new(1000000, 10000000, 3000000, 10);

    private static byte[] Fixture(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "gif", name));

    [TestMethod]
    public void Reused_histogram_maps_new_colours_and_rejects_distant_matches()
    {
        var output = new ArrayBufferWriter<byte>();
        using var encoder = new GifEncoder(output, null, 128, false);
        using var picture = new PlanarImage(128, 64, ColorModel.Rgb, [new(128, 64), new(128, 64), new(128, 64)]);
        for (int i = 0; i < 4; i++)
        {
            for (int y = 0; y < picture.Height; y++)
            {
                var red = picture.ColorPlanes[0].Row(y);
                var green = picture.ColorPlanes[1].Row(y);
                var blue = picture.ColorPlanes[2].Row(y);
                for (int x = 0; x < picture.Width; x++)
                {
                    red[x] = (byte)(2 * x + i * 8);
                    green[x] = (byte)(y * 4);
                    blue[x] = (byte)(x == 0 && y == 0 ? i switch { 2 => 8, 3 => 255, _ => 0 } : 0);
                }
            }
            encoder.AddFrame(picture, 1);
        }
        encoder.Finish();
        using var decoder = new GifDecoder(output.WrittenMemory, Limits);
        for (int i = 0; i < 4; i++)
        {
            Assert.IsTrue(decoder.MoveNext());
            Assert.IsNull(decoder.Current.Alpha);
            Assert.IsTrue(Math.Abs(decoder.Current.ColorPlanes[0].Row(0)[0] - i * 8) < 24);
            int blue = decoder.Current.ColorPlanes[2].Row(0)[0];
            Assert.IsTrue(i == 3 ? blue > 230 : blue < 24);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Repainting_a_full_palette_keeps_distinct_green(bool restoreGreen)
    {
        var output = new ArrayBufferWriter<byte>();
        using var encoder = new GifEncoder(output, null, 128, false);
        using var image = new PlanarImage(256, 64, ColorModel.Rgb,
            [new(256, 64), new(256, 64), new(256, 64)], new(256, 64));
        for (int y = 0; y < 64; y++)
        {
            image.Alpha!.Row(y).Fill(255);
        }
        for (int x = 0; x < 255; x++)
        {
            image.ColorPlanes[0].Row(0)[x] = (byte)x;
        }
        if (restoreGreen)
        {
            image.ColorPlanes[1].Row(0)[255] = 255;
        }
        encoder.AddFrame(image, 0);
        if (!restoreGreen)
        {
            for (int y = 0; y < 64; y++)
            {
                image.ColorPlanes[1].Row(y)[(y == 0 ? 255 : 0)..].Fill(255);
            }
        }
        image.Alpha!.Row(63)[255] = 0;
        image.ColorPlanes[1].Row(63)[255] = 0;
        encoder.AddFrame(image, 0);
        encoder.Finish();
        using var decoder = new GifDecoder(output.WrittenMemory, Limits);
        Assert.IsTrue(decoder.MoveNext());
        Assert.IsTrue(decoder.MoveNext());
        var expected = Pixels(image);
        var actual = Pixels(decoder.Current);
        int redError = 0;
        for (int i = 0; i < expected.Length; i += 4)
        {
            redError += Math.Abs(expected[i] - actual[i]);
            Assert.AreEqual(expected[i + 1], actual[i + 1]);
            Assert.AreEqual(expected[i + 2], actual[i + 2]);
            Assert.AreEqual(expected[i + 3], actual[i + 3]);
        }
        Assert.AreEqual(1, redError);
    }

    [TestMethod]
    public void Composited_frames_match_independent_reader()
    {
        var expected = Fixture("passes.rgba");
        using var decoder = new GifDecoder(Fixture("passes.gif"), Limits);
        Assert.AreEqual(9, decoder.Width);
        Assert.AreEqual(11, decoder.Height);
        int offset = 0;
        foreach (int delay in new[] { 2, 5, 4, 3 })
        {
            Assert.IsTrue(decoder.MoveNext());
            Assert.AreEqual(delay, decoder.DelayHundredths);
            Assert.AreEqual(7, decoder.Repetitions);
            var actual = Pixels(decoder.Current);
            for (int i = 0; i < actual.Length; i++, offset++)
            {
                if (i % 4 == 3 || expected[offset | 3] != 0)
                {
                    Assert.AreEqual(expected[offset], actual[i], $"Byte {offset}");
                }
            }
        }
        Assert.IsFalse(decoder.MoveNext());
    }

    private static byte[] Pixels(PlanarImage frame)
    {
        byte[] result = new byte[frame.Width * frame.Height * 4];
        int i = 0;
        for (int y = 0; y < frame.Height; y++)
        {
            for (int x = 0; x < frame.Width; x++)
            {
                foreach (var plane in frame.ColorPlanes)
                {
                    result[i++] = plane.Row(y)[x];
                }
                result[i++] = frame.Alpha == null ? (byte)255 : frame.Alpha.Row(y)[x];
            }
        }
        return result;
    }

    private static void Read(byte[] data, GifLimits limits)
    {
        using var reader = new GifDecoder(data, limits);
        while (reader.MoveNext())
        {
        }
    }

    [TestMethod]
    public void Background_is_transparent_and_undefined_indices_are_black()
    {
        byte[] data = [.. "GIF89a"u8, 3, 0, 1, 0, 128, 1, 0, 255, 0, 0, 0, 255, 0,
            33, 249, 4, 8, 0, 0, 0, 0, 44, 1, 0, 0, 0, 2, 0, 1, 0, 0, 2, 2, 204, 10, 0,
            44, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2, 2, 68, 1, 0, 59];
        using var decoder = new GifDecoder(data, Limits);
        Assert.IsTrue(decoder.MoveNext());
        CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 0, 0, 255, 0, 255, 0, 0, 0, 255 }, Pixels(decoder.Current));
        Assert.IsTrue(decoder.MoveNext());
        CollectionAssert.AreEqual(new byte[] { 255, 0, 0, 255, 0, 0, 0, 0, 0, 0, 0, 0 }, Pixels(decoder.Current));
    }

    [TestMethod]
    [DataRow((byte)0)]
    [DataRow((byte)10)]
    public void Picture_without_width_is_refused(byte height)
    {
        byte[] data = [.. "GIF89a"u8, 0, 0, height, 0, 0, 0, 0, 44, 0, 0, 0, 0, 0, 0, height, 0, 0, 2, 1, 44, 0, 59];
        Assert.ThrowsExactly<InvalidImageException>(() => new GifDecoder(data, Limits));
    }

    [TestMethod]
    public void Empty_blocks_between_images_are_skipped()
    {
        var data = Fixture("passes.gif");
        int second = data.AsSpan().IndexOf(new byte[] { 33, 249, 4, 13 });
        using var expected = new GifDecoder(data, Limits);
        using var actual = new GifDecoder((byte[])[.. data[..second], 0, 0, 0, .. data[second..^1], 0, 59], Limits);
        while (expected.MoveNext())
        {
            Assert.IsTrue(actual.MoveNext());
            CollectionAssert.AreEqual(Pixels(expected.Current), Pixels(actual.Current));
        }
        Assert.IsFalse(actual.MoveNext());
    }

    [TestMethod]
    public void Truncated_last_frame_ends_an_animation()
    {
        var data = Fixture("passes.gif");
        using var decoder = new GifDecoder(data.AsMemory()[..^5], Limits);
        Assert.IsTrue(decoder.MoveNext());
        Assert.IsTrue(decoder.MoveNext());
        Assert.IsTrue(decoder.MoveNext());
        Assert.IsFalse(decoder.MoveNext());
        Assert.IsFalse(decoder.MoveNext());
    }

    [TestMethod]
    public void Cancellation_is_observed_by_each_operation()
    {
        using var decoder = new GifDecoder(Fixture("passes.gif"), Limits);
        using var encoder = new GifEncoder(new ArrayBufferWriter<byte>(), null, 128, false);
        var token = new CancellationToken(true);
        Assert.ThrowsExactly<OperationCanceledException>(() => decoder.MoveNext(token));
        Assert.IsTrue(decoder.MoveNext());
        Assert.ThrowsExactly<OperationCanceledException>(() => encoder.AddFrame(decoder.Current, 0, token));
        encoder.AddFrame(decoder.Current, 0);
        Assert.ThrowsExactly<OperationCanceledException>(() => encoder.Finish(token));
    }

    [TestMethod]
    public void Clearing_a_moving_sprite_restores_the_quantized_background()
    {
        var output = new ArrayBufferWriter<byte>();
        using var encoder = new GifEncoder(output, null, 128, true);
        using var image = new PlanarImage(96, 64, ColorModel.Rgb,
            [new(96, 64), new(96, 64), new(96, 64)], new(96, 64));
        for (int i = 0; i < 3; i++)
        {
            for (int y = 0; y < 64; y++)
            {
                for (int x = 0; x < 96; x++)
                {
                    image.ColorPlanes[0].Row(y)[x] = (byte)(x * 2);
                    image.ColorPlanes[1].Row(y)[x] = (byte)(y * 4);
                    image.ColorPlanes[2].Row(y)[x] = (byte)(x + y);
                    image.Alpha!.Row(y)[x] = (byte)(x < 48 || x / 16 == 3 + i ? 255 : 0);
                }
            }
            encoder.AddFrame(image, 0);
        }
        encoder.Finish();
        using var decoder = new GifDecoder(output.WrittenMemory, Limits);
        Assert.IsTrue(decoder.MoveNext());
        var first = Pixels(decoder.Current);
        for (int i = 1; i < 3; i++)
        {
            Assert.IsTrue(decoder.MoveNext());
            var actual = Pixels(decoder.Current);
            for (int y = 0; y < 64; y++)
            {
                int start = y * 96 * 4;
                Assert.IsTrue(first.AsSpan(start, 192).SequenceEqual(actual.AsSpan(start, 192)));
                Assert.AreEqual((byte)0, actual[start + 48 * 4 + 3]);
                Assert.AreEqual((byte)255, actual[start + (48 + i * 16) * 4 + 3]);
            }
        }
    }

    [TestMethod]
    [DataRow(false, 0)]
    [DataRow(true, 0)]
    [DataRow(true, 2)]
    public void Still_regions_survive_changing_palettes(bool dither, int tolerance)
    {
        var output = new ArrayBufferWriter<byte>();
        using var encoder = new GifEncoder(output, null, 128, dither, (byte)tolerance);
        using var image = new PlanarImage(96, 64, ColorModel.Rgb, [new(96, 64), new(96, 64), new(96, 64)]);
        for (int frame = 0; frame < 4; frame++)
        {
            for (int y = 0; y < 64; y++)
            {
                for (int x = 0; x < 96; x++)
                {
                    bool still = x >= 24 && x < 72;
                    image.ColorPlanes[0].Row(y)[x] = (byte)(x * 2 + (still ? frame % (tolerance + 1) : frame * 50));
                    image.ColorPlanes[1].Row(y)[x] = (byte)(y * 4);
                    image.ColorPlanes[2].Row(y)[x] = (byte)(x + y);
                }
            }
            encoder.AddFrame(image, 0);
        }
        encoder.Finish();
        using var decoder = new GifDecoder(output.WrittenMemory, Limits);
        Assert.IsTrue(decoder.MoveNext());
        var first = Pixels(decoder.Current);
        for (int i = 1; i < 4; i++)
        {
            Assert.IsTrue(decoder.MoveNext());
            var actual = Pixels(decoder.Current);
            Assert.IsFalse(first.AsSpan(0, 96).SequenceEqual(actual.AsSpan(0, 96)));
            for (int y = 0; y < 64; y++)
            {
                int start = (y * 96 + 24) * 4;
                Assert.IsTrue(first.AsSpan(start, 192).SequenceEqual(actual.AsSpan(start, 192)));
            }
        }
    }

    [TestMethod]
    public void Full_dictionary_stays_usable_until_clear()
    {
        using var decoder = new GifDecoder(Fixture("late.gif"), Limits);
        Assert.IsTrue(decoder.MoveNext());
        Assert.IsNull(decoder.Current.Alpha);
        var row = decoder.Current.ColorPlanes[0].Row(0);
        for (int i = 0; i < 4096; i++)
        {
            Assert.AreEqual((byte)i, row[i]);
        }
        Assert.AreEqual((byte)42, row[4096]);
    }

    [TestMethod]
    public void Sparse_changes_use_transparent_gaps_and_charge_whole_canvases()
    {
        var output = new ArrayBufferWriter<byte>();
        using var encoder = new GifEncoder(output, null, 128, false);
        using var image = new PlanarImage(256, 1, ColorModel.Rgb, [new(256, 1), new(256, 1), new(256, 1)]);
        var row = image.ColorPlanes[0].Row(0);
        for (int i = 0; i < row.Length; i++)
        {
            row[i] = (byte)i;
        }
        encoder.AddFrame(image, 0);
        row[5] = row[250] = 0;
        encoder.AddFrame(image, 1);
        row[6] = 0;
        encoder.AddFrame(image, 2);
        encoder.Finish();
        var data = output.WrittenSpan.ToArray();
        Assert.IsTrue(data.AsSpan().IndexOf(new byte[] { 33, 249, 4, 5, 1, 0, 0, 0, 44, 5, 0, 0, 0, 246, 0 }) >= 0);
        using var decoder = new GifDecoder(data, Limits);
        Assert.IsTrue(decoder.MoveNext());
        Assert.IsTrue(decoder.MoveNext());
        Assert.IsTrue(decoder.MoveNext());
        Assert.IsTrue(row.SequenceEqual(decoder.Current.ColorPlanes[0].Row(0)));
        Assert.ThrowsExactly<InvalidImageException>(() => Read(data, Limits with { MaximumPixels = 767 }));
    }

    [TestMethod]
    public void Limits_are_cumulative()
    {
        var bytes = Fixture("passes.gif");
        Read(bytes, new(396, 5632, 558, 4));
        Assert.ThrowsExactly<InvalidImageException>(() => Read(bytes, Limits with { MaximumPixels = 395 }));
        Assert.ThrowsExactly<InvalidImageException>(() => Read(bytes, Limits with { MaximumFrames = 3 }));
        Assert.ThrowsExactly<InvalidImageException>(() => Read(bytes, Limits with { MaximumWorkingBytes = 5631 }));
        Assert.ThrowsExactly<InvalidImageException>(() => Read(bytes, Limits with { MaximumWork = 557 }));
    }

    [TestMethod]
    public void First_frame_does_not_need_the_rest()
    {
        var data = Fixture("passes.gif");
        int second = data.AsSpan().IndexOf(new byte[] { 33, 249, 4, 13 });
        data[second] = 42;
        using var decoder = new GifDecoder(data, Limits);
        Assert.IsTrue(decoder.MoveNext());
        Assert.ThrowsExactly<InvalidImageException>(() => decoder.MoveNext());
    }

    [TestMethod]
    public void Damage_and_all_truncations_are_bounded()
    {
        var data = Fixture("passes.gif");
        Read(data[..^1], Limits);
        Assert.ThrowsExactly<InvalidImageException>(() => Read(data[..65], Limits));
        for (int i = 0; i < data.Length; i++)
        {
            var damaged = data.ToArray();
            damaged[i] ^= 255;
            TryRead(damaged);
            TryRead(data[..i]);
        }

        static void TryRead(byte[] input)
        {
            try
            {
                Read(input, Limits);
            }
            catch (InvalidImageException)
            {
            }
        }
    }

    [TestMethod]
    public void Missing_palette_zero_canvas_and_unknown_extension()
    {
        byte[] data = [.. "GIF87a"u8, 0, 0, 0, 0, 0, 0, 0, 33, 123, 1, 25, 0,
            44, 1, 0, 0, 0, 2, 0, 1, 0, 0, 2, 2, 204, 10, 0];
        using var decoder = new GifDecoder(data, Limits);
        Assert.AreEqual(3, decoder.Width);
        Assert.IsTrue(decoder.MoveNext());
        CollectionAssert.AreEqual(new byte[] { 0, 1, 3 }, decoder.Current.ColorPlanes[0].Row(0).ToArray());
        data[6] = 2;
        using var clipped = new GifDecoder(data, Limits);
        Assert.IsTrue(clipped.MoveNext());
        CollectionAssert.AreEqual(new byte[] { 0, 1 }, clipped.Current.ColorPlanes[0].Row(0).ToArray());
        data[^3] = 44;
        Assert.ThrowsExactly<InvalidImageException>(() => Read(data, Limits));
    }

    [TestMethod]
    [DataRow("exact")]
    [DataRow("gradient")]
    [DataRow("dither")]
    [DataRow("motion")]
    public void Encoding_is_repeatable_and_preserves_binary_alpha(string name)
    {
        var expected = new List<byte[]>();
        var bytes = Encode(name, expected);
        CollectionAssert.AreEqual(bytes, Encode(name, []));
        using var decoder = new GifDecoder(bytes, Limits);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.IsTrue(decoder.MoveNext());
            Assert.AreEqual(i + 3, decoder.DelayHundredths);
            var actual = Pixels(decoder.Current);
            for (int j = 0; j < actual.Length; j++)
            {
                if (j % 4 == 3 || expected[i][j | 3] != 0)
                {
                    int limit = j % 4 == 3 ? 0 : name switch { "gradient" => 26, "dither" => 51, _ => 0 };
                    Assert.IsTrue(Math.Abs(expected[i][j] - actual[j]) <= limit);
                }
            }
        }
        Assert.IsFalse(decoder.MoveNext());
        if (Environment.GetEnvironmentVariable("GIF_CHECK_DIRECTORY") is string directory)
        {
            File.WriteAllBytes(Path.Combine(directory, name + ".gif"), bytes);
            for (int i = 0; i < expected.Count; i++)
            {
                File.WriteAllBytes(Path.Combine(directory, $"{name}{i}.rgba"), expected[i]);
            }
        }
    }

    private static byte[] Encode(string name, List<byte[]> expected)
    {
        var output = new ArrayBufferWriter<byte>();
        using var encoder = new GifEncoder(output, 7, 128, name == "dither");
        const int Size = 256;
        using var image = new PlanarImage(Size, Size, ColorModel.Rgb,
            [new(Size, Size), new(Size, Size), new(Size, Size)], new(Size, Size));
        var random = new Random(41);
        for (int i = 0; i < (name == "motion" ? 4 : 1); i++)
        {
            for (int y = 0; y < Size; y++)
            {
                for (int x = 0; x < Size; x++)
                {
                    int value = name == "exact" ? random.Next(256) : x;
                    bool motion = name == "motion";
                    image.ColorPlanes[0].Row(y)[x] = motion ? (byte)255 : (byte)value;
                    image.ColorPlanes[1].Row(y)[x] = motion ? (byte)0 : name == "exact" ? (byte)value : (byte)y;
                    image.ColorPlanes[2].Row(y)[x] = (byte)(motion ? 0 : 255 - value);
                    image.Alpha!.Row(y)[x] = motion && (x < i * 4 || x >= i * 4 + 30 || y > 30) ? (byte)127 : (byte)128;
                }
            }
            encoder.AddFrame(image, (ushort)(3 + i));
            var pixels = Pixels(image);
            for (int a = 3; a < pixels.Length; a += 4)
            {
                pixels[a] = pixels[a] < 128 ? (byte)0 : (byte)255;
            }
            expected.Add(pixels);
        }
        encoder.Finish();
        return output.WrittenSpan.ToArray();
    }
}
