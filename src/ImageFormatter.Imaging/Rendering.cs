using System.Numerics;
using ImageFormatter.Imaging.Color;
using ImageFormatter.Imaging.Metadata;
using ImageFormatter.Imaging.Processing;

namespace ImageFormatter.Imaging;

internal static partial class Composition
{
    private static PlanarImage Render(PlanarImage source, ImageMetadata metadata, Layout layout, Background background,
        Output output, long budget, CancellationToken token)
    {
        var (width, height, x, y, w, h) = layout;
        if (output.Format == FileFormat.Jpeg)
        {
            background = background with { A = 255 };
        }
        bool opaque = Opaque(source.Alpha, token);
        bool direct = output.Subsample && source.ColorModel is ColorModel.YCbCrFullRange or ColorModel.YCbCrVideoRange &&
            metadata.Transform is null or { IsSrgb: true };
        if (output.Subsample && opaque && metadata.Orientation == default && metadata.Transform == null &&
            source.ColorModel is ColorModel.Gray or ColorModel.YCbCrFullRange && ((x | y) & 1) == 0 &&
            (background.A == 255 || w == width && h == height))
        {
            return Resize(source, layout, Ycc(background), token);
        }

        var (rw, rh) = metadata.Orientation.Size(w, h);
        bool convertRgb = output.Subsample && opaque && source.ColorModel == ColorModel.Rgb &&
            metadata.Transform is null or { IsSrgb: true };
        var scaled = Scale(source, opaque, rw, rh, budget, token, convertRgb);
        direct |= convertRgb;
        using var picture = metadata.Orientation.Apply(direct ? scaled : ImageColor.ToSrgb(scaled, metadata, budget, token), budget, token);
        if (output.Subsample && !direct)
        {
            for (int row = 0; row < h; row++)
            {
                token.ThrowIfCancellationRequested();
                ConvertRow(picture.ColorPlanes[0].Row(row), picture.ColorPlanes[1].Row(row),
                    picture.ColorPlanes[2].Row(row), Vector.IsHardwareAccelerated);
            }
        }
        return Composite(picture, layout, background, output.Subsample, token);
    }

    private static FullRangeColor Ycc(Background background)
    {
        Span<byte> values = [background.R, background.G, background.B];
        ConvertRow(values[..1], values[1..2], values[2..], false);
        return new(values[0], values[1], values[2]);
    }

    private static bool Opaque(Plane? alpha, CancellationToken token)
    {
        if (alpha == null) { return true; }
        for (int y = 0; y < alpha.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            if (alpha.Row(y).ContainsAnyExcept((byte)255)) { return false; }
        }
        return true;
    }

    internal static PlanarImage Scale(PlanarImage source, bool opaque, int w, int h, long budget, CancellationToken token,
        bool convertRgb = false, bool vectorize = true)
    {
        token.ThrowIfCancellationRequested();
        long live = ((w + 63L) & ~63L) * h * (source.ColorPlanes.Length + (opaque ? 0 : 1));
        foreach (var plane in source.ColorPlanes) { live += (long)plane.Stride * plane.Height; }
        if (source.Alpha != null) { live += (long)source.Alpha.Stride * source.Height; }
        bool weighted = !opaque && (w != source.Width || h != source.Height);
        bool transpose = (long)w * source.Height > (long)h * source.Width;
        InvalidImageException.RequireMemory(live <= budget);
        Axis? horizontal = null, vertical = null;
        if (weighted)
        {
            int channels = source.ColorPlanes.Length + 1;
            horizontal = new(source.Width, w);
            vertical = new(source.Height, h);
            InvalidImageException.RequireMemory(Math.Max(w, source.Width) <= Array.MaxLength / (sizeof(double) * channels) &&
                live + CoverageResizer.WorkingBytes(source.Width, source.Height, w, channels, vertical.Support, transpose) <= budget);
        }
        var planes = new Plane[source.ColorPlanes.Length];
        Plane? alpha = null;
        try
        {
            if (!opaque)
            {
                alpha = new Plane(w, h);
                if (!weighted) { PlaneResizer.Resize(source.Alpha!, alpha, token); }
            }
            if (weighted)
            {
                for (int i = 0; i < planes.Length; i++) { planes[i] = new Plane(w, h); }
                CoverageResizer.Resize(source, planes, alpha!, horizontal!, vertical!,
                    transpose, vectorize, token);
            }
            for (int i = 0; i < planes.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var plane = planes[i] ??= new Plane(w, h);
                if (!weighted)
                {
                    PlaneResizer.Resize(source.ColorPlanes[i], source.ColorExtents[i], plane, new(w, h), token);
                }
                if (source.ColorModel == ColorModel.YCbCrVideoRange)
                {
                    int range = i == 0 ? 219 : 224;
                    for (int y = 0; y < h; y++)
                    {
                        token.ThrowIfCancellationRequested();
                        SampleRows.FullRange(plane.Row(y), range, vectorize);
                    }
                }
            }
            var model = source.ColorModel == ColorModel.YCbCrVideoRange ? ColorModel.YCbCrFullRange : source.ColorModel;
            if (convertRgb)
            {
                for (int row = 0; row < h; row++)
                {
                    token.ThrowIfCancellationRequested();
                    ConvertRow(planes[0].Row(row), planes[1].Row(row), planes[2].Row(row), Vector.IsHardwareAccelerated);
                }
                model = ColorModel.YCbCrFullRange;
            }
            return new(w, h, model, planes, alpha);
        }
        catch
        {
            foreach (var plane in planes) { plane?.Dispose(); }
            alpha?.Dispose();
            throw;
        }
    }

