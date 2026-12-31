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
        int quality = layout.Format == ImageFileFormat.Jpeg ? request.JpegQuality ?? JpegQuality : request.WebPQuality ?? WebPQuality;
        var (r, g, b, a) = Fill(layout);
        var writer = new ArrayBufferWriter<byte>();
        return Composition.Encode(data,
            new(layout.Width, layout.Height, layout.X, layout.Y, layout.PictureWidth, layout.PictureHeight),
            new(r, g, b, a), Output(layout.Format, quality, request.Lossless, options.GifDithering), Limits(data.Length), writer, token)
            ? writer.WrittenSpan.ToArray() : null;
    }

    public byte[]? RemoveMetadata(ReadOnlyMemory<byte> data, CancellationToken token) =>
        Composition.RemoveMetadata(data, Limits(data.Length), token);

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
        bool lossless = Imaging.WebP.Lossless.WebPLossless.Fits(layout.Width, layout.Height, budget);
        int quality = layout.Format == ImageFileFormat.Jpeg ? JpegQuality : WebPQuality;
        Composition.Encode(picture, Output(layout.Format, quality, lossless, false), budget, writer, token);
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
