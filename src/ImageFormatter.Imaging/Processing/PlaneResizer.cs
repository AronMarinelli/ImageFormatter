using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace ImageFormatter.Imaging.Processing;

internal static class PlaneResizer
{
    internal static void Resize(Plane source, Plane destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        Resize(source, destination, 0, 0, destination.Width, destination.Height, cancellationToken);
    }

    internal static void Resize(Plane source, Plane destination, int destinationX, int destinationY,
        int width, int height, CancellationToken cancellationToken) =>
        ResizeCore(source, destination, destinationX, destinationY, width, height, true, cancellationToken);

    internal static void Resize(Plane source, PlaneExtent sourceExtent, Plane destination,
        PlaneExtent destinationExtent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        Resize(source, sourceExtent, destination, destinationExtent, 0, 0, destination.Width, destination.Height,
            cancellationToken);
    }

    /// <summary>The destination extent is relative to the rectangle's top left corner, in plane samples.</summary>
    internal static void Resize(Plane source, PlaneExtent sourceExtent, Plane destination, PlaneExtent destinationExtent,
        int destinationX, int destinationY, int width, int height, CancellationToken cancellationToken) =>
        ResizeCore(source, sourceExtent, destination, destinationExtent, destinationX, destinationY, width, height,
            true, cancellationToken);

    internal static void ResizeCore(Plane source, Plane destination, int destinationX, int destinationY,
        int width, int height, bool vectorize, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ResizeCore(source, PlaneExtent.Of(source), destination, new PlaneExtent(width, height),
            destinationX, destinationY, width, height, vectorize, cancellationToken);
    }

