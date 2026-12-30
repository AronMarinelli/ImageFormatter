namespace ImageFormatter.Imaging.Drawing;

internal sealed class Glyph
{
    internal static readonly Dictionary<char, Glyph> Alphabet = Create();
    internal Band[] Bands { get; }
    internal double Origin { get; private set; }
    internal int Advance { get; private set; }
    private readonly Stroke[] _strokes;
    private readonly double _width;

    private Glyph(double width, params Stroke[] strokes)
    {
        _width = width;
        _strokes = strokes;
        Bands = Stroke.Union(strokes);
    }

    private const string NarrowLeft = "ACGOQSTVWXYZ";
    private const string NarrowRight = "ABCDFGLOPQRSTVWXYZ";

    private void Space(char letter)
    {
        if (Bands.Length == 0)
        {
            Advance = 35;
            return;
        }

        double min = Bands.Min(b => Math.Min(b.Left, b.LeftEnd));
        double max = Bands.Max(b => Math.Max(b.Right, b.RightEnd));
        double left = Bearing(letter, NarrowLeft, "acdefgoqs023689");
        double right = Bearing(letter, NarrowRight, "bcefoprs0235689");
        Origin = left - min;
        Advance = (int)Math.Round((max + Origin + right) * 10);
    }

    private static double Bearing(char letter, string capitals, string curves)
    {
        if (capitals.Contains(letter))
        {
            return .62;
        }

        return "vwyx".Contains(letter) ? .22 : curves.Contains(letter) ? .58 : .87;
    }

    internal static int Kern(char left, char right) => (left, right) switch
    {
        ('A' or 'L', 'T' or 'V' or 'W' or 'Y') or ('T' or 'V' or 'W' or 'Y', 'A') => -14,
        ('V' or 'W' or 'Y' or 'T', 'o' or 'a' or 'e' or 'u') => -10,
        ('F', 'o' or 'e' or 'a') => -8,
        ('A', 'f') => -7,
        ('r', 't') => -4,
        ('f', 'o') => -3,
        _ when NarrowRight.Contains(left) && NarrowLeft.Contains(right) => 3,
        _ => 0,
    };

    private static Stroke P(double x, double y) => new(x, y);
    private static Stroke Box(double x, double y, double w, double h) => P(x, y).To(x + w, y).To(x + w, y + h).To(x, y + h);
    private static Stroke Stem(double x, double y = 0, double bottom = 10) => Box(x, y, 1.4, bottom - y);
    private static Stroke Dot(double x, double y) => Box(x - .72, y - .72, 1.44, 1.44);

    internal static Stroke L(double x, double y, double u, double v)
    {
        double dx = u - x, dy = v - y;
        double factor = .66 / Math.Sqrt(dx * dx + dy * dy);
        double a = dy * factor, b = dx * factor;
        if (dx == 0 || dy == 0)
        {
            return dx == 0 ? Box(x - .7, Math.Min(y, v), 1.4, Math.Abs(dy))
                : Box(Math.Min(x, u), y - .61, Math.Abs(dx), 1.22);
        }

        return P(x - a, y + b).To(x + a, y - b).To(u + a, v - b).To(u - a, v + b);
    }

    private static Stroke Ring(double x, double y, double r) => Arc(x, y, r, 0, 4);
    private static Stroke Top(double x, double y, double r) => Arc(x, y, r, 2, 2);
    private static Stroke Bottom(double x, double y, double r) => Arc(x, y, r, 0, 2);
    private static Stroke Left(double x, double y, double r) => Arc(x, y, r, 1, 2);
    private static Stroke Right(double x, double y, double r) => Arc(x, y, r, 3, 2);

    internal static Stroke Arc(double x, double y, double r, int start, int count)
    {
        (int X, int Y)[] directions = [(1, 0), (0, 1), (-1, 0), (0, -1)];
        Stroke? path = null;
        for (int pass = 0; pass <= 1; pass++)
        {
            double radius = r + (pass == 0 ? .62 : -.62);
            int step = pass == 0 ? 1 : -1;
            int index = pass == 0 ? start : start + count;
            var p = directions[index % 4];
            double a = x + radius * p.X, b = y + radius * p.Y;
            path = path?.To(a, b) ?? P(a, b);
            for (int i = 0; i < count; i++)
            {
                index += step;
                var q = directions[index % 4];
                double u = x + radius * q.X, v = y + radius * q.Y;
                double k = radius * .552285;
                path.Curve(a + q.X * k, b + q.Y * k, u + p.X * k, v + p.Y * k, u, v);
                p = q;
                a = u;
                b = v;
            }
        }

        return path!;
    }

    private static Stroke Oval(double w, double top, double bottom, double side = 1.4, double cap = 1.22)
    {
        double mid = (top + bottom) / 2, h = (bottom - top) / 2, x = w / 2;
        double a = x * .64, b = h * .65, c = (x - side) * .64, d = (h - cap) * .65;
        return P(x, top).Curve(x + a, top, w, mid - b, w, mid)
            .Curve(w, mid + b, x + a, bottom, x, bottom)
            .Curve(x - a, bottom, 0, mid + b, 0, mid)
            .Curve(0, mid - b, x - a, top, x, top).To(x, top + cap)
            .Curve(x - c, top + cap, side, mid - d, side, mid)
            .Curve(side, mid + d, x - c, bottom - cap, x, bottom - cap)
            .Curve(x + c, bottom - cap, w - side, mid + d, w - side, mid)
            .Curve(w - side, mid - d, x + c, top + cap, x, top + cap);
    }

