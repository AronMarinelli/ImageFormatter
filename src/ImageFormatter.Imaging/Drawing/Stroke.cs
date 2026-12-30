namespace ImageFormatter.Imaging.Drawing;

internal sealed class Stroke(double x, double y)
{
    private readonly List<(double X, double Y)> _points = [(x, y)];

    internal Stroke To(double u, double v)
    {
        _points.Add((u, v));
        return this;
    }

    internal Stroke Curve(double a, double b, double c, double d, double u, double v)
    {
        var (startX, startY) = _points[^1];
        const int steps = 32;
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            double s = 1 - t;
            double Coordinate(double p, double q, double r, double end) =>
                s * s * s * p + 3 * s * t * (s * q + t * r) + t * t * t * end;
            To(Coordinate(startX, a, c, u), Coordinate(startY, b, d, v));
        }

        return this;
    }

    internal Stroke Transform(double sx, double sy, double dx, double dy)
    {
        var first = _points[0];
        Stroke result = new(first.X * sx + dx, first.Y * sy + dy);
        for (int i = 1; i < _points.Count; i++)
        {
            var p = _points[i];
            result.To(p.X * sx + dx, p.Y * sy + dy);
        }

        return result;
    }

    private readonly record struct Edge(double X, double Y, double End, double Slope, int Wind)
    {
        internal double At(double level) => X + (level - Y) * Slope;
    }

    private void AddEdges(List<Edge> edges)
    {
        var previous = _points[^1];
        double area = 0;
        foreach (var p in _points)
        {
            area += previous.X * p.Y - p.X * previous.Y;
            previous = p;
        }

        int sign = area < 0 ? -1 : 1;
        foreach (var p in _points)
        {
            if (previous.Y != p.Y)
            {
                double slope = (p.X - previous.X) / (p.Y - previous.Y);
                edges.Add(previous.Y < p.Y
                    ? new(previous.X, previous.Y, p.Y, slope, sign)
                    : new(p.X, p.Y, previous.Y, slope, -sign));
            }

            previous = p;
        }
    }

    internal static Band[] Union(Stroke[] strokes)
    {
        List<Edge> edges = [];
        foreach (Stroke stroke in strokes)
        {
            stroke.AddEdges(edges);
        }

        SortedSet<double> levels = [];
        for (int i = 0; i < edges.Count; i++)
        {
            Edge a = edges[i];
            levels.Add(a.Y);
            levels.Add(a.End);
            for (int j = 0; j < i; j++)
            {
                Edge b = edges[j];
                double start = Math.Max(a.Y, b.Y), end = Math.Min(a.End, b.End);
                if (start < end && a.Slope != b.Slope)
                {
                    double cross = start + (b.At(start) - a.At(start)) / (a.Slope - b.Slope);
                    if (cross > start && cross < end)
                    {
                        levels.Add(cross);
                    }
                }
            }
        }

        // Between consecutive vertices and crossings, the left-to-right edge order is fixed.
        List<Band> bands = [];
        List<Edge> active = [];
        double top = levels.Min;
        foreach (double bottom in levels)
        {
            double mid = (top + bottom) / 2;
            if (bottom - top > 1e-10)
            {
                active.Clear();
                foreach (Edge edge in edges)
                {
                    if (edge.Y < mid && mid < edge.End)
                    {
                        active.Add(edge);
                    }
                }

                active.Sort((a, b) => a.At(mid).CompareTo(b.At(mid)));
                int wind = 0;
                Edge left = default;
                foreach (Edge edge in active)
                {
                    if (wind == 0)
                    {
                        left = edge;
                    }

                    wind += edge.Wind;
                    if (wind == 0 && edge.At(mid) > left.At(mid))
                    {
                        bands.Add(new(top, bottom, left.At(top), left.At(bottom), edge.At(top), edge.At(bottom)));
                    }
                }
            }

            top = bottom;
        }

        return [.. bands];
    }
}

internal readonly record struct Band(double Top, double Bottom, double Left, double LeftEnd, double Right, double RightEnd)
{
    internal Band Place(double x, double y, double scale) => new(
        y + Top * scale, y + Bottom * scale, x + Left * scale, x + LeftEnd * scale, x + Right * scale, x + RightEnd * scale);

    internal double Area(int x, int y)
    {
        double start = Math.Max(y, Top), end = Math.Min(y + 1, Bottom);
        if (start >= end)
        {
            return 0;
        }

        double a = (start - Top) / (Bottom - Top), b = (end - Top) / (Bottom - Top);
        return (end - start) * (Integral(Right - x, RightEnd - Right, a, b) - Integral(Left - x, LeftEnd - Left, a, b));
    }

    // Mean width to the left of a straight edge, clipped to one pixel.
    private static double Integral(double offset, double slope, double a, double b)
    {
        double u = offset + a * slope, v = offset + b * slope;
        double low = Math.Min(u, v), high = Math.Max(u, v);
        if (low >= 1 || high <= 0 || low == high)
        {
            return Math.Clamp(low, 0, 1);
        }

        double l = Math.Max(0, low), h = Math.Min(1, high);
        return ((h - l) * (h + l) / 2 + Math.Max(0, high - 1)) / (high - low);
    }
}
