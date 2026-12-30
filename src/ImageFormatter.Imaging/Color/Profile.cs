using System.Numerics;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ImageFormatter.Imaging.Color;

internal readonly record struct ProfileLimits(int MaximumBytes, int MaximumTags);

internal sealed partial class ColorTransform
{
    private static void Require(bool condition)
    {
        if (!condition)
        {
            throw new InvalidDataException();
        }
    }

    private static int Number(ReadOnlySpan<byte> data, int offset) => ReadInt32BigEndian(data[offset..]);
    private static float Fixed(ReadOnlySpan<byte> data, int offset) => Number(data, offset) / 65536f;
    private static Vector3 Triple(ReadOnlySpan<byte> data, int offset) =>
        new(Fixed(data, offset), Fixed(data, offset + 4), Fixed(data, offset + 8));

    public static ColorTransform? FromProfile(ReadOnlySpan<byte> data, int channels, ProfileLimits limits)
    {
        if (data.Length < 132 || data.Length > limits.MaximumBytes || Number(data, 0) != data.Length ||
            !data[36..].StartsWith("acsp"u8) || data[8] is not (2 or 4) ||
            data.Length > Array.MaxLength)
        {
            return null;
        }

        var profileClass = data[12..16];
        bool requiresTable = profileClass.SequenceEqual("prtr"u8) || profileClass.SequenceEqual("spac"u8);
        if (!requiresTable && !profileClass.SequenceEqual("scnr"u8) && !profileClass.SequenceEqual("mntr"u8))
        {
            return null;
        }
        bool lab = data[20..].StartsWith("Lab "u8);
        if (!lab && !data[20..].StartsWith("XYZ "u8))
        {
            return null;
        }

        int count = Number(data, 128);
        if (count < 1 || count > limits.MaximumTags || count > (data.Length - 132) / 12)
        {
            return null;
        }

        int expected = Number(data, 16) switch
        {
            0x52474220 => 3,
            0x434d594b => 4,
            0x47524159 => 1,
            _ => 0,
        };
        if (expected == 0 || channels != expected)
        {
            return null;
        }

        try
        {
            var tags = new Dictionary<int, ReadOnlyMemory<byte>>();
            var ranges = new (int Start, int End)[count];
            var copy = data.ToArray();
            for (int i = 0; i < count; i++)
            {
                int pos = 132 + 12 * i;
                int offset = Number(data, pos + 4), size = Number(data, pos + 8);
                Require(offset >= 132 + count * 12 && offset % 4 == 0 && size >= 8 && size <= data.Length - offset);
                Require(tags.TryAdd(Number(data, pos), copy.AsMemory(offset, size)));
                ranges[i] = (offset, offset + size);
            }

            // ICC.1 7.3.1 allows multiple references to the same complete element.
            Array.Sort(ranges);
            for (int i = 1; i < count; i++)
            {
                Require(ranges[i] == ranges[i - 1] || ranges[i].Start >= ranges[i - 1].End);
            }

            ReadOnlyMemory<byte> Tag(ReadOnlySpan<byte> name)
            {
                Require(tags.TryGetValue(Number(name, 0), out var tag));
                return tag;
            }

            Vector3 Primary(ReadOnlySpan<byte> name)
            {
                var tag = Tag(name).Span;
                Require(tag.StartsWith("XYZ "u8));
                return FromD50(Triple(tag, 8));
            }

            if (channels == 1)
            {
                // ICC.1 8.5.3 and F.2: an output profile needs no table either, and the curve gives L* when the connection space is Lab.
                Require(!profileClass.SequenceEqual("spac"u8));
                var curve = Curve(Tag("kTRC"u8), out _);
                return new(1, lab ? p => new Vector3(FromLab(new(curve(p[0]), 0, 0)).Y) : p => new Vector3(curve(p[0])));
            }
            bool perceptual = tags.TryGetValue(Number("A2B0"u8, 0), out var lut);
            if (perceptual || tags.TryGetValue(Number("A2B1"u8, 0), out lut))
            {
                return Table(lut, channels, lab, perceptual && data[8] == 4);
            }

            Require(!requiresTable && !lab && channels == 3);
            return Matrix(Primary("rXYZ"u8), Primary("gXYZ"u8), Primary("bXYZ"u8),
                Curve(Tag("rTRC"u8), out _), Curve(Tag("gTRC"u8), out _), Curve(Tag("bTRC"u8), out _));
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentOutOfRangeException or OverflowException)
        {
            return null;
        }
    }

    private static Func<float, float> Curve(ReadOnlyMemory<byte> memory, out int size)
    {
        var data = memory.Span;
        if (data.StartsWith("curv"u8))
        {
            int n = Number(data, 8);
            Require(n >= 0 && n <= (data.Length - 12) / 2);
            size = 12 + 2 * n;
            if (n == 0)
            {
                return Identity;
            }
            if (n == 1)
            {
                float gamma = ReadUInt16BigEndian(data[12..]) / 256f;
                Require(gamma > 0);
                return x => MathF.Pow(x, gamma);
            }
            return Ramp(memory[12..], n, 2);
        }

        Require(data.StartsWith("para"u8));
        int kind = ReadUInt16BigEndian(data[8..]);
        int parameters = kind switch { 0 => 1, 1 => 3, 2 => 4, 3 => 5, 4 => 7, _ => 0 };
        size = 12 + parameters * 4;
        Require(parameters > 0 && data.Length >= size);
        float g = Fixed(data, 12);
        float a = kind > 0 ? Fixed(data, 16) : 1;
        float b = kind > 0 ? Fixed(data, 20) : 0;
        float c = kind >= 2 ? Fixed(data, 24) : 0;
        float d = kind >= 3 ? Fixed(data, 28) : -b / a;
        float e = kind == 4 ? Fixed(data, 32) : kind == 2 ? c : 0;
        float f = kind == 4 ? Fixed(data, 36) : kind == 2 ? c : 0;
        Require(g > 0 && a > 0);
        return x => float.Clamp(x >= d ? MathF.Pow(MathF.Max(0, a * x + b), g) + e :
            (kind >= 3 ? c * x : 0) + f, 0, 1);
    }

    private static float Entry(ReadOnlySpan<byte> data, int i, int bytes) =>
        bytes == 1 ? data[i] / 255f : ReadUInt16BigEndian(data[(2 * i)..]) / 65535f;

    private static float Identity(float x) => x;

    private static Func<float, float> Ramp(ReadOnlyMemory<byte> memory, int n, int bytes)
    {
        Require(n >= 2 && n <= memory.Length / bytes);
        if (n == 2 && Entry(memory.Span, 0, bytes) == 0 && Entry(memory.Span, 1, bytes) == 1)
        {
            return Identity;
        }
        return x =>
        {
            double at = (double)x * (n - 1);
            int i = Math.Min((int)at, n - 2);
            float weight = (float)(at - i);
            return Entry(memory.Span, i, bytes) * (1 - weight) + Entry(memory.Span, i + 1, bytes) * weight;
        };
    }
}
