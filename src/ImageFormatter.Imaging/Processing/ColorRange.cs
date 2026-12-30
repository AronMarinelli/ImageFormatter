namespace ImageFormatter.Imaging.Processing;

internal static class ColorRange
{
    /// <summary>The caller owns both images independently. Alpha is copied unchanged.</summary>
    internal static PlanarImage FullToVideo(PlanarImage image, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.ColorModel != ColorModel.YCbCrFullRange || image.ColorPlanes is [null, _, _] or [_, null, _] or [_, _, null])
        {
            throw new ArgumentException("Expected three full-range YCbCr planes.", nameof(image));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var planes = new Plane[3];
        Plane? alpha = null;
        try
        {
            for (int i = 0; i < planes.Length; i++)
            {
                Plane source = image.ColorPlanes[i];
                var target = planes[i] = new Plane(source.Width, source.Height);
                int excursion = i == 0 ? 219 : 224;
                for (int y = 0; y < source.Height; y++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var input = source.Row(y);
                    var output = target.Row(y);
                    for (int x = 0; x < input.Length; x++)
                    {
                        output[x] = (byte)(16 + (input[x] * excursion + 127) / 255);
                    }
                }
            }

            if (image.Alpha is { } original)
            {
                alpha = new Plane(original.Width, original.Height);
                for (int y = 0; y < original.Height; y++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    original.Row(y).CopyTo(alpha.Row(y));
                }
            }

            return new PlanarImage(image.Width, image.Height, ColorModel.YCbCrVideoRange, planes, alpha,
                image.ColorExtents.ToArray());
        }
        catch
        {
            foreach (var plane in planes)
            {
                plane?.Dispose();
            }
            alpha?.Dispose();
            throw;
        }
    }
}
