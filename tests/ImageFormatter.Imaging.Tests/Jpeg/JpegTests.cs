using System.Security.Cryptography;
using ImageFormatter.Imaging.Jpeg;
using ImageFormatter.Imaging.Processing;

namespace ImageFormatter.Imaging.Tests.Jpeg;

[TestClass]
public sealed class JpegTests
{
    private static DecodeLimits Limits(long pixels) => new(pixels, 1_000_000, 100);

    private static byte[] Fixture(string name) => Fixtures.ReadAllBytes($"jpeg/{name}");

    [TestMethod]
    public void Progressive_samples_match_original_decoder()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string name in new[] { "gray33", "progressive444", "422", "progressive440", "progressive", "empty-bands" })
        {
            var data = Fixture(name + ".jpg");
            var header = JpegDecoder.ReadHeader(data);
            foreach (int scale in new[] { 1, 2, 4, 8 })
            {
                using var image = JpegDecoder.Decode(data, (header.Width + scale - 1) / scale,
                    (header.Height + scale - 1) / scale, new DecodeLimits(1024 * 1024, 4_000_000, 150), default);
                foreach (var plane in image.ColorPlanes)
                {
                    for (int y = 0; y < plane.Height; y++)
                    {
                        hash.AppendData(plane.Row(y));
                    }
                }
            }
        }

        // All visible rows, in component order, from aa22691.
        Assert.AreEqual("AFF0A48669BE9C4A8C882D94851E3CB30D3C95D863C943D1CCAFB12637795B4A", Convert.ToHexString(hash.GetHashAndReset()));
    }

    [TestMethod]
    public void Half_size_420_keeps_colour_aligned_with_brightness_after_resizing()
    {
        using var image = JpegDecoder.Decode(Fixture("alignment.jpg"), 51, 43, Limits(101 * 85), default);
        Assert.AreEqual(new PlaneExtent(50.5, 42.5), image.ColorExtents[0]);
        using var result = new Plane(37, 31);
        var target = PlaneExtent.Of(result);
        PlaneResizer.Resize(image.ColorPlanes[0], image.ColorExtents[0], result, target, default);
        var luma = Centroid(result);
        Assert.AreEqual(64.0 * result.Width / 101, luma.X, 0.05);
        Assert.AreEqual(48.0 * result.Height / 85, luma.Y, 0.05);
        for (int i = 1; i <= 2; i++)
        {
            Assert.AreEqual(new PlaneExtent(25.25, 21.25), image.ColorExtents[i]);
            PlaneResizer.Resize(image.ColorPlanes[i], image.ColorExtents[i], result, target, default);
            var chroma = Centroid(result);
            double dx = chroma.X - luma.X, dy = chroma.Y - luma.Y;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            Console.WriteLine($"Plane {i} centroid distance {distance:F6} pixels");
            Assert.IsLessThan(0.05, distance);
        }
    }

    private static (double X, double Y) Centroid(Plane plane)
    {
        double mass = 0, horizontal = 0, vertical = 0;
        for (int y = 0; y < plane.Height; y++)
        {
            var row = plane.Row(y);
            for (int x = 0; x < row.Length; x++)
            {
                int weight = row[x] - 64;
                mass += weight;
                horizontal += weight * (x + 0.5);
                vertical += weight * (y + 0.5);
            }
        }

        return (horizontal / mass, vertical / mass);
    }

    [TestMethod]
    [DataRow("444", 1, 1, false)]
    [DataRow("422", 2, 1, true)]
    [DataRow("420", 2, 2, false)]
    [DataRow("440", 1, 2, false)]
    [DataRow("progressive", 2, 2, true)]
    [DataRow("gray1", 1, 1, false)]
    [DataRow("gray7", 1, 1, false)]
    [DataRow("gray33", 1, 1, true)]
    [DataRow("separate", 1, 1, false)]
    public void Matches_independent_planes(string name, int dx, int dy, bool progressive)
    {
        var data = Fixture(name + ".jpg");
        var header = JpegDecoder.ReadHeader(data);
        Assert.AreEqual(progressive, header.IsProgressive);
        for (int level = 0; level <= 3; level++)
        {
            int scale = 1 << level;
            int w = (header.Width + scale - 1) / scale;
            int h = (header.Height + scale - 1) / scale;
            using var image = JpegDecoder.Decode(data, level == 0 ? 0 : w, level == 0 ? 0 : h, Limits(5000), default);
            Assert.AreEqual(w, image.Width);
            Assert.AreEqual(h, image.Height);
            Assert.AreEqual(name.StartsWith("gray", StringComparison.Ordinal) ? ColorModel.Gray : ColorModel.YCbCrFullRange, image.ColorModel);
            var expected = name == "separate" ? Fixture($"separate{level}.bin") :
                level == 0 ? Fixture(name + ".bin") : null;
            int offset = 0;
            for (int i = 0; i < image.ColorPlanes.Length; i++)
            {
                var plane = image.ColorPlanes[i];
                Assert.AreEqual(i == 0 ? w : (w + dx - 1) / dx, plane.Width);
                Assert.AreEqual(i == 0 ? h : (h + dy - 1) / dy, plane.Height);
                int divisor = header.Width == 1 && level > 0 ? 8 : scale;

                Assert.AreEqual(new PlaneExtent((double)header.Width / (divisor * (i == 0 ? 1 : dx)),
                    (double)header.Height / (divisor * (i == 0 ? 1 : dy))), image.ColorExtents[i]);
                if (expected == null)
                {
                    continue;
                }

                int max = 0, sum = 0;
                for (int y = 0; y < plane.Height; y++)
                {
                    foreach (byte value in plane.Row(y))
                    {
                        int error = Math.Abs(value - expected[offset++]);
                        max = Math.Max(max, error);
                        sum += error;
                    }
                }

                double mean = (double)sum / (plane.Width * plane.Height);
                Console.WriteLine($"{name}/{scale} plane {i} max {max} sum {sum} mean {mean:F5}");
                Assert.IsLessThanOrEqualTo(2, max);
                Assert.IsLessThanOrEqualTo(0.25, mean);
            }

            Assert.AreEqual(expected?.Length ?? 0, offset);
        }
    }

    [TestMethod]
    public void Recognizes_rgb_and_respects_one_sided_minimum()
    {
        var data = Fixture("rgb.jpg");
        using var image = JpegDecoder.Decode(data, 0, 10, Limits(561), default);
        Assert.AreEqual(ColorModel.Rgb, image.ColorModel);
        Assert.AreEqual(17, image.Height);
        Assert.AreEqual(9, image.Width);
    }

    [TestMethod]
    [DataRow(0, true)]
    [DataRow(1, false)]
    [DataRow(-1, false)]
    [DataRow(-2, false)]
    public void Only_the_registered_application_segment_selects_rgb_for_numbered_components(int transform, bool rgb)
    {
        var data = Fixture("rgb.jpg");
        data = Rename(data, [1, 2, 3]);
        int app = data.AsSpan().IndexOf("Adobe\0"u8);
        Assert.IsGreaterThan(3, app);
        if (transform == -1)
        {
            data = [.. data.AsSpan(0, app - 4), .. data.AsSpan(app + 12)];
        }
        else if (transform == -2)
        {
            data[app + 5] = 1;
        }
        else
        {
            data[app + 11] = (byte)transform;
        }

        using var image = JpegDecoder.Decode(data, 0, 0, Limits(561), default);
        Assert.AreEqual(rgb ? ColorModel.Rgb : ColorModel.YCbCrFullRange, image.ColorModel);
    }

    private static byte[] Rename(byte[] data, byte[] names)
    {
        byte[] result = [.. data];
        int frame = result.AsSpan().IndexOf(new byte[] { 255, 192 }) + 10;
        int scan = result.AsSpan().IndexOf(new byte[] { 255, 218 }) + 5;
        for (int i = 0; i < 3; i++)
        {
            result[frame + 3 * i] = names[i];
            result[scan + 2 * i] = names[i];
        }
        return result;
    }

    [TestMethod]
    [DataRow("RGB", "", true)]
    [DataRow("RGB", "JFIF", false)]
    [DataRow("RGB", "Adobe", false)]
    [DataRow("BGR", "", false)]
    [DataRow("rgb", "", false)]
    public void Component_letters_select_rgb_when_no_segment_describes_the_colours(string names, string segment, bool rgb)
    {
        var data = Rename(Fixture("rgb.jpg"), System.Text.Encoding.ASCII.GetBytes(names));
        int app = data.AsSpan().IndexOf("Adobe\0"u8);
        ReadOnlySpan<byte> described = segment switch
        {
            "JFIF" => [255, 224, 0, 16, .. "JFIF\0"u8, 1, 1, 0, 0, 1, 0, 1, 0, 0],
            "Adobe" => [255, 238, 0, 14, .. "Adobe\0"u8, 100, 0, 0, 0, 0, 1],
            _ => []
        };
        data = [.. data.AsSpan(0, app - 4), .. described, .. data.AsSpan(app + 12)];
        using var image = JpegDecoder.Decode(data, 0, 0, Limits(561), default);
        Assert.AreEqual(rgb ? ColorModel.Rgb : ColorModel.YCbCrFullRange, image.ColorModel);
    }

    [TestMethod]
    [DataRow("420.jpg")]
    [DataRow("progressive.jpg")]
    public void Zero_bytes_may_follow_the_data_of_a_scan(string name)
    {
        var data = Fixture(name);
        var limits = Limits(1_000_000);
        using var expected = JpegDecoder.Decode(data, 0, 0, limits, default);
        foreach (int count in new[] { 1, 7, 8, 9, 300 })
        {
            using var actual = JpegDecoder.Decode([.. data.AsSpan(..^2), .. new byte[count], 255, 217], 0, 0, limits, default);
            AssertSamePicture(expected, actual);
            byte[] unknown = [.. data.AsSpan(..^2), .. new byte[count], 1, 255, 217];
            Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.Decode(unknown, 0, 0, limits, default));
        }
    }

    [TestMethod]
    public void Header_leaves_decoding_tables_to_the_decoder()
    {
        var data = Fixture("420.jpg");
        byte[] damaged = [255, 216, 255, 196, 0, 4, 255, 255, .. data.AsSpan(2)];
        Assert.AreEqual(JpegDecoder.ReadHeader(data), JpegDecoder.ReadHeader(damaged));
        Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.Decode(damaged, 0, 0, Limits(1_000_000), default));
        Assert.ThrowsExactly<OperationCanceledException>(() => JpegDecoder.ReadHeader(data, new(true)));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(4)]
    [DataRow(8)]
    public void Chroma_extent_uses_unrounded_frame_dimensions(int scale)
    {
        using var image = JpegDecoder.Decode(Fixture("alignment.jpg"), (101 + scale - 1) / scale, 0,
            Limits(101 * 85), default);
        Assert.AreEqual(new PlaneExtent(101.0 / scale, 85.0 / scale), image.ColorExtents[0]);
        Assert.AreEqual(new PlaneExtent(50.5 / scale, 42.5 / scale), image.ColorExtents[1]);
        Assert.AreEqual(image.ColorExtents[1], image.ColorExtents[2]);
    }

    [TestMethod]
    public void Empty_progressive_runs_respect_the_host_scan_limit()
    {
        var data = Fixture("empty-bands.jpg");
        var limits = new DecodeLimits(1024 * 1024, 4_000_000, 129);
        using var image = JpegDecoder.Decode(data, 0, 0, limits, default);
        for (int y = 0; y < image.Height; y++)
        {
            Assert.IsFalse(image.ColorPlanes[0].Row(y).ContainsAnyExcept((byte)128));
        }

        Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.Decode(data, 0, 0,
            limits with { MaximumScans = 128 }, default));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(4)]
    [DataRow(8)]
    public void Correction_overflow_is_rejected_even_for_unused_frequencies(int scale)
    {
        var data = Fixture("correction-limit.jpg");
        using var image = JpegDecoder.Decode(data, 8 / scale, 0, Limits(64), default);
        data[^3] |= 0x20;
        Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.Decode(data, 8 / scale, 0, Limits(64), default));
    }

    [TestMethod]
    public void Exceptional_correction_flags_fit_the_working_limit()
    {
        var data = Fixture("correction-limit.jpg");
        var limits = new DecodeLimits(64, 64 + 10 + 8, 3);
        using var image = JpegDecoder.Decode(data, 1, 1, limits, default);
        Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.Decode(data, 1, 1,
            limits with { MaximumWorkingBytes = limits.MaximumWorkingBytes - 1 }, default));
    }

    [TestMethod]
    public void Working_limit_counts_unused_space_between_block_chunks()
    {
        var data = Fixture("empty-bands.jpg");
        const int blocks = 128 * 128;
        const int blockBytes = 8 + 49 * 2;
        const int chunkBytes = 63 * 1024;
        const int perChunk = chunkBytes / blockBytes;
        const int bytes = 512 * 512 + blocks / perChunk * chunkBytes + blocks % perChunk * blockBytes;
        var limits = new DecodeLimits(1024 * 1024, bytes, 129);
        using var image = JpegDecoder.Decode(data, 512, 512, limits, default);
        Assert.AreEqual(512, image.Width);
        Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.Decode(data, 512, 512,
            limits with { MaximumWorkingBytes = bytes - 1 }, default));
    }

    [TestMethod]
    [DataRow(2, 49)]
    [DataRow(4, 25)]
    [DataRow(8, 1)]
    public void Reduced_progressive_budget_includes_only_used_frequencies(int scale, int coefficients)
    {
        var data = Fixture("gray33.jpg");
        int height = (41 + scale - 1) / scale;
        int bytes = 64 * height + 5 * 6 * (coefficients * sizeof(short) + sizeof(ulong));
        var limits = new DecodeLimits(33 * 41, bytes, 100);
        using var image = JpegDecoder.Decode(data, 0, height, limits, default);
        Assert.AreEqual(height, image.Height);
        Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.Decode(data, 0, height,
            limits with { MaximumWorkingBytes = bytes - 1 }, default));
        Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.Decode(data, 0, 0, limits, default));
    }

    [TestMethod]
    public void Host_limits_include_padded_rows_and_progressive_buffers()
    {
        var data = Fixture("gray33.jpg");
        var limits = new DecodeLimits(33 * 41, 64 * 41 + 5 * 6 * (128 + 8), 100);
        using var image = JpegDecoder.Decode(data, 0, 0, limits, default);
        Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.Decode(data, 0, 0,
            limits with { MaximumWorkingBytes = limits.MaximumWorkingBytes - 1 }, default));
        Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.Decode(data, 0, 0,
            limits with { MaximumScans = 1 }, default));
        Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.Decode(data, 1, 1,
            limits with { MaximumPixels = 1352 }, default));
    }

    [TestMethod]
    public void Rejects_oversize_and_cancels()
    {
        var data = Fixture("420.jpg");
        Assert.ThrowsExactly<OperationCanceledException>(() => JpegDecoder.Decode(data, 0, 0, Limits(561), new CancellationToken(true)));
        int frame = data.AsSpan().IndexOf(new byte[] { 255, 192 });
        data.AsSpan(frame + 5, 4).Fill(255);
        Assert.AreEqual(65535, JpegDecoder.ReadHeader(data).Width);
        Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.Decode(data, 1, 1, Limits(int.MaxValue), default));
    }

    [TestMethod]
    public void Progressive_requires_a_first_dc_scan_for_every_component()
    {
        var data = Fixture("fractional.jpg");
        int frame = data.AsSpan().IndexOf(new byte[] { 255, 192 });
        data[frame + 1] = 194;
        int scan = data.AsSpan().IndexOf(new byte[] { 255, 218 });
        // The first component has eight blocks, each with a one-bit zero difference.
        byte[] first = [.. data.AsSpan(0, scan), 255, 218, 0, 8, 1, 1, 0, 0, 0, 0, 0];
        byte[] all = [.. first, 255, 218, 0, 8, 1, 2, 0, 0, 0, 0, 3,
            255, 218, 0, 8, 1, 3, 0, 0, 0, 0, 63];
        for (int scale = 1; scale <= 8; scale *= 2)
        {
            int width = (29 + scale - 1) / scale;
            using var image = JpegDecoder.Decode(all, width, 0, Limits(377), default);
            Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.Decode(first, width, 0, Limits(377), default));
            Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.Decode([.. first, 255, 217], width, 0, Limits(377), default));
        }
    }

    [TestMethod]
    [DataRow("gray1")]
    [DataRow("gray7")]
    [DataRow("gray33")]
    [DataRow("420")]
    [DataRow("422")]
    [DataRow("440")]
    [DataRow("444")]
    [DataRow("alignment")]
    [DataRow("correction-limit")]
    [DataRow("empty-bands")]
    [DataRow("fractional")]
    [DataRow("progressive")]
    [DataRow("progressive440")]
    [DataRow("progressive444")]
    [DataRow("rgb")]
    [DataRow("separate")]
    public void Prefixes_must_end_on_complete_scans(string name)
    {
        var data = Fixture(name + ".jpg");
        var header = JpegDecoder.ReadHeader(data);
        var limits = new DecodeLimits(1024 * 1024, 4_000_000, 150);
        for (int scale = 1; scale <= 8; scale *= 2)
        {
            int width = (header.Width + scale - 1) / scale;
            int height = (header.Height + scale - 1) / scale;
            using var whole = JpegDecoder.Decode(data, width, height, limits, default);
            for (int n = 0; n < data.Length; n++)
            {
                PlanarImage decoded;
                try
                {
                    decoded = JpegDecoder.Decode(data.AsSpan(0, n), width, height, limits, default);
                }
                catch (InvalidImageException) when (n < data.Length - 2)
                {
                    continue;
                }

                using var prefix = decoded;
                if (n >= data.Length - 2)
                {
                    AssertSamePicture(whole, prefix);
                    continue;
                }

                // A progressive stream can legitimately stop between complete scans.
                int marker = data[n] == 255 ? n : n - 1;
                Assert.IsTrue(header.IsProgressive && marker >= 0 && data[marker] == 255 && data[marker + 1] is 0xc4 or 0xda,
                    $"Unexpected success at byte {n}, scale 1/{scale}.");
                byte[] terminated = [.. data.AsSpan(0, marker), 255, 217];
                using var approximation = JpegDecoder.Decode(terminated, width, height, limits, default);
                AssertSamePicture(approximation, prefix);
            }

            using var trailing = JpegDecoder.Decode([.. data, 255, 218, 0], width, height, limits, default);
            AssertSamePicture(whole, trailing);
        }
    }

    [TestMethod]
    [DataRow("gray7")]
    [DataRow("gray33")]
    [DataRow("420")]
    [DataRow("422")]
    [DataRow("440")]
    [DataRow("444")]
    [DataRow("alignment")]
    [DataRow("correction-limit")]
    [DataRow("fractional")]
    [DataRow("progressive")]
    [DataRow("progressive440")]
    [DataRow("progressive444")]
    [DataRow("rgb")]
    [DataRow("separate")]
    public void Allowed_truncation_shows_everything_that_arrived(string name)
    {
        var data = Fixture(name + ".jpg");
        var header = JpegDecoder.ReadHeader(data);
        var limits = new DecodeLimits(1024 * 1024, 4_000_000, 150) { AllowTruncatedJpeg = true };
        int scan = data.AsSpan().IndexOf(new byte[] { 255, 218 });
        int first = scan + 2 + data[scan + 3];
        for (int scale = 1; scale <= 8; scale *= 2)
        {
            int width = (header.Width + scale - 1) / scale;
            int height = (header.Height + scale - 1) / scale;
            using var whole = JpegDecoder.Decode(data, width, height, limits, default);
            int arrived = 0;
            for (int n = 0; n < data.Length; n++)
            {
                PlanarImage decoded;
                try
                {
                    decoded = JpegDecoder.Decode(data.AsSpan(0, n), width, height, limits, default);
                }
                catch (InvalidImageException) when (arrived == 0)
                {
                    continue;
                }

                using var prefix = decoded;
                Assert.IsGreaterThan(first, n);
                if (n >= data.Length - 2)
                {
                    AssertSamePicture(whole, prefix);
                    continue;
                }

                int same = 0;
                for (int i = 0; i < whole.ColorPlanes.Length; i++)
                {
                    for (int y = 0; y < whole.ColorPlanes[i].Height; y++)
                    {
                        var expected = whole.ColorPlanes[i].Row(y);
                        var actual = prefix.ColorPlanes[i].Row(y);
                        for (int x = 0; x < expected.Length; x++)
                        {
                            same += actual[x] == expected[x] ? 1 : 0;
                            Assert.IsTrue(header.IsProgressive || actual[x] == expected[x] || actual[x] == 128, $"Byte {n}, plane {i}, {x}, {y}.");
                        }
                    }
                }
                Assert.IsTrue(header.IsProgressive || same >= arrived, $"Byte {n} removed samples.");
                arrived = Math.Max(1, same);
            }
            Assert.IsGreaterThan(0, arrived);
        }
    }

    [TestMethod]
    public void Allowed_truncation_replaces_an_incomplete_unit_in_every_plane()
    {
        var data = Fixture("420.jpg");
        var limits = Limits(4096) with { AllowTruncatedJpeg = true };
        using var whole = JpegDecoder.Decode(data, 0, 0, limits, default);
        using var image = JpegDecoder.Decode(data.AsSpan(0, data.Length * 9 / 10), 0, 0, limits, default);
        var (light, blue) = (image.ColorPlanes[0], image.ColorPlanes[1]);
        int row = 0;
        while (light.Row(row).SequenceEqual(whole.ColorPlanes[0].Row(row))) { row++; }
        int column = light.Row(row).CommonPrefixLength(whole.ColorPlanes[0].Row(row));
        Assert.AreEqual(0, row % 16);
        Assert.AreEqual(0, column % 16);
        Assert.IsGreaterThan(0, row + column);
        for (int y = row; y < image.Height; y++)
        {
            int kept = y < row + 16 ? column : 0;
            Assert.IsFalse(light.Row(y)[kept..].ContainsAnyExcept((byte)128));
            Assert.IsFalse(blue.Row(y / 2)[(kept / 2)..].ContainsAnyExcept((byte)128));
        }
    }

    [TestMethod]
    public void Allowed_truncation_leaves_out_the_colour_that_has_no_scan_yet()
    {
        var limits = Limits(4096) with { AllowTruncatedJpeg = true };
        foreach (string name in new[] { "separate.jpg", "fractional.jpg" })
        {
            var data = Fixture(name);
            int frame = data.AsSpan().IndexOf(new byte[] { 255, 192 });
            int scan = data.AsSpan().IndexOf(new byte[] { 255, 218 });
            byte[] one;
            if (name == "separate.jpg")
            {
                int next = scan + 2 + data.AsSpan(scan + 2).IndexOf(new byte[] { 255, 218 });
                one = data[..next];
            }
            else
            {
                data[frame + 1] = 194;
                // The first component has eight blocks, each with a one-bit zero difference.
                one = [.. data.AsSpan(0, scan), 255, 218, 0, 8, 1, 1, 0, 0, 0, 0, 0];
            }
            using var image = JpegDecoder.Decode(one, 0, 0, limits, default);
            foreach (var plane in image.ColorPlanes[1..])
            {
                for (int y = 0; y < plane.Height; y++)
                {
                    Assert.IsFalse(plane.Row(y).ContainsAnyExcept((byte)128));
                }
            }
            Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.Decode([.. one, 255, 217], 0, 0, limits, default));
        }
    }

    [TestMethod]
    [DataRow("420.jpg")]
    [DataRow("progressive.jpg")]
    public void Allowed_truncation_still_rejects_damage(string name)
    {
        var data = Fixture(name);
        var limits = Limits(4096) with { AllowTruncatedJpeg = true };
        int cut = name == "420.jpg" ? data.Length * 3 / 4 : data.AsSpan().IndexOf(new byte[] { 255, 218 }) + 30;
        Assert.AreNotEqual(255, data[cut - 1]);
        using var image = JpegDecoder.Decode(data.AsSpan(0, cut), 0, 0, limits, default);
        byte[][] endings = [[255, 217], [255, 208], [255, 1, 0, 0], [255, 218, .. data.AsSpan(cut)], [255, 196, 0, 1]];
        foreach (byte[] ending in endings)
        {
            Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.Decode([.. data.AsSpan(0, cut), .. ending], 0, 0, limits, default));
        }
        byte[] whole = data[..^2];
        byte[][] segments = [[255, 1], [255, 196, 0, 1], [255, 219, 0, 2], [255, 218, 0, 3, 1, 255, 217], [7, 7]];
        foreach (byte[] segment in segments)
        {
            Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.Decode([.. whole, .. segment], 0, 0, limits, default));
        }
    }

    private static void AssertSamePicture(PlanarImage expected, PlanarImage actual)
    {
        Assert.AreEqual(expected.ColorModel, actual.ColorModel);
        Assert.AreEqual(expected.Width, actual.Width);
        Assert.AreEqual(expected.Height, actual.Height);
        Assert.IsTrue(expected.ColorExtents.SequenceEqual(actual.ColorExtents));
        for (int i = 0; i < expected.ColorPlanes.Length; i++)
        {
            var plane = expected.ColorPlanes[i];
            for (int y = 0; y < plane.Height; y++)
            {
                Assert.IsTrue(plane.Row(y).SequenceEqual(actual.ColorPlanes[i].Row(y)));
            }
        }
    }

    [TestMethod]
    [DataRow("progressive.jpg", false)]
    [DataRow("420.jpg", false)]
    [DataRow("progressive.jpg", true)]
    [DataRow("420.jpg", true)]
    public void Mutations_only_raise_image_errors(string name, bool cut)
    {
        var data = Fixture(name);
        var limits = Limits(4096) with { AllowTruncatedJpeg = cut };
        var random = new Random(715);
        for (int i = 0; i < 3000; i++)
        {
            int position = random.Next(data.Length);
            byte saved = data[position];
            data[position] ^= (byte)random.Next(1, 256);
            try
            {
                int length = cut ? random.Next(data.Length + 1) : data.Length;
                using var image = JpegDecoder.Decode(data.AsSpan(0, length), 0, 0, limits, default);
            }
            catch (InvalidImageException)
            {
            }

            data[position] = saved;
        }
    }

    [TestMethod]
    [DataRow("progressive444.jpg")]
    [DataRow("420.jpg")]
    public void Damage_before_the_end_marker_is_not_a_cut(string name)
    {
        var data = Fixture(name);
        Assert.IsTrue(data.AsSpan().EndsWith<byte>([255, 217]));
        bool Accepted(ReadOnlySpan<byte> file, bool allowed)
        {
            try
            {
                JpegDecoder.Decode(file, 0, 0, Limits(65536) with { AllowTruncatedJpeg = allowed }, default).Dispose();
                return true;
            }
            catch (InvalidImageException)
            {
                return false;
            }
        }

        int scans = 0;
        for (int i = data.AsSpan().IndexOf<byte>([255, 218]); i < data.Length - 3; i++)
        {
            if (data[i] != 255 || data[i + 1] is 0 or 255 or (>= 208 and <= 215)) { continue; }
            // The segment now claims to reach far past the end of the file.
            data[i + 2] ^= 255;
            Assert.IsFalse(Accepted(data, true), $"{i}");
            Assert.AreEqual(scans > 0, Accepted(data.AsSpan(0, data.Length - 2), true), $"{i}");
            data[i + 2] ^= 255;
            scans += data[i + 1] == 218 ? 1 : 0;
        }
        Assert.IsGreaterThan(0, scans);

        var random = new Random(91);
        for (int i = 0; i < 2000; i++)
        {
            int position = random.Next(data.Length - 2);
            byte saved = data[position];
            data[position] ^= (byte)random.Next(1, 256);
            Assert.AreEqual(Accepted(data, false), Accepted(data, true), $"{position}");
            data[position] = saved;
        }
    }

    [TestMethod]
    public void Fractional_sampling_rounds_up_after_scaling()
    {
        var data = Fixture("fractional.jpg");
        using var image = JpegDecoder.Decode(data, 12, 0, Limits(377), default);
        Assert.AreEqual(15, image.Width);
        Assert.AreEqual(11, image.ColorPlanes[1].Width);
        Assert.AreEqual(4, image.ColorPlanes[2].Width);
        Assert.AreEqual(7, image.ColorPlanes[1].Height);
        Assert.AreEqual(new PlaneExtent(10.875, 6.5), image.ColorExtents[1]);
        Assert.AreEqual(new PlaneExtent(3.625, 6.5), image.ColorExtents[2]);
    }

    [TestMethod]
    [DataRow(195, "Lossless")]
    [DataRow(201, "Arithmetic")]
    [DataRow(198, "Hierarchical")]
    public void Rejects_unsupported_frames(int marker, string reason)
    {
        var data = Fixture("420.jpg");
        int frame = data.AsSpan().IndexOf(new byte[] { 255, 192 });
        data[frame + 1] = (byte)marker;
        var error = Assert.ThrowsExactly<InvalidImageException>(() => JpegDecoder.ReadHeader(data));
        Assert.Contains(reason, error.Message);
    }

    [TestMethod]
    public void Vector_transform_matches_scalar()
    {
        var random = new Random(486);
        using var scalar = new Plane(8, 8);
        using var vector = new Plane(8, 8);
        short[] coefficients = new short[64];
        ushort[] table = new ushort[64];
        for (int sample = 0; sample < 1000; sample++)
        {
            for (int i = 0; i < 64; i++)
            {
                bool extreme = sample >= 500;
                coefficients[i] = (short)(extreme ? random.Next(-32768, 32768) : random.Next(-25, 26));
                table[i] = (ushort)(extreme ? random.Next(60000, 65536) : random.Next(1, 20));
            }

            for (int size = 1; size <= 8; size *= 2)
            {
                var quantizer = new JpegDecoder.Quantizer(table, size);
                JpegDecoder.Transform(coefficients, quantizer, scalar, 0, 0, size, false);
                JpegDecoder.Transform(coefficients, quantizer, vector, 0, 0, size, true);
                for (int y = 0; y < size; y++)
                {
                    Assert.IsTrue(scalar.Row(y)[..size].SequenceEqual(vector.Row(y)[..size]));
                }
            }
        }
    }
}