    private static Dictionary<char, Glyph> Create()
    {
        Stroke stem = Stem(0), bar = L(0, 5, 6, 5);
        Stroke bowl = Oval(6.6, 2.65, 10.15);
        Stroke attached = P(1.1, 4.4).Curve(1.7, 3.2, 2.5, 2.65, 3.7, 2.65)
            .Curve(5.6, 2.65, 6.65, 4, 6.65, 6.35).Curve(6.65, 8.8, 5.55, 10.15, 3.65, 10.15)
            .Curve(2.4, 10.15, 1.6, 9.55, 1.1, 8.5).To(1.1, 7)
            .Curve(1.7, 8.6, 2.4, 9, 3.4, 9).Curve(4.65, 9, 5.25, 8, 5.25, 6.35)
            .Curve(5.25, 4.7, 4.6, 3.8, 3.4, 3.8).Curve(2.4, 3.8, 1.7, 4.3, 1.1, 5.8);
        Stroke reversed = attached.Transform(-1, 1, 6.65, 0);
        Stroke arch = P(1.15, 4.4).Curve(1.8, 3.2, 2.6, 2.65, 3.85, 2.65)
            .Curve(5.45, 2.65, 6.1, 3.6, 6.1, 5.3).To(6.1, 10).To(4.7, 10).To(4.7, 5.5)
            .Curve(4.7, 4.35, 4.3, 3.85, 3.3, 3.85).Curve(2.4, 3.85, 1.65, 4.55, 1.15, 5.7);
        Stroke open = P(8.05, 2.85).To(6.65, 2.85).Curve(6.35, 1.65, 5.5, 1.08, 4.35, 1.08)
            .Curve(2.4, 1.08, 1.46, 2.6, 1.46, 5).Curve(1.46, 7.4, 2.4, 8.92, 4.35, 8.92)
            .Curve(5.65, 8.92, 6.4, 8.2, 6.7, 7.05).To(8.1, 7.05)
            .Curve(7.7, 9.1, 6.4, 10.15, 4.3, 10.15).Curve(1.5, 10.15, 0, 8.2, 0, 5)
            .Curve(0, 1.8, 1.5, -.15, 4.3, -.15).Curve(6.35, -.15, 7.7, .85, 8.05, 2.85);
        Stroke loop = P(1, 0).To(4, 0).Curve(6.1, 0, 7.15, 1.15, 7.15, 3)
            .Curve(7.15, 4.9, 6.05, 6, 4, 6).To(1, 6).To(1, 4.8).To(3.9, 4.8)
            .Curve(5.1, 4.8, 5.7, 4.2, 5.7, 3).Curve(5.7, 1.8, 5.1, 1.2, 3.9, 1.2).To(1, 1.2);
        Stroke snake = P(6.95, 2.7).To(5.55, 2.7).Curve(5.42, 1.54, 4.68, 1.04, 3.48, 1.04)
            .Curve(2.3, 1.04, 1.62, 1.56, 1.62, 2.49).Curve(1.62, 4.95, 7.18, 3.25, 7.18, 7.27)
            .Curve(7.18, 9.06, 5.84, 10.15, 3.65, 10.15).Curve(1.4, 10.15, .12, 9.15, 0, 7.08)
            .To(1.43, 7.08).Curve(1.58, 8.42, 2.38, 8.96, 3.67, 8.96)
            .Curve(4.99, 8.96, 5.73, 8.39, 5.73, 7.38).Curve(5.73, 4.79, .2, 6.58, .2, 2.58)
            .Curve(.2, .92, 1.48, -.15, 3.5, -.15).Curve(5.53, -.15, 6.84, .85, 6.95, 2.7);
        Stroke oval = Oval(8.75, -.15, 10.15);
        Stroke leg = P(3.3, 5.5).To(4.9, 5.5).To(7.6, 10).To(5.94, 10);
        Stroke vee = P(0, 2.8).To(1.5, 2.8).To(3.35, 8.48).To(5.22, 2.8).To(6.68, 2.8).To(4.05, 10).To(2.6, 10);
        Stroke six = P(6.7, 2.45).To(5.35, 2.45).Curve(5.1, 1.48, 4.6, 1, 3.64, 1)
            .Curve(2.12, 1, 1.42, 2.53, 1.36, 4.92).Curve(2, 4.1, 2.8, 3.74, 3.83, 3.74)
            .Curve(5.68, 3.74, 6.85, 4.97, 6.85, 6.87).To(5.46, 6.87)
            .Curve(5.46, 5.59, 4.79, 4.88, 3.52, 4.88).Curve(2.33, 4.88, 1.49, 5.64, 1.49, 6.83)
            .Curve(1.49, 8.13, 2.26, 8.99, 3.54, 8.99).Curve(4.79, 8.99, 5.46, 8.14, 5.46, 6.87)
            .To(6.85, 6.87).Curve(6.85, 8.82, 5.57, 10.15, 3.52, 10.15)
            .Curve(1.11, 10.15, 0, 8.47, 0, 5.37).Curve(0, 1.75, 1.24, -.15, 3.69, -.15)
            .Curve(5.34, -.15, 6.39, .75, 6.7, 2.45);
        Stroke brace = P(4, -1).To(4, .14).Curve(2.75, .14, 2.64, .58, 2.64, 1.52).To(2.64, 3.19)
            .Curve(2.64, 4.28, 2.24, 4.98, 1.48, 5.24).Curve(2.24, 5.51, 2.64, 6.21, 2.64, 7.3)
            .To(2.64, 8.98).Curve(2.64, 9.92, 2.75, 10.36, 4, 10.36).To(4, 11.5)
            .Curve(1.94, 11.5, 1.31, 10.77, 1.31, 9).To(1.31, 7.35).Curve(1.31, 6.22, 1.03, 5.82, 0, 5.82)
            .To(0, 4.67).Curve(1.03, 4.67, 1.31, 4.27, 1.31, 3.14).To(1.31, 1.5).Curve(1.31, -.27, 1.94, -1, 4, -1);
        Stroke smallS = P(5.72, 4.82).To(4.41, 4.82).Curve(4.31, 4.09, 3.81, 3.72, 2.92, 3.72)
            .Curve(2.07, 3.72, 1.57, 4.07, 1.57, 4.64).Curve(1.57, 6.27, 5.89, 5.03, 5.89, 7.92)
            .Curve(5.89, 9.32, 4.72, 10.15, 2.99, 10.15).Curve(1.2, 10.15, .12, 9.34, 0, 7.79)
            .To(1.36, 7.79).Curve(1.45, 8.67, 2.06, 9.06, 3.01, 9.06).Curve(3.96, 9.06, 4.51, 8.71, 4.51, 8.03)
            .Curve(4.51, 6.37, .21, 7.56, .21, 4.78).Curve(.21, 3.51, 1.28, 2.65, 2.95, 2.65)
            .Curve(4.65, 2.65, 5.62, 3.49, 5.72, 4.82);
        var set = new Dictionary<char, Glyph>
        {
            [' '] = new(1),
            ['\u00a0'] = new(1),
            ['A'] = new(9, P(0, 10).To(3.65, 0).To(5.25, 0).To(8.9, 10).To(7.38, 10).To(4.44, 1.55).To(1.48, 10), Box(2.1, 6.05, 4.7, 1.18)),
            ['B'] = new(7, stem, loop.Transform(.94, .88, 0, 0), loop.Transform(1, .98, 0, 4.12)),
            ['C'] = new(8, open),
            ['D'] = new(8, stem, P(1, 0).To(3.55, 0).Curve(6.6, 0, 8.1, 1.7, 8.1, 5)
                .Curve(8.1, 8.3, 6.6, 10, 3.55, 10).To(1, 10).To(1, 8.78).To(3.48, 8.78)
                .Curve(5.6, 8.78, 6.64, 7.6, 6.64, 5).Curve(6.64, 2.4, 5.6, 1.22, 3.48, 1.22).To(1, 1.22)),
            ['E'] = new(6, stem, Box(0, 0, 6.35, 1.22), Box(0, 4.25, 5.8, 1.2), Box(0, 8.78, 6.5, 1.22)),
            ['F'] = new(6, stem, Box(0, 0, 6.25, 1.22), Box(0, 4.5, 5.6, 1.2)),
            ['G'] = new(8, open, Box(4.55, 4.85, 3.55, 1.16), Box(6.7, 5, 1.4, 3.1)),
            ['H'] = new(8, stem, Stem(6.25), Box(0, 4.3, 7, 1.22)),
            ['I'] = new(1.4, stem),
            ['J'] = new(6, P(4.45, 0).To(5.85, 0).To(5.85, 7).Curve(5.85, 9.1, 4.8, 10.15, 2.9, 10.15)
                .Curve(1, 10.15, 0, 9, 0, 7.12).To(1.36, 7.12).Curve(1.36, 8.35, 1.9, 8.95, 2.9, 8.95)
                .Curve(3.98, 8.95, 4.45, 8.34, 4.45, 7)),
            ['K'] = new(8, stem, P(1, 5.2).To(5.9, 0).To(7.7, 0).To(1, 7), P(3, 4.7).To(4, 3.7).To(8, 10).To(6.35, 10)),
            ['L'] = new(6, stem, Box(0, 8.78, 6.1, 1.22)),
            ['M'] = new(10, stem, Stem(8.3), P(1, 0).To(2.05, 0).To(4.85, 7.85).To(7.65, 0).To(8.7, 0).To(8.7, 1.9).To(5.46, 10).To(4.24, 10).To(1, 1.9)),
            ['N'] = new(8, stem, Stem(6.4), P(0, 0).To(1.52, 0).To(7.8, 10).To(6.28, 10)),
            ['O'] = new(8.75, oval),
            ['P'] = new(7, stem, loop),
            ['Q'] = new(9, oval, P(4.5, 7.22).To(6, 7.22).To(9, 11).To(7.45, 11)),
            ['R'] = new(7, stem, loop, leg),
            ['S'] = new(7, snake),
            ['T'] = new(8, Box(0, 0, 7.85, 1.22), Stem(3.225)),
            ['U'] = new(8, P(0, 0).To(1.4, 0).To(1.4, 6.35).Curve(1.4, 8.14, 2.2, 8.93, 3.8, 8.93)
                .Curve(5.4, 8.93, 6.2, 8.14, 6.2, 6.35).To(6.2, 0).To(7.6, 0).To(7.6, 6.4)
                .Curve(7.6, 8.86, 6.3, 10.15, 3.8, 10.15).Curve(1.3, 10.15, 0, 8.86, 0, 6.4)),
            ['V'] = new(9, P(0, 0).To(1.52, 0).To(4.36, 8.37).To(7.18, 0).To(8.7, 0).To(5.12, 10).To(3.58, 10)),
            ['W'] = new(12, P(0, 0).To(1.5, 0).To(3.4, 8.1).To(5.56, 0).To(6.94, 0).To(9.1, 8.1).To(11, 0).To(12.5, 0)
                .To(9.9, 10).To(8.36, 10).To(6.25, 2.19).To(4.14, 10).To(2.6, 10)),
            ['X'] = new(8, P(0, 0).To(1.66, 0).To(8.2, 10).To(6.54, 10), P(0, 10).To(6.54, 0).To(8.2, 0).To(1.66, 10)),
            ['Y'] = new(8, P(0, 0).To(1.64, 0).To(4.25, 4.68).To(6.9, 0).To(8.5, 0).To(4.95, 6.02).To(4.95, 10).To(3.55, 10).To(3.55, 6.02)),
            ['Z'] = new(7, P(0, 0).To(7.2, 0).To(7.2, 1.08).To(1.65, 8.8).To(7.3, 8.8).To(7.3, 10).To(0, 10).To(0, 8.85).To(5.5, 1.2).To(0, 1.2)),
            ['a'] = new(6, P(.35, 4.92).Curve(.44, 3.45, 1.58, 2.65, 3.36, 2.65).Curve(5.22, 2.65, 6, 3.49, 6, 5.16)
                .To(6, 8.34).To(6.14, 10).To(4.84, 10).To(4.71, 9.1).Curve(4.12, 9.8, 3.34, 10.15, 2.36, 10.15)
                .Curve(.88, 10.15, 0, 9.34, 0, 8.03).Curve(0, 6.34, 1.38, 5.6, 3.78, 5.6).To(4.64, 5.6)
                .To(4.64, 6.62).To(3.8, 6.62).Curve(2.17, 6.62, 1.4, 7, 1.4, 7.94).Curve(1.4, 8.67, 1.88, 9.05, 2.7, 9.05)
                .Curve(3.63, 9.05, 4.33, 8.52, 4.64, 7.83).To(4.64, 5.12).Curve(4.64, 4.17, 4.21, 3.72, 3.24, 3.72)
                .Curve(2.27, 3.72, 1.78, 4.16, 1.7, 4.92)),
            ['b'] = new(7, Stem(0, -.4), attached),
            ['c'] = new(6, P(6.23, 5.19).To(4.91, 5.19).Curve(4.76, 4.27, 4.19, 3.77, 3.26, 3.77)
                .Curve(2.05, 3.77, 1.38, 4.67, 1.38, 6.4).Curve(1.38, 8.13, 2.05, 9.03, 3.26, 9.03)
                .Curve(4.19, 9.03, 4.76, 8.53, 4.91, 7.61).To(6.23, 7.61).Curve(6, 9.2, 5, 10.15, 3.26, 10.15)
                .Curve(1.15, 10.15, 0, 8.75, 0, 6.4).Curve(0, 4.05, 1.15, 2.65, 3.26, 2.65)
                .Curve(5, 2.65, 6, 3.6, 6.23, 5.19)),
            ['d'] = new(7, Stem(5.25, -.4), reversed),
            ['e'] = new(6, P(6.35, 7.94).Curve(6.04, 9.4, 4.92, 10.15, 3.32, 10.15).Curve(1.23, 10.15, 0, 8.75, 0, 6.44)
                .Curve(0, 4, 1.26, 2.65, 3.31, 2.65).Curve(5.42, 2.65, 6.47, 4.09, 6.47, 6.52).To(6.47, 6.89)
                .To(1.37, 6.89).To(1.37, 5.84).To(5.1, 5.84).Curve(5.02, 4.5, 4.41, 3.75, 3.27, 3.75)
                .Curve(2.12, 3.75, 1.36, 4.62, 1.36, 6.44).Curve(1.36, 8.14, 2.03, 9.04, 3.36, 9.04)
                .Curve(4.22, 9.04, 4.81, 8.71, 5.02, 7.94)),
            ['f'] = new(4, Box(0, 2.8, 4.1, 1.1), P(1.25, 10).To(1.25, 1.96).Curve(1.25, .35, 2, -.4, 3.55, -.4)
                .To(4.38, -.4).To(4.38, .73).To(3.73, .73).Curve(2.94, .73, 2.65, 1.07, 2.65, 1.96).To(2.65, 10)),
            ['g'] = new(7, reversed, P(5.25, 2.8).To(6.65, 2.8).To(6.65, 9.73).Curve(6.65, 12, 5.52, 13.1, 3.31, 13.1)
                .Curve(1.5, 13.1, .48, 12.35, .29, 10.97).To(1.64, 10.97).Curve(1.85, 11.68, 2.36, 11.98, 3.36, 11.98)
                .Curve(4.62, 11.98, 5.25, 11.27, 5.25, 9.73)),
            ['h'] = new(6, Stem(0, -.4), arch),
            ['i'] = new(1.4, Stem(0, 2.8), Dot(.7, .66)),
            ['j'] = new(3, Dot(2.27, .66), P(1.57, 2.8).To(2.97, 2.8).To(2.97, 10.68).Curve(2.97, 12.25, 2.27, 13, .7, 13)
                .To(0, 13).To(0, 11.86).To(.52, 11.86).Curve(1.26, 11.86, 1.57, 11.5, 1.57, 10.68)),
            ['k'] = new(6, Stem(0, -.4), P(1, 6.3).To(4.5, 2.8).To(6.27, 2.8).To(1, 7.94), P(2.36, 5.98).To(3.34, 5.1).To(6.52, 10).To(4.85, 10)),
            ['l'] = new(1.4, Stem(0, -.4)),
            ['m'] = new(11, Stem(0, 2.8), arch, arch.Transform(1, 1, 4.7, 0)),
            ['n'] = new(6, Stem(0, 2.8), arch),
            ['o'] = new(6.6, bowl),
            ['p'] = new(7, Stem(0, 2.8, 13), attached),
            ['q'] = new(7, Stem(5.25, 2.8, 13), reversed),
            ['r'] = new(4, Stem(0, 2.8), P(1.13, 4.7).Curve(1.66, 3.29, 2.52, 2.65, 3.71, 2.65)
                .To(4.03, 2.65).To(4.03, 4.03).To(3.5, 4.03).Curve(2.26, 4.03, 1.66, 4.84, 1.13, 6.31)),
            ['s'] = new(6, smallS),
            ['t'] = new(4, Box(0, 2.8, 4.06, 1.1), P(1.22, .89).To(2.62, .89).To(2.62, 7.94)
                .Curve(2.62, 8.69, 2.91, 8.93, 3.62, 8.93).To(4.1, 8.93).To(4.1, 10).To(3.14, 10.06)
                .Curve(1.78, 10.06, 1.22, 9.45, 1.22, 8.07)),
            ['u'] = new(6, Stem(4.7, 2.8), arch.Transform(-1, -1, 6.1, 12.8)),
            ['v'] = new(7, vee),
            ['w'] = new(10, P(0, 2.8).To(1.41, 2.8).To(2.84, 8.27).To(4.45, 2.8).To(5.72, 2.8).To(7.32, 8.27).To(8.76, 2.8)
                .To(10.17, 2.8).To(8.02, 10).To(6.65, 10).To(5.08, 4.78).To(3.52, 10).To(2.15, 10)),
            ['x'] = new(7, P(0, 2.8).To(1.6, 2.8).To(6.6, 10).To(5, 10), P(0, 10).To(5, 2.8).To(6.6, 2.8).To(1.6, 10)),
            ['y'] = new(7, vee, P(2.82, 9.5).To(4.23, 9.5).To(3.57, 11.17).Curve(3.01, 12.63, 2.54, 13, 1.14, 13)
                .To(.52, 13).To(.52, 11.85).To(.91, 11.85).Curve(1.76, 11.85, 2.03, 11.63, 2.36, 10.76)),
            ['z'] = new(6, P(0, 2.8).To(5.85, 2.8).To(5.85, 3.8).To(1.62, 8.9).To(5.92, 8.9).To(5.92, 10).To(0, 10).To(0, 9).To(4.2, 3.9).To(0, 3.9)),
            ['0'] = new(6.8, Oval(6.8, -.15, 10.15)),
            ['1'] = new(5, P(0, 1.82).To(2.9, 0).To(4, 0).To(4, 10).To(2.6, 10).To(2.6, 1.68).To(.64, 2.9), Box(.4, 8.84, 5.75, 1.16)),
            ['2'] = new(7, P(.05, 2.94).Curve(.14, .97, 1.38, -.15, 3.41, -.15).Curve(5.44, -.15, 6.61, .91, 6.61, 2.69)
                .Curve(6.61, 4.33, 5.67, 5.17, 4.19, 6.57).To(1.75, 8.8).To(6.79, 8.8).To(6.79, 10).To(0, 10).To(0, 8.91)
                .To(3.35, 5.72).Curve(4.7, 4.45, 5.21, 3.8, 5.21, 2.77).Curve(5.21, 1.58, 4.57, 1.01, 3.35, 1.01)
                .Curve(2.19, 1.01, 1.52, 1.69, 1.42, 2.94)),
            ['3'] = new(7, P(.16, 2.62).Curve(.32, .91, 1.53, -.15, 3.43, -.15).Curve(5.33, -.15, 6.51, .87, 6.51, 2.52)
                .Curve(6.51, 3.61, 5.96, 4.4, 4.91, 4.77).Curve(6.14, 5.08, 6.84, 5.94, 6.84, 7.21)
                .Curve(6.84, 9.02, 5.44, 10.15, 3.39, 10.15).Curve(1.33, 10.15, .12, 9.1, 0, 7.3)
                .To(1.38, 7.3).Curve(1.5, 8.42, 2.2, 8.99, 3.42, 8.99).Curve(4.74, 8.99, 5.43, 8.35, 5.43, 7.15)
                .Curve(5.43, 6, 4.67, 5.41, 3.25, 5.41).To(2.28, 5.41).To(2.28, 4.27).To(3.27, 4.27)
                .Curve(4.42, 4.27, 5.14, 3.69, 5.14, 2.61).Curve(5.14, 1.59, 4.55, 1.01, 3.38, 1.01)
                .Curve(2.34, 1.01, 1.65, 1.52, 1.53, 2.62)),
            ['4'] = new(7, P(0, 6.52).To(4.51, 0).To(5.91, 0).To(5.91, 10).To(4.56, 10).To(4.56, 1.99).To(1.4, 6.58)
                .To(7.25, 6.58).To(7.25, 7.74).To(0, 7.74)),
            ['5'] = new(7, P(.76, 0).To(6.34, 0).To(6.34, 1.2).To(1.95, 1.2).To(1.68, 4.11)
                .Curve(2.26, 3.71, 2.88, 3.51, 3.66, 3.51).Curve(5.6, 3.51, 6.79, 4.77, 6.79, 6.77)
                .Curve(6.79, 8.82, 5.47, 10.15, 3.38, 10.15).Curve(1.41, 10.15, .18, 9.14, 0, 7.36)
                .To(1.37, 7.36).Curve(1.53, 8.43, 2.2, 8.99, 3.37, 8.99).Curve(4.65, 8.99, 5.38, 8.2, 5.38, 6.79)
                .Curve(5.38, 5.39, 4.65, 4.66, 3.36, 4.66).Curve(2.53, 4.66, 1.91, 4.95, 1.46, 5.53).To(.27, 5.3)),
            ['6'] = new(7, six),
            ['7'] = new(7, P(0, 0).To(6.78, 0).To(6.78, 1.1).To(2.82, 10).To(1.3, 10).To(5.35, 1.22).To(0, 1.22)),
            ['8'] = new(7, Oval(6.9, 4.28, 10.15, 1.38, 1.14), Oval(6.25, -.15, 5.34, 1.36, 1.13).Transform(1, 1, .325, 0)),
            ['9'] = new(7, six.Transform(-1, -1, 6.85, 10)),
            ['!'] = new(0, L(0, 0, 0, 7), Dot(0, 10)),
            ['"'] = new(3, L(0, 0, 0, 3), L(3, 0, 3, 3)),
            ['#'] = new(8, L(3, 0, 1, 10), L(7, 0, 5, 10), L(1, 3, 8, 3), L(0, 7, 7, 7)),
            ['%'] = new(9, Ring(2, 2, 2), Ring(7, 8, 2), L(1, 10, 8, 0)),
            ['&'] = new(8, Ring(3, 2, 2), Left(3, 7, 3), L(3, 10, 8, 5), L(1.5, 3.3, 8, 10)),
            ['\''] = new(0, L(0, 0, 0, 3)),
            ['('] = new(3, Arc(3, 3, 3, 2, 1), L(0, 3, 0, 8), Arc(3, 8, 3, 1, 1)),
            [')'] = new(3, Arc(0, 3, 3, 3, 1), L(3, 3, 3, 8), Arc(0, 8, 3, 0, 1)),
            ['*'] = new(6, L(3, 0, 3, 6), L(0, 1.5, 6, 4.5), L(0, 4.5, 6, 1.5)),
            ['+'] = new(6, bar, L(3, 2, 3, 8)),
            [','] = new(1, L(1, 10, 0, 12)),
            ['-'] = new(4, L(0, 6, 4, 6)),
            ['.'] = new(0, Dot(0, 10)),
            ['/'] = new(6, L(0, 11, 6, 0)),
            [':'] = new(0, Dot(0, 5), Dot(0, 10)),
            [';'] = new(1, Dot(1, 5), L(1, 10, 0, 12)),
            ['<'] = new(6, L(6, 2, 0, 5), L(0, 5, 6, 8)),
            ['='] = new(6, L(0, 4, 6, 4), L(0, 7, 6, 7)),
            ['>'] = new(6, L(0, 2, 6, 5), L(6, 5, 0, 8)),
            ['?'] = new(6, Top(3, 3, 3), L(6, 3, 3, 6), L(3, 6, 3, 7), Dot(3, 10)),
            ['@'] = new(11, Ring(5.5, 5.5, 2.5), Left(5.5, 5.5, 5.5), Top(5.5, 5.5, 5.5), L(8, 3, 8, 7), Bottom(9.5, 7, 1.5), L(11, 7, 11, 5.5), L(5.5, 11, 8, 11)),
            ['['] = new(3, Stem(0, -.6, 10.6), Box(0, -.6, 3.4, 1.17), Box(0, 9.43, 3.4, 1.17)),
            ['\\'] = new(6, L(0, 0, 6, 11)),
            [']'] = new(3, Stem(2, -.6, 10.6), Box(0, -.6, 3.4, 1.17), Box(0, 9.43, 3.4, 1.17)),
            ['^'] = new(6, L(0, 3, 3, 0), L(3, 0, 6, 3)),
            ['_'] = new(7, L(0, 12, 7, 12)),
            ['`'] = new(2, L(0, 0, 2, 2)),
            ['{'] = new(4, brace),
            ['|'] = new(0, L(0, -1, 0, 12)),
            ['}'] = new(4, brace.Transform(-1, 1, 4, 0)),
            ['~'] = new(6, Top(1.5, 5, 1.5), Bottom(4.5, 5, 1.5)),
            ['¡'] = new(0, Dot(0, 2), L(0, 5, 0, 12)),
            ['¢'] = new(5, Left(3, 6, 3), L(3, 3, 5, 3), L(3, 9, 5, 9), L(3, 1, 3, 11)),
            ['£'] = new(8, Top(4, 3, 3), L(1, 3, 1, 10), bar, L(0, 10, 8, 10)),
            ['¤'] = new(8, Ring(4, 5, 3), L(0, 1, 2, 3), L(6, 3, 8, 1), L(0, 9, 2, 7), L(6, 7, 8, 9)),
            ['¥'] = new(8, L(0, 0, 4, 5), L(8, 0, 4, 5), L(4, 5, 4, 10), L(1, 5, 7, 5), L(1, 8, 7, 8)),
            ['¦'] = new(0, L(0, -1, 0, 4), L(0, 7, 0, 12)),
            ['§'] = new(6, Ring(3, 5, 3), Top(3, 0, 2), L(1, 0, .3, 4), Bottom(3, 10, 2), L(5, 10, 5.7, 6)),
            ['¨'] = new(4, Dot(0, 1), Dot(4, 1)),
            ['©'] = new(12, Ring(6, 5, 6), Left(6, 5, 3), L(6, 2, 8, 2), L(6, 8, 8, 8)),
            ['ª'] = new(4, Ring(2, 2, 2), L(4, 0, 4, 4), L(0, 7, 4, 7)),
            ['«'] = new(7, L(3, 3, 0, 6), L(0, 6, 3, 9), L(7, 3, 4, 6), L(4, 6, 7, 9)),
            ['¬'] = new(7, L(0, 5, 7, 5), L(7, 5, 7, 8)),
            ['\u00ad'] = new(3, L(0, 6, 3, 6)),
            ['®'] = new(12, Ring(6, 5, 6), L(4, 2, 4, 8), L(4, 2, 6.5, 2), Right(6.5, 3.5, 1.5), L(4, 5, 6.5, 5), L(6, 5, 8, 8)),
            ['¯'] = new(5, L(0, 0, 5, 0)),
            ['°'] = new(4, Ring(2, 2, 2)),
            ['±'] = new(6, L(0, 4, 6, 4), L(3, 1, 3, 7), L(0, 10, 6, 10)),
            ['²'] = new(4, Top(2, 2, 2), L(4, 2, 0, 5), L(0, 5, 4, 5)),
            ['³'] = new(4, L(0, 0, 2.75, 0), Right(2.75, 1.25, 1.25), Right(2.75, 3.75, 1.25), L(1, 2.5, 2.75, 2.5), L(0, 5, 2.75, 5)),
            ['´'] = new(2, L(0, 2, 2, 0)),
            ['¶'] = new(7, Left(3, 3, 3), L(3, 0, 7, 0), L(3, 0, 3, 12), L(6, 0, 6, 12)),
            ['·'] = new(0, Dot(0, 6)),
            ['¸'] = new(2, Right(.5, 11.5, 1.5), L(0, 13, .5, 13)),
            ['¹'] = new(2, L(0, 1, 2, 0), L(2, 0, 2, 5)),
            ['º'] = new(4, Ring(2, 2, 2), L(0, 7, 4, 7)),
            ['»'] = new(7, L(0, 3, 3, 6), L(3, 6, 0, 9), L(4, 3, 7, 6), L(7, 6, 4, 9)),
            ['¿'] = new(6, Bottom(3, 9, 3), L(0, 9, 3, 6), L(3, 6, 3, 5), Dot(3, 2)),
            ['×'] = new(6, L(0, 2, 6, 8), L(0, 8, 6, 2)),
            ['÷'] = new(6, bar, Dot(3, 2), Dot(3, 8)),
            ['€'] = new(9, Left(6, 5, 5), L(6, 0, 9, 0), L(6, 10, 9, 10), L(0, 3.5, 6, 3.5), L(0, 6.5, 6, 6.5)),
            ['‘'] = new(1, L(0, 0, 1, 2.5)),
            ['’'] = new(1, L(1, 0, 0, 2.5)),
            ['‚'] = new(1, L(1, 9, 0, 11)),
            ['“'] = new(4, L(0, 0, 1, 2), L(3, 0, 4, 2)),
            ['”'] = new(4, L(1, 1, 0, 3), L(4, 1, 3, 3)),
            ['„'] = new(4, L(1, 9, 0, 11), L(4, 9, 3, 11)),
            ['‹'] = new(3, L(3, 3, 0, 6), L(0, 6, 3, 9)),
            ['›'] = new(3, L(0, 3, 3, 6), L(3, 6, 0, 9)),
            ['–'] = new(7, L(0, 6, 7, 6)),
            ['—'] = new(11, L(0, 6, 11, 6)),
            ['…'] = new(6, Dot(0, 10), Dot(3, 10), Dot(6, 10)),
        };

        Stroke[] Shift(char c, double x) => Array.ConvertAll(set[c]._strokes, s => s.Transform(1, 1, x, 0));
        set['Æ'] = new(12, [.. Shift('E', 5.6), P(0, 10).To(5.38, 0).To(6.72, 0).To(1.57, 10), Box(2.39, 6.05, 4, 1.18)]);
        set['æ'] = new(11, [.. set['a']._strokes, .. Shift('e', 4.8)]);
        set['Œ'] = new(13, [.. Shift('E', 6.5), .. Array.ConvertAll(set['D']._strokes, s => s.Transform(-.98, 1, 7.94, 0))]);
        set['œ'] = new(12, [bowl, .. Shift('e', 5.39)]);
        set['Ð'] = new(9, [.. set['D']._strokes, Box(-1.1, 4.35, 5.1, 1.19)]);
        set['ð'] = new(7, bowl, P(1.06, -.22).To(2.88, -.22).Curve(5.58, 1.46, 6.6, 3.15, 6.6, 6.42)
            .To(5.25, 6.42).Curve(5.25, 3.57, 4.13, 1.79, 1.06, -.22), L(2.05, 2.14, 5.32, -.19));
        set['Ø'] = new(9, oval, L(.31, 10, 8.44, 0));
        set['ø'] = new(7, bowl, L(.22, 10, 6.38, 2.8));
        set['Þ'] = new(7, stem, loop.Transform(1, 1, 0, 2));
        set['þ'] = new(7, Stem(0, -.4, 13), attached);
        set['µ'] = new(6, [.. set['u']._strokes, Stem(0, 6.5, 13)]);
        set['ß'] = new(7, P(0, 10).To(0, 2.68).Curve(0, .66, 1.08, -.4, 3.13, -.4)
            .Curve(4.95, -.4, 6.02, .62, 6.02, 2.19).Curve(6.02, 3.26, 5.36, 4.04, 4.37, 4.69)
            .Curve(5.99, 5.3, 6.75, 6.15, 6.75, 7.46).Curve(6.75, 9.17, 5.57, 10.15, 3.72, 10.15)
            .To(2.74, 10.07).To(2.74, 8.94).To(3.61, 8.99).Curve(4.75, 8.99, 5.34, 8.49, 5.34, 7.51)
            .Curve(5.34, 6.55, 4.7, 5.93, 3.06, 5.39).To(3.06, 4.27).Curve(4.18, 3.48, 4.63, 2.99, 4.63, 2.24)
            .Curve(4.63, 1.22, 4.09, .76, 3.07, .76).Curve(1.95, .76, 1.4, 1.37, 1.4, 2.68).To(1.4, 10));

        set['$'] = new(7, [.. set['S']._strokes, L(3.5, -2, 3.5, 12)]);
        Stroke[] one = [L(0, 1, 2, 0), L(2, 0, 2, 4)];
        Stroke[] four = [L(10, 6, 7, 9), L(7, 9, 11, 9), L(10, 6, 10, 11)];
        set['¼'] = new(11, [.. one, L(2, 10, 9, 0), .. four]);
        set['½'] = new(11, [.. one, L(2, 10, 9, 0), Top(9, 7, 2), L(11, 7, 7, 10), L(7, 10, 11, 10)]);
        set['¾'] = new(11, [.. set['³']._strokes, L(2, 10, 9, 0), .. four]);

        AddAccents("AEIOUaeiou", "ÀÈÌÒÙàèìòù", (x, y) => [P(x - 1.8, y - 2).To(x - .18, y - 2).To(x + 1.14, y).To(x, y)]);
        AddAccents("AEIOUYaeiouy", "ÁÉÍÓÚÝáéíóúý", (x, y) => [P(x + 1.8, y - 2).To(x + .18, y - 2).To(x - 1.14, y).To(x, y)]);
        AddAccents("AEIOUaeiou", "ÂÊÎÔÛâêîôû", (x, y) => [P(x - 2.25, y).To(x - .55, y - 2).To(x + .55, y - 2).To(x + 2.25, y).To(x + .95, y).To(x, y - 1.05).To(x - .95, y)]);
        AddAccents("ANOano", "ÃÑÕãñõ", (x, y) => [Top(x - 1, y - 1, 1), Bottom(x + 1, y - 1, 1)]);
        AddAccents("AEIOUYaeiouy", "ÄËÏÖÜŸäëïöüÿ", (x, y) => [Dot(x - 2, y), Dot(x + 2, y)]);
        AddAccents("Aa", "Åå", (x, y) => [Ring(x, y - 1, 1.25)]);
        AddAccents("Cc", "Çç", (x, _) => [Right(x, 11.5, 1.5), L(x - 1, 13, x, 13)]);
        AddAccents("SsZz", "ŠšŽž", (x, y) => [P(x - 2.25, y - 2).To(x - .55, y).To(x + .55, y).To(x + 2.25, y - 2).To(x + .95, y - 2).To(x, y - .95).To(x - .95, y - 2)]);
        foreach (var (letter, glyph) in set)
        {
            glyph.Space(letter);
        }

        return set;

        void AddAccents(string bases, string letters, Func<double, double, Stroke[]> accent)
        {
            for (int i = 0; i < bases.Length; i++)
            {
                char c = bases[i];
                Glyph basis = c == 'i' ? new(1.4, Stem(0, 2.8)) : set[c];
                double w = basis._width;
                set.Add(letters[i], new(w, [.. basis._strokes, .. accent(w / 2.0, char.IsUpper(c) ? -2.1 : .9)]));
            }
        }
    }
}
