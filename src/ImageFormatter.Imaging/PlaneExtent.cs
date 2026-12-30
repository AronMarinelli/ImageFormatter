namespace ImageFormatter.Imaging;

/// <summary>
/// The part of a plane that the picture covers, measured in samples of that plane.
/// </summary>
/// <remarks>
/// A picture 101 pixels wide has a half-width chroma plane of 51 samples, of which it covers 50.5.
/// Scaling by the 51 instead would shift colour against brightness.
/// </remarks>
internal readonly record struct PlaneExtent(double Width, double Height)
{
    public static PlaneExtent Of(Plane plane) => new(plane.Width, plane.Height);

    public bool Fits(Plane plane) =>
        Width > plane.Width - 1 && Width <= plane.Width &&
        Height > plane.Height - 1 && Height <= plane.Height;
}
