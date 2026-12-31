using ImageFormatter.Imaging.Jpeg;
using ImageFormatter.Imaging.Png;
using ImageFormatter.Imaging.WebP;

namespace ImageFormatter.Imaging.Tests;

[TestClass]
public sealed class WorkingSetTests
{
    private static readonly string[] Names = [.. Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "fixtures"), "*",
        SearchOption.AllDirectories).Where(name => Path.GetExtension(name) is ".jpg" or ".png" or ".gif" or ".webp")];

    private static Composition.Output Result(FileFormat format, bool lossless = false) => new(format, 75, lossless, WebPEffort.Fast);

    private static long Estimate(WorkingSet set, int width, int height, FileFormat format, bool lossless = false) =>
        set.Estimate(new(width, height, 0, 0, width, height), true, Result(format, lossless));

    [TestMethod]
    public void Start_of_a_file_is_enough()
    {
        int read = 0;
        foreach (string name in Names)
        {
            var bytes = File.ReadAllBytes(name);
            WorkingSet? whole;
            try
            {
                whole = WorkingSet.Read(bytes, bytes.Length, default);
            }
            catch (InvalidImageException)
            {
                continue;
            }
            Assert.IsNotNull(whole, name);
            var info = Composition.Identify(bytes, new(int.MaxValue, new(long.MaxValue, long.MaxValue, int.MaxValue), int.MaxValue, int.MaxValue,
                new(0, 0)), default);
            Assert.IsTrue((info.Width, info.Height) == (whole.Width, whole.Height) || (info.Width, info.Height) == (whole.Height, whole.Width), name);
            Assert.AreEqual(info.Format, whole.Format);
            bool known = false;
            for (int length = 12; length < bytes.Length; length++)
            {
                WorkingSet? start;
                try
                {
                    start = WorkingSet.Read(bytes.AsMemory(0, length), bytes.Length, default);
                }
                catch (InvalidImageException)
                {
                    Assert.Fail($"{name} at {length}");
                    throw;
                }
                Assert.IsTrue(!known || start != null, name);
                if (start != null)
                {
                    known = true;
                    Assert.AreEqual((whole.Width, whole.Height), (start.Width, start.Height), name);
                    Assert.IsGreaterThanOrEqualTo(Estimate(whole, 5, 5, FileFormat.WebP), Estimate(start, 5, 5, FileFormat.WebP), name);
                }
            }
            read++;
        }
        Assert.IsGreaterThan(60, read);
    }

    [TestMethod]
    public void Rotation_is_known_where_the_file_tells_it()
    {
        byte[] exif = [.. "II*\0"u8, 8, 0, 0, 0, 1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0];
        var upright = Fixtures.ReadAllBytes("jpeg/420.jpg");
        byte[] turned = [255, 216, 255, 0xE1, 0, (byte)(exif.Length + 8), .. "Exif\0\0"u8, .. exif, .. upright.AsSpan(2)];
        var start = WorkingSet.Read(turned.AsMemory(0, turned.Length - 100), turned.Length, default)!;
        Assert.AreEqual((2, 1), start.Orientation.Size(1, 2));
        Assert.AreEqual((1, 2), WorkingSet.Read(upright, upright.Length, default)!.Orientation.Size(1, 2));

        var picture = Fixtures.ReadAllBytes("png/index.png");
        byte[] late = [.. picture.AsSpan(0, picture.Length - 12), .. Chunk("eXIf", exif), .. picture.AsSpan(picture.Length - 12)];
        Assert.AreEqual((1, 2), WorkingSet.Read(late.AsMemory(0, late.Length - 40), late.Length, default)!.Orientation.Size(1, 2));
        Assert.AreEqual((2, 1), WorkingSet.Read(late, late.Length, default)!.Orientation.Size(1, 2));
    }

    private static byte[] Chunk(string type, byte[] body)
    {
        byte[] content = [.. System.Text.Encoding.ASCII.GetBytes(type), .. body];
        var length = new byte[4];
        var check = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, body.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(check, PngChunk.Crc(content));
        return [.. length, .. content, .. check];
    }

    [TestMethod]
    [DataRow("jpeg/420.jpg")]
    [DataRow("jpeg/progressive.jpg")]
    [DataRow("jpeg/gray7.jpg")]
    [DataRow("color/ink.jpg")]
    public void Jpeg_decoder_needs_exactly_what_is_calculated(string name)
    {
        var bytes = Fixtures.ReadAllBytes(name);
        var frame = JpegDecoder.ReadFrame(bytes, default)!.Value;
        for (int scale = 1; scale <= 8; scale *= 2)
        {
            int width = (frame.Width + scale - 1) / scale, height = (frame.Height + scale - 1) / scale;
            var (planes, coefficients) = frame.WorkingBytes(width, height);
            Assert.AreEqual(frame.IsProgressive, coefficients > 0);
            JpegDecoder.Decode(bytes, width, height, new(long.MaxValue, planes + coefficients, int.MaxValue), default).Dispose();
            var error = Assert.ThrowsExactly<InvalidImageException>(() =>
                JpegDecoder.Decode(bytes, width, height, new(long.MaxValue, planes + coefficients - 1, int.MaxValue), default));
            Assert.AreEqual(ImageProblem.Memory, error.Problem);
        }
    }

    [TestMethod]
    public void Decoders_fit_in_the_estimate()
    {
        foreach (string name in Names)
        {
            var bytes = File.ReadAllBytes(name);
            WorkingSet? set = null;
            try
            {
                set = WorkingSet.Read(bytes, bytes.Length, default)!;
                // Without the fixed part, which covers what does not grow with the picture.
                long budget = Estimate(set, 1, 1, FileFormat.Jpeg);
                var limits = new DecodeLimits(long.MaxValue, budget, int.MaxValue);
                (set.Format switch
                {
                    FileFormat.Jpeg => JpegDecoder.Decode(bytes, 2, 2, limits, default),
                    FileFormat.Png => PngDecoder.Decode(bytes, limits),
                    FileFormat.WebP => WebPDecoder.Decode(bytes, limits),
                    _ => null
                })?.Dispose();
            }
            catch (InvalidImageException error)
            {
                Assert.IsTrue(set == null || error.Problem != ImageProblem.Memory, name);
            }
        }
    }

    [TestMethod]
    public void Expensive_routes_cost_more()
    {
        var progressive = WorkingSet.Read(Fixtures.ReadAllBytes("jpeg/progressive.jpg"), long.MaxValue, default)!;
        Assert.IsGreaterThan(Estimate(progressive, 1000, 1000, FileFormat.WebP), Estimate(progressive, 1000, 1000, FileFormat.WebP, lossless: true));
        Assert.IsGreaterThan(Estimate(progressive, 1000, 1000, FileFormat.WebP), Estimate(progressive, 2000, 1000, FileFormat.WebP));
        Assert.IsGreaterThanOrEqualTo(8 << 20, Estimate(progressive, 1, 1, FileFormat.Jpeg));
        var opaque = WorkingSet.Read(Fixtures.ReadAllBytes("png/index.png"), long.MaxValue, default)!;
        Assert.AreEqual(FileFormat.Png, opaque.Format);
        Assert.IsGreaterThan(0, Estimate(WorkingSet.Drawing(640, 480), 640, 480, FileFormat.WebP, lossless: true));
        foreach (var format in new[] { FileFormat.Jpeg, FileFormat.Png, FileFormat.Gif, FileFormat.WebP })
        {
            Assert.IsGreaterThan(0, Estimate(progressive, 65535, 65535, format));
        }
    }
}
