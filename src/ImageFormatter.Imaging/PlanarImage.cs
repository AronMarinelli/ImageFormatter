namespace ImageFormatter.Imaging;

/// <summary>
/// Colour planes may be smaller than the image when chroma is subsampled. The alpha plane always has the size of the image.
/// </summary>
internal sealed class PlanarImage : IDisposable
{
    private readonly Plane[] _colorPlanes;
    private readonly PlaneExtent[] _colorExtents;

    public PlanarImage(
        int width,
        int height,
        ColorModel colorModel,
        Plane[] colorPlanes,
        Plane? alpha = null,
        PlaneExtent[]? colorExtents = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentNullException.ThrowIfNull(colorPlanes);

        if (colorPlanes.Length != PlaneCount(colorModel))
        {
            throw new ArgumentException($"{colorModel} needs {PlaneCount(colorModel)} planes, not {colorPlanes.Length}.", nameof(colorPlanes));
        }

        foreach (var plane in colorPlanes)
        {
            ArgumentNullException.ThrowIfNull(plane, nameof(colorPlanes));
        }

        if (alpha is not null && (alpha.Width != width || alpha.Height != height))
        {
            throw new ArgumentException("The alpha plane must have the size of the image.", nameof(alpha));
        }

        colorExtents ??= Array.ConvertAll(colorPlanes, PlaneExtent.Of);

        if (colorExtents.Length != colorPlanes.Length || !colorExtents.Zip(colorPlanes, (extent, plane) => extent.Fits(plane)).All(fits => fits))
        {
            throw new ArgumentException("Every colour plane needs an extent that ends within its last row and column.", nameof(colorExtents));
        }

        Width = width;
        Height = height;
        ColorModel = colorModel;
        _colorPlanes = [.. colorPlanes];
        _colorExtents = [.. colorExtents];
        Alpha = alpha;
    }

    public int Width { get; }

    public int Height { get; }

    public ColorModel ColorModel { get; }

    public ReadOnlySpan<Plane> ColorPlanes => _colorPlanes;

    public ReadOnlySpan<PlaneExtent> ColorExtents => _colorExtents;

    public Plane? Alpha { get; }

    public void Dispose()
    {
        foreach (var plane in _colorPlanes)
        {
            plane.Dispose();
        }

        Alpha?.Dispose();
    }

    private static int PlaneCount(ColorModel colorModel) => colorModel switch
    {
        ColorModel.Gray => 1,
        ColorModel.Rgb or ColorModel.YCbCrFullRange or ColorModel.YCbCrVideoRange => 3,
        ColorModel.Cmyk => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(colorModel)),
    };
}
