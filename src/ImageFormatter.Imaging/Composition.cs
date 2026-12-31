using System.Buffers;
using System.IO.Compression;
using System.Runtime.Intrinsics;
using ImageFormatter.Imaging.Color;
using ImageFormatter.Imaging.Gif;
using ImageFormatter.Imaging.Jpeg;
using ImageFormatter.Imaging.Jpeg.Encoding;
using ImageFormatter.Imaging.Metadata;
using ImageFormatter.Imaging.Png;
using ImageFormatter.Imaging.Processing;
using ImageFormatter.Imaging.WebP;
using ImageFormatter.Imaging.WebP.Lossless;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ImageFormatter.Imaging;

internal enum FileFormat { Unsupported, Jpeg, Png, Gif, WebP }

internal static partial class Composition
{
    internal const decimal DecodeRatio = 1.5m;
    internal readonly record struct Limits(int SourceBytes, DecodeLimits Decode, int OutputWidth, int OutputHeight,
        ProfileLimits Profile, long AnimationPixels = long.MaxValue, int Frames = int.MaxValue)
    {
        internal GifLimits Gif(bool animated)
        {
            long pixels = animated ? AnimationPixels : Decode.MaximumPixels;
            long work = pixels > long.MaxValue / 4 ? long.MaxValue : 4 * pixels;
            return new(pixels, Decode.MaximumWorkingBytes, work, animated ? Frames : int.MaxValue);
        }
    }

    internal readonly record struct Layout(int Width, int Height, int X, int Y, int PictureWidth, int PictureHeight);
    internal readonly record struct Background(byte R, byte G, byte B, byte A);
    internal readonly record struct Output(FileFormat Format, int Quality, bool Lossless, WebPEffort Effort,
        byte AlphaThreshold = 128, bool Dither = true, CompressionLevel Compression = CompressionLevel.Optimal)
    {
        internal bool Subsample => Format == FileFormat.Jpeg || Format == FileFormat.WebP && !Lossless;
    }

    internal readonly record struct Info(FileFormat Format, int Width, int Height, bool HasAlpha, bool IsAnimated)
    {
        internal int GifFrames { get; init; } = 1;
    }

    internal static Info Identify(ReadOnlyMemory<byte> source, Limits limits, CancellationToken token) =>
        Inspect(source, limits, true, token, out _);

