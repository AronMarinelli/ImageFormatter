using ImageFormatter.Imaging.Metadata;

namespace ImageFormatter.Imaging.Tests.Metadata;

[TestClass]
public sealed class OrientationTests
{
    [TestMethod]
    [DataRow(1, "123456")]
    [DataRow(2, "321654")]
    [DataRow(3, "654321")]
    [DataRow(4, "456123")]
    [DataRow(5, "142536")]
    [DataRow(6, "415263")]
    [DataRow(7, "635241")]
    [DataRow(8, "362514")]
    public void Containers(int value, string expected)
    {
        byte[] Read(string ext) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "color", $"{value}.{ext}"));
        Check(ImageMetadata.Jpeg(Read("jpg"), 3, default));
        Check(ImageMetadata.Png(Read("png"), default));
        Check(ImageMetadata.WebP(ImageFormatter.Imaging.WebP.WebPDecoder.ReadHeader(Read("webp")), default));

        void Check(ImageMetadata metadata)
        {
            var orientation = metadata.Orientation;
            Assert.AreEqual(value >= 5 ? (2, 3) : (3, 2), orientation.Size(3, 2));
            var plane = new Plane(3, 2);
            "123"u8.CopyTo(plane.Row(0));
            "456"u8.CopyTo(plane.Row(1));
            using var image = orientation.Apply(new PlanarImage(3, 2, ColorModel.Gray, [plane]), 320, default);
            Assert.AreEqual(orientation.Size(3, 2), (image.Width, image.Height));
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.AreEqual((byte)expected[i], image.ColorPlanes[0].Row(i / image.Width)[i % image.Width]);
            }
        }
    }

    [TestMethod]
    public void FirstRecordOfSeveralCounts()
    {
        byte[] Read(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "color", name));
        var rotated = Read("6.jpg");
        var upright = Read("1.jpg");
        int start = upright.AsSpan().IndexOf("Exif"u8) - 4;
        var record = upright.AsSpan(start, 36);
        byte[] file = [.. rotated.AsSpan(0, start + 36), .. record, .. rotated.AsSpan(start + 36)];
        Assert.AreEqual((2, 3), ImageMetadata.Jpeg(file, 3, default).Orientation.Size(3, 2));
        file = [.. rotated.AsSpan(0, start), .. record, .. rotated.AsSpan(start)];
        Assert.AreEqual((3, 2), ImageMetadata.Jpeg(file, 3, default).Orientation.Size(3, 2));

        file = [.. Read("6.webp"), .. Read("1.webp").AsSpan()[^34..]];
        file[4] += 34;
        Assert.AreEqual((2, 3), Composed(file));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(0)]
    public void LastWebPRecordMayLackItsPadding(int counted)
    {
        byte[] file = [.. File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "color", "6.webp")), 0];
        file[^31]++;
        file[4] += (byte)(1 + counted);
        Assert.AreEqual((2, 3), Composed(counted == 1 ? [.. file, 0] : file));
    }

    private static (int, int) Composed(byte[] file)
    {
        var info = Composition.Identify(file, new(4096, new(1000, 100_000, 1), 100, 100, default), default);
        return (info.Width, info.Height);
    }

    [TestMethod]
    public void NextDirectoryIsIndependent()
    {
        var data = Convert.FromHexString("49492A00080000000100120103000100000006000000FFFFFFFF");
        var orientation = Orientation.Read(data);
        Assert.AreEqual((2, 3), orientation.Size(3, 2));
        static PlanarImage Image() => new(3, 2, ColorModel.Gray, [new(3, 2)], new(3, 2));
        Assert.ThrowsExactly<InvalidImageException>(() => orientation.Apply(Image(), 511, default));
        using var image = orientation.Apply(Image(), 512, default);
        Assert.AreEqual(3, image.Alpha!.Height);
        Assert.ThrowsExactly<OperationCanceledException>(() => orientation.Apply(Image(), 512, new(true)));
        Assert.ThrowsExactly<InvalidImageException>(() => default(Orientation).Apply(Image(), 255, default));
    }

    [TestMethod]
    public void TruncatedDirectory()
    {
        var data = Convert.FromHexString("49492A0008000000010012010300010000000600000000000000");
        for (int i = 0; i < data.Length; i++)
        {
            Assert.AreEqual(default, Orientation.Read(data.AsSpan(0, i)));
        }
        Assert.AreEqual((2, 3), Orientation.Read(data).Size(3, 2));
    }
}
