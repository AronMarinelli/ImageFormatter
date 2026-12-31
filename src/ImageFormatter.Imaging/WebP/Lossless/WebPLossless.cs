using System.Buffers;
using System.Buffers.Binary;

namespace ImageFormatter.Imaging.WebP.Lossless;

internal static class WebPLossless
{
    internal static bool Fits(int width, int height, long maxWorkingBytes) =>
        maxWorkingBytes >= 2_097_152 + (96L * width * height);

    internal static bool FitsAlpha(int width, int height, long maxWorkingBytes) =>
        maxWorkingBytes >= AlphaEncoder.WorkingBytes(width, height);

    internal static void Encode(PlanarImage source, bool preserveTransparentRgb, WebPEffort effort,
        long maxWorkingBytes, IBufferWriter<byte> destination, CancellationToken cancellationToken)
    {
        var width = source.Width;
        var height = source.Height;
        cancellationToken.ThrowIfCancellationRequested();
        InvalidImageException.RequireLimit(width <= 16383 && height <= 16383);
        InvalidImageException.RequireMemory(Fits(width, height, maxWorkingBytes));
        if (source.ColorModel is not (ColorModel.Gray or ColorModel.Rgb))
        {
            throw new InvalidImageException("Lossless WebP needs RGB or gray.");
        }
        foreach (var plane in source.ColorPlanes)
        {
            if (plane.Width != width || plane.Height != height)
            {
                throw new InvalidImageException("Lossless WebP needs full-size planes.");
            }
        }
        using var buffer = new Plane(4 * width * height, 1);
        var data = buffer.Row(0);
        var gray = source.ColorModel == ColorModel.Gray;
        var transparent = false;
        for (var y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var red = source.ColorPlanes[0].Row(y);
            var green = gray ? red : source.ColorPlanes[1].Row(y);
            var blue = gray ? red : source.ColorPlanes[2].Row(y);
            var alpha = source.Alpha is null ? default : source.Alpha.Row(y);
            for (var x = 0; x < width; x++)
            {
                var a = alpha.IsEmpty ? 255 : alpha[x];
                transparent |= a != 255;
                var rgb = a == 0 && !preserveTransparentRgb ? 0 : red[x] << 16 | green[x] << 8 | blue[x];
                data.Set(y * width + x, a << 24 | rgb);
            }
        }
        var body = Transforms.Compress(data, width, height, effort == WebPEffort.Thorough, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var length = 5 + body.Length;
        Start(destination, 12 + Padded(length));
        Header(destination, "VP8L"u8, length);
        destination.Write([(byte)47]);
        Number(destination, width - 1 | (height - 1) << 14 | (transparent ? 1 << 28 : 0));
        Payload(destination, body, length, cancellationToken);
    }

    internal static byte[] EncodeAlpha(Plane alpha, WebPEffort effort, long maxWorkingBytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        InvalidImageException.RequireLimit(alpha.Width <= 16383 && alpha.Height <= 16383);
        InvalidImageException.RequireMemory(FitsAlpha(alpha.Width, alpha.Height, maxWorkingBytes));
        return AlphaEncoder.Encode(alpha, effort == WebPEffort.Thorough, cancellationToken);
    }

    /// <summary>
    /// Requires a completed, trusted VP8 key frame without header or padding from its RIFF chunk.
    /// Only the key-frame header is checked. The caller must bypass this method for opaque images
    /// and write a simple VP8 container instead.
    /// </summary>
    internal static void WriteExtended(ReadOnlySpan<byte> vp8, Plane alpha, WebPEffort effort,
        long maxWorkingBytes, IBufferWriter<byte> destination, CancellationToken cancellationToken)
    {
        if (vp8.Length < 10 ||
            (vp8[0] & 1) != 0 || !vp8[3..6].SequenceEqual([(byte)157, (byte)1, (byte)42]) ||
            (BinaryPrimitives.ReadUInt16LittleEndian(vp8[6..]) & 16383) != alpha.Width ||
            (BinaryPrimitives.ReadUInt16LittleEndian(vp8[8..]) & 16383) != alpha.Height)
        {
            throw new InvalidImageException("Expected a matching VP8 key frame.");
        }
        var payload = EncodeAlpha(alpha, effort, maxWorkingBytes, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        Start(destination, 38 + Padded(payload.Length) + Padded(vp8.Length));
        Header(destination, "VP8X"u8, 10);
        Number(destination, 16);
        Dimension(destination, alpha.Width);
        Dimension(destination, alpha.Height);
        Header(destination, "ALPH"u8, payload.Length);
        Payload(destination, payload, payload.Length, cancellationToken);
        Header(destination, "VP8 "u8, vp8.Length);
        Payload(destination, vp8, vp8.Length, cancellationToken);
    }

    private static void Dimension(IBufferWriter<byte> writer, int size)
    {
        var buffer = writer.GetSpan(3);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer, (ushort)(size - 1));
        buffer[2] = 0;
        writer.Advance(3);
    }

    private static uint Padded(int length) => (uint)length + ((uint)length & 1);

    private static void Number(IBufferWriter<byte> writer, int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(writer.GetSpan(4), value);
        writer.Advance(4);
    }

    private static void Start(IBufferWriter<byte> writer, uint size)
    {
        writer.Write("RIFF"u8);
        BinaryPrimitives.WriteUInt32LittleEndian(writer.GetSpan(4), size);
        writer.Advance(4);
        writer.Write("WEBP"u8);
    }

    private static void Header(IBufferWriter<byte> writer, ReadOnlySpan<byte> tag, int length)
    {
        writer.Write(tag);
        Number(writer, length);
    }

    internal static void Copy(ReadOnlySpan<byte> source, Span<byte> destination, CancellationToken token)
    {
        for (var i = 0; i < source.Length; i += 65536)
        {
            token.ThrowIfCancellationRequested();
            source.Slice(i, Math.Min(source.Length - i, 65536)).CopyTo(destination[i..]);
        }
    }

    private static void Payload(IBufferWriter<byte> writer, ReadOnlySpan<byte> data, int length, CancellationToken token)
    {
        while (!data.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            var size = Math.Min(65536, data.Length);
            var destination = writer.GetSpan(size);
            token.ThrowIfCancellationRequested();
            data[..size].CopyTo(destination);
            writer.Advance(size);
            data = data[size..];
        }
        token.ThrowIfCancellationRequested();
        if ((length & 1) != 0) { writer.Write([(byte)0]); }
    }
}
