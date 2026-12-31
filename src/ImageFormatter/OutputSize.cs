using System.Diagnostics.CodeAnalysis;

namespace ImageFormatter;

internal sealed partial class ImageRequestParser
{
    /// <summary>Source dimensions are in pixels after orientation. Derived sides round to nearest, ties up.</summary>
    /// <exception cref="ArgumentNullException">The request is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A source side is nonpositive or its format is undefined.</exception>
    public bool TryGetOutput(ImageRequest request, int sourceWidth, int sourceHeight, ImageFileFormat sourceFormat,
        [NotNullWhen(true)] out OutputLayout? output, [NotNullWhen(false)] out RequestError? error)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceHeight);

        if (!Enum.IsDefined(sourceFormat))
        {
            throw new ArgumentOutOfRangeException(nameof(sourceFormat));
        }
        var format = request.Format ?? sourceFormat;
        int formatLimit = format switch
        {
            ImageFileFormat.WebP => 16383,
            ImageFileFormat.Gif or ImageFileFormat.Jpeg => 65535,
            ImageFileFormat.Png => int.MaxValue,
            _ => throw new ArgumentOutOfRangeException(nameof(sourceFormat))
        };
        bool box = request.Width.HasValue && request.Height.HasValue;
        int? width = Bound(request.Width, request.MaxWidth);
        int? height = Bound(request.Height, request.MaxHeight);
        bool fits = (width == null || width >= sourceWidth) && (height == null || height >= sourceHeight);
        bool keepSize = fits && (!request.Enlarge || (request.Width == null && request.Height == null));

        long pictureWidth = sourceWidth;
        long pictureHeight = sourceHeight;
        if (!keepSize)
        {
            if (width is int w && (height == null || (long)w * sourceHeight <= (long)height.Value * sourceWidth))
            {
                pictureWidth = w;
                pictureHeight = Scale(w, sourceHeight, sourceWidth);
            }
            else
            {
                pictureHeight = height!.Value;
                pictureWidth = Scale(pictureHeight, sourceWidth, sourceHeight);
            }
        }

        bool pad = box && !keepSize && request.Fit == ImageFit.Contain;
        long canvasWidth = pad ? width!.Value : pictureWidth;
        long canvasHeight = pad ? height!.Value : pictureHeight;
        output = null;
        if (!request.IsOriginal && (canvasWidth > formatLimit || canvasHeight > formatLimit))
        {
            error = new(Cause(formatLimit, formatLimit), FormattableString.Invariant($"{format} supports at most {formatLimit} pixels per side."));
            return false;
        }
        if (!request.IsOriginal && (canvasWidth > _maxWidth || canvasHeight > _maxHeight))
        {
            error = new(Cause(_maxWidth, _maxHeight), "Output exceeds the configured dimensions.");
            return false;
        }

        bool original = format == sourceFormat && canvasWidth == sourceWidth && canvasHeight == sourceHeight
            && request.Background == null && !(format == ImageFileFormat.Jpeg && request.JpegQuality.HasValue)
            && !(format == ImageFileFormat.WebP && (request.WebPQuality.HasValue || request.Lossless));
        output = new((int)canvasWidth, (int)canvasHeight, (int)((canvasWidth - pictureWidth) / 2),
            (int)((canvasHeight - pictureHeight) / 2), (int)pictureWidth, (int)pictureHeight, format,
            request.Background ?? (format == ImageFileFormat.Jpeg ? RgbaColor.White : default), original);
        error = null;
        return true;

        RequestErrorKind Cause(int? maxWidth, int? maxHeight) =>
            width > maxWidth || height > maxHeight ? RequestErrorKind.Invalid : RequestErrorKind.Original;
    }

    private static int? Bound(int? target, int? maximum) =>
        target is int side && maximum is int limit ? Math.Min(side, limit) : target ?? maximum;

    private static long Scale(long side, int numerator, int denominator) =>
        Math.Max(1, (side * numerator + denominator / 2) / denominator);
}
