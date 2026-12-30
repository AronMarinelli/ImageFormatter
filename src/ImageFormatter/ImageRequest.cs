using System.Globalization;

namespace ImageFormatter;

/// <summary>Dimensions are optional positive pixel counts. Missing format retains the source.
/// Missing qualities use encoder defaults, otherwise each ranges from 0 to 100 inclusive.</summary>
internal sealed record ImageRequest
{
    internal ImageRequest() { }

    public bool IsOriginal { get; internal init; }
    public int? Width { get; internal init; }
    public int? Height { get; internal init; }
    public int? MaxWidth { get; internal init; }
    public int? MaxHeight { get; internal init; }
    public ImageFit Fit { get; internal init; }
    public bool Enlarge { get; internal init; }
    /// <summary>Straight RGBA channels, or null for a format-dependent background.</summary>
    public RgbaColor? Background { get; internal init; }
    public ImageFileFormat? Format { get; internal init; }
    public int? JpegQuality { get; internal init; }
    public int? WebPQuality { get; internal init; }
    public bool Lossless { get; internal init; }

    public string CacheKey => IsOriginal ? "v1:original" : string.Create(CultureInfo.InvariantCulture,
        $"v1:{Width}:{Height}:{MaxWidth}:{MaxHeight}:{Fit}:{Enlarge}:{Background?.Hex}:{Format}:{JpegQuality}:{WebPQuality}:{Lossless}");
}

/// <summary>Canvas and picture dimensions in pixels. X and Y measure from the top left of the canvas.</summary>
internal sealed record OutputLayout(int Width, int Height, int X, int Y, int PictureWidth, int PictureHeight,
    ImageFileFormat Format, RgbaColor Background, bool IsOriginal);
