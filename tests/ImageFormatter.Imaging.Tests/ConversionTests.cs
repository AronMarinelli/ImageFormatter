using System.Buffers;
using System.IO.Compression;
using ImageFormatter.Imaging.Gif;
using ImageFormatter.Imaging.Metadata;
using ImageFormatter.Imaging.Png;
using ImageFormatter.Imaging.WebP;
using static ImageFormatter.Imaging.Composition;

namespace ImageFormatter.Imaging.Tests;

[TestClass]
public sealed class ConversionTests
{
    private static readonly Limits Budget = new(1 << 20, new(1_000_000, 32 << 20, 128), 512, 512, new(1 << 18, 128));
    private static readonly Output[] Outputs =
    [
        new(FileFormat.Png, 90, false, WebPEffort.Fast),
        new(FileFormat.Jpeg, 90, false, WebPEffort.Fast),
        new(FileFormat.WebP, 90, false, WebPEffort.Fast),
        new(FileFormat.WebP, 90, true, WebPEffort.Fast),
        new(FileFormat.Gif, 90, false, WebPEffort.Fast)
    ];

    private static byte[] ConvertImage(byte[] source, Layout layout, Output output, Background background = default)
    {
        var result = new ArrayBufferWriter<byte>();
        Assert.IsTrue(Encode(source, layout, background, output, Budget, result, default));
        return result.WrittenSpan.ToArray();
    }

    private static PlanarImage Pattern(bool transparent)
    {
        var image = new PlanarImage(32, 32, ColorModel.Rgb, [new(32, 32), new(32, 32), new(32, 32)],
            transparent ? new Plane(32, 32) : null);
        for (int y = 0; y < 32; y++)
        {
            image.ColorPlanes[0].Row(y)[..16].Fill(210);
            image.ColorPlanes[1].Row(y)[..16].Fill(60);
            image.ColorPlanes[2].Row(y)[..16].Fill(55);
            image.ColorPlanes[1].Row(y)[16..].Fill(255);
            image.ColorPlanes[2].Row(y)[16..].Fill(255);
            if (image.Alpha != null) { image.Alpha.Row(y)[..16].Fill(255); }
        }
        return image;
    }

