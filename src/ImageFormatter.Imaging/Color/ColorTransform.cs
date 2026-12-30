using System.Numerics;

namespace ImageFormatter.Imaging.Color;

internal sealed partial class ColorTransform
{
    private delegate Vector3 ConvertPixel(ReadOnlySpan<float> input);

    private readonly ConvertPixel _linear;
    private Grid? _grid;
    private Func<Vector3, Vector3>? _finish;
    private static readonly byte[] Transfer = Enumerable.Range(0, 65536).Select(i => (byte)(Encode(i / 65535f) * 255 + .5f)).ToArray();
    private readonly record struct Contributions(Vector3[] Red, Vector3[] Green, Vector3[] Blue);
    private Contributions? Primaries { get; init; }

    private ColorTransform(int channels, ConvertPixel linear)
    {
        Channels = channels;
        _linear = linear;
    }

    public int Channels { get; }
    public bool IsSrgb { get; private set; }

    private static float Encode(float x) =>
        x <= .0031308f ? 12.92f * x : 1.055f * MathF.Pow(x, 1 / 2.4f) - .055f;

    private static byte Output(float x, bool exact)
    {
        x = float.Clamp(x, 0, 1);
        return exact ? (byte)(Encode(x) * 255 + .5f) : Transfer[(int)(x * 65535 + .5f)];
    }

    private static Vector3 Indices(Vector3 v) =>
        Vector3.Clamp(v, Vector3.Zero, Vector3.One) * 65535 + new Vector3(.5f);

    internal void ConvertRow(Span<byte> red, Span<byte> green, Span<byte> blue, ReadOnlySpan<byte> black,
        bool vectorize = true)
    {
        if (IsSrgb)
        {
            return;
        }
        bool accelerated = vectorize && Vector.IsHardwareAccelerated;
        if (accelerated && Primaries is { } p)
        {
            for (int i = 0; i < red.Length; i++)
            {
                var v = Indices(p.Red[red[i]] + p.Green[green[i]] + p.Blue[blue[i]]);
                red[i] = Transfer[(int)v.X];
                green[i] = Transfer[(int)v.Y];
                blue[i] = Transfer[(int)v.Z];
            }
            return;
        }
        if (accelerated && _grid is { } grid)
        {
            for (int i = 0; i < red.Length; i++)
            {
                var v = Indices(_finish!(grid.Lookup(red[i], green[i], blue[i], black.IsEmpty ? (byte)0 : black[i])));
                red[i] = Transfer[(int)v.X];
                green[i] = Transfer[(int)v.Y];
                blue[i] = Transfer[(int)v.Z];
            }
            return;
        }
        for (int i = 0; i < red.Length; i++)
        {
            var v = _linear([red[i] / 255f, green[i] / 255f, blue[i] / 255f, black.IsEmpty ? 0 : black[i] / 255f]);
            red[i] = Output(v.X, false);
            green[i] = Output(v.Y, false);
            blue[i] = Output(v.Z, false);
        }
    }

    public (byte R, byte G, byte B) Convert(byte r, byte g, byte b, byte k = 0, bool exact = false)
    {
        if (!exact && IsSrgb)
        {
            return (r, g, b);
        }
        var v = !exact && _grid != null ? _finish!(_grid.Lookup(r, g, b, k)) :
            _linear([r / 255f, g / 255f, b / 255f, k / 255f]);
        return (Output(v.X, exact), Output(v.Y, exact), Output(v.Z, exact));
    }

    private static Vector3 FromD50(Vector3 v) =>
        new(3.1338561f * v.X - 1.6168667f * v.Y - .4906146f * v.Z,
            -.9787684f * v.X + 1.9161415f * v.Y + .033454f * v.Z,
            .0719453f * v.X - .2289914f * v.Y + 1.4052427f * v.Z);

    private static Vector3 FromLab(Vector3 v)
    {
        static float Inverse(float f) => f > 6f / 29 ? f * f * f : (116 * f - 16) / 903.2963f;
        float y = (100 * v.X + 16) / 116;
        return new(.9642f * Inverse(y + (255 * v.Y - 128) / 500),
            Inverse(y), .8249f * Inverse(y - (255 * v.Z - 128) / 200));
    }

    // Keep product rounding and summation order independent of hardware FMA support.
    private static float Dot(Vector3 a, Vector3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    private static Vector3 Cross(Vector3 a, Vector3 b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    private static ColorTransform Matrix(Vector3 red, Vector3 green, Vector3 blue,
        Func<float, float> r, Func<float, float> g, Func<float, float> b)
    {
        Require(MathF.Abs(Dot(red, Cross(green, blue))) > 1e-8f);
        var rt = new Vector3[256];
        var gt = new Vector3[256];
        var bt = new Vector3[256];
        for (int i = 0; i < 256; i++)
        {
            float x = i / 255f;
            rt[i] = red * r(x);
            gt[i] = green * g(x);
            bt[i] = blue * b(x);
        }
        var transform = new ColorTransform(3, p => rt[(int)(p[0] * 255)] + gt[(int)(p[1] * 255)] +
            bt[(int)(p[2] * 255)])
        { Primaries = new(rt, gt, bt) };
        transform.IsSrgb = MatrixMatchesSrgb(rt, gt, bt);
        return transform;
    }

    private static bool MatrixMatchesSrgb(Vector3[] red, Vector3[] green, Vector3[] blue)
    {
        static (Vector3 Low, Vector3 High) Bounds(Vector3[] values)
        {
            Vector3 low = values[0], high = values[0];
            foreach (var value in values)
            {
                low = Vector3.Min(low, value);
                high = Vector3.Max(high, value);
            }
            return (low, high);
        }

        var (rLow, rHigh) = Bounds(red);
        var (gLow, gHigh) = Bounds(green);
        var (bLow, bHigh) = Bounds(blue);
        for (int i = 0; i < 256; i++)
        {
            // At a fixed input level, the other two contributions vary independently.
            rLow.X = rHigh.X = red[i].X;
            gLow.Y = gHigh.Y = green[i].Y;
            bLow.Z = bHigh.Z = blue[i].Z;
            var low = rLow + gLow + bLow;
            var high = rHigh + gHigh + bHigh;
            if (Output(low.X, true) < i - 1 || Output(low.Y, true) < i - 1 || Output(low.Z, true) < i - 1 ||
                Output(high.X, true) > i + 1 || Output(high.Y, true) > i + 1 || Output(high.Z, true) > i + 1)
            {
                return false;
            }
        }
        return true;
    }
}
