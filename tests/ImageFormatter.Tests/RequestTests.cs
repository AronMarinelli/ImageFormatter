using System.Text;
using Microsoft.Extensions.Configuration;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace ImageFormatter.Tests;

[TestClass]
public sealed class RequestTests
{
    private static IEnumerable<KeyValuePair<string, string>> Query(string query) =>
        query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(pair =>
        {
            int index = pair.IndexOf('=');
            return KeyValuePair.Create(pair[..index], pair[(index + 1)..]);
        });

    private static ImageRequest Parse(ImageRequestParser parser, string query)
    {
        Assert.IsTrue(parser.TryParse(Query(query), out var request, out var error), error?.Message);
        return request;
    }

    [TestMethod]
    public void ConfigurationBindsAndIsSnapshotted()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""
            {
              "Presets": { "Small": { "width": 80, "JpegQuality": 42, "background": "red" } },
              "Defaults": { "format": "webp", "lossless": true },
              "AllowedParameters": "Preset, Background, Quality, WebPQuality",
              "ParameterAliases": {"bg-color":"Background"},
              "ParameterNames": {"Preset":"size"},
              "MaxOutputWidth": null
            }
            """));
        var options = new ConfigurationBuilder().AddJsonStream(stream).Build().Get<ImageFormatterOptions>()!;
        Assert.IsNull(options.MaxOutputWidth);
        var parser = new ImageRequestParser(options);
        options.Presets.Clear();
        options.AllowedParameters = ImageParameters.None;
        var request = Parse(parser, "BGCOLOR=#abc&size=SMALL&webpquality=0&quality=100");
        Assert.AreEqual(80, request.Width);
        Assert.AreEqual(new RgbaColor(170, 187, 204, 255), request.Background);
        Assert.AreEqual(100, request.JpegQuality);
        Assert.AreEqual(0, request.WebPQuality);
        Assert.AreEqual(ImageFileFormat.WebP, request.Format);
        Assert.IsTrue(request.Lossless);
        Assert.IsTrue(Parse(parser, "preset=small").IsOriginal);
        Assert.IsFalse(parser.TryParse(Query("width=100"), out _, out var error));
        Assert.AreEqual(RequestErrorKind.NotPermitted, error.Kind);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("unknown=xyz&signature=abc")]
    public void OriginalBypassesDefaults(string query)
    {
        var parser = new ImageRequestParser(new() { Defaults = { Width = 20 } });
        var request = Parse(parser, query);
        Assert.IsTrue(request.IsOriginal);
        Assert.IsTrue(parser.TryGetOutput(request, 65535, 1, ImageFileFormat.Jpeg, out var output, out _));
        Assert.IsTrue(output.IsOriginal);
    }

    [TestMethod]
    [DataRow("transparent", "00000000")]
    [DataRow("LightGoldenrodYellow", "fafad2ff")]
    [DataRow("abc", "aabbccff")]
    [DataRow("#123456", "123456ff")]
    [DataRow("#12345678", "12345678")]
    public void ColorSpellings(string value, string rgba)
    {
        var parser = new ImageRequestParser(new());
        Assert.AreEqual(Parse(parser, "background=" + rgba).CacheKey, Parse(parser, "background=" + value).CacheKey);
    }

    [TestMethod]
    public void PermissionsFollowAliasesAndDoNotRestrictPresetValues()
    {
        ImageFormatterOptions options = new()
        {
            AllowedParameters = ImageParameters.Preset,
            Defaults = { JpegQuality = 33 },
            Presets = { ["p"] = new() { Quality = 50, WebPQuality = 60 } }
        };
        options.AddAlias(ImageParameters.Quality, "q");
        var parser = new ImageRequestParser(options);
        var request = Parse(parser, "preset=p&q=");
        Assert.AreEqual(50, request.JpegQuality);
        Assert.AreEqual(60, request.WebPQuality);
        Assert.IsFalse(parser.TryParse(Query("preset=p&q=3"), out _, out var error));
        Assert.AreEqual(RequestErrorKind.NotPermitted, error.Kind);
    }

    [TestMethod]
    public void KeyUsesEffectiveValues()
    {
        var options = new ImageFormatterOptions { Presets = { ["a"] = new() { Format = ImageFileFormat.Jpeg, Width = 1 } } };
        options.AddAlias(ImageParameters.Width, "w");
        var parser = new ImageRequestParser(options);
        Assert.AreNotEqual(Parse(parser, "width=1").CacheKey, Parse(parser, "width=2").CacheKey);
        var first = Parse(parser, "preset=A&background=RebeccaPurple&quality=10&maxwidth=2");
        var second = Parse(parser, "WEBP-quality=10&max-width=02&format=JPEG&w=1&jpegquality=10&background=663399ff");
        Assert.AreEqual(first.CacheKey, second.CacheKey);
        Assert.AreNotEqual(first.CacheKey, Parse(parser, "preset=a").CacheKey);
    }

    [TestMethod]
    [DataRow("width=-1")]
    [DataRow("height=0")]
    [DataRow("width=١")]
    [DataRow("width=2147483648")]
    [DataRow("width=+2")]
    [DataRow("width=1.5")]
    [DataRow("quality= 10")]
    [DataRow("quality=101&jpeg-quality=1")]
    [DataRow("lossless=1")]
    [DataRow("enlarge=yes")]
    [DataRow("fit=cover")]
    [DataRow("background=#red")]
    [DataRow("background=ffff")]
    [DataRow("format=<script>")]
    [DataRow("preset=missing")]
    [DataRow("preset=a&preset=A")]
    [DataRow("max-width=1&MAXWIDTH=1")]
    [DataRow("w=1&width=2")]
    public void InvalidQuery(string query)
    {
        var options = new ImageFormatterOptions { Presets = { ["a"] = new() { Width = 1 } } };
        options.AddAlias(ImageParameters.Width, "w");
        var parser = new ImageRequestParser(options);
        Assert.IsFalse(parser.TryParse(Query(query), out _, out var error));
        Assert.AreEqual(RequestErrorKind.Invalid, error.Kind);
        Assert.IsFalse(error.Message.Contains('<'));
    }

    [TestMethod]
    public void TypedPresetAndClearedPermissions()
    {
        ImageFormatterOptions options = new();
        options.Presets.Add("small", new()
        {
            Width = 750,
            Height = 750,
            Enlarge = true,
            Background = "ffffff",
            Format = ImageFileFormat.WebP
        });
        var parser = new ImageRequestParser(options);
        options.Presets["SMALL"].Width = 1;
        var request = Parse(parser, "preset=small");
        Assert.AreEqual(750, request.Width);
        Assert.AreEqual(750, request.Height);
        Assert.IsTrue(request.Enlarge);
        Assert.AreEqual(RgbaColor.White, request.Background);
        Assert.AreEqual(ImageFileFormat.WebP, request.Format);
        options.AllowedParameters = ImageParameters.None;
        Assert.IsFalse(new ImageRequestParser(options).TryParse(Query("preset=small"), out _, out var error));
        Assert.AreEqual(RequestErrorKind.NotPermitted, error.Kind);
    }

    [TestMethod]
    public void InvalidCallerArguments()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new ImageRequestParser(null!));
        var parser = new ImageRequestParser(new());
        var request = Parse(parser, "format=png");
        Assert.ThrowsExactly<ArgumentNullException>(() => parser.TryParse(null!, out _, out _));
        Assert.ThrowsExactly<ArgumentNullException>(() => parser.TryGetOutput(null!, 1, 1, ImageFileFormat.Png, out _, out _));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => parser.TryGetOutput(request, 0, 1, ImageFileFormat.Png, out _, out _));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => parser.TryGetOutput(request, 1, -1, ImageFileFormat.Png, out _, out _));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => parser.TryGetOutput(request, 1, 1, (ImageFileFormat)42, out _, out _));
    }

    [TestMethod]
    [DataRow(ImageParameters.None)]
    [DataRow(ImageParameters.All)]
    [DataRow(ImageParameters.Height | ImageParameters.Width)]
    [DataRow((ImageParameters)8192)]
    public void MethodsRequireOneParameter(ImageParameters parameter)
    {
        ImageFormatterOptions options = new();
        Assert.ThrowsExactly<ArgumentException>(() => options.AddAlias(parameter, "w"));
        Assert.ThrowsExactly<ArgumentException>(() => options.ReplaceName(parameter, "w"));
        Assert.IsEmpty(options.ParameterAliases);
        Assert.IsEmpty(options.ParameterNames);
    }

    [TestMethod]
    public void VisitorMessagesUseQueryNames()
    {
        var parser = new ImageRequestParser(new() { AllowedParameters = ImageParameters.MaxWidth });
        Assert.IsFalse(parser.TryParse(Query("maxwidth=bad"), out _, out var invalid));
        StringAssert.Contains(invalid.Message, "max-width");
        Assert.IsFalse(parser.TryParse(Query("webpquality=1"), out _, out var forbidden));
        StringAssert.Contains(forbidden.Message, "webp-quality");
    }

    [TestMethod]
    public void NullAliasNamesPublicArgument()
    {
        ImageFormatterOptions options = new();
        var error = Assert.ThrowsExactly<ArgumentNullException>(() => options.AddAlias(ImageParameters.Width, null!));
        Assert.AreEqual("alias", error.ParamName);
    }

    [TestMethod]
    [DataRow(ImageParameters.Width, "HE-ight", ImageParameters.Height)]
    [DataRow(ImageParameters.Height, "W-IDth", ImageParameters.Width)]
    public void ReplacementConflictIdentifiesConfiguredEntry(ImageParameters parameter, string spelling, ImageParameters unchanged)
    {
        ImageFormatterOptions options = new();
        options.ReplaceName(parameter, spelling);
        var error = Assert.ThrowsExactly<ArgumentException>(() => new ImageRequestParser(options));
        StringAssert.Contains(error.Message, $"ParameterNames[{parameter}]");
        StringAssert.Contains(error.Message, spelling);
        Assert.IsFalse(error.Message.Contains($"ParameterNames[{unchanged}]", StringComparison.Ordinal));
    }

    [TestMethod]
    public void OptionsIdentifyEntry()
    {
        Check(o => o.MaxOutputWidth = 0, "MaxOutputWidth");
        Check(o => o.MaxOutputHeight = -1, "MaxOutputHeight");
        Check(o => o.AddAlias(ImageParameters.Width, "MAXWIDTH"), "MAXWIDTH");
        Check(o => o.AddAlias(ImageParameters.Width, "signature"), "signature");
        Check(o => o.ReplaceName(ImageParameters.Width, "signature"), "signature");
        Check(o => o.ReplaceName(ImageParameters.Width, ""), "width");
        Check(o => o.AllowedParameters = (ImageParameters)8192, "AllowedParameters");
        Check(o => o.ParameterAliases["w"] = ImageParameters.None, "ParameterAliases[w]");
        Check(o => o.ParameterAliases["w"] = ImageParameters.Width | ImageParameters.Height, "ParameterAliases[w]");
        Check(o => o.ParameterNames[ImageParameters.None] = "w", "ParameterNames[None]");
        Check(o => o.ParameterNames[ImageParameters.Width | ImageParameters.Height] = "w", "Width, Height");
        Check(o => o.ParameterNames[ImageParameters.Width] = "tamaño", "tamaño");
        Check(o => o.AddAlias(ImageParameters.Height, "höhe"), "höhe");
        Check(o => { o.AddAlias(ImageParameters.Width, "a-b"); o.AddAlias(ImageParameters.Height, "AB"); }, "AB");
        Check(o => o.Defaults.Fit = (ImageFit)0, "fit");
        Check(o => o.Defaults.Format = (ImageFileFormat)0, "format");
        Check(o => o.Defaults.Quality = 101, "quality");
        Check(o => o.Defaults.Fit = (ImageFit)42, "fit");
        Check(o => o.Defaults.Format = (ImageFileFormat)42, "format");
        Check(o => o.Defaults.Width = 0, "width");
        Check(o => o.Defaults.Height = -1, "height");
        Check(o => o.Defaults.MaxHeight = 0, "max-height");
        Check(o => o.Defaults.MaxWidth = 0, "max-width");
        Check(o => o.Defaults.JpegQuality = -1, "jpeg-quality");
        Check(o => o.Defaults.WebPQuality = 101, "webp-quality");
        Check(o => o.AddAlias(ImageParameters.Width, ""), "ParameterAliases[]");
        Check(o => o.ReplaceName(ImageParameters.Width, "height"), "width");
        Check(o => o.ReplaceName(ImageParameters.Width, "height"), "height");
        Check(o => o.Presets["empty"] = new(), "Presets:empty");
        Check(o => o.Presets["x"] = null!, "Presets[x]");
        Check(o => o.Presets["small"] = new() { Background = "bad!" }, "small");
        Check(o => o.Presets[""] = new(), "preset name");
        ImageFormatterOptions named = new();
        named.Presets.Add("p", new());
        Assert.ThrowsExactly<ArgumentException>(() => named.Presets.Add("P", new()));

        static void Check(Action<ImageFormatterOptions> change, string entry)
        {
            ImageFormatterOptions options = new();
            change(options);
            StringAssert.Contains(Assert.ThrowsExactly<ArgumentException>(() => new ImageRequestParser(options)).Message, entry);
        }
    }

    [TestMethod]
    [DataRow("width=400&height=300&format=webp", 800, 400, 400, 300, 400, 200)]
    [DataRow("width=400&height=300&fit=inside", 800, 400, 400, 200, 400, 200)]
    [DataRow("width=400&height=300", 80, 40, 80, 40, 80, 40)]
    [DataRow("width=400&height=301&enlarge=true", 80, 40, 400, 301, 400, 200)]
    [DataRow("height=1", 3, 2, 2, 1, 2, 1)]
    [DataRow("width=1", 65535, 1, 1, 1, 1, 1)]
    [DataRow("width=100&max-height=10", 200, 100, 20, 10, 20, 10)]
    [DataRow("max-width=100&enlarge=true", 1, 1, 1, 1, 1, 1)]
    [DataRow("format=png", 1, 65535, 1, 65535, 1, 65535)]
    public void Layout(string query, int w, int h, int cw, int ch, int pw, int ph)
    {
        var parser = new ImageRequestParser(new() { MaxOutputHeight = null });
        Assert.IsTrue(parser.TryGetOutput(Parse(parser, query), w, h, ImageFileFormat.Jpeg, out var result, out _));
        Assert.AreEqual((cw, ch, pw, ph, (cw - pw) / 2, (ch - ph) / 2),
            (result.Width, result.Height, result.PictureWidth, result.PictureHeight, result.X, result.Y));
        Assert.AreEqual(query.Contains("format=", StringComparison.Ordinal) ? default : RgbaColor.White, result.Background);
        Assert.AreEqual(w == cw && h == ch && result.Format == ImageFileFormat.Jpeg, result.IsOriginal);
    }

    [TestMethod]
    public void LimitsIncludeDerivedSides()
    {
        var parser = new ImageRequestParser(new() { MaxOutputHeight = null });
        var request = Parse(parser, "format=webp");
        Assert.IsTrue(parser.TryGetOutput(request, 4096, 16383, ImageFileFormat.Png, out _, out _));
        Assert.IsFalse(parser.TryGetOutput(request, 4097, 1, ImageFileFormat.Png, out _, out _));
        Assert.IsFalse(parser.TryGetOutput(request, 1, 16384, ImageFileFormat.Png, out _, out var error));
        StringAssert.Contains(error.Message, "16383");
        Assert.IsFalse(parser.TryGetOutput(Parse(parser, "width=2147483647&enlarge=true"), 1, int.MaxValue, ImageFileFormat.Png, out _, out _));
    }

    [TestMethod]
    [DataRow("format=webp", 4097, 1, RequestErrorKind.Original)]
    [DataRow("quality=50", 1, 4097, RequestErrorKind.Original)]
    [DataRow("width=100", 10, 1000, RequestErrorKind.Original)]
    [DataRow("max-width=4096&max-height=4097&format=webp", 4097, 5000, RequestErrorKind.Invalid)]
    [DataRow("max-height=100", 5000, 100, RequestErrorKind.Original)]
    [DataRow("width=4097", 10, 10, RequestErrorKind.Invalid)]
    [DataRow("height=4097&width=1", 10, 10, RequestErrorKind.Invalid)]
    public void ErrorNamesTheRequestOrTheOriginal(string query, int width, int height, object kind)
    {
        var parser = new ImageRequestParser(new());
        Assert.IsFalse(parser.TryGetOutput(Parse(parser, query + "&enlarge=true"), width, height, ImageFileFormat.Jpeg, out _, out var error));
        Assert.AreEqual(kind, error.Kind);
    }

    [TestMethod]
    public void RandomLayoutsRespectBoundsAndRatio()
    {
        var random = new Random(123);
        var parser = new ImageRequestParser(new());
        for (int i = 0; i < 10000; i++)
        {
            int w = random.Next(1, 65536), h = random.Next(1, 65536);
            int x = random.Next(1, 4097), y = random.Next(1, 4097);
            var request = Parse(parser, FormattableString.Invariant($"width={x}&height={y}&fit={(i % 2 == 0 ? "inside" : "contain")}&enlarge={i % 4 < 2}"));
            Assert.IsTrue(parser.TryGetOutput(request, w, h, ImageFileFormat.WebP, out var result, out _));
            Assert.IsTrue(result.Width <= x && result.Height <= y && result.X >= 0 && result.Y >= 0);
            Assert.IsTrue(result.PictureWidth > 0 && result.PictureWidth + result.X <= result.Width);
            Assert.IsTrue(result.PictureHeight > 0 && result.PictureHeight + result.Y <= result.Height);
            Assert.IsTrue(Math.Abs(result.PictureWidth * h - result.PictureHeight * w) <= Math.Max(w, h));
        }
    }
}
