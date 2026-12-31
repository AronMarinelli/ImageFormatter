using static System.Buffers.Binary.BinaryPrimitives;

namespace ImageFormatter.Imaging.WebP;

internal readonly ref struct WebPHeader
{
    public int Width { get; init; }
    public int Height { get; init; }
    public bool IsLossless { get; init; }
    public bool HasAlpha { get; init; }
    public bool IsAnimated { get; init; }
    public ReadOnlySpan<byte> IccProfile { get; init; }
    public ReadOnlySpan<byte> Exif { get; init; }
    internal ReadOnlySpan<byte> Frame { get; init; }
    internal ReadOnlySpan<byte> Transparency { get; init; }
    internal int X { get; init; }
    internal int Y { get; init; }
    internal int FrameWidth { get; init; }
    internal int FrameHeight { get; init; }
}

internal static partial class WebPDecoder
{
    private static void Require(bool valid)
    {
        if (!valid) { throw new InvalidImageException("Invalid or truncated WebP image."); }
    }

    private static int Triple(ReadOnlySpan<byte> data) => data[0] | data[1] << 8 | data[2] << 16;

    private static ReadOnlySpan<byte> Chunk(ReadOnlySpan<byte> data, out int consumed)
    {
        Require(data.Length >= 8);
        uint size = ReadUInt32LittleEndian(data[4..]);
        Require(size <= data.Length - 8);
        consumed = 8 + (int)size;
        if ((size & 1) != 0 && consumed < data.Length) { consumed++; }
        return data.Slice(8, (int)size);
    }

    public static WebPHeader ReadHeader(ReadOnlySpan<byte> source)
    {
        Require(source.Length >= 20 && source.StartsWith("RIFF"u8) && source[8..].StartsWith("WEBP"u8));
        uint size = ReadUInt32LittleEndian(source[4..]);
        Require(size >= 12 && size <= source.Length - 7);
        bool missingPad = size == source.Length - 7;
        var data = source.Slice(12, (int)size - 4 - (missingPad ? 1 : 0));
        if (missingPad)
        {
            var tail = data;
            while (!tail.IsEmpty)
            {
                var chunk = Chunk(tail, out int used);
                if (used == tail.Length) { Require((chunk.Length & 1) != 0 && used == 8 + chunk.Length); }
                tail = tail[used..];
            }
            Require(!data.IsEmpty);
        }
        int width = 0, height = 0, x = 0, y = 0, w = 0, h = 0;
        bool animated = false, animationHeader = false, lossless = false, alpha = false;
        ReadOnlySpan<byte> profile = default, exif = default, frame = default, mask = default, nested = default;
        if (data.StartsWith("VP8X"u8))
        {
            var ext = Chunk(data, out int length);
            Require(ext.Length >= 10);
            animated = (ext[0] & 2) != 0;
            alpha = (ext[0] & 16) != 0;
            width = Triple(ext[4..]) + 1;
            height = Triple(ext[7..]) + 1;
            Require((long)width * height <= uint.MaxValue);
            data = data[length..];
        }

        while (!data.IsEmpty)
        {
            Require(!data.StartsWith("VP8X"u8));
            var body = Chunk(data, out int length);
            if (data.StartsWith("ICCP"u8) && profile.IsEmpty) { profile = body; }
            else if (data.StartsWith("EXIF"u8) && exif.IsEmpty) { exif = body; }
            else if (data.StartsWith("ANIM"u8))
            {
                Require(animated && body.Length == 6 && !animationHeader);
                animationHeader = true;
            }
            else if (data.StartsWith("ANMF"u8))
            {
                Require(animationHeader && body.Length >= 24);
                if (nested.IsEmpty)
                {
                    x = Triple(body) * 2;
                    y = Triple(body[3..]) * 2;
                    w = Triple(body[6..]) + 1;
                    h = Triple(body[9..]) + 1;
                    Require(x + w <= width && y + h <= height);
                    nested = body[16..];
                }
            }
            else if (data.StartsWith("ALPH"u8) || data.StartsWith("VP8 "u8) || data.StartsWith("VP8L"u8))
            {
                Require(!animated);
                break;
            }
            data = data[length..];
        }
        if (animated) { data = nested; }
        while (!data.IsEmpty)
        {
            Require(!data.StartsWith("VP8X"u8));
            var body = Chunk(data, out int length);
            if (data.StartsWith("ALPH"u8))
            {
                Require(width != 0 && frame.IsEmpty && mask.IsEmpty && body.Length > 1 && (body[0] & 3) <= 1);
                mask = body;
                alpha = true;
            }
            else if (data.StartsWith("VP8 "u8) || data.StartsWith("VP8L"u8))
            {
                Require(frame.IsEmpty && body.Length >= 5);
                frame = body;
                lossless = data[3] == 'L';
            }
            else if (data.StartsWith("EXIF"u8) && exif.IsEmpty) { exif = body; }
            else if (data.StartsWith("ICCP"u8) && profile.IsEmpty) { profile = body; }
            data = data[length..];
        }
        Require(!frame.IsEmpty);
        int fw, fh;
        if (lossless)
        {
            Require(frame[0] == 47 && frame[4] < 32 && mask.IsEmpty);
            uint bits = ReadUInt32LittleEndian(frame[1..]);
            fw = 1 + (int)(bits & 16383);
            fh = 1 + (int)(bits >> 14 & 16383);
            alpha |= (frame[4] & 16) != 0;
        }
        else
        {
            Require(frame.Length >= 10 && (frame[0] & 25) == 16);
            Require(frame[3] == 157 && frame[4] == 1 && frame[5] == 42);
            fw = ReadUInt16LittleEndian(frame[6..]) & 16383;
            fh = ReadUInt16LittleEndian(frame[8..]) & 16383;
            Require(fw * fh != 0 && Triple(frame) >> 5 <= frame.Length - 10);
        }
        if (width == 0) { width = fw; height = fh; }
        Require(animated ? fw == w && fh == h : fw == width && fh == height);
        return new WebPHeader
        {
            Width = width,
            Height = height,
            FrameWidth = fw,
            FrameHeight = fh,
            X = x,
            Y = y,
            IsAnimated = animated,
            IsLossless = lossless,
            HasAlpha = alpha || fw != width || fh != height,
            Frame = frame,
            Transparency = mask,
            IccProfile = profile,
            Exif = exif
        };
    }

