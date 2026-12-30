using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using ImageFormatter.Imaging.Color;
using ImageFormatter.Imaging.Jpeg;
using ImageFormatter.Imaging.Metadata;
using ImageFormatter.Imaging.Png;

namespace ImageFormatter.Imaging.Tests.Color;

[TestClass]
public sealed class ProfileTests
{
    private static readonly ProfileLimits Limits = new(65536, 32);

    private static byte[] Read(string file) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "color", file));

    [TestMethod]
    public async Task CmykRounding()
    {
        const string childFlag = "IMAGEFORMATTER_SCALAR_CHECK";
        bool child = Environment.GetEnvironmentVariable(childFlag) == "1";
        if (child)
        {
            Assert.IsFalse(Vector.IsHardwareAccelerated);
        }

        var transform = ColorTransform.FromProfile(Read("cmyk.icc"), 4, Limits);
        Assert.IsNotNull(transform);
        var expected = ((byte)42, (byte)98, (byte)118);
        Assert.AreEqual(expected, transform.Convert(210, 117, 46, 198));
        using var plane = new Plane(4, 1);
        foreach (bool vectorize in new[] { true, false })
        {
            var row = plane.Row(0);
            row[0] = 210;
            row[1] = 117;
            row[2] = 46;
            row[3] = 198;
            transform.ConvertRow(row[..1], row[1..2], row[2..3], row[3..], vectorize);
            Assert.AreEqual(expected, (row[0], row[1], row[2]));
        }

        if (!child)
        {
            var directory = Directory.CreateTempSubdirectory();
            var start = new ProcessStartInfo("dotnet")
            {
                ArgumentList = { typeof(ProfileTests).Assembly.Location, "--filter", "FullyQualifiedName~ProfileTests.CmykRounding",
                    "--results-directory", directory.FullName },
                Environment = { [childFlag] = "1", ["DOTNET_EnableHWIntrinsic"] = "0" },
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = directory.FullName
            };
            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                Assert.AreEqual(0, process.ExitCode);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    await process.WaitForExitAsync();
                }
                directory.Delete(true);
            }
        }
    }

    [TestMethod]
    [DataRow("plateau.icc")]
    [DataRow("table-plateau.icc")]
    public void CurveBetweenProbes(string name)
    {
        var transform = ColorTransform.FromProfile(Read(name), 3, Limits);
        Assert.IsNotNull(transform);
        Assert.IsFalse(transform.IsSrgb);
        Assert.AreEqual(((byte)128, (byte)44, (byte)66), transform.Convert(191, 44, 66));
    }

    [TestMethod]
    public void TableIdentity()
    {
        var data = Read("table-srgb.icc");
        var transform = ColorTransform.FromProfile(data, 3, Limits);
        Assert.IsNotNull(transform);
        Assert.IsTrue(transform.IsSrgb);
        int grid = data.AsSpan().IndexOf("mft2"u8) + 52 + 3 * 256 * 2;
        int vertex = (1 * 9 + 3) * 9 + 6;
        data.AsSpan(grid + 6 * vertex, 6).Clear();
        var changed = ColorTransform.FromProfile(data, 3, Limits);
        Assert.IsNotNull(changed);
        Assert.IsFalse(changed.IsSrgb);
        Assert.AreNotEqual(((byte)99, (byte)165, (byte)225), changed.Convert(99, 165, 225));
    }

    [TestMethod]
    public void SharedAndOverlappingTags()
    {
        var data = Read("matrix.icc");
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(140), 24);
        Assert.IsNull(ColorTransform.FromProfile(data, 3, Limits));
        data = Read("matrix.icc");
        int red = data.AsSpan().IndexOf("rTRC"u8);
        int blue = data.AsSpan().IndexOf("bTRC"u8);
        data.AsSpan(red + 4, 8).CopyTo(data.AsSpan(blue + 4));
        Assert.IsNotNull(ColorTransform.FromProfile(data, 3, Limits));
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(blue + 8), 20);
        Assert.IsNull(ColorTransform.FromProfile(data, 3, Limits));
    }

    [TestMethod]
    [DataRow("matrix", 3)]
    [DataRow("rgb", 3)]
    [DataRow("byte", 3)]
    [DataRow("cmyk", 4)]
    public void Reference(string name, int channels)
    {
        var transform = ColorTransform.FromProfile(Read(name + ".icc"), channels, Limits);
        Assert.IsNotNull(transform);
        var data = Read(name + ".bin");
        using var red = new Plane(4096, 2);
        using var green = new Plane(4096, 2);
        using var blue = new Plane(4096, 2);
        using var black = new Plane(4096, 1);
        for (int i = 0; i < 4096; i++)
        {
            red.Row(0)[i] = data[i * channels];
            green.Row(0)[i] = data[i * channels + 1];
            blue.Row(0)[i] = data[i * channels + 2];
            black.Row(0)[i] = data[i * channels + 3];
        }
        red.Row(0).CopyTo(red.Row(1));
        green.Row(0).CopyTo(green.Row(1));
        blue.Row(0).CopyTo(blue.Row(1));
        transform.ConvertRow(red.Row(0), green.Row(0), blue.Row(0), channels == 4 ? black.Row(0) : default);
        transform.ConvertRow(red.Row(1), green.Row(1), blue.Row(1), channels == 4 ? black.Row(0) : default, false);
        Assert.IsTrue(red.Row(0).SequenceEqual(red.Row(1)));
        Assert.IsTrue(green.Row(0).SequenceEqual(green.Row(1)));
        Assert.IsTrue(blue.Row(0).SequenceEqual(blue.Row(1)));
        int[] largest = new int[3], total = new int[3], fast = new int[3];
        for (int i = 0; i < 4096; i++)
        {
            int p = i * channels;
            var (r, g, b) = transform.Convert(data[p], data[p + 1], data[p + 2], data[p + 3]);
            Assert.AreEqual((r, g, b), (red.Row(0)[i], green.Row(0)[i], blue.Row(0)[i]));
            var (er, eg, eb) = transform.Convert(data[p], data[p + 1], data[p + 2], data[p + 3], true);
            Measure(0, r, er);
            Measure(1, g, eg);
            Measure(2, b, eb);

            void Measure(int c, byte value, byte exact)
            {
                int difference = Math.Abs(value - data[4096 * channels + 3 * i + c]);
                largest[c] = Math.Max(largest[c], difference);
                total[c] += difference;
                fast[c] = Math.Max(fast[c], Math.Abs(value - exact));
            }
        }
        Console.WriteLine($"{name} maximum {string.Join(',', largest)} total {string.Join(',', total)} fast {string.Join(',', fast)}");
        Assert.IsTrue(largest.Max() <= 1);
        Assert.IsTrue(total.Max() <= 4096);
        Assert.IsTrue(fast.Max() <= 1);
    }

    [TestMethod]
    public void ForwardTablesRequired()
    {
        foreach (var signature in new[] { "prtr"u8.ToArray(), "spac"u8.ToArray() })
        {
            var data = Read("cmyk.icc");
            signature.CopyTo(data, 12);
            Assert.IsNotNull(ColorTransform.FromProfile(data, 4, Limits));
            "B2A0"u8.CopyTo(data.AsSpan(132));
            Assert.IsNull(ColorTransform.FromProfile(data, 4, Limits));
            data = Read("matrix.icc");
            signature.CopyTo(data, 12);
            Assert.IsNull(ColorTransform.FromProfile(data, 3, Limits));
        }
    }

    [TestMethod]
    public void MarkerAndSmallMatrixDifferences()
    {
        var jpeg = Read("ink.jpg");
        jpeg[jpeg.AsSpan().IndexOf("Adobe"u8) + 5] = 1;
        Assert.IsNull(ImageMetadata.Jpeg(jpeg, 4, Limits).AdobeTransform);
        var data = Read("srgb.icc");
        int red = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(136));
        data[red + 11] += 12;
        var transform = ColorTransform.FromProfile(data, 3, Limits);
        Assert.IsNotNull(transform);
        Assert.IsTrue(transform.IsSrgb);
        Assert.AreEqual(((byte)250, (byte)12, (byte)6), transform.Convert(250, 12, 6));
    }

    [TestMethod]
    public void MissingProfileChecksum()
    {
        var file = Read("priority.png");
        int type = file.AsSpan().IndexOf("iCCP"u8);
        int n = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(type - 4));
        file.AsSpan(type + n + 4).CopyTo(file.AsSpan(type + n));
        Array.Resize(ref file, file.Length - 4);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(type - 4), n - 4);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(type + n), PngChunk.Crc(file.AsSpan(type, n)));
        Assert.IsNull(ImageMetadata.Png(file, Limits).Transform);
        using var image = PngDecoder.Decode(file, new(100, 100000, 1), Limits.MaximumBytes, out var metadata);
        Assert.IsNull(metadata.IccProfile);
    }

    [TestMethod]
    public void FractionalChromaAndGray()
    {
        var source = new PlanarImage(3, 1, ColorModel.YCbCrFullRange, [new(3, 1), new(2, 1), new(2, 1)],
            colorExtents: [new(3, 1), new(1.5, 1), new(1.5, 1)]);
        source.ColorPlanes[0].Row(0).Fill(80);
        source.ColorPlanes[1].Row(0).Fill(128);
        source.ColorPlanes[2].Row(0).Fill(128);
        source.ColorPlanes[2].Row(0)[1] = 138;
        using var rgb = ImageColor.ToSrgb(source, default, 384);
        Assert.IsTrue(rgb.ColorPlanes[0].Row(0).SequenceEqual(new byte[] { 80, 80, 94 }));
        var gray = new PlanarImage(1, 1, ColorModel.Gray, [new(1, 1)]);
        gray.ColorPlanes[0].Row(0)[0] = 128;
        using var corrected = ImageColor.ToSrgb(gray, new(default, ColorTransform.FromProfile(Read("gray.icc"), 1, Limits)), 256);
        Assert.AreEqual((byte)138, corrected.ColorPlanes[2].Row(0)[0]);
    }

    [TestMethod]
    public void WorkingSetAndCancellation()
    {
        static PlanarImage Image() => new(1, 1, ColorModel.Rgb, [new(1, 1), new(1, 1), new(1, 1)]);
        Assert.ThrowsExactly<InvalidImageException>(() => ImageColor.ToSrgb(Image(), default, 191));
        Assert.ThrowsExactly<OperationCanceledException>(() => ImageColor.ToSrgb(Image(), default, 192, new(true)));
        var source = Image();
        var first = source.ColorPlanes[0];
        var transform = ColorTransform.FromProfile(Read("matrix.icc"), 3, Limits);
        using var rgb = ImageColor.ToSrgb(source, new(default, transform), 192);
        Assert.AreSame(first, rgb.ColorPlanes[0]);
    }

    [TestMethod]
    public void GrayAndPng()
    {
        var gray = ColorTransform.FromProfile(Read("gray.icc"), 1, Limits);
        Assert.IsNotNull(gray);
        Assert.AreEqual(((byte)138, (byte)138, (byte)138), gray.Convert(128, 0, 0));
        Assert.IsNull(ImageMetadata.Png(Read("srgb.png"), Limits).Transform);
        var linear = ImageMetadata.Png(Read("gamma.png"), Limits).Transform;
        var fallback = ImageMetadata.Png(Read("fallback.png"), Limits).Transform;
        var priority = ImageMetadata.Png(Read("priority.png"), Limits).Transform;
        Assert.IsNotNull(linear);
        Assert.IsNotNull(fallback);
        Assert.IsNotNull(priority);
        Assert.AreEqual(((byte)188, (byte)188, (byte)188), linear.Convert(128, 128, 128));
        Assert.AreEqual(linear.Convert(128, 128, 128), fallback.Convert(128, 128, 128));
        Assert.AreEqual(ColorTransform.FromProfile(Read("matrix.icc"), 3, Limits)!.Convert(110, 50, 180),
            priority.Convert(110, 50, 180));
    }

    [TestMethod]
    [DataRow("prtr", "XYZ ", 138)]
    [DataRow("mntr", "Lab ", 60)]
    [DataRow("prtr", "Lab ", 60)]
    public void GrayCurveIsEnoughForEveryDevice(string device, string connection, int expected)
    {
        var data = Read("gray.icc");
        System.Text.Encoding.ASCII.GetBytes(device).CopyTo(data, 12);
        System.Text.Encoding.ASCII.GetBytes(connection).CopyTo(data, 20);
        var transform = ColorTransform.FromProfile(data, 1, Limits);
        Assert.IsNotNull(transform);
        // The curve gives 0.25294 at code 128: that is luminance, or L* 25.294 and so luminance 0.04511.
        Assert.AreEqual(((byte)expected, (byte)expected, (byte)expected), transform.Convert(128, 0, 0));
        "spac"u8.CopyTo(data.AsSpan(12));
        Assert.IsNull(ColorTransform.FromProfile(data, 1, Limits));
    }

    [TestMethod]
    public void DamagedTables()
    {
        var data = Read("cmyk.icc");
        Assert.IsNull(ColorTransform.FromProfile(data, 3, Limits));
        Assert.IsNull(ColorTransform.FromProfile(data, 4, new(data.Length - 1, 32)));
        Assert.IsNull(ColorTransform.FromProfile(data, 4, new(data.Length, 1)));
        for (int i = 0; i < 360; i++)
        {
            data[i] ^= 255;
            ColorTransform.FromProfile(data, 4, Limits)?.Convert(255, 0, 100, 255);
            data[i] ^= 255;
        }
    }

    [TestMethod]
    [DataRow("ink.jpg", false)]
    [DataRow("profile.jpg", true)]
    public void FourComponents(string file, bool embedded)
    {
        var data = Read(file);
        var metadata = ImageMetadata.Jpeg(data, 4, Limits);
        Assert.AreEqual((byte)0, metadata.AdobeTransform);
        Assert.AreEqual(embedded, metadata.Transform != null);
        var decoded = JpegDecoder.Decode(data, 0, 0, new(100, 100000, 100), default);
        Assert.AreEqual(ColorModel.Cmyk, decoded.ColorModel);
        using var rgb = ImageColor.ToSrgb(decoded, metadata, 100000);
        var expected = metadata.Transform?.Convert(20, 50, 90, 110) ?? ((byte)134, (byte)117, (byte)94);
        Assert.AreEqual(expected, (rgb.ColorPlanes[0].Row(0)[0], rgb.ColorPlanes[1].Row(0)[0], rgb.ColorPlanes[2].Row(0)[0]));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    public void ParametricCurve(int kind)
    {
        var data = Read("gray.icc");
        int offset = data.Length;
        Array.Resize(ref data, data.Length + 40);
        void Set(int pos, int value) => System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(pos), value);
        Set(0, data.Length);
        Set(136, data.Length - 40);
        Set(140, 40);
        "para"u8.CopyTo(data.AsSpan(offset));
        Set(offset + 8, kind << 16);
        Set(offset + 12, 2 << 16);
        Set(offset + 16, 1 << 16);
        var transform = ColorTransform.FromProfile(data, 1, Limits);
        Assert.IsNotNull(transform);
        Assert.AreEqual(((byte)137, (byte)137, (byte)137), transform.Convert(128, 0, 0));
    }

    [TestMethod]
    public void SplitProfileAndRelativeIntent()
    {
        var data = Read("rgb.icc");
        "A2B1"u8.CopyTo(data.AsSpan(132));
        var relative = ColorTransform.FromProfile(data, 3, Limits);
        Assert.IsNotNull(relative);
        var perceptual = ColorTransform.FromProfile(Read("rgb.icc"), 3, Limits);
        Assert.IsNotNull(perceptual);
        Assert.AreNotEqual(perceptual.Convert(1, 1, 1), relative.Convert(1, 1, 1));

        static byte[] Segment(byte index, ReadOnlySpan<byte> part)
        {
            int length = part.Length + 16;
            return [255, 226, (byte)(length >> 8), (byte)length, .. "ICC_PROFILE\0"u8, index, 2, .. part];
        }

        byte[] first = Segment(1, data.AsSpan(0, 100));
        byte[] last = Segment(2, data.AsSpan(100));
        Assert.IsNotNull(ImageMetadata.Jpeg([255, 216, .. last, .. first], 3, Limits).Transform);
        Assert.IsNull(ImageMetadata.Jpeg([255, 216, .. first, .. first], 3, Limits).Transform);
        Assert.IsNull(ImageMetadata.Jpeg([255, 216, .. last], 3, Limits).Transform);
    }

    [TestMethod]
    public void IdentityAndYcck()
    {
        var transform = ColorTransform.FromProfile(Read("srgb.icc"), 3, Limits);
        Assert.IsNotNull(transform);
        Assert.IsTrue(transform.IsSrgb);
        var data = Read("ycck.jpg");
        var decoded = JpegDecoder.Decode(data, 0, 0, new(100, 100000, 100), default);
        using var rgb = ImageColor.ToSrgb(decoded, ImageMetadata.Jpeg(data, 4, Limits), 100000);
        Assert.AreEqual(((byte)169, (byte)159, (byte)144),
            (rgb.ColorPlanes[0].Row(0)[0], rgb.ColorPlanes[1].Row(0)[0], rgb.ColorPlanes[2].Row(0)[0]));
    }

    [TestMethod]
    public void InkPolarity()
    {
        Assert.AreEqual(((byte)42, (byte)42, (byte)42, (byte)15), ImageColor.Ink(42, 128, 128, 240, 2));
        Assert.AreEqual(((byte)1, (byte)2, (byte)3, (byte)4), ImageColor.Ink(1, 2, 3, 4, null));
    }
}
