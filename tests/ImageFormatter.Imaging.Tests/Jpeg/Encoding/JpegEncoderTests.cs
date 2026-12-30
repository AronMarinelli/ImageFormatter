using System.Buffers;
using System.Security.Cryptography;
using ImageFormatter.Imaging.Jpeg;
using ImageFormatter.Imaging.Jpeg.Encoding;

namespace ImageFormatter.Imaging.Tests.Jpeg.Encoding;

[TestClass]
public sealed class JpegEncoderTests
{
    [TestMethod]
    [DataRow(9, 11, 1, 98,
        "4B001BE3B136057585CA64DD2A6A2F52C69BE2BBAD3F0DAEEA67D76FCFF87AC8",
        "8369EBEBDD3ED128ACAD1DAC5B002A9EA348ED6EED19961E20A360339BC08024")]
    [DataRow(17, 17, 2, 80,
        "078CF9803F40AFA17047730A370BEFC4A6840FACA687A150801AAB877CBE5E7B",
        "06355DFF0B750FEAFD4773757000BB81D3A6254080C2AFC1FA60B3C38936C254")]
    [DataRow(97, 67, 2, 80,
        "9CF6BA3D7F34876EDF509E2D79E5867F3686C93F8F7CE4CD2F9D25AF748E9024",
        "6F8F324BADC1812D56C79590602AC566F4B76DD5827A5EEA8AF6A0C2836CCB85")]
    [DataRow(4097, 2048, 0, 80,
        "DCD2943B1A45CBF6048E3BCC42A619801E35A787D85ED74BA55106C703C55606",
        "DA2C4AA2D48FD1D3CADEE5BFB1F328C44C509AC5ADFADDC12A8D20EA53875C04")]
    public void Files_match_original_encoder(int width, int height, int divisor, int quality, string fast, string thorough)
    {
        using var source = Picture(width, height, divisor);
        for (int i = 0; i < source.ColorPlanes.Length; i++)
        {
            var plane = source.ColorPlanes[i];
            for (int y = 0; y < plane.Height; y++)
            {
                var row = plane.Row(y);
                for (int x = 0; x < row.Length; x++)
                {
                    row[x] = (byte)((x * 31 + y * 47 + i * 51 + x * y * 7) ^ (x >> 2));
                }
            }
        }

        var sampling = divisor == 1 ? JpegSampling.Yuv444 : JpegSampling.Yuv420;
        foreach (var effort in Enum.GetValues<JpegEffort>())
        {
            byte[] data = Encode(source, quality, effort, sampling);
            Assert.AreEqual(effort == JpegEffort.Fast ? fast : thorough, Convert.ToHexString(SHA256.HashData(data)));
        }
    }

    [TestMethod]
    [DataRow(1, 1, 0, 0)]
    [DataRow(1, 1, 2, 100)]
    [DataRow(9, 17, 2, 75)]
    [DataRow(33, 27, 1, 100)]
    [DataRow(65535, 1, 2, 85)]
    [DataRow(1, 65535, 0, 75)]
    [DataRow(513, 333, 2, 82)]
    public void Round_trip_is_deterministic(int width, int height, int divisor, int quality)
    {
        using var source = Picture(width, height, divisor);
        var sampling = divisor == 1 ? JpegSampling.Yuv444 : JpegSampling.Yuv420;
        foreach (var effort in Enum.GetValues<JpegEffort>())
        {
            byte[] data = Encode(source, quality, effort, sampling);
            CollectionAssert.AreEqual(data, Encode(source, quality, effort, sampling));
            Assert.IsTrue(data.AsSpan(6, 5).SequenceEqual("JFIF\0"u8));
            var header = JpegDecoder.ReadHeader(data);
            Assert.AreEqual(width, header.Width);
            Assert.AreEqual(height, header.Height);
            if (width == 1 && height == 1)
            {
                Assert.IsFalse(header.IsProgressive);
            }

            using var decoded = JpegDecoder.Decode(data, 0, 0, new(1000000, 64000000, 5), default);
            Assert.AreEqual(source.ColorModel, decoded.ColorModel);
            for (int i = 0; i < source.ColorPlanes.Length; i++)
            {
                var plane = source.ColorPlanes[i];
                var actual = decoded.ColorPlanes[i];
                Assert.AreEqual(plane.Width, actual.Width);
                Assert.AreEqual(plane.Height, actual.Height);
                for (int y = 0; y < plane.Height; y++)
                {
                    for (int x = 0; x < plane.Width; x++)
                    {
                        Assert.IsTrue(Math.Abs(plane.Row(y)[x] - actual.Row(y)[x]) <= (quality == 100 ? 2 : 32));
                    }
                }
            }
        }
    }

