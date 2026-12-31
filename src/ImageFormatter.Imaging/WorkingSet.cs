using ImageFormatter.Imaging.Gif;
using ImageFormatter.Imaging.Jpeg;
using ImageFormatter.Imaging.Metadata;
using ImageFormatter.Imaging.Png;
using ImageFormatter.Imaging.WebP;
using ImageFormatter.Imaging.WebP.Lossless;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ImageFormatter.Imaging;

/// <summary>Estimates what a job allocates from the first bytes of its file. It counts the arrays that grow with the picture, and
/// assumes the most expensive route where the header leaves a choice. A crafted file can take more, up to the limit per stage.</summary>
internal sealed class WorkingSet
{
    // Colour profiles and their tables, compression windows, code tables and palettes.
    private const long Fixed = 8 << 20;

    private readonly record struct Decoded(long Peak, long Kept);

    private readonly FileFormat _format;
    private readonly int _colors;
    private readonly bool _alpha;
    private readonly bool _lossless;
    private readonly JpegFrame? _jpeg;
    private readonly long _length;

    internal int Width { get; }
    internal int Height { get; }
    internal FileFormat Format => _format;
    /// <summary>Upright as long as the part of the file that was read does not say otherwise.</summary>
    internal Orientation Orientation { get; private init; }

    private WorkingSet(FileFormat format, int width, int height, int colors, bool alpha, long length, bool lossless = false, JpegFrame? jpeg = null)
    {
        (_format, Width, Height, _colors, _alpha, _length, _lossless, _jpeg) = (format, width, height, colors, alpha, length, lossless, jpeg);
    }

    /// <summary>A picture that is drawn and not decoded.</summary>
    internal static WorkingSet Drawing(int width, int height) => new(FileFormat.Unsupported, width, height, 3, true, 0);

    /// <summary>Null when the file goes on and its start does not tell enough. Damage throws InvalidImageException.</summary>
    internal static WorkingSet? Read(ReadOnlyMemory<byte> start, long length, CancellationToken token)
    {
        var data = start.Span;
        if (data is [255, 216, ..])
        {
            return JpegDecoder.ReadFrame(data, token) is { } frame
                ? new(FileFormat.Jpeg, frame.Width, frame.Height, frame.Components.Length, false, length, jpeg: frame)
                {
                    Orientation = ImageMetadata.Jpeg(data, frame.Components.Length, default).Orientation
                } : null;
        }
        if (data.StartsWith(PngChunk.Signature))
        {
            if (data.Length < 33 && data.Length < length)
            {
                return null;
            }
            var header = PngDecoder.ReadHeader(data);
            // The decoder refuses this too. Its sides have 31 bits, so the sums below could overflow.
            InvalidImageException.RequireMemory((long)header.Width * header.Height <= Array.MaxLength);
            return new(FileFormat.Png, header.Width, header.Height, header.ColorType is 0 or 4 ? 1 : 3,
                header.ColorType is 4 or 6 || !Opaque(data[33..]), length)
            {
                Orientation = data.Length == length ? ImageMetadata.Png(start, default, token).Orientation : default
            };
        }
        if (data.StartsWith("GIF"u8))
        {
            try
            {
                using var gif = new GifDecoder(start, new(long.MaxValue, long.MaxValue, long.MaxValue, int.MaxValue));
                return new(FileFormat.Gif, gif.Width, gif.Height, 3, true, length);
            }
            catch (InvalidImageException error) when (data.Length < length && error.Problem == ImageProblem.Damage)
            {
                return null;
            }
        }
        return WebP(data, length);
    }

    /// <summary>True only if no chunk before the picture gives it transparency or another frame.</summary>
    private static bool Opaque(ReadOnlySpan<byte> chunks)
    {
        while (chunks.Length >= 12)
        {
            var type = chunks.Slice(4, 4);
            if (type.SequenceEqual("IDAT"u8))
            {
                return true;
            }
            long next = 12L + ReadUInt32BigEndian(chunks);
            if (type.SequenceEqual("tRNS"u8) || type.SequenceEqual("acTL"u8) || next > chunks.Length)
            {
                return false;
            }
            chunks = chunks[(int)next..];
        }
        return false;
    }

    // RFC 9649 §2.5–2.7. The full reader needs the whole file, because it looks for metadata after the picture.
    private static WorkingSet? WebP(ReadOnlySpan<byte> data, long length)
    {
        int width = 0, height = 0;
        bool alpha = false;
        for (long at = 12; at + 8 <= data.Length;)
        {
            var chunk = data[(int)at..];
            var body = chunk[8..];
            // A picture of one colour can be shorter than the fields of another chunk.
            if (body.Length < Fields(chunk))
            {
                break;
            }
            if (chunk.StartsWith("VP8X"u8))
            {
                alpha = (body[0] & 16) != 0;
                width = 1 + (ReadInt32LittleEndian(body[4..]) & 0xFFFFFF);
                height = 1 + (ReadInt32LittleEndian(body[6..]) >>> 8);
            }
            else if (chunk.StartsWith("ANMF"u8))
            {
                // A frame is a list of chunks after its own 16 bytes.
                alpha = true;
                at += 24;
                continue;
            }
            else if (chunk.StartsWith("ALPH"u8))
            {
                alpha = true;
            }
            else if (chunk.StartsWith("VP8L"u8))
            {
                uint bits = ReadUInt32LittleEndian(body[1..]);
                return Picture(1 + (int)(bits & 16383), 1 + (int)((bits >> 14) & 16383), true, Turn(data, length));
            }
            else if (chunk.StartsWith("VP8 "u8))
            {
                return Picture(ReadUInt16LittleEndian(body[6..]) & 16383, ReadUInt16LittleEndian(body[8..]) & 16383, false, Turn(data, length));
            }
            long size = ReadUInt32LittleEndian(chunk[4..]);
            at += 8 + size + (size & 1);
        }
        return data.Length < length ? null : throw new InvalidImageException("Missing WebP picture.");

        static int Fields(ReadOnlySpan<byte> chunk) => chunk.StartsWith("VP8X"u8) || chunk.StartsWith("VP8 "u8) ? 10 :
            chunk.StartsWith("ANMF"u8) ? 16 : chunk.StartsWith("VP8L"u8) ? 5 : 0;

        static Orientation Turn(ReadOnlySpan<byte> data, long length) =>
            data.Length == length ? Orientation.Read(WebPDecoder.ReadHeader(data).Exif) : default;

        WorkingSet Picture(int w, int h, bool lossless, Orientation orientation)
        {
            if (w == 0 || h == 0)
            {
                throw new InvalidImageException("Invalid WebP dimensions.");
            }
            bool covered = width == 0 || (width == w && height == h);
            return new(FileFormat.WebP, Math.Max(width, w), Math.Max(height, h), 3, alpha || lossless || !covered, length, lossless)
            {
                Orientation = orientation
            };
        }
    }