    private static long Bytes(int width, int height) => ((width + 63L) & ~63L) * height;

    public static PlanarImage Decode(ReadOnlySpan<byte> source, DecodeLimits limits, CancellationToken cancellationToken = default)
        => Decode(source, limits, true, cancellationToken);

    internal static PlanarImage Decode(ReadOnlySpan<byte> source, DecodeLimits limits, bool vectorize, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var header = ReadHeader(source);
        int width = header.Width, height = header.Height, w = header.FrameWidth, h = header.FrameHeight;
        int cw = header.IsLossless ? width : (width + 1) / 2, ch = header.IsLossless ? height : (height + 1) / 2;
        // RFC 9649 §3.4 makes the VP8L alpha bit advisory.
        bool alpha = header.IsLossless || header.HasAlpha;
        long output = Bytes(width, height) * (alpha ? 2 : 1) + 2 * Bytes(cw, ch);
        InvalidImageException.RequireLimit((long)width * height <= limits.MaximumPixels);
        InvalidImageException.RequireMemory(Bytes(width, height) <= Array.MaxLength && output <= limits.MaximumWorkingBytes);
        long budget = limits.MaximumWorkingBytes - output;
        if (!header.IsLossless)
        {
            int pw = (w + 15) & ~15, ph = (h + 15) & ~15;
            budget -= pw * 24L * Math.Min(3, ph / 16) + pw * 4L + 4096;
        }
        bool compressed = header.IsLossless || !header.Transparency.IsEmpty && (header.Transparency[0] & 3) == 1;
        InvalidImageException.RequireMemory(budget >= (compressed ? Bytes(w * 4, h) + 948 : 0));
        var image = new PlanarImage(width, height, header.IsLossless ? ColorModel.Rgb : ColorModel.YCbCrVideoRange,
            [new(width, height), new(cw, ch), new(cw, ch)], alpha ? new(width, height) : null,
            header.IsLossless ? null : [new(width, height), new(width / 2d, height / 2d), new(width / 2d, height / 2d)]);
        try
        {
            var mask = header.Transparency;
            if (compressed)
            {
                var decoder = new Lossless(header.IsLossless ? header.Frame[5..] : mask[1..], budget, vectorize, cancellationToken);
                decoder.Decode(image, header);
                if (header.IsLossless && !header.HasAlpha)
                {
                    for (int y = 0; y < height; y++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (image.Alpha!.Row(y).ContainsAnyExcept((byte)255)) { return image; }
                    }
                    image.Alpha!.Dispose();
                    return new PlanarImage(width, height, ColorModel.Rgb, image.ColorPlanes.ToArray());
                }
            }
            if (!header.IsLossless)
            {
                if (image.Alpha is { } a)
                {
                    Require(mask.IsEmpty || (mask[0] & 3) != 0 || mask.Length == 1 + w * h);
                    for (int j = 0; j < h; j++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var row = a.Row(header.Y + j).Slice(header.X, w);
                        if (mask.IsEmpty) { row.Fill(255); continue; }
                        if ((mask[0] & 3) == 0) { mask.Slice(1 + j * w, w).CopyTo(row); }
                        int filter = mask[0] >> 2 & 3;
                        if (filter == 0) { continue; }
                        var prev = j == 0 ? default : a.Row(header.Y + j - 1)[header.X..];
                        for (int i = 0; i < w; i++)
                        {
                            int left = i == 0 ? 0 : row[i - 1], top = j == 0 ? 0 : prev[i];
                            int prediction = j == 0 ? left : i == 0 ? top : filter == 1 ? left : filter == 2 ? top : Math.Clamp(left + top - prev[i - 1], 0, 255);
                            row[i] += (byte)prediction;
                        }
                    }
                }
                new Lossy(header.Frame, vectorize, cancellationToken).Decode(image, header);
                if (w != width || h != height)
                {
                    ExtendChroma(image.ColorPlanes[1], header, cancellationToken);
                    ExtendChroma(image.ColorPlanes[2], header, cancellationToken);
                }
            }
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    /// <summary>Enlarging the chroma of a frame smaller than the canvas reads past its edge. Repeat the edge there, so that no
    /// colour from outside the frame reaches a visible pixel.</summary>
    private static void ExtendChroma(Plane plane, WebPHeader header, CancellationToken cancellationToken)
    {
        int left = header.X / 2, right = left + ((header.FrameWidth + 1) / 2);
        int top = header.Y / 2, bottom = top + ((header.FrameHeight + 1) / 2);
        for (int y = top; y < bottom; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = plane.Row(y);
            row[..left].Fill(row[left]);
            row[right..].Fill(row[right - 1]);
        }
        for (int y = 0; y < plane.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (y < top || y >= bottom)
            {
                plane.Row(y < top ? top : bottom - 1).CopyTo(plane.Row(y));
            }
        }
    }
}
