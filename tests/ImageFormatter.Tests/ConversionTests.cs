using ImageFormatter.Imaging;

namespace ImageFormatter.Tests;

[TestClass]
public sealed class ConversionTests
{
    private static readonly ImageFileFormat[] Formats = Enum.GetValues<ImageFileFormat>();

    private static OutputLayout Canvas(ImageFileFormat format, int width, int height, string background = "eee") =>
        new(width, height, 0, 0, width, height, format, CssColor.Parse(background)!.Value, false);

    [TestMethod]
    [DataRow(EncodingEffort.Fast)]
    [DataRow(EncodingEffort.Thorough)]
    public void EveryFormatConvertsToEveryFormat(EncodingEffort effort)
    {
        var conversion = new Conversion(new() { Effort = effort });
        foreach (var from in Formats)
        {
            byte[] source = conversion.Draw(Canvas(from, 160, 120), default);
            Assert.AreEqual(new SourceInfo(160, 120, from), conversion.Read(source, default));
            foreach (var to in Formats)
            {
                foreach (bool lossless in new[] { false, true })
                {
                    var layout = new OutputLayout(80, 90, 0, 15, 80, 60, to, default, false);
                    byte[] result = conversion.Encode(source, new() { Lossless = lossless }, layout, default)!;
                    Assert.AreEqual(new SourceInfo(80, 90, to), conversion.Read(result, default));
                }
            }
        }
    }

    [TestMethod]
    public void OptionsReachTheEncoders()
    {
        byte[] source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "day.jpg"));
        byte[] Make(ImageFormatterOptions options, ImageFileFormat format, ImageRequest request) =>
            new Conversion(options).Encode(source, request, Canvas(format, 301, 227, "transparent"), default)!;

        foreach (var format in Formats.Where(f => f != ImageFileFormat.Gif))
        {
            CollectionAssert.AreNotEqual(Make(new(), format, new()), Make(new() { Effort = EncodingEffort.Thorough }, format, new()), format.ToString());
        }
        CollectionAssert.AreNotEqual(Make(new(), ImageFileFormat.Gif, new()), Make(new() { GifDithering = false }, ImageFileFormat.Gif, new()));
        CollectionAssert.AreNotEqual(Make(new(), ImageFileFormat.Jpeg, new()), Make(new(), ImageFileFormat.Jpeg, new() { JpegQuality = 20, WebPQuality = 75 }));
        CollectionAssert.AreNotEqual(Make(new(), ImageFileFormat.WebP, new()), Make(new(), ImageFileFormat.WebP, new() { WebPQuality = 20, JpegQuality = 75 }));
        CollectionAssert.AreEqual(Make(new(), ImageFileFormat.Jpeg, new()), Make(new(), ImageFileFormat.Jpeg, new() { JpegQuality = Conversion.JpegQuality }));
    }

    [TestMethod]
    public void JpegShowsTransparentBackgroundsAsWhite()
    {
        var conversion = new Conversion(new());
        byte[] Drawn(string background) => conversion.Draw(Canvas(ImageFileFormat.Jpeg, 64, 48, background), default);
        CollectionAssert.AreEqual(Drawn("ffffff"), Drawn("transparent"));
        CollectionAssert.AreEqual(Drawn("7f7f7f"), Drawn("00000080"));
        CollectionAssert.AreNotEqual(Drawn("ffffff"), Drawn("000000"));
    }

    [TestMethod]
    public void LimitsApplyToOriginalsAndResults()
    {
        byte[] source = new Conversion(new()).Draw(Canvas(ImageFileFormat.Png, 400, 300), default);
        var webp = Canvas(ImageFileFormat.WebP, 300, 200);
        ImageProblem Problem(ImageFormatterOptions options, byte[] data) => Assert.ThrowsExactly<InvalidImageException>(() =>
            new Conversion(options).Encode(data, new(), webp, default)).Problem;

        Assert.IsNotNull(new Conversion(new() { MaxSourcePixels = 120_000 }).Encode(source, new(), webp, default));
        Assert.AreEqual(ImageProblem.Limit, Problem(new() { MaxSourcePixels = 119_999 }, source));
        Assert.AreEqual(ImageProblem.Memory, Problem(new() { MaxWorkingBytes = 100_000 }, source));
        Assert.AreEqual(ImageProblem.Limit, Problem(new() { MaxOutputWidth = 299 }, source));
        Assert.AreEqual(ImageProblem.Damage, Problem(new(), source[..^20]));
        var unlimited = new ImageFormatterOptions
        {
            MaxSourceBytes = null,
            MaxSourcePixels = null,
            MaxWorkingBytes = null,
            MaxOutputWidth = null,
            MaxOutputHeight = null,
            MaxProfileBytes = null,
            MaxAnimationFrames = null,
            MaxAnimationPixels = null,
            MaxJpegScans = null
        };
        foreach (var format in Formats)
        {
            Assert.IsNotNull(new Conversion(unlimited).Encode(source, new(), Canvas(format, 300, 200), default));
        }
    }

    [TestMethod]
    public void LargestTransparentWebPFitsTheDefaults()
    {
        var conversion = new Conversion(new());
        byte[] source = conversion.Draw(Canvas(ImageFileFormat.Png, 150, 100, "transparent"), default);
        byte[] result = conversion.Encode(source, new(), Canvas(ImageFileFormat.WebP, 4096, 4096, "transparent"), default)!;
        Assert.AreEqual(new SourceInfo(4096, 4096, ImageFileFormat.WebP), conversion.Read(result, default));
        Assert.AreEqual("ALPH", System.Text.Encoding.ASCII.GetString(result, 30, 4));
    }

    [TestMethod]
    public void OptionShowsTheRestOfACutJpeg()
    {
        byte[] source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "day.jpg"));
        byte[] cut = source[..(source.Length * 2 / 3)];
        var allowed = new Conversion(new() { AllowTruncatedJpeg = true });
        foreach (var format in Formats)
        {
            var canvas = Canvas(format, 120, 90);
            var error = Assert.ThrowsExactly<InvalidImageException>(() => new Conversion(new()).Encode(cut, new(), canvas, default));
            Assert.AreEqual(ImageProblem.Damage, error.Problem);
            Assert.AreEqual(new SourceInfo(120, 90, format), allowed.Read(allowed.Encode(cut, new(), canvas, default)!, default));
            CollectionAssert.AreEqual(new Conversion(new()).Encode(source, new(), canvas, default), allowed.Encode(source, new(), canvas, default));
        }
        int scan = source.AsSpan().LastIndexOf(new byte[] { 255, 218 });
        Assert.ThrowsExactly<InvalidImageException>(() => allowed.Encode(source.AsMemory(0, scan), new(), Canvas(ImageFileFormat.Png, 120, 90), default));
    }

    [TestMethod]
    public void LargePlaceholderFallsBackToLossyWebP()
    {
        var conversion = new Conversion(new() { MaxWorkingBytes = 32 << 20 });
        byte[] small = conversion.Draw(Canvas(ImageFileFormat.WebP, 400, 300), default);
        byte[] large = conversion.Draw(Canvas(ImageFileFormat.WebP, 1600, 1200), default);
        Assert.AreEqual("VP8L", System.Text.Encoding.ASCII.GetString(small, 12, 4));
        Assert.AreEqual("VP8 ", System.Text.Encoding.ASCII.GetString(large, 12, 4));
    }
}
