using System.Numerics;

namespace ImageFormatter.Imaging.Color;

internal sealed partial class ColorTransform
{
    internal static ColorTransform? FromPng(int gamma, ReadOnlySpan<byte> chromaticity, int channels)
    {
        float Decode(float x) => gamma > 0 ? MathF.Pow(x, 100000f / gamma) :
            x <= .04045f ? x / 12.92f : MathF.Pow((x + .055f) / 1.055f, 2.4f);

        if (channels == 1)
        {
            return gamma > 0 ? new(1, p => new Vector3(Decode(p[0]))) : null;
        }

        if (chromaticity.Length == 32)
        {
            Span<Vector3> points = stackalloc Vector3[4];
            for (int i = 0; i < 4; i++)
            {
                int x = Number(chromaticity, i * 8), y = Number(chromaticity, i * 8 + 4);
                if (x < 0 || y <= 0 || x + (long)y > 100000)
                {
                    return FromPng(gamma, default, channels);
                }
                points[i] = new((float)x / y, 1, (100000f - x - y) / y);
            }
            var white = points[0];
            var red = points[1];
            var green = points[2];
            var blue = points[3];
            float det = Dot(red, Cross(green, blue));
            if (MathF.Abs(det) > 1e-8f)
            {
                red *= Dot(white, Cross(green, blue)) / det;
                float scale = Dot(points[1], Cross(white, blue)) / det;
                blue *= Dot(points[1], Cross(green, white)) / det;
                green *= scale;
                var sourceWhite = Bradford(white);
                if (red.Y > 0 && green.Y > 0 && blue.Y > 0 &&
                    sourceWhite.X > 0 && sourceWhite.Y > 0 && sourceWhite.Z > 0)
                {
                    var ratio = Bradford(new(.95047f, 1, 1.08883f)) / sourceWhite;
                    Vector3 Adapt(Vector3 v)
                    {
                        var cone = Bradford(v) * ratio;
                        var xyz = new Vector3(
                            .986993f * cone.X - .147054f * cone.Y + .159963f * cone.Z,
                            .432305f * cone.X + .51836f * cone.Y + .049291f * cone.Z,
                            -.008529f * cone.X + .040043f * cone.Y + .968487f * cone.Z);
                        return new(3.240454f * xyz.X - 1.537139f * xyz.Y - .498531f * xyz.Z,
                            -.969266f * xyz.X + 1.876011f * xyz.Y + .041556f * xyz.Z,
                            .055643f * xyz.X - .204026f * xyz.Y + 1.057225f * xyz.Z);
                    }
                    try
                    {
                        return Matrix(Adapt(red), Adapt(green), Adapt(blue), Decode, Decode, Decode);
                    }
                    catch (InvalidDataException)
                    {
                        return FromPng(gamma, default, channels);
                    }
                }
            }
        }
        return gamma > 0 ? Matrix(Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, Decode, Decode, Decode) : null;
    }

    private static Vector3 Bradford(Vector3 v) =>
        new(.8951f * v.X + .2664f * v.Y - .1614f * v.Z,
            -.7502f * v.X + 1.7135f * v.Y + .0367f * v.Z,
            .0389f * v.X - .0685f * v.Y + 1.0296f * v.Z);
}