    [TestMethod]
    public void Progressive_handles_multiple_maximum_end_runs()
    {
        using var image = new PlanarImage(2048, 2048, ColorModel.Gray, [new Plane(2048, 2048)]);
        byte[] file = Encode(image, 100, JpegEffort.Fast, JpegSampling.Yuv420);
        Assert.IsTrue(JpegDecoder.ReadHeader(file).IsProgressive);
        using var decoded = JpegDecoder.Decode(file, 0, 0, new(4194304, 64000000, 3), default);
        Assert.AreEqual((byte)0, decoded.ColorPlanes[0].Row(2047)[2047]);
    }

    [TestMethod]
    public void Vector_and_scalar_agree_on_edges_and_interior()
    {
        using var plane = new Plane(19, 17);
        var random = new Random(87);
        for (int y = 0; y < plane.Height; y++)
        {
            random.NextBytes(plane.Row(y));
        }

        var scalar = new short[64];
        var vector = new short[64];
        for (int quality = 0; quality <= 100; quality++)
        {
            var transform = new ForwardTransform(quality, quality % 2 == 0);
            for (int i = 0; i < 17; i++)
            {
                ulong expected = transform.Compute(plane, i, i, scalar, default, false);
                ulong actual = transform.Compute(plane, i, i, vector, default, true);
                Assert.AreEqual(expected, actual);
                CollectionAssert.AreEqual(scalar, vector);
            }
        }
    }

    [TestMethod]
    public void Skewed_distribution_has_prefix_codes_with_space_for_fill()
    {
        var table = new Huffman();
        table.Frequency[0] = table.Frequency[1] = 1;
        for (int i = 2; i < 40; i++)
        {
            table.Frequency[i] = table.Frequency[i - 1] + table.Frequency[i - 2];
        }

        table.Build();
        int limit = 0;
        foreach (int i in table.Symbols)
        {
            Assert.IsTrue(table.Length[i] is >= 1 and <= 16);
            int unit = 1 << (16 - table.Length[i]);
            Assert.AreEqual(limit, unit * table.Code[i]);
            limit += unit;
        }

        Assert.IsLessThan(65536, limit);
    }

    [TestMethod]
    public void Rejects_bad_arguments_before_output()
    {
        using var source = Picture(13, 19, 1);
        using var large = Picture(65536, 1, 0);
        var writer = new ArrayBufferWriter<byte>();
        Assert.ThrowsExactly<ArgumentException>(() => JpegEncoder.Encode(source, 80, JpegEffort.Fast, writer, default));
        Assert.ThrowsExactly<ArgumentException>(() => JpegEncoder.Encode(large, 80, JpegEffort.Fast, writer, default));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => JpegEncoder.Encode(source, 101, JpegEffort.Fast, writer, default));
        Assert.ThrowsExactly<OperationCanceledException>(() => JpegEncoder.Encode(source, 80, JpegEffort.Fast, writer, new(true)));
        Assert.AreEqual(0, writer.WrittenCount);
    }

    private static byte[] Encode(PlanarImage source, int quality, JpegEffort effort, JpegSampling sampling)
    {
        var result = new ArrayBufferWriter<byte>();
        JpegEncoder.Encode(source, quality, effort, result, default, sampling);
        return result.WrittenSpan.ToArray();
    }

    private static PlanarImage Picture(int width, int height, int divisor)
    {
        Plane Chroma() => new((width + divisor - 1) / divisor, (height + divisor - 1) / divisor);
        Plane[] planes = divisor == 0 ? [new(width, height)] : [new(width, height), Chroma(), Chroma()];
        for (int i = 0; i < planes.Length; i++)
        {
            for (int y = 0; y < planes[i].Height; y++)
            {
                var row = planes[i].Row(y);
                for (int x = 0; x < row.Length; x++)
                {
                    row[x] = (byte)(50 + i * 32 + Math.Abs((x + y) % 192 - 96));
                }
            }
        }

        return new PlanarImage(width, height, divisor == 0 ? ColorModel.Gray : ColorModel.YCbCrFullRange, planes);
    }
}
