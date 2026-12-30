namespace ImageFormatter.Imaging.Gif;

internal sealed class GifFrequentColors
{
    private readonly int[] _groups = new int[65536];
    private readonly int[] _changes = new int[65536];
    private readonly int[] _counts = new int[99 * 256];
    private int _limit;

    public ReadOnlySpan<int> Changes => _changes;

    public static int Center(int group) => (group & 0xfc00) << 8 | (group & 0x3e0) << 6 | (group & 31) << 3 | 0x020404;

    private static int Group(int color) => (color >> 8 & 0xfc00) | (color >> 6 & 0x3e0) | (color >> 3 & 31);

    // Multiplication by an odd number permutes the low 24 bits. The low
    // byte of the input and the upper 16 bits of the product identify RGB.
    private static int Bucket(int color) => (int)((uint)color * 2654435769u >> 8) & 65535;

    public bool Contains(int color)
    {
        int start = _groups[Bucket(color)];
        return start < 0 && _counts[~start + (byte)color] > _limit;
    }

    public bool Collect(PlanarImage frame, CancellationToken token)
    {
        Array.Clear(_groups);
        Array.Clear(_changes);
        _limit = (int)((long)frame.Width * frame.Height / 100);
        for (int y = 0; y < frame.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            var red = frame.ColorPlanes[0].Row(y);
            var green = frame.ColorPlanes[1].Row(y);
            var blue = frame.ColorPlanes[2].Row(y);
            var alpha = frame.Alpha!.Row(y);
            for (int x = 0; x < frame.Width; x++)
            {
                if (alpha[x] != 0)
                {
                    int color = red[x] << 16 | green[x] << 8 | blue[x];
                    _groups[Bucket(color)]++;
                    if (alpha[x] == 255)
                    {
                        _changes[Group(color)]++;
                    }
                }
            }
        }

        // At most 99 disjoint groups can each exceed one per cent.
        int length = 0;
        for (int i = 0; i < _groups.Length; i++)
        {
            if (_groups[i] > _limit)
            {
                _groups[i] = ~length;
                length += 256;
            }
        }
        if (length == 0)
        {
            return false;
        }
        Array.Clear(_counts, 0, length);
        int maximum = 0;
        for (int y = 0; y < frame.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            var red = frame.ColorPlanes[0].Row(y);
            var green = frame.ColorPlanes[1].Row(y);
            var blue = frame.ColorPlanes[2].Row(y);
            var alpha = frame.Alpha!.Row(y);
            for (int x = 0; x < frame.Width; x++)
            {
                int color = red[x] << 16 | green[x] << 8 | blue[x];
                int start = _groups[Bucket(color)];
                if (start < 0 && alpha[x] != 0)
                {
                    maximum = Math.Max(maximum, ++_counts[~start + (byte)color]);
                }
            }
        }
        return maximum > _limit;
    }
}
