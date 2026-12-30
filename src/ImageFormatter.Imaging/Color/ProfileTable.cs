using System.Numerics;
using System.Runtime.CompilerServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ImageFormatter.Imaging.Color;

internal sealed partial class ColorTransform
{
    private sealed class Grid
    {
        private readonly record struct Coordinate(int Offset, float Weight);
        private readonly record struct Corners(int First, int Second);
        private Corners[] _corners = [];
        private int _end;
        private Vector4[] _points = [];
        private Coordinate[] _coordinates = [];
        private readonly int[] _steps;
        private readonly int[] _stride;
        private readonly ReadOnlyMemory<byte> _cells;
        private readonly int _bytes;

        public Grid(ReadOnlyMemory<byte> memory, ReadOnlySpan<byte> sizes, int bytes, out int length)
        {
            Require(bytes is 1 or 2);
            _bytes = bytes;
            _steps = new int[sizes.Length];
            _stride = new int[sizes.Length];
            int count = 3;
            for (int i = sizes.Length - 1; i >= 0; i--)
            {
                Require(sizes[i] >= 2);
                _steps[i] = sizes[i] - 1;
                _stride[i] = count;
                count = checked(count * sizes[i]);
            }
            length = checked(count * bytes);
            _cells = memory[..length];
        }

        private Vector3 Point(int i) => new(Entry(_cells.Span, i, _bytes),
            Entry(_cells.Span, i + 1, _bytes), Entry(_cells.Span, i + 2, _bytes));

        public int Intervals(int axis) => _steps[axis];