    private static byte[] Png(bool transparent)
    {
        using var image = Pattern(transparent);
        var writer = new ArrayBufferWriter<byte>();
        PngEncoder.Encode(image, CompressionLevel.Fastest, writer);
        return writer.WrittenSpan.ToArray();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Every_pair_is_repeatable_and_keeps_coverage(bool transparent)
    {
        var png = Png(transparent);
        foreach (var input in Outputs)
        {
            if (transparent && input.Format == FileFormat.Jpeg) { continue; }
            var source = ConvertImage(png, new(32, 32, 0, 0, 32, 32), input);
            foreach (var output in Outputs)
            {
                foreach (int side in new[] { 17, 32, 39 })
                {
                    Layout layout = new(side, side, 0, 0, side, side);
                    var bytes = ConvertImage(source, layout, output);
                    CollectionAssert.AreEqual(bytes, ConvertImage(source, layout, output));
                    var info = Identify(bytes, Budget, default);
                    Assert.AreEqual(output.Format, info.Format);
                    Assert.AreEqual((side, side), (info.Width, info.Height));
                    Assert.IsFalse(info.IsAnimated);
                    if (output.Format != FileFormat.Gif)
                    {
                        Assert.AreEqual(transparent && output.Format != FileFormat.Jpeg, info.HasAlpha, $"{input} to {output}");
                    }
                    var flat = ConvertImage(source, layout, output, new(40, 100, 170, 255));
                    using var decoded = PngDecoder.Decode(ConvertImage(flat, layout, Outputs[0]), Budget.Decode);
                    ReadOnlySpan<byte> expected = transparent ? [40, 100, 170] : [0, 255, 255];
                    for (int i = 0; i < 3; i++)
                    {
                        int actual = decoded.ColorPlanes[i].Row(side / 2)[^2];
                        Assert.IsTrue(Math.Abs(expected[i] - actual) <= (output.Subsample || input.Subsample ? 12 : 1),
                            $"{input} to {output}, {side}, channel {i} was {actual}");
                    }
                }
            }
        }
    }

    [TestMethod]
    public void Transparent_cyan_cannot_tint_red_on_blue()
    {
        var result = ConvertImage(Png(true), new(19, 21, 1, 3, 17, 17), Outputs[0], new(0, 0, 255, 128));
        using var decoded = PngDecoder.Decode(result, Budget.Decode);
        Assert.AreEqual((byte)128, decoded.Alpha!.Row(0)[0]);
        Assert.AreEqual((byte)255, decoded.ColorPlanes[2].Row(3)[0]);
        Assert.AreEqual((byte)192, decoded.Alpha.Row(9)[9]);
        Assert.AreEqual((byte)140, decoded.ColorPlanes[0].Row(9)[9]);
        Assert.AreEqual((byte)40, decoded.ColorPlanes[1].Row(9)[9]);
        Assert.AreEqual((byte)121, decoded.ColorPlanes[2].Row(9)[9]);
    }

    [TestMethod]
    public void Stored_black_and_white_average_to_mid_code()
    {
        using var image = Pattern(false);
        foreach (var plane in image.ColorPlanes)
        {
            for (int y = 0; y < 32; y++)
            {
                plane.Row(y)[..16].Clear();
                plane.Row(y)[16..].Fill(255);
            }
        }
        var writer = new ArrayBufferWriter<byte>();
        PngEncoder.Encode(image, CompressionLevel.Fastest, writer);
        var bytes = ConvertImage(writer.WrittenSpan.ToArray(), new(1, 1, 0, 0, 1, 1), Outputs[0]);
        using var decoded = PngDecoder.Decode(bytes, Budget.Decode);
        Assert.AreEqual((byte)128, decoded.ColorPlanes[0].Row(0)[0]);
    }

    [TestMethod]
    public void Only_gif_reads_past_first_frame()
    {
        var writer = new ArrayBufferWriter<byte>();
        using var encoder = new GifEncoder(writer, 4, 128, false);
        using var a = Pattern(true);
        using var b = Pattern(false);
        encoder.AddFrame(a, 7);
        encoder.AddFrame(b, 23);
        int first = writer.WrittenCount;
        encoder.Finish();
        byte[] source = writer.WrittenSpan.ToArray();
        Assert.IsTrue(Identify(source, Budget, default).IsAnimated);
        byte[] damaged = [.. source];
        damaged[first] = 1;
        Layout layout = new(19, 23, 1, 3, 17, 17);
        foreach (var output in Outputs)
        {
            var bytes = ConvertImage(source, layout, output);
            if (output.Format != FileFormat.Gif)
            {
                CollectionAssert.AreEqual(bytes, ConvertImage(damaged, layout, output));
                continue;
            }
            using var decoder = new GifDecoder(bytes, Budget.Gif(true));
            Assert.IsTrue(decoder.MoveNext());
            Assert.AreEqual(4, decoder.Repetitions);
            Assert.AreEqual(7, decoder.DelayHundredths);
            Assert.IsTrue(decoder.MoveNext());
            Assert.AreEqual(23, decoder.DelayHundredths);
            Assert.IsFalse(decoder.MoveNext());
            Assert.ThrowsExactly<InvalidImageException>(() => ConvertImage(damaged, layout, output));
        }
    }

    [TestMethod]
    public void Animation_cut_off_in_a_later_frame_keeps_the_frames_before_it()
    {
        var writer = new ArrayBufferWriter<byte>();
        using var encoder = new GifEncoder(writer, 4, 128, false);
        using var a = Pattern(true);
        using var b = Pattern(false);
        encoder.AddFrame(a, 7);
        encoder.AddFrame(b, 23);
        int first = writer.WrittenCount;
        encoder.AddFrame(a, 9);
        encoder.Finish();
        byte[] source = writer.WrittenSpan.ToArray();
        Layout layout = new(19, 23, 1, 3, 17, 17);
        for (int length = first; length < source.Length; length++)
        {
            var part = source[..length];
            Assert.AreEqual((32, 32), (Identify(part, Budget, default).Width, Identify(part, Budget, default).Height));
            using var decoder = new GifDecoder(ConvertImage(part, layout, Outputs[^1]), Budget.Gif(true));
            Assert.IsTrue(decoder.MoveNext());
            Assert.AreEqual(4, decoder.Repetitions);
        }
    }

    [TestMethod]
    [DataRow(1000, 1000, 400, 400)]
    [DataRow(200, 5000, 200, 20)]
    [DataRow(5000, 200, 20, 200)]
    public void TransparentScalingChargesOnlyWhatItHolds(int width, int height, int targetWidth, int targetHeight)
    {
        static long Bytes(int w, int h) => 4L * ((w + 63) & ~63) * h;
        using var image = new PlanarImage(width, height, ColorModel.Rgb,
            [new(width, height), new(width, height), new(width, height)], new Plane(width, height));
        long planes = Bytes(width, height) + Bytes(targetWidth, targetHeight);
        using var result = Scale(image, false, targetWidth, targetHeight, planes + (1 << 20), default);
        Assert.AreEqual((targetWidth, targetHeight), (result.Width, result.Height));
        Assert.ThrowsExactly<InvalidImageException>(() => Scale(image, false, targetWidth, targetHeight, planes, default));
    }

    [TestMethod]
    public void AnimationLimitsCountTheLargerSideOfTheConversion()
    {
        var writer = new ArrayBufferWriter<byte>();
        using var encoder = new GifEncoder(writer, null, 128, false);
        using var frame = Pattern(false);
        for (int i = 0; i < 3; i++)
        {
            encoder.AddFrame(frame, 1);
        }
        encoder.Finish();
        byte[] source = writer.WrittenSpan.ToArray();
        Assert.AreEqual(3, Identify(source, Budget, default).GifFrames);
        var gif = Outputs.Single(o => o.Format == FileFormat.Gif);

        bool Fits(int side, Limits limits, Output output)
        {
            try
            {
                return Encode(source, new(side, side, 0, 0, side, side), default, output, limits, new ArrayBufferWriter<byte>(), default);
            }
            catch (InvalidImageException)
            {
                return false;
            }
        }

        Assert.IsTrue(Fits(8, Budget with { AnimationPixels = 3 * 32 * 32, Frames = 3 }, gif));
        Assert.IsFalse(Fits(8, Budget with { AnimationPixels = (3 * 32 * 32) - 1 }, gif));
        Assert.IsFalse(Fits(8, Budget with { Frames = 2 }, gif));
        Assert.IsTrue(Fits(40, Budget with { AnimationPixels = 3 * 40 * 40 }, gif));
        Assert.IsFalse(Fits(40, Budget with { AnimationPixels = (3 * 40 * 40) - 1 }, gif));
        Assert.IsTrue(Fits(8, Budget with { AnimationPixels = 1, Frames = 1 }, Outputs[0]));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Only_files_without_extras_are_plain(bool transparent)
    {
        var png = Png(transparent);
        foreach (var output in Outputs)
        {
            var bytes = ConvertImage(png, new(32, 32, 0, 0, 32, 32), output);
            Assert.IsTrue(PlainImage.Matches(bytes), $"{output}");
            Assert.IsFalse(PlainImage.Matches([.. bytes, 0]), $"{output} with trailing data");
            for (int length = 0; length < bytes.Length; length++)
            {
                Assert.IsFalse(PlainImage.Matches(bytes.AsSpan(0, length)), $"{output} cut off at {length}");
            }

            byte[] note = output.Format switch
            {
                FileFormat.Jpeg => [255, 254, 0, 4, 1, 2],
                FileFormat.Png => [0, 0, 0, 1, .. "tEXt"u8, 1, 0, 0, 0, 0],
                FileFormat.Gif => [0x21, 254, 1, 1, 0],
                _ => [.. "EXIF"u8, 2, 0, 0, 0, 1, 2]
            };
            int position = output.Format switch
            {
                FileFormat.Jpeg => 2,
                FileFormat.Png => bytes.Length - 12,
                FileFormat.Gif => bytes.Length - 1,
                _ => bytes.Length
            };
            byte[] noted = [.. bytes.AsSpan(0, position), .. note, .. bytes.AsSpan(position)];
            if (output.Format == FileFormat.WebP)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(noted.AsSpan(4), noted.Length - 8);
            }
            Assert.IsFalse(PlainImage.Matches(noted), $"{output} with a note");
        }
    }

    [TestMethod]
    [DataRow("jpeg/progressive.jpg", true)]
    [DataRow("jpeg/rgb.jpg", true)]
    [DataRow("jpeg/gray7.jpg", true)]
    [DataRow("color/6.jpg", false)]
    [DataRow("color/profile.jpg", false)]
    [DataRow("color/ink.jpg", false)]
    [DataRow("png/index.png", true)]
    [DataRow("png/animated.png", false)]
    [DataRow("color/gamma.png", false)]
    [DataRow("color/6.webp", false)]
    [DataRow("gif/passes.gif", true)]
    public void Profiles_inks_and_second_pictures_are_not_plain(string name, bool plain)
    {
        var bytes = Fixtures.ReadAllBytes(name);
        Assert.AreEqual(plain, PlainImage.Matches(bytes));
        var random = new Random(5);
        for (int i = 0; i < 2000; i++)
        {
            var changed = bytes.ToArray();
            random.NextBytes(changed.AsSpan(random.Next(changed.Length - 4), 4));
            PlainImage.Matches(changed.AsSpan(0, random.Next(changed.Length)));
        }
    }

    [TestMethod]
    [DataRow("png/index.png", "pHYs", 9, true)]
    [DataRow("png/index.png", "pHYs", 10, false)]
    [DataRow("png/index.png", "sRGB", 1, true)]
    [DataRow("png/index.png", "sRGB", 2, false)]
    [DataRow("png/index.png", "tRNS", 1, true)]
    [DataRow("png/index.png", "tRNS", 257, false)]
    [DataRow("png/index.png", "PLTE", 771, false)]
    [DataRow("png/index.png", "IHDR", 14, false)]
    [DataRow("png/matrix-0-8-0.png", "tRNS", 2, true)]
    [DataRow("png/matrix-0-8-0.png", "tRNS", 6, false)]
    [DataRow("png/matrix-2-8-0.png", "tRNS", 6, true)]
    [DataRow("png/matrix-2-8-0.png", "tRNS", 7, false)]
    [DataRow("png/matrix-4-8-0.png", "tRNS", 2, false)]
    [DataRow("png/matrix-6-8-0.png", "tRNS", 6, false)]
    [DataRow("png/index.png", "PLTE", 3, false)]
    [DataRow("png/matrix-2-8-0.png", "PLTE", 3, true)]
    [DataRow("png/matrix-2-8-0.png", "PLTE", 4, false)]
    [DataRow("png/matrix-2-8-0.png", "IHDR", 13, false)]
    public void Chunks_that_are_too_long_are_not_plain(string name, string type, int length, bool plain)
    {
        var bytes = Fixtures.ReadAllBytes(name);
        byte[] chunk = [0, 0, (byte)(length >> 8), (byte)length, .. System.Text.Encoding.ASCII.GetBytes(type), .. new byte[length + 4]];
        Assert.AreEqual(plain, PlainImage.Matches([.. bytes.AsSpan(0, bytes.Length - 12), .. chunk, .. bytes.AsSpan(bytes.Length - 12)]));
    }

    [TestMethod]
    [DataRow(0xDD, 2, true)]
    [DataRow(0xDD, 3, false)]
    [DataRow(0xDB, 65, true)]
    [DataRow(0xDB, 130, true)]
    [DataRow(0xDB, 66, false)]
    [DataRow(0xC4, 17, true)]
    [DataRow(0xC4, 34, true)]
    [DataRow(0xC4, 18, false)]
    [DataRow(0xDA, 8, false)]
    [DataRow(0xC0, 16, false)]
    public void Segments_that_are_too_long_are_not_plain(int marker, int length, bool plain)
    {
        var bytes = Fixtures.ReadAllBytes("jpeg/rgb.jpg");
        byte[] content = new byte[length];
        if (marker is 0xDA or 0xC0)
        {
            content[marker == 0xDA ? 0 : 5] = 1;
        }
        Assert.AreEqual(plain, PlainImage.Matches([255, 216, 255, (byte)marker, 0, (byte)(length + 2), .. content, .. bytes.AsSpan(2)]));
    }

    private static byte[] Segment(byte marker, params ReadOnlySpan<byte> content) =>
        [255, marker, (byte)((content.Length + 2) >> 8), (byte)(content.Length + 2), .. content];

    private static byte[] Exif(byte orientation) =>
        Segment(0xE1, [.. "Exif\0\0II*\0"u8, 8, 0, 0, 0, 1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, orientation, 0, 0, 0, 0, 0, 0, 0]);

    private static byte[] Profile(string name)
    {
        return Segment(0xE2, [.. "ICC_PROFILE\0"u8, 1, 1, .. Fixtures.ReadAllBytes("color/" + name)]);
    }

    [TestMethod]
    [DataRow("jpeg/420.jpg")]
    [DataRow("jpeg/progressive.jpg")]
    [DataRow("jpeg/rgb.jpg")]
    [DataRow("jpeg/gray7.jpg")]
    [DataRow("jpeg/separate.jpg")]
    public void Metadata_is_removed_without_a_change_to_the_picture(string name)
    {
        var plain = Fixtures.ReadAllBytes(name);
        Assert.IsTrue(PlainImage.Matches(plain));
        CollectionAssert.AreEqual(plain, RemoveMetadata(plain, Budget, default));
        byte[] extras =
        [
            .. Exif(1), .. Segment(0xE1, "http://ns.adobe.com/xap/1.0/\0<x/>"u8), .. Segment(0xE0, "JFXX\0secret"u8), .. Segment(0xED, "Photoshop 3.0\0"u8),
            .. Segment(0xE2, "MPF\0secret"u8), .. Segment(0xEF), .. Segment(0xFE, "secret"u8), 255, 255
        ];
        // The first segment ends here, so the extras also stand between those of the picture.
        int second = 4 + plain[5];
        foreach (byte[] changed in (byte[][])
        [
            [255, 216, .. extras, .. plain.AsSpan(2)],
            [.. plain.AsSpan(0, second), .. extras, .. plain.AsSpan(second)],
            [.. plain.AsSpan(0, plain.Length - 2), .. extras, 255, 217],
            [.. plain, .. plain],
            [.. plain, 1, 2, 3],
            [.. plain.AsSpan(0, plain.Length - 2), 255, 255, 255, 217]
        ])
        {
            Assert.IsFalse(PlainImage.Matches(changed));
            CollectionAssert.AreEqual(plain, RemoveMetadata(changed, Budget, default));
        }
    }

    [TestMethod]
    public void Thumbnail_is_removed_from_its_segment()
    {
        var plain = Fixtures.ReadAllBytes("jpeg/420.jpg");
        Assert.AreEqual(0xE0, plain[3]);
        byte[] changed = [255, 216, .. Segment(0xE0, [.. plain.AsSpan(6, 12), 1, 1, 9, 9, 9]), .. plain.AsSpan(20)];
        CollectionAssert.AreEqual(plain, RemoveMetadata(changed, Budget, default));
    }

    [TestMethod]
    public void Pictures_that_need_a_change_are_not_only_stripped()
    {
        var plain = Fixtures.ReadAllBytes("jpeg/420.jpg");
        byte[] With(byte[] segment) => [255, 216, .. segment, .. plain.AsSpan(2)];
        for (byte i = 0; i <= 9; i++)
        {
            Assert.AreEqual(i is >= 2 and <= 8, RemoveMetadata(With(Exif(i)), Budget, default) == null);
        }
        CollectionAssert.AreEqual(plain, RemoveMetadata(With(Profile("srgb.icc")), Budget, default));
        Assert.IsNull(RemoveMetadata(With(Profile("rgb.icc")), Budget, default));
        // A profile that is too large is ignored, as when the picture is encoded.
        CollectionAssert.AreEqual(plain, RemoveMetadata(With(Profile("rgb.icc")), Budget with { Profile = new(1, 128) }, default));
        foreach (string name in new[] { "color/ink.jpg", "color/ycck.jpg", "color/profile.jpg", "png/index.png", "color/6.webp" })
        {
            Assert.IsNull(RemoveMetadata(Fixtures.ReadAllBytes(name), Budget, default));
        }
        for (int length = 0; length < plain.Length; length++)
        {
            Assert.IsNull(PlainImage.WithoutMetadata(plain.AsSpan(0, length)));
        }
        Assert.IsNull(PlainImage.WithoutMetadata(With(Segment(0xDC, 0, 9))));
        Assert.IsNull(PlainImage.WithoutMetadata(With([1, 2])));
    }

    [TestMethod]
    public void Random_damage_gives_a_plain_file_or_nothing()
    {
        var random = new Random(7);
        foreach (string name in new[] { "jpeg/progressive.jpg", "jpeg/420.jpg", "color/1.jpg" })
        {
            var bytes = Fixtures.ReadAllBytes(name);
            for (int i = 0; i < 5000; i++)
            {
                byte[] changed = [.. bytes.AsSpan(0, 2), .. Exif(1), .. bytes.AsSpan(2)];
                for (int j = random.Next(1, 4); j > 0; j--)
                {
                    changed[random.Next(changed.Length)] = random.Next(3) == 0 ? (byte)255 : (byte)random.Next(256);
                }
                var result = PlainImage.WithoutMetadata(changed.AsSpan(0, random.Next(4) == 0 ? random.Next(changed.Length) : changed.Length));
                Assert.IsTrue(result == null || (PlainImage.Matches(result) && result.AsSpan().IndexOf("Exif"u8) < 0));
            }
        }
    }

    [TestMethod]
    [Timeout(10_000)]
    public void Long_fill_is_read_once()
    {
        byte[] fill = new byte[48 << 20];
        Array.Fill(fill, (byte)255);
        fill[1] = 216;
        Assert.IsNull(PlainImage.WithoutMetadata(fill));
        fill[^1] = 217;
        Assert.IsNull(PlainImage.WithoutMetadata(fill));
    }

    [TestMethod]
    public void Orientation_is_applied_once()
    {
        foreach (string extension in new[] { "jpg", "png", "webp" })
        {
            for (int i = 1; i <= 8; i++)
            {
                var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "color", $"{i}.{extension}"));
                var info = Identify(bytes, Budget, default);
                var (w, h) = i < 5 ? (11, 7) : (7, 11);
                var png = ConvertImage(bytes, new(w, h, 0, 0, w, h), Outputs[0]);
                using var decoded = PngDecoder.Decode(png, Budget.Decode);
                Assert.AreEqual((w, h), (decoded.Width, decoded.Height));
                Assert.AreEqual(i < 5 ? info.Width : info.Height,
                    Identify(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "color", $"1.{extension}")), Budget, default).Width);
                Assert.AreEqual(-1, png.AsSpan().IndexOf("eXIf"u8));
            }
        }
    }

    [TestMethod]
    public void Unknown_damaged_over_limit_and_cancelled_are_distinct()
    {
        Assert.AreEqual(FileFormat.Unsupported, Identify("RIFF0000WAVE"u8.ToArray(), Budget, default).Format);
        Assert.ThrowsExactly<InvalidImageException>(() => Identify(new byte[] { 255, 216 }, Budget, default));
        var png = Png(true);
        var writer = new ArrayBufferWriter<byte>();
        foreach (var output in Outputs)
        {
            Assert.ThrowsExactly<InvalidImageException>(() => Encode(png, new(513, 4, 0, 0, 1, 1), default, output, Budget, writer, default));
            Assert.ThrowsExactly<OperationCanceledException>(() => Encode(png, new(5, 5, 1, 1, 4, 4), default, output, Budget, writer, new(true)));
        }
        Assert.AreEqual(0, writer.WrittenCount);
    }
    [TestMethod]
    public void Animated_webp_always_becomes_a_still()
    {
        byte[] source = WebP.WebPDecoderTests.Cases().Single(c => WebPDecoder.ReadHeader(c.File).IsAnimated).File;
        Assert.IsTrue(Identify(source, Budget, default).IsAnimated);
        foreach (var output in Outputs)
        {
            var bytes = ConvertImage(source, new(21, 17, 1, 2, 19, 13), output);
            Assert.IsFalse(Identify(bytes, Budget, default).IsAnimated);
        }
    }

    [TestMethod]
    [DataRow(15, 9)]
    [DataRow(16, 12)]
    public void Edge_colours_of_a_small_webp_frame_do_not_depend_on_the_canvas(int width, int height)
    {
        using var picture = WebP.Patterns.Make(width, height, 0);
        for (int y = 0; y < picture.ColorPlanes[1].Height; y++)
        {
            picture.ColorPlanes[1].Row(y).Fill(80);
            picture.ColorPlanes[2].Row(y).Fill(200);
        }
        var writer = new ArrayBufferWriter<byte>();
        WebPEncoder.EncodeLossy(picture, 90, WebPEffort.Fast, writer, default);
        var still = writer.WrittenSpan.ToArray();
        byte[] frame = [3, 0, 0, 2, 0, 0, (byte)(width - 1), 0, 0, (byte)(height - 1), 0, 0, 100, 0, 0, 0, .. still.AsSpan(12)];
        byte[] body = [.. "WEBPVP8X"u8, 10, 0, 0, 0, 2, 0, 0, 0, 39, 0, 0, 29, 0, 0, .. "ANIM"u8, 6, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            .. "ANMF"u8, .. BitConverter.GetBytes(frame.Length), .. frame];
        byte[] animation = [.. "RIFF"u8, .. BitConverter.GetBytes(body.Length), .. body];
        using var expected = PngDecoder.Decode(ConvertImage(still, new(width, height, 0, 0, width, height), Outputs[0]), Budget.Decode);
        using var actual = PngDecoder.Decode(ConvertImage(animation, new(40, 30, 0, 0, 40, 30), Outputs[0]), Budget.Decode);
        for (int y = 0; y < height; y++)
        {
            for (int c = 0; c < 3; c++)
            {
                for (int x = 0; x < width; x++)
                {
                    Assert.IsLessThanOrEqualTo(1, Math.Abs(expected.ColorPlanes[c].Row(y)[x] - actual.ColorPlanes[c].Row(y + 4)[x + 6]));
                }
            }
            Assert.AreEqual((byte)0, actual.Alpha!.Row(y + 4)[5]);
            Assert.AreEqual((byte)255, actual.Alpha.Row(y + 4)[6]);
        }
    }

    [TestMethod]
    public void Transposed_targets_are_resized_in_stored_coordinates()
    {
        var jpeg = ConvertImage(Png(false), new(32, 32, 0, 0, 32, 32), Outputs[1]);
        var reference = ConvertImage(jpeg, new(15, 11, 0, 0, 15, 11), Outputs[0]);
        using var expected = PngDecoder.Decode(reference, Budget.Decode);
        for (byte i = 1; i <= 8; i++)
        {
            byte[] oriented = [255, 216, 255, 225, 0, 34, .. "Exif\0\0II*\0"u8, 8, 0, 0, 0, 1, 0,
                18, 1, 3, 0, 1, 0, 0, 0, i, 0, 0, 0, 0, 0, 0, 0, .. jpeg.AsSpan(2)];
            var (width, height) = i < 5 ? (15, 11) : (11, 15);
            var result = ConvertImage(oriented, new(width, height, 0, 0, width, height), Outputs[0]);
            using var actual = PngDecoder.Decode(result, Budget.Decode);
            for (int y = 0; y < 11; y++)
            {
                for (int x = 0; x < 15; x++)
                {
                    var (u, v) = i >= 5 ? (y, x) : (x, y);
                    if (i is 2 or 3 or 6 or 7) { u = width - 1 - u; }
                    if (i is 3 or 4 or 7 or 8) { v = height - 1 - v; }
                    Assert.AreEqual(expected.ColorPlanes[0].Row(y)[x], actual.ColorPlanes[0].Row(v)[u]);
                }
            }
        }
    }

    private sealed class CancelWriter(CancellationTokenSource cancellation) : IBufferWriter<byte>
    {
        private readonly ArrayBufferWriter<byte> _buffer = new();
        public Memory<byte> GetMemory(int sizeHint = 0) => _buffer.GetMemory(sizeHint);
        public Span<byte> GetSpan(int sizeHint = 0) => _buffer.GetSpan(sizeHint);
        public void Advance(int count)
        {
            _buffer.Advance(count);
            cancellation.Cancel();
        }
    }

    [TestMethod]
    public void Cancellation_during_output_is_observed_by_every_encoder()
    {
        var png = Png(true);
        foreach (var output in Outputs)
        {
            using var cancellation = new CancellationTokenSource();
            var writer = new CancelWriter(cancellation);
            Assert.ThrowsExactly<OperationCanceledException>(() =>
                Encode(png, new(17, 17, 0, 0, 17, 17), default, output, Budget, writer, cancellation.Token));
        }
    }

    [TestMethod]
    public void Color_profile_is_applied_and_removed()
    {
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "color", "profile.jpg"));
        var metadata = Imaging.Metadata.ImageMetadata.Jpeg(source, 4, Budget.Profile);
        Assert.IsNotNull(metadata.Transform);
        var expected = metadata.Transform.Convert(20, 50, 90, 110);
        var bytes = ConvertImage(source, new(3, 5, 0, 0, 3, 5), Outputs[0]);
        Assert.AreEqual(-1, bytes.AsSpan().IndexOf("iCCP"u8));
        using var image = PngDecoder.Decode(bytes, Budget.Decode);
        Assert.AreEqual(expected, (image.ColorPlanes[0].Row(2)[1], image.ColorPlanes[1].Row(2)[1], image.ColorPlanes[2].Row(2)[1]));
    }

    [TestMethod]
    public void Weighted_resize_counts_live_strides_and_scratch_before_renting()
    {
        using var pattern = Pattern(true);
        const int ring = 9 * 320, accumulators = 17 * 4 * 2 * sizeof(double), expandedRow = 32 * 5;
        const long bytes = 4 * 64 * (32 + 17) + ring + accumulators + expandedRow;
        using var result = Scale(pattern, false, 17, 17, bytes, default);
        Assert.AreEqual(17, result.Width);
        Assert.ThrowsExactly<InvalidImageException>(() => Scale(pattern, false, 17, 17, bytes - 1, default));
        Assert.ThrowsExactly<OperationCanceledException>(() => Scale(pattern, false, 17, 17, bytes, new(true)));
        Assert.ThrowsExactly<OperationCanceledException>(() => Identify(Png(false), Budget, new(true)));
    }
}
