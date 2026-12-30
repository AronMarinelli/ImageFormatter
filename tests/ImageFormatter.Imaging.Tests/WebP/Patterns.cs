namespace ImageFormatter.Imaging.Tests.WebP;

internal static class Patterns
{
    internal static PlanarImage Make(int w, int h, int pattern)
    {
        int cw = (w + 1) / 2, ch = (h + 1) / 2;
        var image = new PlanarImage(w, h, ColorModel.YCbCrVideoRange, [new Plane(w, h), new Plane(cw, ch), new Plane(cw, ch)]);
        var random = new Random(17);
        for (int c = 0; c < 3; c++)
        {
            var plane = image.ColorPlanes[c];
            for (int y = 0; y < plane.Height; y++)
            {
                var row = plane.Row(y);
                for (int x = 0; x < row.Length; x++)
                {
                    int noise = random.Next(256);
                    int value = pattern switch
                    {
                        0 => 112 + c * 9,
                        1 => 20 + (x * 7 + y * 5 + c * 15) % 210,
                        2 => 16 + noise * 219 / 255,
                        3 => c != 0 ? 128 : y % 24 is > 4 and < 20 && x % 11 < 9 && (x % 11 < 2 || y % 7 < 2 || x % 11 == 8) ? 32 : 223,
                        5 or 6 => c == 0 ? ((pattern == 5 ? x : y) % 13 < 3 ? 198 : 41) + noise / 32 : 128,
                        _ => c == 0 ? 120 + (int)(44 * Math.Sin(x * .034 + y * .02) + 28 * Math.Cos(y * .067) +
                            15 * Math.Sin(x * .2 + Math.Cos(y * .22) * 3) + (x % 119 < y % 87 ? 21 : -21)) + noise / 16 - 8
                            : 128 + (int)(22 * Math.Cos(x * .055 + c) + 16 * Math.Sin(y * .06 + c))
                    };
                    row[x] = (byte)Math.Clamp(value, 16, 235);
                }
            }
        }

        return image;
    }
}