    private static PlanarImage Composite(PlanarImage picture, Layout layout, Background background, bool subsample,
        CancellationToken token)
    {
        var (width, height, left, top, w, h) = layout;
        var fill = subsample ? Ycc(background) : new FullRangeColor(background.R, background.G, background.B);
        ReadOnlySpan<byte> values = [fill.Y, fill.Cb, fill.Cr];
        var planes = new Plane[3];
        Plane? alpha = null;
        try
        {
            if (background.A != 255 && (picture.Alpha != null || width != w || height != h))
            {
                alpha = new Plane(width, height);
            }
            for (int i = 0; i < 3; i++)
            {
                planes[i] = new Plane(width, height);
                for (int y = 0; y < height; y++)
                {
                    token.ThrowIfCancellationRequested();
                    var row = planes[i].Row(y);
                    row.Fill(values[i]);
                    if (i == 0 && alpha != null) { alpha.Row(y).Fill(background.A); }
                    if (y < top || y >= top + h) { continue; }
                    var input = picture.ColorPlanes[i].Row(y - top);
                    var output = row.Slice(left, w);
                    if (picture.Alpha == null)
                    {
                        input.CopyTo(output);
                        if (i == 0 && alpha != null) { alpha.Row(y).Slice(left, w).Fill(255); }
                        continue;
                    }
                    var opacity = picture.Alpha.Row(y - top);
                    if (background.A == 0)
                    {
                        input.CopyTo(output);
                        if (i == 0) { opacity.CopyTo(alpha!.Row(y)[left..]); }
                        continue;
                    }
                    if (background.A == 255)
                    {
                        SampleRows.Flatten(input, opacity, output, values[i], true);
                        continue;
                    }
                    var coverage = i == 0 ? alpha!.Row(y).Slice(left, w) : default;
                    for (int x = 0; x < w; x++)
                    {
                        int front = opacity[x] * 255, back = (255 - opacity[x]) * background.A;
                        int total = front + back;
                        output[x] = total == 0 ? input[x] : (byte)((input[x] * front + values[i] * back + total / 2) / total);
                        if (i == 0) { coverage[x] = (byte)((total + 127) / 255); }
                    }
                }
            }
            if (Opaque(alpha, token))
            {
                alpha?.Dispose();
                alpha = null;
            }
            if (!subsample) { return new(width, height, ColorModel.Rgb, planes, alpha); }
            for (int i = 1; i < 3; i++)
            {
                using var full = planes[i];
                var half = planes[i] = new Plane((width + 1) / 2, (height + 1) / 2);
                for (int y = 0; y < height; y += 2)
                {
                    token.ThrowIfCancellationRequested();
                    int next = Math.Min(y + 1, height - 1);
                    SampleRows.Half(full.Row(y), full.Row(next), alpha == null ? default : alpha.Row(y),
                        alpha == null ? default : alpha.Row(next), half.Row(y / 2), true);
                }
            }
            return new(width, height, ColorModel.YCbCrFullRange, planes, alpha,
                [new(width, height), new(width / 2d, height / 2d), new(width / 2d, height / 2d)]);
        }
        catch
        {
            foreach (var plane in planes) { plane?.Dispose(); }
            alpha?.Dispose();
            throw;
        }
    }
}
