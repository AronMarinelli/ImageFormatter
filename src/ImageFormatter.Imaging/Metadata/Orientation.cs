using static System.Buffers.Binary.BinaryPrimitives;

namespace ImageFormatter.Imaging.Metadata;

internal readonly record struct Orientation
{
    private readonly int _value;

    private Orientation(int value) => _value = value;

    public static Orientation Read(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith("Exif\0\0"u8))
        {
            data = data[6..];
        }

        bool little = data.StartsWith("II*\0"u8);
        if (data.Length < 14 || (!little && !data.StartsWith("MM\0*"u8)))
        {
            return default;
        }

        int Word(ReadOnlySpan<byte> p) => little ? ReadUInt16LittleEndian(p) : ReadUInt16BigEndian(p);
        int Long(ReadOnlySpan<byte> p) => little ? ReadInt32LittleEndian(p) : ReadInt32BigEndian(p);

        int start = Long(data[4..]);
        if (start < 8 || start > data.Length - 6 || (start & 1) != 0)
        {
            return default;
        }

        int count = Word(data[start..]);
        if (count * 12 > data.Length - start - 6)
        {
            return default;
        }

        int value = 0;
        for (int i = 0; i < count; i++)
        {
            var entry = data[(start + 2 + i * 12)..];
            if (Word(entry) != 0x112)
            {
                continue;
            }
            if (value != 0 || Word(entry[2..]) != 3 || Long(entry[4..]) != 1)
            {
                return default;
            }
            value = Word(entry[8..]);
            if (value is < 1 or > 8)
            {
                return default;
            }
        }
        return new(value);
    }

    public (int Width, int Height) Size(int width, int height) =>
        _value >= 5 ? (height, width) : (width, height);

    /// <summary>Consumes the input. Dispose only the returned image.</summary>
    public PlanarImage Apply(PlanarImage image, long maximumWorkingBytes, CancellationToken cancellationToken)
    {
        var planes = image.ColorPlanes.ToArray();
        var extents = image.ColorExtents.ToArray();
        var alpha = image.Alpha;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            long live = alpha == null ? 0 : (long)alpha.Stride * alpha.Height;
            foreach (var plane in planes)
            {
                live += (long)plane.Stride * plane.Height;
            }
            if (live > maximumWorkingBytes)
            {
                throw new InvalidImageException("Orientation exceeds the working limit.");
            }
            if (_value <= 1)
            {
                return image;
            }

            for (int i = 0; i < planes.Length; i++)
            {
                planes[i] = Transform(planes[i], ref live, maximumWorkingBytes, cancellationToken);
                if (_value >= 5)
                {
                    extents[i] = new(extents[i].Height, extents[i].Width);
                }
            }
            if (alpha != null)
            {
                alpha = Transform(alpha, ref live, maximumWorkingBytes, cancellationToken);
            }
            if (_value < 5)
            {
                return image;
            }
            return new(image.Height, image.Width, image.ColorModel, planes, alpha, extents);
        }
        catch
        {
            foreach (var plane in planes)
            {
                plane.Dispose();
            }
            alpha?.Dispose();
            throw;
        }
    }

    private Plane Transform(Plane plane, ref long live, long limit, CancellationToken token)
    {
        int w = plane.Width, h = plane.Height;
        if (_value >= 5)
        {
            if (w != h)
            {
                long bytes = ((h + 63L) & ~63L) * w;
                if (bytes > Array.MaxLength || bytes > limit - live)
                {
                    throw new InvalidImageException("Transposed plane exceeds capacity.");
                }
                token.ThrowIfCancellationRequested();
                var result = new Plane(h, w);
                try
                {
                    for (int y = 0; y < h; y++)
                    {
                        token.ThrowIfCancellationRequested();
                        var row = plane.Row(y);
                        for (int x = 0; x < w; x++)
                        {
                            result.Row(_value >= 7 ? w - 1 - x : x)[_value is 6 or 7 ? h - 1 - y : y] = row[x];
                        }
                    }
                }
                catch
                {
                    result.Dispose();
                    throw;
                }
                live += bytes - (long)plane.Stride * h;
                plane.Dispose();
                return result;
            }
            for (int y = 0; y < h; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < y; x++)
                {
                    (plane.Row(y)[x], plane.Row(x)[y]) = (plane.Row(x)[y], plane.Row(y)[x]);
                }
            }
        }
        if (_value is 2 or 3 or 6 or 7)
        {
            for (int y = 0; y < h; y++)
            {
                token.ThrowIfCancellationRequested();
                plane.Row(y).Reverse();
            }
        }
        if (_value is 3 or 4 or 7 or 8)
        {
            for (int y = 0; y < h / 2; y++)
            {
                token.ThrowIfCancellationRequested();
                var top = plane.Row(y);
                var bottom = plane.Row(h - 1 - y);
                for (int x = 0; x < w; x++)
                {
                    (top[x], bottom[x]) = (bottom[x], top[x]);
                }
            }
        }
        return plane;
    }
}
