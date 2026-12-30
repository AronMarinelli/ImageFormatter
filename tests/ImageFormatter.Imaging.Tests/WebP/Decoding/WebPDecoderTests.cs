using ImageFormatter.Imaging.WebP;

namespace ImageFormatter.Imaging.Tests.WebP;

[TestClass]
public sealed class WebPDecoderTests
{
    private static readonly DecodeLimits Limits = new(1000000, 16000000, 1);

    internal static IEnumerable<(byte[] File, byte[] Expected)> Cases()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "fixtures", "webp-decoder");
        foreach (var item in ReadCases(Path.Combine(root, "cases.bin"))) { yield return item; }
        foreach (var item in ReadCases(Path.Combine(root, "overlap.bin"))) { yield return item; }
        var extra = Path.Combine(root, "extra.bin");
        if (File.Exists(extra))
        {
            foreach (var item in ReadCases(extra)) { yield return item; }
        }
    }

    private static IEnumerable<(byte[] File, byte[] Expected)> ReadCases(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        while (reader.BaseStream.Position < reader.BaseStream.Length)
        {
            int length = reader.ReadInt32(), samples = reader.ReadInt32();
            yield return (reader.ReadBytes(length), reader.ReadBytes(samples));
        }
    }

    [TestMethod]
    public void Independent_planes_match()
    {
        var errors = new List<string>();
        foreach (var (file, expected) in Cases())
        {
            var header = WebPDecoder.ReadHeader(file);
            string label = $"{header.Width} lossless={header.IsLossless}";
            try
            {
                using var image = WebPDecoder.Decode(file, Limits);
                int offset = 0;
                for (int c = 0; c < 4; c++)
                {
                    var plane = c == 3 ? image.Alpha : image.ColorPlanes[c];
                    if (plane == null) { continue; }
                    bool mismatch = false;
                    for (int y = 0; y < plane.Height; y++)
                    {
                        var row = plane.Row(y);
                        for (int x = 0; x < row.Length; x++, offset++)
                        {
                            if (!mismatch && expected[offset] != row[x])
                            {
                                errors.Add($"{label} channel {c} at {x},{y} expected {expected[offset]} got {row[x]}");
                                mismatch = true;
                            }
                        }
                    }
                }
                Assert.AreEqual(expected.Length, offset, label);
            }
            catch (InvalidImageException e) { errors.Add(label + e.Message); }
        }
        Assert.IsEmpty(errors, string.Join(Environment.NewLine, errors));
    }

    [TestMethod]
    public void Rejects_truncation_and_limits()
    {
        foreach (var (file, _) in Cases())
        {
            int last = 12;
            while (true)
            {
                int size = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(last + 4));
                last += 8 + size;
                if (last == file.Length)
                {
                    Assert.ThrowsExactly<InvalidImageException>(() => WebPDecoder.Decode(file.AsSpan(0, file.Length - 1), Limits));
                    break;
                }
                last += size & 1;
                if (last == file.Length)
                {
                    using var trimmed = WebPDecoder.Decode(file.AsSpan(0, file.Length - 1), Limits);
                    using var full = WebPDecoder.Decode(file, Limits);
                    Compare(full, trimmed);
                    break;
                }
            }
            Assert.ThrowsExactly<InvalidImageException>(() => WebPDecoder.Decode(file.AsSpan(0, file.Length - 2), Limits));
            Assert.ThrowsExactly<InvalidImageException>(() => WebPDecoder.Decode(file, new(0, 16000000, 1)));
            Assert.ThrowsExactly<InvalidImageException>(() => WebPDecoder.Decode(file, new(1000000, 1, 1)));
            Assert.ThrowsExactly<OperationCanceledException>(() => WebPDecoder.Decode(file, Limits, new CancellationToken(true)));
        }
    }

    [TestMethod]
    public void Animation_preserves_metadata_and_transparent_border()
    {
        var file = Cases().Single(c => WebPDecoder.ReadHeader(c.File).IsAnimated).File;
        var header = WebPDecoder.ReadHeader(file);
        Assert.IsTrue(header.IccProfile.SequenceEqual("profile"u8));
        Assert.IsTrue(header.Exif.SequenceEqual("metadata"u8));
        using var image = WebPDecoder.Decode(file, Limits);
        Assert.AreEqual(35, image.Width);
        Assert.AreEqual(29, image.Height);
        Assert.AreEqual((byte)0, image.Alpha!.Row(0)[0]);
        Assert.AreEqual((byte)1, image.Alpha.Row(8)[6]);
    }

    [TestMethod]
    public void Supports_unaligned_vector_tails()
    {
        var random = new Random(42);
        for (int i = 1; i < 100; i++)
        {
            var bytes = new byte[i * 4 + 1];
            random.NextBytes(bytes);
            byte[] copy = [.. bytes];
            WebPDecoder.RestoreGreen(bytes.AsSpan(1), false);
            WebPDecoder.RestoreGreen(copy.AsSpan(1), true);
            CollectionAssert.AreEqual(bytes, copy);
        }
    }

    [TestMethod]
    public void Rejects_truncated_tokens_with_valid_container_lengths()
    {
        var file = Cases().First(c => c.File.AsSpan(12).StartsWith("VP8 "u8) && c.File.Length > 1000).File;
        var shortened = file[..(file.Length - 20)];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(shortened.AsSpan(4), shortened.Length - 8);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(shortened.AsSpan(16), shortened.Length - 20);
        Assert.IsTrue(WebPDecoder.ReadHeader(shortened).Width > 0);
        Assert.ThrowsExactly<InvalidImageException>(() => WebPDecoder.Decode(shortened, Limits));
    }

    [TestMethod]
    public void Odd_chroma_extent_and_scaling_flags()
    {
        var file = Cases().First(c => c.File.AsSpan(12).StartsWith("VP8 "u8)).File;
        file[27] |= 192;
        file[29] |= 192;
        using var image = WebPDecoder.Decode(file, Limits);
        Assert.AreEqual(ColorModel.YCbCrVideoRange, image.ColorModel);
        Assert.AreEqual(new PlaneExtent(0.5, 0.5), image.ColorExtents[1]);
        Assert.IsNull(image.Alpha);
    }

    [TestMethod]
    public void Damaged_payloads_have_one_error_contract()
    {
        var random = new Random(310);
        foreach (var (file, _) in Cases())
        {
            for (int i = 0; i < 12; i++)
            {
                int index = random.Next(12, file.Length);
                file[index] ^= 255;
                try { using var image = WebPDecoder.Decode(file, Limits); }
                catch (InvalidImageException) { }
                file[index] ^= 255;
            }
        }
    }
    [TestMethod]
    public void Alpha_hint_does_not_discard_transparency()
    {
        var file = Cases().First(c => c.File.AsSpan(12).StartsWith("VP8L"u8) && (c.File[24] & 16) != 0).File;
        file[24] &= 239;
        using var image = WebPDecoder.Decode(file, Limits);
        Assert.AreEqual((byte)1, image.Alpha!.Row(0)[0]);
    }

    [TestMethod]
    [DataRow(1, 1, 1)]
    [DataRow(2, 2, 2)]
    public void Rejects_overfull_and_incomplete_code_length_alphabets(int a, int b, int c)
    {
        var file = Cases().First(pair => pair.File.AsSpan(12).StartsWith("VP8L"u8)).File;
        int bits = a << 8 | b << 11 | c << 14;
        file[25] = 0;
        file[26] = (byte)(bits >> 8);
        file[27] = (byte)(bits >> 16);
        Assert.ThrowsExactly<InvalidImageException>(() => WebPDecoder.Decode(file, Limits));
    }

    [TestMethod]
    public void Partition_lengths_cannot_escape_frame()
    {
        var file = Cases().First(c => c.File.AsSpan(12).StartsWith("VP8 "u8) && WebPDecoder.ReadHeader(c.File).Width == 69).File;
        int first = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(20)) >> 5 & 0x7ffff;
        file.AsSpan(30 + first, 3).Fill(255);
        Assert.ThrowsExactly<InvalidImageException>(() => WebPDecoder.Decode(file, Limits));
    }
    [TestMethod]
    public void Rejects_missing_groups_after_maximum_meta_index()
    {
        var file = Convert.FromHexString("5249464618000000574542505650384C0B0000002F0000000084FEF73F220000");
        Assert.ThrowsExactly<InvalidImageException>(() => WebPDecoder.Decode(file, Limits));
    }

    [TestMethod]
    public void Rejects_long_code_for_single_symbol()
    {
        var file = Convert.FromHexString("5249464618000000574542505650384C0B0000002F00000000104090A0880800");
        Assert.ThrowsExactly<InvalidImageException>(() => WebPDecoder.Decode(file, Limits));
    }

    [TestMethod]
    public void Packed_rows_fit_a_tight_budget_and_a_partial_final_band()
    {
        // A 4000 by 5 constant image has four packed rows per pool chunk.
        var file = Convert.FromHexString("5249464616000000574542505650384C090000002F9F0F0100C88CFE0700");
        using var compact = WebPDecoder.Decode(file, new(20000, 170000, 1));
        using var pooled = WebPDecoder.Decode(file, new(20000, 256000, 1));
        Compare(compact, pooled);
        Assert.AreEqual((byte)1, pooled.ColorPlanes[1].Row(4)[3999]);
    }

    [TestMethod]
    public void Rejects_canvas_after_unknown_chunk()
    {
        var image = Cases().First().File;
        byte[] file = [.. image.AsSpan(0, 12), .. "TEST"u8, 0, 0, 0, 0,
            .. "VP8X"u8, 10, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, .. image.AsSpan(12)];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), file.Length - 8);
        Assert.ThrowsExactly<InvalidImageException>(() => WebPDecoder.ReadHeader(file));
    }

    [TestMethod]
    public void Rejects_second_canvas_after_picture()
    {
        var image = Cases().First().File;
        byte[] file = [.. image.AsSpan(0, 12), .. "VP8X"u8, 10, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            .. image.AsSpan(12), .. "VP8X"u8, 10, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), file.Length - 8);
        Assert.ThrowsExactly<InvalidImageException>(() => WebPDecoder.ReadHeader(file));
    }

    [TestMethod]
    public void Accepts_unambiguous_padding_and_unknown_chunks()
    {
        var file = Cases().First(c => c.File.AsSpan(12).StartsWith("VP8L"u8) && (c.File[16] & 1) == 1).File;
        file[^1] = 77;
        using var padded = WebPDecoder.Decode(file, Limits);
        using var trimmed = WebPDecoder.Decode(file.AsSpan(0, file.Length - 1), Limits);
        byte[] extra = [.. file.AsSpan(0, 12), .. "TEST"u8, 1, 0, 0, 0, 99, 1, .. file.AsSpan(12)];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(extra.AsSpan(4), extra.Length - 8);
        using var extended = WebPDecoder.Decode(extra, Limits);
        Compare(padded, trimmed);
        Compare(padded, extended);
    }

    [TestMethod]
    public void Vector_kernels_match_scalar()
    {
        foreach (var (file, _) in Cases())
        {
            using var scalar = WebPDecoder.Decode(file, Limits, false, default);
            using var vector = WebPDecoder.Decode(file, Limits, true, default);
            Compare(scalar, vector);
        }
    }

    private static void Compare(PlanarImage first, PlanarImage second)
    {
        for (int i = 0; i < 4; i++)
        {
            var a = i == 3 ? first.Alpha : first.ColorPlanes[i];
            var b = i == 3 ? second.Alpha : second.ColorPlanes[i];
            Assert.AreEqual(a == null, b == null);
            if (a == null) { continue; }
            for (int y = 0; y < a.Height; y++) { Assert.IsTrue(a.Row(y).SequenceEqual(b!.Row(y))); }
        }
    }
}