    private static void ResizeCore(Plane source, PlaneExtent sourceExtent, Plane destination, PlaneExtent destinationExtent,
        int destinationX, int destinationY, int width, int height, bool vectorize, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(destinationX);
        ArgumentOutOfRangeException.ThrowIfNegative(destinationY);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, destination.Width - destinationX);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, destination.Height - destinationY);
        if (!sourceExtent.Fits(source))
        {
            throw new ArgumentOutOfRangeException(nameof(sourceExtent));
        }
        if (!(destinationExtent.Width > width - 1 && destinationExtent.Width <= width &&
              destinationExtent.Height > height - 1 && destinationExtent.Height <= height))
        {
            throw new ArgumentOutOfRangeException(nameof(destinationExtent));
        }
        if (source == destination && sourceExtent != destinationExtent)
        {
            throw new ArgumentException("Scaling requires separate planes.", nameof(destination));
        }

        cancellationToken.ThrowIfCancellationRequested();
        Axis? horizontal = sourceExtent.Width == destinationExtent.Width
            ? null : new Axis(sourceExtent.Width, destinationExtent.Width);
        var packed = PackedAxis.Create(horizontal, source.Width, vectorize);
        if (sourceExtent.Height == destinationExtent.Height)
        {
            for (int y = 0; y < height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                FilterRow(source.Row(y), destination.Row(destinationY + y).Slice(destinationX, width), horizontal, packed, vectorize);
            }
            return;
        }

        var vertical = new Axis(sourceExtent.Height, destinationExtent.Height);
        if (sourceExtent.Height > destinationExtent.Height)
        {
            Reduce(source, destination, destinationX, destinationY, width, horizontal, vertical, packed, vectorize, cancellationToken);
            return;
        }

        using var cache = new Plane(width, vertical.Support);
        Span<int> tags = stackalloc int[cache.Height];
        tags.Fill(-1);
        int[] buffer = ArrayPool<int>.Shared.Rent(width);
        try
        {
            var sums = buffer.AsSpan(0, width);
            for (int y = 0; y < height; y++)
            {
                sums.Clear();
                var window = vertical.Windows[y];
                for (int j = 0; j < window.Count; j++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int index = window.First + j;
                    int slot = index % cache.Height;
                    var row = cache.Row(slot);
                    if (tags[slot] != index)
                    {
                        FilterRow(source.Row(index), row, horizontal, packed, vectorize);
                        tags[slot] = index;
                    }
                    Accumulate(row, vertical.Weights[window.Offset + j], sums, vectorize);
                }
                Finish(sums, destination.Row(destinationY + y).Slice(destinationX, width), vectorize);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(buffer);
        }
    }

    private static void Reduce(Plane source, Plane destination, int destinationX, int destinationY, int width,
        Axis? horizontal, Axis vertical, PackedAxis? packed, bool vectorize, CancellationToken cancellationToken)
    {
        var windows = vertical.Windows;
        int capacity = 0;
        int first = 0;
        for (int y = 0; y < windows.Length; y++)
        {
            while (windows[first].First + windows[first].Count <= windows[y].First)
            {
                first++;
            }
            capacity = Math.Max(capacity, y - first + 1);
        }

        using var scratch = new Plane(width, 1);
        var row = scratch.Row(0);
        int[] buffer = ArrayPool<int>.Shared.Rent(width * capacity);
        try
        {
            first = 0;
            for (int index = 0; index < source.Height; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                FilterRow(source.Row(index), row, horizontal, packed, vectorize);
                for (int y = first; y < windows.Length && windows[y].First <= index; y++)
                {
                    var window = windows[y];
                    var sums = buffer.AsSpan(y % capacity * width, width);
                    int tap = index - window.First;
                    if (tap == 0)
                    {
                        sums.Clear();
                    }
                    Accumulate(row, vertical.Weights[window.Offset + tap], sums, vectorize);
                    if (tap == window.Count - 1)
                    {
                        Finish(sums, destination.Row(destinationY + y).Slice(destinationX, width), vectorize);
                        first++;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(buffer);
        }
    }

    private static void Finish(ReadOnlySpan<int> sums, Span<byte> output, bool vectorize)
    {
        int x = 0;
        if (vectorize && Vector128.IsHardwareAccelerated)
        {
            ref int data = ref MemoryMarshal.GetReference(sums);
            ref byte target = ref MemoryMarshal.GetReference(output);
            if (Avx2.IsSupported)
            {
                for (; x <= output.Length - 32; x += 32)
                {
                    var a = Rounded(ref data, x);
                    var b = Rounded(ref data, x + 8);
                    var c = Rounded(ref data, x + 16);
                    var d = Rounded(ref data, x + 24);
                    var lo = Avx2.PackSignedSaturate(a, b);
                    var hi = Avx2.PackSignedSaturate(c, d);
                    var bytes = Avx2.PackUnsignedSaturate(lo, hi);
                    Avx2.PermuteVar8x32(bytes.AsInt32(),
                        Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7)).AsByte().StoreUnsafe(ref target, (nuint)x);
                }
            }
            for (; x <= output.Length - 16; x += 16)
            {
                var a = Rounded128(ref data, x);
                var b = Rounded128(ref data, x + 4);
                var c = Rounded128(ref data, x + 8);
                var d = Rounded128(ref data, x + 12);
                if (Sse2.IsSupported)
                {
                    var first = Sse2.PackSignedSaturate(a, b);
                    var second = Sse2.PackSignedSaturate(c, d);
                    Sse2.PackUnsignedSaturate(first, second).StoreUnsafe(ref target, (nuint)x);
                }
                else
                {
                    var first = Vector128.Narrow(Clamped(a), Clamped(b));
                    var second = Vector128.Narrow(Clamped(c), Clamped(d));
                    Vector128.Narrow(first, second).StoreUnsafe(ref target, (nuint)x);
                }
            }
        }
        for (; x < output.Length; x++)
        {
            output[x] = Round(sums[x]);
        }
    }

    private static Vector256<int> Rounded(ref int data, int x) =>
        (Vector256.LoadUnsafe(ref data, (nuint)x) + Vector256.Create(Axis.Unit / 2)) >> Axis.Bits;

    private static Vector128<int> Rounded128(ref int data, int x) =>
        (Vector128.LoadUnsafe(ref data, (nuint)x) + Vector128.Create(Axis.Unit / 2)) >> Axis.Bits;

    private static Vector128<uint> Clamped(Vector128<int> values) =>
        Vector128.Clamp(values, Vector128<int>.Zero, Vector128.Create(255)).AsUInt32();

    private static byte Round(int sum) =>
        (byte)Math.Clamp((sum + Axis.Unit / 2) >> Axis.Bits, 0, 255);

    private static void FilterRow(ReadOnlySpan<byte> input, Span<byte> output, Axis? axis, PackedAxis? packed, bool vectorize)
    {
        if (packed != null)
        {
            packed.Filter(input, output);
            return;
        }
        if (axis is null)
        {
            input.CopyTo(output);
            return;
        }

        for (int x = 0; x < output.Length; x++)
        {
            var window = axis.Windows[x];
            output[x] = Dot(input.Slice(window.First, window.Count),
                axis.Weights.AsSpan(window.Offset, window.Count), vectorize);
        }
    }

    private static byte Dot(ReadOnlySpan<byte> samples, ReadOnlySpan<int> weights, bool vectorize)
    {
        int x = 0;
        int sum = 0;
        if (vectorize)
        {
            if (Vector512.IsHardwareAccelerated)
            {
                for (; x <= samples.Length - 16; x += 16)
                {
                    var values = Expand512(samples[x..]);
                    sum += Vector512.Dot(values, Vector512.Create(weights[x..]));
                }
            }
            if (Vector256.IsHardwareAccelerated)
            {
                for (; x <= samples.Length - 8; x += 8)
                {
                    var values = Expand256(samples[x..]);
                    sum += Vector256.Dot(values, Vector256.Create(weights[x..]));
                }
            }
            if (Vector128.IsHardwareAccelerated)
            {
                for (; x <= samples.Length - 4; x += 4)
                {
                    var values = Expand128(samples[x..]);
                    sum += Vector128.Dot(values, Vector128.Create(weights[x..]));
                }
            }
        }
        for (; x < samples.Length; x++)
        {
            sum += samples[x] * weights[x];
        }
        return Round(sum);
    }

    private static void Accumulate(ReadOnlySpan<byte> samples, int weight, Span<int> sums, bool vectorize)
    {
        int x = 0;
        if (vectorize && Vector128.IsHardwareAccelerated)
        {
            ref byte source = ref MemoryMarshal.GetReference(samples);
            ref int target = ref MemoryMarshal.GetReference(sums);
            if (Vector256.IsHardwareAccelerated)
            {
                var factor = Vector256.Create(weight);
                for (; x <= samples.Length - 16; x += 16)
                {
                    var bytes = Vector128.LoadUnsafe(ref source, (nuint)x);
                    var words = Vector256.WidenLower(bytes.ToVector256()).AsInt16();
                    var a = Vector256.LoadUnsafe(ref target, (nuint)x) + Vector256.WidenLower(words) * factor;
                    var b = Vector256.LoadUnsafe(ref target, (nuint)(x + 8)) + Vector256.WidenUpper(words) * factor;
                    a.StoreUnsafe(ref target, (nuint)x);
                    b.StoreUnsafe(ref target, (nuint)(x + 8));
                }
            }
            for (; x <= samples.Length - 8; x += 8)
            {
                var bytes = Vector64.LoadUnsafe(ref source, (nuint)x);
                var words = Vector128.WidenLower(bytes.ToVector128()).AsInt16();
                var a = Vector128.LoadUnsafe(ref target, (nuint)x) + Vector128.WidenLower(words) * weight;
                var b = Vector128.LoadUnsafe(ref target, (nuint)(x + 4)) + Vector128.WidenUpper(words) * weight;
                a.StoreUnsafe(ref target, (nuint)x);
                b.StoreUnsafe(ref target, (nuint)(x + 4));
            }
        }
        for (; x < samples.Length; x++)
        {
            sums[x] += samples[x] * weight;
        }
    }

    private static Vector128<int> Expand128(ReadOnlySpan<byte> samples)
    {
        uint packed = BitConverter.IsLittleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(samples)
            : BinaryPrimitives.ReadUInt32BigEndian(samples);
        return Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(packed).AsByte())).AsInt32();
    }

    private static Vector256<int> Expand256(ReadOnlySpan<byte> samples) =>
        Vector256.WidenLower(Vector256.WidenLower(Vector64.Create(samples).ToVector128().ToVector256())).AsInt32();

    private static Vector512<int> Expand512(ReadOnlySpan<byte> samples) =>
        Vector512.WidenLower(Vector512.WidenLower(Vector128.Create(samples).ToVector256().ToVector512())).AsInt32();

    // The alpha filter consumes one reconstructed row at a time. Reuse its scratch space between chroma planes.
    internal sealed class ExpandedRows : IDisposable
    {
        private readonly PlanarImage _source;
        private readonly Axis?[] _horizontal;
        private readonly Axis?[] _vertical;
        private readonly PackedAxis?[] _packed;
        private readonly Plane? _scratch;
        private readonly int[]? _sums;
        private readonly bool _vectorize;

        internal ExpandedRows(PlanarImage source, bool vectorize)
        {
            _source = source;
            _vectorize = vectorize;
            int count = source.ColorPlanes.Length;
            _horizontal = new Axis?[count];
            _vertical = new Axis?[count];
            _packed = new PackedAxis?[count];
            bool needed = false;
            for (int i = 0; i < count; i++)
            {
                var plane = source.ColorPlanes[i];
                if (plane.Width == source.Width && plane.Height == source.Height) { continue; }
                needed = true;
                var extent = source.ColorExtents[i];
                if (extent.Width != source.Width)
                {
                    _horizontal[i] = new Axis(extent.Width, source.Width);
                    _packed[i] = PackedAxis.Create(_horizontal[i], plane.Width, vectorize);
                }
                if (extent.Height != source.Height)
                {
                    _vertical[i] = new Axis(extent.Height, source.Height);
                }
            }
            if (needed)
            {
                _scratch = new Plane(source.Width, 1);
                _sums = new int[source.Width];
            }
        }

        internal ReadOnlySpan<byte> Read(int i, int y)
        {
            var input = _source.ColorPlanes[i];
            if (_horizontal[i] == null && _vertical[i] == null) { return input.Row(y); }
            var output = _scratch!.Row(0);
            if (_vertical[i] is not { } vertical)
            {
                FilterRow(input.Row(y), output, _horizontal[i], _packed[i], _vectorize);
                return output;
            }
            var window = vertical.Windows[y];
            var sums = _sums.AsSpan();
            sums.Clear();
            for (int j = 0; j < window.Count; j++)
            {
                FilterRow(input.Row(window.First + j), output, _horizontal[i], _packed[i], _vectorize);
                Accumulate(output, vertical.Weights[window.Offset + j], sums, _vectorize);
            }
            Finish(sums, output, _vectorize);
            return output;
        }

        public void Dispose() => _scratch?.Dispose();
    }
}