    /// <summary>The most expensive stage in bytes, without the file itself.</summary>
    internal long Estimate(Composition.Layout layout, bool opaqueBackground, Composition.Output output)
    {
        var (width, height, _, _, w, h) = layout;
        var (rw, rh) = Orientation.Size(w, h);
        var (peak, kept) = Decode(rw, rh);
        long scaled = Math.Max(Bytes(rw, rh), Bytes(rh, rw));
        long canvas = Bytes(width, height);
        long halves = output.Subsample ? 2 * Bytes((width + 1) / 2, (height + 1) / 2) : 0;
        int alpha = _alpha ? 1 : 0;
        int cover = !opaqueBackground && (_alpha || width != w || height != h) ? 1 : 0;

        // Gray expands to three planes, and a turn takes one more.
        long resize = kept + ((_colors + alpha + (_colors == 1 ? 3 : 1)) * scaled);
        long compose = kept + ((3 + alpha) * scaled) + ((3 + cover) * canvas) + halves;
        long result = output.Subsample ? ((1 + cover) * canvas) + halves : (3 + cover) * canvas;
        long copies = output.Format == FileFormat.Gif ? 7 * canvas : output is { Format: FileFormat.WebP, Lossless: false } ? result : 0;
        long write = result + copies + (_format is FileFormat.Unsupported or FileFormat.Gif ? kept : 0);
        // The pool of planes keeps what the largest stage used, while the other arrays of a later stage are new.
        long planes = Math.Max(Math.Max(peak, resize), Math.Max(compose, write));
        return Fixed + planes + Math.Max(_alpha ? Weighing(rw, rh) : 0, Encoding(output, width, height, cover == 1));
    }

    private Decoded Decode(int width, int height)
    {
        long plane = Bytes(Width, Height);
        switch (_format)
        {
            case FileFormat.Jpeg:
                var (planes, coefficients) = _jpeg!.Value.WorkingBytes(Composition.Minimum(width, Composition.DecodeRatio),
                    Composition.Minimum(height, Composition.DecodeRatio));
                return new(planes + coefficients, planes);
            case FileFormat.Png:
                int count = _colors + (_alpha ? 1 : 0);
                return new((count * plane) + (2 * Bytes(8L * Width, 1)), count * plane);
            case FileFormat.Gif:
                // A frame that is taken back needs a second canvas.
                return new(8 * plane, 8 * plane);
            case FileFormat.WebP when _lossless:
                return new((4 * plane) + (Bytes(4L * Width, Height) * 5 / 4), 4 * plane);
            case FileFormat.WebP:
                long kept = ((_alpha ? 2 : 1) * plane) + (2 * Bytes((Width + 1) / 2, (Height + 1) / 2));
                return new(kept + (_alpha ? Bytes(4L * Width, Height) * 5 / 4 : 0) + (80L * Width), kept);
            default:
                return new(4 * plane, 4 * plane);
        }
    }

    private long Weighing(int width, int height)
    {
        int support = (int)Math.Min(Height, (2L * Height / height) + 3);
        bool transpose = (long)width * Height > (long)height * Width;
        return Processing.CoverageResizer.WorkingBytes(Width, Height, width, _colors + 1, support, transpose);
    }

    /// <summary>What an encoder needs besides planes. A growing buffer and the copy that is made of it take up to three times the result.</summary>
    private long Encoding(Composition.Output output, int width, int height, bool alpha)
    {
        long pixels = (long)width * height;
        int channels = alpha ? 4 : 3;
        return output.Format switch
        {
            FileFormat.Jpeg => pixels * 13 / 2,
            FileFormat.Png => (16L * channels * width) + (3 * channels * pixels),
            // Up to 2^18 colours are counted before a palette is chosen.
            FileFormat.Gif => (16 << 20) + (3 * Animation(pixels)),
            _ when output.Lossless => (96 + (3 * channels)) * pixels,
            _ => (3 * pixels) + (alpha ? AlphaEncoder.WorkingBytes(width, height) + (3 * pixels) : 0)
        };
    }

    // The number of frames is known only at the end of the file. Results of the same size are about as large as their original.
    private long Animation(long pixels) => _format != FileFormat.Gif ? pixels * 3 / 2 :
        Math.Max(pixels * 3 / 2, (long)Math.Min(long.MaxValue / 8, 2m * _length * Math.Max(1m, (decimal)pixels / ((decimal)Width * Height))));

    private static long Bytes(long width, int height)
    {
        long stride = (width + 63) & ~63L;
        return stride <= ImageChunkPool.Size ? ImageChunks.Capacity(height, (int)stride) : stride * height;
    }
}
