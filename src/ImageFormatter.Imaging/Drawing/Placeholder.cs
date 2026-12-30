namespace ImageFormatter.Imaging.Drawing;

internal readonly record struct Rgba(byte R, byte G, byte B, byte A);

internal static class Placeholder
{
    internal const int MaximumLength = 1024;
    private const int LineHeight = 21;
    private const double Margin = .06;
    private const double MinimumCapHeight = 9;
    private const double CapFraction = .1;

    internal static void ValidateText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaximumLength)
        {
            throw new ArgumentException($"Placeholder text exceeds {MaximumLength} characters.", nameof(text));
        }

        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('\r' or '\n') && !Glyph.Alphabet.ContainsKey(text[i]))
            {
                int code = char.IsSurrogatePair(text, i) ? char.ConvertToUtf32(text, i) : text[i];
                throw new ArgumentException($"Unsupported placeholder character U+{code:X4} at index {i}.", nameof(text));
            }
        }
    }

    /// <summary>Returns caller-owned straight RGB(A). Limits count pixels and padded plane bytes.</summary>
    internal static PlanarImage Draw(int width, int height, string text, Rgba foreground, Rgba background,
        DecodeLimits limits, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateText(text);
        const int alignment = Plane.StrideAlignment;
        long stride = ((long)width + alignment - 1) / alignment * alignment;
        bool alpha = background.A != 255;
        if (width <= 0 || height <= 0 || (long)width * height > limits.MaximumPixels ||
            stride * height > Array.MaxLength || stride * height * (alpha ? 4 : 3) > limits.MaximumWorkingBytes)
        {
            throw new InvalidImageException("Placeholder exceeds image limits.");
        }

        Plane[] planes = new Plane[3];
        Plane? opacity = null;
        try
        {
            for (int i = 0; i < planes.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                planes[i] = new Plane(width, height);
            }

            if (alpha)
            {
                opacity = new Plane(width, height);
            }

            var image = new PlanarImage(width, height, ColorModel.Rgb, planes, opacity);
            if (foreground.A != 0 && text.Length != 0)
            {
                Paint(image, text, cancellationToken);
            }

            Composite(image, foreground, background, cancellationToken);
            return image;
        }
        catch
        {
            foreach (Plane? plane in planes)
            {
                plane?.Dispose();
            }

            opacity?.Dispose();
            throw;
        }
    }

    private readonly record struct Line(string Text, int Width);

    private static void Paint(PlanarImage image, string text, CancellationToken token)
    {
        string[][] paragraphs = text.ReplaceLineEndings("\n").Split('\n')
            .Select(p => p.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray();
        static int WidthOf(string word)
        {
            int width = 0;
            char previous = default;
            foreach (char c in word)
            {
                width += Glyph.Kern(previous, c) + Glyph.Alphabet[c].Advance;
                previous = c;
            }

            return width;
        }

        int space = Glyph.Alphabet[' '].Advance;
        double availableWidth = 10.0 * image.Width * (1 - 2 * Margin);
        double availableHeight = image.Height * (1 - 2 * Margin);
        int low = paragraphs.SelectMany(p => p).Select(WidthOf).DefaultIfEmpty(1).Max();
        int high = WidthOf(text.ReplaceLineEndings(" "));
        if (high == 0)
        {
            return;
        }

        int Wrap(int limit, List<Line>? lines = null)
        {
            int count = 0;
            foreach (string[] words in paragraphs)
            {
                int start = 0, width = 0;
                for (int i = 0; i < words.Length; i++)
                {
                    int next = WidthOf(words[i]);
                    if (width > 0 && width + space + next > limit)
                    {
                        lines?.Add(new(string.Join(' ', words, start, i - start), width));
                        count++;
                        start = i;
                        width = 0;
                    }

                    width += (width == 0 ? 0 : space) + next;
                }

                lines?.Add(new(string.Join(' ', words, start, words.Length - start), width));
                count++;
            }

            return count;
        }

        double HeightScale(int limit) => availableHeight / (LineHeight * Wrap(limit));
        double Scale(int limit) => Math.Min(availableWidth / limit, HeightScale(limit));

        // Height permits larger letters as the line budget widens. Width permits smaller ones.
        int minimum = low;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (HeightScale(mid) < availableWidth / mid)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        int budget = low > minimum && Scale(low - 1) > Scale(low) ? low - 1 : low;
        double preferred = Math.Max(MinimumCapHeight, CapFraction * Math.Min(image.Width, image.Height));
        double scale = Math.Min(Scale(budget), preferred / 10);
        if (10 * scale < MinimumCapHeight)
        {
            return;
        }

        List<Line> lines = [];
        Wrap((int)Math.Min(int.MaxValue, Math.Floor(availableWidth / scale + 1e-8)), lines);
        double top = (image.Height - lines.Count * LineHeight * scale) / 2;
        foreach (Line line in lines)
        {
            double left = (image.Width - line.Width * scale / 10) / 2;
            char previous = default;
            foreach (char c in line.Text)
            {
                Glyph glyph = Glyph.Alphabet[c];
                left += Glyph.Kern(previous, c) * scale / 10;
                DrawGlyph(image, glyph, left + glyph.Origin * scale, top + 5.5 * scale, scale, token);
                left += glyph.Advance * scale / 10;
                previous = c;
            }

            top += LineHeight * scale;
        }
    }

    private static void DrawGlyph(PlanarImage image, Glyph glyph, double left, double top, double scale, CancellationToken token)
    {
        foreach (Band part in glyph.Bands)
        {
            Band band = part.Place(left, top, scale);
            int start = Math.Max(0, (int)Math.Min(band.Left, band.LeftEnd));
            int end = Math.Min(image.Width, (int)Math.Ceiling(Math.Max(band.Right, band.RightEnd)));
            for (int y = Math.Max(0, (int)band.Top); y < band.Bottom && y < image.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                Span<byte> high = image.ColorPlanes[0].Row(y);
                Span<byte> middle = image.ColorPlanes[1].Row(y);
                Span<byte> low = image.ColorPlanes[2].Row(y);
                for (int x = start; x < end; x++)
                {
                    int value = (high[x] << 16) | (middle[x] << 8) | low[x];
                    value = Math.Clamp(value + (int)(band.Area(x, y) * Full + .5), 0, Full);
                    high[x] = (byte)(value >> 16);
                    middle[x] = (byte)(value >> 8);
                    low[x] = (byte)value;
                }
            }
        }
    }

    // Borrow the three cleared colour planes for 24-bit area sums until compositing.
    private const int Full = 0xffffff;

    private static void Composite(PlanarImage image, Rgba ink, Rgba paper, CancellationToken token)
    {
        for (int y = 0; y < image.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            Span<byte> red = image.ColorPlanes[0].Row(y);
            Span<byte> green = image.ColorPlanes[1].Row(y);
            Span<byte> blue = image.ColorPlanes[2].Row(y);
            for (int x = 0; x < image.Width; x++)
            {
                if ((x & 4095) == 0)
                {
                    token.ThrowIfCancellationRequested();
                }

                int value = (red[x] << 16) | (green[x] << 8) | blue[x];
                double weight = ink.A * ((double)value / Full);
                double under = paper.A * (1 - weight / 255);
                double alpha = weight + under;
                byte Blend(byte a, byte b) => weight == 0 ? b : (byte)((a * weight + b * under) / alpha + .5);
                red[x] = Blend(ink.R, paper.R);
                green[x] = Blend(ink.G, paper.G);
                blue[x] = Blend(ink.B, paper.B);
                if (image.Alpha is { } opacity)
                {
                    opacity.Row(y)[x] = (byte)(alpha + .5);
                }
            }
        }
    }
}