        public bool Prepare(Func<float, float>[] input)
        {
            int count = _cells.Length / (3 * _bytes);
            if (count > 262144)
            {
                return false;
            }
            _points = new Vector4[count];
            for (int i = 0; i < count; i++)
            {
                _points[i] = new(Point(3 * i), 0);
            }
            _coordinates = new Coordinate[256 * _steps.Length];
            int x = _stride[^3] / 3, y = _stride[^2] / 3, z = 1;
            _end = x + y + z;
            // Descending weight orders indexed by the three pairwise comparisons.
            _corners = [new(x, x + y), new(y, y + x), default, new(y, y + z),
                new(x, x + z), default, new(z, z + x), new(z, z + y)];
            for (int i = 0; i < _steps.Length; i++)
            {
                for (int value = 0; value < 256; value++)
                {
                    float p = input[i](value / 255f) * _steps[i];
                    int low = Math.Min((int)p, _steps[i] - 1);
                    _coordinates[i * 256 + value] = new(low * (_stride[i] / 3), p - low);
                }
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector4 Slice(Vector4[] points, int start, int first, int second, int end, float u, float v, float w)
        {
            var a = points[start];
            var b = points[start + first];
            var c = points[start + second];
            var d = points[start + end];
            return Vector4.Clamp(a + u * (b - a) + v * (c - b) + w * (d - c), Vector4.Zero, Vector4.One);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector3 Lookup(byte a, byte b, byte c, byte d)
        {
            var ca = _coordinates[a];
            var cb = _coordinates[256 + b];
            var cc = _coordinates[512 + c];
            bool four = _steps.Length == 4;
            var cd = four ? _coordinates[768 + d] : default;
            int start = ca.Offset + cb.Offset + cc.Offset + cd.Offset;
            float u = four ? cb.Weight : ca.Weight;
            float v = four ? cc.Weight : cb.Weight;
            float w = four ? cd.Weight : cc.Weight;
            int order = (v > u ? 1 : 0) | (w > u ? 2 : 0) | (w > v ? 4 : 0);
            var corners = _corners[order];
            float high = float.MaxNative(u, v), low = float.MinNative(u, v);
            float middle = float.MinNative(high, float.MaxNative(low, w));
            high = float.MaxNative(high, w);
            low = float.MinNative(low, w);
            var lower = Slice(_points, start, corners.First, corners.Second, _end, high, middle, low);
            if (!four)
            {
                return lower.AsVector3();
            }
            var upper = Slice(_points, start + _stride[0] / 3, corners.First, corners.Second, _end, high, middle, low);
            return (lower * (1 - ca.Weight) + upper * ca.Weight).AsVector3();
        }

        public Vector3 Interpolate(ReadOnlySpan<float> input)
        {
            Span<float> weights = stackalloc float[4];
            Span<int> strides = stackalloc int[4];
            int offset = 0;
            int first = _steps.Length - 3;
            for (int i = 0; i < _steps.Length; i++)
            {
                float p = input[i] * _steps[i];
                int low = Math.Min((int)p, _steps[i] - 1);
                offset += low * _stride[i];
                int j = i;
                while (j > first && weights[j - 1] < p - low)
                {
                    weights[j] = weights[j - 1];
                    strides[j] = strides[j - 1];
                    j--;
                }
                weights[j] = p - low;
                strides[j] = _stride[i];
            }

            var lower = Tetrahedron(offset, weights[first..], strides[first..]);
            if (first == 0)
            {
                return lower;
            }
            var upper = Tetrahedron(offset + strides[0], weights[1..], strides[1..]);
            return lower * (1 - weights[0]) + upper * weights[0];
        }

        private Vector3 Tetrahedron(int offset, ReadOnlySpan<float> w, ReadOnlySpan<int> s)
        {
            var a = Point(offset);
            var b = Point(offset += s[0]);
            var c = Point(offset += s[1]);
            var d = Point(offset + s[2]);
            return Vector3.Clamp(a + w[0] * (b - a) + w[1] * (c - b) + w[2] * (d - c),
                Vector3.Zero, Vector3.One);
        }
    }

    private static Func<float, float>[] Curves(ReadOnlyMemory<byte> memory, int offset, int count)
    {
        Require(offset >= 32 && offset % 4 == 0);
        var curves = new Func<float, float>[count];
        for (int i = 0; i < count; i++)
        {
            curves[i] = Curve(memory[offset..], out int size);
            offset = checked(offset + ((size + 3) & ~3));
        }
        return curves;
    }

    private static Func<float, float>[] Ramps(ReadOnlyMemory<byte> memory, int n, int bytes, int count)
    {
        Require(n is >= 2 and <= 4096);
        var curves = new Func<float, float>[count];
        for (int i = 0; i < count; i++)
        {
            curves[i] = Ramp(memory[(i * n * bytes)..], n, bytes);
        }
        return curves;
    }

    private static Vector3 Map(Func<float, float>[] curves, Vector3 v) =>
        new(curves[0](v.X), curves[1](v.Y), curves[2](v.Z));

    private static ColorTransform Table(ReadOnlyMemory<byte> memory, int channels, bool lab, bool perceptual)
    {
        var data = memory.Span;
        Require(data.Length >= 32 && data[8] == channels && data[9] == 3);
        Func<float, float>[]? input = null, middle = null;
        Func<float, float>[] output;
        Grid? grid = null;
        Vector3 x = default, y = default, z = default, bias = default;
        float scale = lab ? 1 : 65535 / 32768f;
        if (data.StartsWith("mAB "u8))
        {
            int matrix = Number(data, 16), m = Number(data, 20);
            int clut = Number(data, 24), a = Number(data, 28);
            Require((matrix == 0) == (m == 0) && (clut == 0) == (a == 0));
            output = Curves(memory, Number(data, 12), 3);
            if (matrix != 0)
            {
                Require(matrix >= 32 && matrix % 4 == 0 && matrix <= data.Length - 48);
                middle = Curves(memory, m, 3);
                x = Triple(data, matrix);
                y = Triple(data, matrix + 12);
                z = Triple(data, matrix + 24);
                bias = Triple(data, matrix + 36);
            }
            if (clut != 0)
            {
                Require(clut >= 32 && clut % 4 == 0 && clut <= data.Length - 20);
                input = Curves(memory, a, channels);
                grid = new(memory[(clut + 20)..], data.Slice(clut, channels), data[clut + 16], out _);
            }
            else
            {
                Require(channels == 3);
            }
        }
        else
        {
            bool small = data.StartsWith("mft1"u8);
            Require(small || data.StartsWith("mft2"u8));
            int bytes = small ? 1 : 2;
            int start = small ? 48 : 52;
            int n = small ? 256 : ReadUInt16BigEndian(data[48..]);
            int end = small ? 256 : ReadUInt16BigEndian(data[50..]);
            input = Ramps(memory[start..], n, bytes, channels);
            start += n * bytes * channels;
            Span<byte> sizes = stackalloc byte[channels];
            sizes.Fill(data[10]);
            grid = new(memory[start..], sizes, bytes, out int length);
            output = Ramps(memory[(start + length)..], end, bytes, 3);
            if (lab)
            {
                scale = small ? 1 : 65535 / 65280f;
            }
            else if (small)
            {
                scale = 255 / 128f;
            }
        }

        Vector3 Finish(Vector3 v)
        {
            if (middle != null)
            {
                v = Map(middle, v);
                v = Vector3.Clamp(new Vector3(Dot(x, v), Dot(y, v), Dot(z, v)) + bias,
                    Vector3.Zero, Vector3.One);
            }
            v = Map(output, v) * scale;
            return Connection(v, lab, perceptual);
        }

        var transform = new ColorTransform(channels, p =>
        {
            Vector3 v;
            if (grid != null)
            {
                Span<float> values = stackalloc float[4];
                for (int i = 0; i < channels; i++)
                {
                    values[i] = input![i](p[i]);
                }
                v = grid.Interpolate(values);
            }
            else
            {
                v = new(p);
            }
            return Finish(v);
        });
        if (grid != null && grid.Prepare(input!))
        {
            transform._grid = grid;
            transform._finish = middle == null && output.All(curve => curve == Identity)
                ? v => Connection(v * scale, lab, perceptual) : Finish;
        }
        transform.IsSrgb = channels == 3 && transform.TableMatchesSrgb(grid, input);
        return transform;
    }

    private bool TableMatchesSrgb(Grid? grid, Func<float, float>[]? input)
    {
        bool Matches(byte r, byte g, byte b)
        {
            var (x, y, z) = Convert(r, g, b, exact: true);
            return Math.Abs(x - r) <= 1 && Math.Abs(y - g) <= 1 && Math.Abs(z - b) <= 1;
        }

        for (int i = 0; i < 256; i++)
        {
            byte v = (byte)i;
            if (!Matches(v, v, v) || !Matches(v, 0, 0) || !Matches(0, v, 0) || !Matches(0, 0, v))
            {
                return false;
            }
        }

        const int maxCells = 16;
        Span<byte> red = stackalloc byte[2 * maxCells + 1];
        Span<byte> green = stackalloc byte[red.Length];
        Span<byte> blue = stackalloc byte[red.Length];
        int nr = Probes(0, red), ng = Probes(1, green), nb = Probes(2, blue);
        foreach (byte r in red[..nr])
        {
            foreach (byte g in green[..ng])
            {
                foreach (byte b in blue[..nb])
                {
                    if (!Matches(r, g, b))
                    {
                        return false;
                    }
                }
            }
        }
        return true;

        int Probes(int axis, Span<byte> levels)
        {
            int intervals = grid?.Intervals(axis) ?? maxCells;
            int cells = Math.Min(intervals, maxCells);
            Span<float> positions = stackalloc float[256];
            for (int i = 0; i < positions.Length; i++)
            {
                positions[i] = intervals * (input == null ? i / 255f : input[axis](i / 255f));
            }
            levels[0] = 0;
            levels[2 * cells] = 255;
            for (int i = 1; i < 2 * cells; i++)
            {
                int cell = cells == 1 ? 0 : (i / 2) * (intervals - 1) / (cells - 1);
                float target = cell + (i % 2) * .5f;
                int nearest = 0;
                for (int j = 1; j < positions.Length; j++)
                {
                    if (MathF.Abs(positions[j] - target) < MathF.Abs(positions[nearest] - target))
                    {
                        nearest = j;
                    }
                }
                levels[i] = (byte)nearest;
            }
            return 2 * cells + 1;
        }
    }

    private static Vector3 Connection(Vector3 v, bool lab, bool perceptual)
    {
        var xyz = lab ? FromLab(v) : v;
        if (perceptual)
        {
            // ICC.1 Table 16 gives perceptual reference black above zero.
            var black = new Vector3(.003357f, .003479f, .002869f);
            var white = new Vector3(.9642f, 1, .8249f);
            xyz = (xyz - black) * white / (white - black);
        }
        return FromD50(xyz);
    }
}
