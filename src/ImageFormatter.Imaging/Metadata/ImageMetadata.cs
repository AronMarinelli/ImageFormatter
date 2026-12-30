using ImageFormatter.Imaging.Color;
using ImageFormatter.Imaging.Png;
using ImageFormatter.Imaging.WebP;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ImageFormatter.Imaging.Metadata;

internal readonly record struct ImageMetadata(Orientation Orientation, ColorTransform? Transform, byte? AdobeTransform = null)
{
    public static ImageMetadata Jpeg(ReadOnlySpan<byte> file, int channels, ProfileLimits limits)
    {
        if (!file.StartsWith([byte.MaxValue, (byte)0xd8]))
        {
            return default;
        }
        var rest = file[2..];
        Orientation orientation = default;
        byte? adobe = null;
        Span<Range> pieces = stackalloc Range[256];
        pieces.Clear();
        int total = 0, count = 0, found = 0;
        bool invalid = false, oriented = false;
        while (rest.Length >= 4 && rest[0] == 255)
        {
            rest = rest.TrimStart((byte)255);
            if (rest.Length < 3 || rest[0] is 0xda or 0xd9)
            {
                break;
            }
            int length = ReadUInt16BigEndian(rest[1..]);
            if (length < 2 || length >= rest.Length)
            {
                break;
            }
            var payload = rest[3..(length + 1)];
            if (rest[0] == 0xe1 && !oriented && payload.StartsWith("Exif\0\0"u8))
            {
                orientation = Orientation.Read(payload);
                oriented = true;
            }
            if (rest[0] == 0xee && payload.Length >= 12 && payload.StartsWith("Adobe\0"u8))
            {
                adobe = payload[11];
            }
            if (rest[0] == 0xe2 && payload.StartsWith("ICC_PROFILE\0"u8) && !invalid)
            {
                if (payload.Length <= 14 || payload[12] == 0 || payload[12] > payload[13] ||
                    (count != 0 && count != payload[13]) || pieces[payload[12]].Start.Value != 0)
                {
                    invalid = true;
                }
                else
                {
                    count = payload[13];
                    int start = file.Length - rest.Length + 17;
                    total += payload.Length - 14;
                    pieces[payload[12]] = start..(start + payload.Length - 14);
                    found++;
                }
            }
            rest = rest[(length + 1)..];
        }
        if (invalid || found != count || total == 0 || total > limits.MaximumBytes)
        {
            return new(orientation, null, adobe);
        }

        byte[] profile = new byte[total];
        int offset = 0;
        for (int i = 1; i <= count; i++)
        {
            var part = file[pieces[i]];
            part.CopyTo(profile.AsSpan(offset));
            offset += part.Length;
        }
        return new(orientation, ColorTransform.FromProfile(profile, channels, limits), adobe);
    }

    public static ImageMetadata WebP(WebPHeader header, ProfileLimits limits) =>
        new(Orientation.Read(header.Exif), ColorTransform.FromProfile(header.IccProfile, 3, limits));

    public static ImageMetadata Png(ReadOnlyMemory<byte> file, ProfileLimits limits, CancellationToken cancellationToken = default)
    {
        try
        {
            var header = PngDecoder.ReadHeader(file.Span);
            var metadata = PngDecoder.ReadMetadata(file, header, limits.MaximumBytes, cancellationToken);
            return FromPng(metadata, header.ColorType, limits);
        }
        catch (InvalidImageException)
        {
            return default;
        }
    }

    public static ImageMetadata FromPng(PngMetadata metadata, int colorType, ProfileLimits limits)
    {
        int channels = colorType is 0 or 4 ? 1 : 3;
        var transform = ColorTransform.FromProfile(metadata.IccProfile, channels, limits);
        if (transform == null && !metadata.IsSrgb)
        {
            Span<byte> coordinates = stackalloc byte[32];
            if (metadata.Chromaticities is { Length: 8 } points)
            {
                for (int i = 0; i < points.Length; i++)
                {
                    WriteUInt32BigEndian(coordinates[(4 * i)..], points[i]);
                }
            }
            else
            {
                coordinates = default;
            }
            transform = ColorTransform.FromPng((int)(metadata.Gamma ?? 0), coordinates, channels);
        }
        return new(Orientation.Read(metadata.Exif.Span), transform);
    }
}
