using System.Buffers;
using System.IO.Compression;
using ImageFormatter.Imaging;
using ImageFormatter.Imaging.Drawing;
using ImageFormatter.Imaging.WebP;

namespace ImageFormatter;

/// <summary>Dimensions are in pixels after orientation. Frames exceeds one only for animated GIF.</summary>
internal readonly record struct SourceInfo(int Width, int Height, ImageFileFormat Format)
{
    internal int Frames { get; init; } = 1;
}

internal interface IConversion
{
    public SourceInfo? Read(ReadOnlyMemory<byte> data, CancellationToken token);
    public byte[]? Encode(ReadOnlyMemory<byte> data, ImageRequest request, OutputLayout layout, CancellationToken token);
    /// <summary>The same picture without encoding it again, or null when that is not possible.</summary>
    public byte[]? RemoveMetadata(ReadOnlyMemory<byte> data, CancellationToken token);
    /// <summary>The memory that a request needs besides the file, from the first bytes of a file of the given length.
    /// Null when these do not tell enough, and never for a whole file.</summary>
    public long? Estimate(ReadOnlyMemory<byte> start, long length, ImageRequest request, ImageRequestParser parser, CancellationToken token);
}

internal sealed class Conversion(ImageFormatterOptions options) : IConversion
{
    internal const int JpegQuality = 75;
    internal const int WebPQuality = 75;

