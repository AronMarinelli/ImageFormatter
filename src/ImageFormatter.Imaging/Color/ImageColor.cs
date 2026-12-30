using ImageFormatter.Imaging.Metadata;

namespace ImageFormatter.Imaging.Color;

internal static class ImageColor
{
    /// <summary>Consumes the decoded image and returns owned full-resolution RGB planes.</summary>
    public static PlanarImage ToSrgb(PlanarImage source, ImageMetadata metadata, long maximumWorkingBytes,
        CancellationToken cancellationToken = default)
    {
        var planes = source.ColorPlanes;
        var transform = metadata.Transform;
        if (transform?.Channels != planes.Length)
        {
            transform = null;
        }
        var result = new Plane[3];
        bool complete = false;
        bool reuse = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source.ColorModel == ColorModel.YCbCrVideoRange)
            {
                throw new InvalidImageException("Expected full-range colour samples.");
            }

            int width = source.Width, height = source.Height;
            long bytes = ((width + 63L) & ~63L) * height;
            long live = 0;
            bool full = planes.Length >= 3;
            foreach (var plane in planes)
            {
                live += (long)plane.Stride * plane.Height;
            }
            foreach (var extent in source.ColorExtents)
            {
                full &= extent == new PlaneExtent(width, height);
            }
            if (source.Alpha != null)
            {
                live += (long)source.Alpha.Stride * height;
            }
            if (live > maximumWorkingBytes || bytes > Array.MaxLength || (!full && 3 * bytes > maximumWorkingBytes - live))
            {
                throw new InvalidImageException("Colour conversion exceeds the working limit.");
            }
            if (full && source.ColorModel == ColorModel.Rgb && (transform == null || transform.IsSrgb))
            {
                complete = reuse = true;
                return source;
            }
            for (int i = 0; i < result.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                result[i] = full ? planes[i] : new(width, height);
            }

            for (int y = 0; y < height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!full)
                {
                    for (int c = 0; c < Math.Min(3, planes.Length); c++)
                    {
                        ExpandRow(source, y, c, result[c].Row(y));
                    }
                }
                var red = result[0].Row(y);
                var green = result[1].Row(y);
                var blue = result[2].Row(y);
                if (planes.Length == 4 && !full)
                {
                    ConvertInkRow(source, y, red, green, blue, transform, metadata.AdobeTransform);
                    continue;
                }
                if (planes.Length == 1)
                {
                    red.CopyTo(green);
                    red.CopyTo(blue);
                }
                ConvertRow(source.ColorModel, red, green, blue, full && planes.Length == 4 ? planes[3].Row(y) : default,
                    transform, metadata.AdobeTransform);
            }

            var image = new PlanarImage(width, height, ColorModel.Rgb, result, source.Alpha);
            reuse = full;
            complete = true;
            return image;
        }
        finally
        {
            for (int i = reuse ? 3 : 0; i < planes.Length; i++)
            {
                planes[i].Dispose();
            }
            if (!complete)
            {
                source.Alpha?.Dispose();
                foreach (var plane in result)
                {
                    plane?.Dispose();
                }
            }
        }
    }

    private static void ExpandRow(PlanarImage source, int y, int channel, Span<byte> output)
    {
        var extent = source.ColorExtents[channel];
        var row = source.ColorPlanes[channel].Row((int)((y + .5) * extent.Height / source.Height));
        if (extent.Width == output.Length)
        {
            row.CopyTo(output);
        }
        else if (extent.Width * 2 == output.Length)
        {
            for (int x = 0; x < output.Length; x++)
            {
                output[x] = row[x / 2];
            }
        }
        else
        {
            for (int x = 0; x < output.Length; x++)
            {
                output[x] = row[(int)((x + .5) * extent.Width / output.Length)];
            }
        }
    }

    private static void ConvertInkRow(PlanarImage source, int y, Span<byte> red, Span<byte> green,
        Span<byte> blue, ColorTransform? transform, byte? adobe)
    {
        var extent = source.ColorExtents[3];
        var row = source.ColorPlanes[3].Row((int)((y + .5) * extent.Height / source.Height));
        for (int x = 0; x < red.Length; x++)
        {
            byte black = row[(int)((x + .5) * extent.Width / red.Length)];
            var (c, m, ink, k) = Ink(red[x], green[x], blue[x], black, adobe);
            (red[x], green[x], blue[x]) = transform?.Convert(c, m, ink, k) ??
                (Reflect(c, k), Reflect(m, k), Reflect(ink, k));
        }
    }

    private static void ConvertRow(ColorModel model, Span<byte> r, Span<byte> g, Span<byte> b,
        Span<byte> black, ColorTransform? transform, byte? adobe)
    {
        if (!black.IsEmpty)
        {
            if (adobe is 0 or 2)
            {
                for (int x = 0; x < r.Length; x++)
                {
                    (r[x], g[x], b[x], black[x]) = Ink(r[x], g[x], b[x], black[x], adobe);
                }
            }
            if (transform == null)
            {
                for (int x = 0; x < r.Length; x++)
                {
                    r[x] = Reflect(r[x], black[x]);
                    g[x] = Reflect(g[x], black[x]);
                    b[x] = Reflect(b[x], black[x]);
                }
            }
        }
        else if (model == ColorModel.YCbCrFullRange)
        {
            for (int x = 0; x < r.Length; x++)
            {
                (r[x], g[x], b[x]) = FromYcc(r[x], g[x], b[x]);
            }
        }
        if (transform is { IsSrgb: false })
        {
            transform.ConvertRow(r, g, b, black);
        }
    }

    private static byte Reflect(byte ink, byte k) => (byte)(((255 - ink) * (255 - k) + 127) / 255);

    internal static (byte C, byte M, byte Y, byte K) Ink(byte a, byte b, byte c, byte k, byte? adobe)
    {
        if (adobe == 2)
        {
            var (cyan, magenta, yellow) = FromYcc(a, b, c);
            return (cyan, magenta, yellow, (byte)(255 - k));
        }
        return adobe == 0 ? ((byte)(255 - a), (byte)(255 - b), (byte)(255 - c), (byte)(255 - k)) : (a, b, c, k);
    }

    private static (byte, byte, byte) FromYcc(byte y, byte cb, byte cr)
    {
        static byte Clip(double value) => (byte)Math.Clamp(value + .5, 0, 255);
        return (Clip(y + 1.402 * (cr - 128)), Clip(y - .344136 * (cb - 128) - .714136 * (cr - 128)),
            Clip(y + 1.772 * (cb - 128)));
    }
}