    private static Info Inspect(ReadOnlyMemory<byte> source, Limits limits, bool scan, CancellationToken token,
        out ImageMetadata metadata)
    {
        token.ThrowIfCancellationRequested();
        InvalidImageException.RequireLimit(source.Length <= limits.SourceBytes);
        var data = source.Span;
        metadata = default;
        var profile = scan ? default : limits.Profile;
        Info info;
        if (data is [255, 216, ..])
        {
            var h = JpegDecoder.ReadHeader(data, token);
            CheckSource(h.Width, h.Height, limits);
            metadata = ImageMetadata.Jpeg(data, h.ComponentCount, profile);
            info = new(FileFormat.Jpeg, h.Width, h.Height, false, false);
        }
        else if (data.StartsWith(PngChunk.Signature))
        {
            var h = PngDecoder.ReadHeader(data);
            CheckSource(h.Width, h.Height, limits);
            bool alpha = h.ColorType is 4 or 6, animated = false;
            if (scan)
            {
                var chunks = data[33..];
                while (chunks.Length >= 12)
                {
                    token.ThrowIfCancellationRequested();
                    int n = ReadInt32BigEndian(chunks);
                    Require(n >= 0 && n <= chunks.Length - 12);
                    var type = chunks.Slice(4, 4);
                    if (type.SequenceEqual("IDAT"u8)) { break; }
                    alpha |= type.SequenceEqual("tRNS"u8);
                    animated |= type.SequenceEqual("acTL"u8);
                    chunks = chunks[(12 + n)..];
                }
            }
            metadata = ImageMetadata.Png(source, profile, token);
            info = new(FileFormat.Png, h.Width, h.Height, alpha, animated);
        }
        else if (data.StartsWith("GIF"u8))
        {
            using var gif = new GifDecoder(source, limits.Gif(false));
            return scan ? GifInfo(data, gif, token, out _) : new(FileFormat.Gif, gif.Width, gif.Height, false, false);
        }
        else if (data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8))
        {
            var h = WebPDecoder.ReadHeader(data);
            CheckSource(h.Width, h.Height, limits);
            metadata = ImageMetadata.WebP(h, profile);
            info = new(FileFormat.WebP, h.Width, h.Height, h.HasAlpha, h.IsAnimated);
        }
        else
        {
            return default;
        }
        var (w, height) = metadata.Orientation.Size(info.Width, info.Height);
        return info with { Width = w, Height = height };
    }

    /// <summary>A JPEG in the same quality, without anything but the picture. Null when that would show another picture than
    /// Encode does, because it has to be turned or its colours converted, and for other formats.</summary>
    internal static byte[]? RemoveMetadata(ReadOnlyMemory<byte> source, Limits limits, CancellationToken token)
    {
        if (source.Span is not [255, 216, ..])
        {
            return null;
        }
        var header = JpegDecoder.ReadHeader(source.Span, token);
        var metadata = ImageMetadata.Jpeg(source.Span, header.ComponentCount, limits.Profile);
        return metadata.Orientation.IsUpright && metadata.Transform is null or { IsSrgb: true } ? PlainImage.WithoutMetadata(source.Span) : null;
    }

    private static void CheckSource(int width, int height, Limits limits) =>
        InvalidImageException.RequireLimit((long)width * height <= limits.Decode.MaximumPixels);

    private static void Require(bool valid)
    {
        if (!valid) { throw new InvalidImageException("Invalid image structure."); }
    }

    // GIF89a §§18–23. Skip the data sub-blocks without opening the LZW stream. Damage after the start of an image ends the count,
    // because the decoder decides which frames are usable.
    private static Info GifInfo(ReadOnlySpan<byte> data, GifDecoder gif, CancellationToken token, out int? repetitions)
    {
        repetitions = null;
        int frames = 0;
        bool alpha = false;
        var rest = data[(13 + Table(data[10]))..];
        while (Block(ref rest, ref repetitions)) { }
        Require(frames > 0);
        return new(FileFormat.Gif, gif.Width, gif.Height, alpha, frames > 1) { GifFrames = frames };

        static int Table(byte flags) => flags < 128 ? 0 : 6 << (flags & 7);

        bool Block(ref ReadOnlySpan<byte> rest, ref int? repetitions)
        {
            token.ThrowIfCancellationRequested();
            rest = rest.TrimStart((byte)0);
            bool application = false;
            switch (rest)
            {
                case [0x2c, _, _, _, _, _, _, _, _, var flags, ..]:
                    if (frames++ == 0)
                    {
                        alpha |= ReadUInt32LittleEndian(rest[1..]) != 0 || ReadUInt16LittleEndian(rest[5..]) < gif.Width ||
                            ReadUInt16LittleEndian(rest[7..]) < gif.Height;
                    }
                    int start = 11 + Table(flags);
                    if (rest.Length <= start) { return false; }
                    rest = rest[start..];
                    break;
                case [0x21, var label, ..]:
                    if (label == 0xf9)
                    {
                        if (rest.Length < 8 || rest[2] != 4) { return false; }
                        alpha |= (rest[3] & 1) != 0;
                    }
                    application = label == 255;
                    rest = rest[2..];
                    break;
                default:
                    return false;
            }
            for (bool first = true; ; first = false)
            {
                token.ThrowIfCancellationRequested();
                if (rest.IsEmpty || rest[0] >= rest.Length) { return false; }
                var part = rest.Slice(1, rest[0]);
                rest = rest[(part.Length + 1)..];
                if (part.IsEmpty) { return true; }
                if (application && first)
                {
                    application = part.SequenceEqual("NETSCAPE2.0"u8) || part.SequenceEqual("ANIMEXTS1.0"u8);
                }
                else if (application && part is [1, _, _])
                {
                    repetitions = ReadUInt16LittleEndian(part[1..]);
                }
            }
        }
    }

    /// <returns>False for an unrecognised signature. Damaged input throws InvalidImageException.</returns>
    internal static bool Encode(ReadOnlyMemory<byte> source, Layout layout, Background background, Output output,
        Limits limits, IBufferWriter<byte> destination, CancellationToken token, decimal ratio = DecodeRatio)
    {
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThan(ratio, 1m);
        ArgumentOutOfRangeException.ThrowIfLessThan((int)output.Format, (int)FileFormat.Jpeg);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((int)output.Format, (int)FileFormat.WebP);
        var (width, height, x, y, w, h) = layout;
        int maximum = output.Format switch
        {
            FileFormat.WebP => 16383,
            FileFormat.Png => int.MaxValue,
            _ => ushort.MaxValue
        };
        long stride = (width + 63L) & ~63L;
        long budget = limits.Decode.MaximumWorkingBytes;
        Require(width > 0 && height > 0 && w > 0 && h > 0 && x >= 0 && x <= width - w && y >= 0 && y <= height - h);
        InvalidImageException.RequireLimit(width <= Math.Min(maximum, limits.OutputWidth) && height <= Math.Min(maximum, limits.OutputHeight));
        InvalidImageException.RequireMemory(stride * height <= Math.Min(Array.MaxLength, budget / 4));
        if (output.Format == FileFormat.Png)
        {
            InvalidImageException.RequireMemory(((4L * width + 63) & ~63L) * 4 <= Math.Min(Array.MaxLength, budget));
        }
        if (output.Format == FileFormat.WebP && output.Lossless)
        {
            InvalidImageException.RequireMemory(WebPLossless.Fits(width, height, budget));
        }
        var info = Inspect(source, limits, false, token, out var metadata);
        if (info.Format == FileFormat.Unsupported) { return false; }
        var (rw, rh) = metadata.Orientation.Size(w, h);
        if (info.Format == FileFormat.Png)
        {
            // PNG permits 31-bit sides. Axis tables and four RGBA scratch rows must fit managed arrays.
            long samples = 4L * Math.Max(info.Width, info.Height) + 2L * Math.Max(w, h);
            InvalidImageException.RequireMemory(samples <= Array.MaxLength / sizeof(int) && samples * sizeof(int) <= budget);
        }
        InvalidImageException.RequireMemory(((rw + 63L) & ~63L) * rh <= Math.Min(Array.MaxLength, budget / 4));
        bool animated = info.Format == FileFormat.Gif && output.Format == FileFormat.Gif;
        using var gif = info.Format == FileFormat.Gif ? new GifDecoder(source, limits.Gif(animated)) : null;
        int? repetitions = null;
        if (animated)
        {
            int frames = GifInfo(source.Span, gif!, token, out repetitions).GifFrames;
            InvalidImageException.RequireLimit(frames <= limits.Frames && (frames == 1 ||
                Math.Max((long)info.Width * info.Height, (long)width * height) <= limits.AnimationPixels / frames));
        }
        Require(gif == null || gif.MoveNext(token));
        using var animation = output.Format == FileFormat.Gif
            ? new GifEncoder(destination, repetitions, output.AlphaThreshold, output.Dither) : null;
        do
        {
            using var decoded = info.Format switch
            {
                FileFormat.Jpeg => JpegDecoder.Decode(source.Span, Minimum(rw, ratio), Minimum(rh, ratio), limits.Decode, token),
                FileFormat.Png => PngDecoder.Decode(source, limits.Decode, token),
                FileFormat.WebP => WebPDecoder.Decode(source.Span, limits.Decode, token),
                _ => null
            };
            using var canvas = Render(decoded ?? gif!.Current, metadata, layout, background, output, budget, token);
            decoded?.Dispose();
            token.ThrowIfCancellationRequested();
            if (animation != null)
            {
                animation.AddFrame(canvas, (ushort)(gif?.DelayHundredths ?? 0), token);
            }
            else
            {
                Write(canvas, output, budget, destination, token);
            }
        } while (animation != null && gif != null && gif.MoveNext(token));
        animation?.Finish(token);
        token.ThrowIfCancellationRequested();
        return true;
    }

    /// <summary>Encodes a drawn full-range picture at its own size. The caller owns the picture.</summary>
    internal static void Encode(PlanarImage picture, Output output, long budget, IBufferWriter<byte> destination, CancellationToken token)
    {
        using var canvas = Render(picture, default, new(picture.Width, picture.Height, 0, 0, picture.Width, picture.Height),
            default, output, budget, token);
        if (output.Format != FileFormat.Gif)
        {
            Write(canvas, output, budget, destination, token);
            return;
        }
        using var frames = new GifEncoder(destination, null, output.AlphaThreshold, output.Dither);
        frames.AddFrame(canvas, 0, token);
        frames.Finish(token);
    }

    internal static int Minimum(int side, decimal ratio) =>
        (int)Math.Min(ushort.MaxValue, decimal.Ceiling(side * Math.Min(ushort.MaxValue, ratio)));

    private static void Write(PlanarImage canvas, Output output, long budget, IBufferWriter<byte> destination,
        CancellationToken token)
    {
        if (output.Format == FileFormat.Png)
        {
            PngEncoder.Encode(canvas, output.Compression, destination, token);
        }
        else if (output.Format == FileFormat.Jpeg)
        {
            JpegEncoder.Encode(canvas, output.Quality, output.Effort == WebPEffort.Fast ? JpegEffort.Fast : JpegEffort.Thorough,
                destination, token);
        }
        else if (output.Lossless)
        {
            WebPLossless.Encode(canvas, false, output.Effort, budget, destination, token);
        }
        else
        {
            using var video = ColorRange.FullToVideo(canvas, token);
            if (video.Alpha == null)
            {
                WebPEncoder.EncodeLossy(video, output.Quality, output.Effort, destination, token);
                return;
            }
            InvalidImageException.RequireMemory(WebPLossless.FitsAlpha(video.Width, video.Height, budget));
            var frame = new ArrayBufferWriter<byte>();
            using var colors = new PlanarImage(video.Width, video.Height, video.ColorModel, video.ColorPlanes.ToArray());
            WebPEncoder.Encode(colors, output.Quality, output.Effort, frame, Vector128.IsHardwareAccelerated, null,
                WebPEncoder.RetryAt, token, frameOnly: true);
            WebPLossless.WriteExtended(frame.WrittenSpan, video.Alpha, output.Effort, budget, destination, token);
        }
    }
}