    internal static ImageFileFormat? Recognize(ReadOnlySpan<byte> data)
    {
        if (data is [255, 216, ..])
        {
            return ImageFileFormat.Jpeg;
        }
        if (data is [137, 80, 78, 71, 13, 10, 26, 10, ..])
        {
            return ImageFileFormat.Png;
        }
        if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8))
        {
            return ImageFileFormat.Gif;
        }
        return data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8)
            ? ImageFileFormat.WebP : null;
    }

    public SourceInfo? Read(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        if (Recognize(data.Span) is not { } format)
        {
            return null;
        }
        var info = Composition.Identify(data, Limits(data.Length) with { Decode = new(long.MaxValue, long.MaxValue, int.MaxValue) }, token);
        return new(info.Width, info.Height, format) { Frames = info.GifFrames };
    }

    public byte[]? Encode(ReadOnlyMemory<byte> data, ImageRequest request, OutputLayout layout, CancellationToken token)
    {
        var (r, g, b, a) = Fill(layout);
        var writer = new ArrayBufferWriter<byte>();
        return Composition.Encode(data, Place(layout), new(r, g, b, a), Output(layout, request), Limits(data.Length), writer, token)
            ? writer.WrittenSpan.ToArray() : null;
    }

    private static Composition.Layout Place(OutputLayout layout) =>
        new(layout.Width, layout.Height, layout.X, layout.Y, layout.PictureWidth, layout.PictureHeight);

    private Composition.Output Output(OutputLayout layout, ImageRequest request) => Output(layout.Format,
        layout.Format == ImageFileFormat.Jpeg ? request.JpegQuality ?? JpegQuality : request.WebPQuality ?? WebPQuality,
        request.Lossless, options.GifDithering);

    private Composition.Output DrawingOutput(OutputLayout layout) => Output(layout.Format,
        layout.Format == ImageFileFormat.Jpeg ? JpegQuality : WebPQuality,
        Imaging.WebP.Lossless.WebPLossless.Fits(layout.Width, layout.Height, options.MaxWorkingBytes ?? long.MaxValue), false);

    public byte[]? RemoveMetadata(ReadOnlyMemory<byte> data, CancellationToken token) =>
        Composition.RemoveMetadata(data, Limits(data.Length), token);

    public long? Estimate(ReadOnlyMemory<byte> start, long length, ImageRequest request, ImageRequestParser parser, CancellationToken token)
    {
        try
        {
            if (WorkingSet.Read(start, length, token) is not { } set)
            {
                // A whole file without a header fails before the job allocates anything.
                return start.Length < length ? null : 0;
            }
            var (width, height) = set.Orientation.Size(set.Width, set.Height);
            if ((long)width * height > options.MaxSourcePixels ||
                !parser.TryGetOutput(request, width, height, Recognize(start.Span)!.Value, out var layout, out _))
            {
                return 0;
            }
            // An original in the right size is copied up to twice.
            return Math.Max(layout.IsOriginal ? 2 * length : 0,
                set.Estimate(Place(layout), Fill(layout).Alpha == 255, Output(layout, request)));
        }
        catch (InvalidImageException)
        {
            // The job finds the same damage just as early.
            return 0;
        }
    }

    internal long EstimateDrawing(OutputLayout layout) => WorkingSet.Drawing(layout.Width, layout.Height).Estimate(
        new(layout.Width, layout.Height, 0, 0, layout.Width, layout.Height), false, DrawingOutput(layout));

    internal static void ValidateText(string text) => Placeholder.ValidateText(text);

    /// <summary>Null when the picture needs more working memory than allowed.</summary>
    internal byte[]? TryDraw(OutputLayout layout, CancellationToken token)
    {
        try
        {
            return Draw(layout, token);
        }
        catch (InvalidImageException ex) when (ex.Problem == ImageProblem.Memory)
        {
            return null;
        }
    }

    internal byte[] Draw(OutputLayout layout, CancellationToken token)
    {
        var field = options.Placeholder;
        long budget = options.MaxWorkingBytes ?? long.MaxValue;
        var (r, g, b, a) = Fill(layout);
        var (textR, textG, textB, textA) = CssColor.Parse(field.TextColor)!.Value;
        using var picture = Placeholder.Draw(layout.Width, layout.Height, field.Text, new(textR, textG, textB, textA), new(r, g, b, a),
            new(long.MaxValue, budget, int.MaxValue), token);
        var writer = new ArrayBufferWriter<byte>();
        Composition.Encode(picture, DrawingOutput(layout), budget, writer, token);
        return writer.WrittenSpan.ToArray();
    }

    /// <summary>JPEG has no transparency, so blend a translucent background over white.</summary>
    private static RgbaColor Fill(OutputLayout layout)
    {
        var color = layout.Background;
        return layout.Format != ImageFileFormat.Jpeg ? color : new(Over(color.Red), Over(color.Green), Over(color.Blue), 255);

        byte Over(byte value) => (byte)(((value * color.Alpha) + (255 * (255 - color.Alpha)) + 127) / 255);
    }

    private Composition.Output Output(ImageFileFormat format, int quality, bool lossless, bool dither) =>
        new(format switch
        {
            ImageFileFormat.Jpeg => FileFormat.Jpeg,
            ImageFileFormat.Png => FileFormat.Png,
            ImageFileFormat.Gif => FileFormat.Gif,
            ImageFileFormat.WebP => FileFormat.WebP,
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        }, quality, lossless, options.Effort == EncodingEffort.Thorough ? WebPEffort.Thorough : WebPEffort.Fast,
            options.GifAlphaThreshold, dither,
            options.Effort == EncodingEffort.Thorough ? CompressionLevel.SmallestSize : CompressionLevel.Optimal);

    private Composition.Limits Limits(int length) => new(length,
        new(options.MaxSourcePixels ?? long.MaxValue, options.MaxWorkingBytes ?? long.MaxValue, options.MaxJpegScans ?? int.MaxValue)
        {
            AllowTruncatedJpeg = options.AllowTruncatedJpeg
        },
        options.MaxOutputWidth ?? int.MaxValue, options.MaxOutputHeight ?? int.MaxValue,
        new(options.MaxProfileBytes ?? int.MaxValue, int.MaxValue),
        options.MaxAnimationPixels ?? long.MaxValue, options.MaxAnimationFrames ?? int.MaxValue);
}
