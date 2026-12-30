using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ImageFormatter.Imaging.Processing;

// Split each Q20 coefficient exactly. The low part is zero on many integral reductions.
internal sealed class PackedAxis
{
    private readonly short[] _high;
    private readonly short[]? _low;
    private readonly bool[]? _residual;
    private readonly int[] _starts;
    private readonly int _step;
    private readonly int _width;
    private const int Shift = 6;

    internal static PackedAxis? Create(Axis? axis, int source, bool vectorize)
    {
        if (!vectorize || !BitConverter.IsLittleEndian || (!Sse2.IsSupported && !AdvSimd.Arm64.IsSupported) || axis == null || source < 16 || axis.Windows.Length < 4)
        {
            return null;
        }
        int count = 0;
        foreach (var window in axis.Windows)
        {
            count = Math.Max(count, window.Count);
            long magnitude = 0;
            foreach (int weight in axis.Weights.AsSpan(window.Offset, window.Count))
            {
                magnitude += Math.Abs((long)weight);
            }
            if (magnitude > Axis.Unit * 3 / 2) { return null; }
        }
        if (count > 512) { return null; }
        int step = count <= 4 ? 4 : count <= 8 ? 8 : (count + 15) & ~15;
        if (!Avx2.IsSupported) { step = (count + 7) & ~7; }
        if (step > source || axis.Windows.Length > Array.MaxLength / step || axis.Windows.Length > Array.MaxLength / 128) { return null; }
        return new(axis, source, step);
    }

    private PackedAxis(Axis axis, int source, int step)
    {
        _width = source;
        _step = step;
        _starts = new int[axis.Windows.Length];
        _high = new short[axis.Windows.Length * step];
        for (int x = 0; x < _starts.Length; x++)
        {
            var window = axis.Windows[x];
            int start = _starts[x] = Math.Min(window.First, source - step);
            int offset = x * step + window.First - start;
            for (int j = 0; j < window.Count; j++)
            {
                int weight = axis.Weights[window.Offset + j];
                int high = (weight + 32) >> Shift;
                int low = weight - (high << Shift);
                _high[offset + j] = (short)high;
                if (low != 0)
                {
                    if (!Avx2.IsSupported)
                    {
                        _residual ??= new bool[(_starts.Length + 3) / 4];
                        _residual[x / 4] = true;
                    }
                    _low ??= new short[_high.Length];
                    _low[offset + j] = (short)low;
                }
            }
        }
        if (Ssse3.IsSupported || AdvSimd.Arm64.IsSupported) { _pairs = Group(source); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Pair(ref byte sample, ref short weight)
    {
        var values = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref sample));
        return Avx2.MultiplyAddAdjacent(values, Vector256.LoadUnsafe(ref weight));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Pair(ref byte sample, ref short high, ref short low)
    {
        var values = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref sample));
        var a = Avx2.MultiplyAddAdjacent(values, Vector256.LoadUnsafe(ref high));
        var b = Avx2.MultiplyAddAdjacent(values, Vector256.LoadUnsafe(ref low));
        return (a << Shift) + b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Wide(ref byte sample, ref short high, ref short low) =>
        Pair(ref sample, ref high, ref low) +
        Pair(ref Unsafe.Add(ref sample, 16), ref Unsafe.Add(ref high, 16), ref Unsafe.Add(ref low, 16));

    internal void Filter(ReadOnlySpan<byte> input, Span<byte> output)
    {
        if (input.Length != _width || output.Length != _starts.Length)
        {
            throw new ArgumentException("Incompatible filter row.");
        }
        if (!Avx2.IsSupported)
        {
            int i = _pairs == null ? 0 : Groups128(input, default, output, _pairs);
            if (_step == 16 && (Ssse3.IsSupported || AdvSimd.Arm64.IsSupported))
            {
                ref byte data = ref MemoryMarshal.GetReference(input);
                for (; i <= _starts.Length - 4; i += 4)
                {
                    if (_residual != null && _residual[i / 4])
                    {
                        for (int k = i; k < i + 4; k++)
                        {
                            long sum = Dot128(input.Slice(_starts[k], _step), default, k * _step);
                            output[k] = (byte)Math.Clamp((sum + Axis.Unit / 2) >> Axis.Bits, 0, 255);
                        }
                        continue;
                    }
                    var sums = Four128(ref data, default, i);
                    var rounded = (sums + Vector128.Create(8192)) >> 14;
                    if (Sse2.IsSupported)
                    {
                        var words = Sse2.PackSignedSaturate(rounded, rounded);
                        WriteUInt32LittleEndian(output[i..], Sse2.PackUnsignedSaturate(words, words).AsUInt32().ToScalar());
                    }
                    else
                    {
                        rounded = Vector128.Clamp(rounded, Vector128<int>.Zero, Vector128.Create(255));
                        output[i] = (byte)rounded[0];
                        output[i + 1] = (byte)rounded[1];
                        output[i + 2] = (byte)rounded[2];
                        output[i + 3] = (byte)rounded[3];
                    }
                }
            }
            for (; i < _starts.Length; i++)
            {
                long sum = Dot128(input.Slice(_starts[i], _step), default, i * _step);
                output[i] = (byte)Math.Clamp((sum + Axis.Unit / 2) >> Axis.Bits, 0, 255);
            }
            return;
        }
        var starts = _starts;
        var high = _high;
        var low = _low;
        int x = _pairs == null ? 0 : FilterGroups(input, output, _pairs);
        if (_step == 16 && low == null)
        {
            for (; x <= starts.Length - 4; x += 4)
            {
                ref byte data = ref MemoryMarshal.GetReference(input);
                int p = x * 16;
                var a = Pair(ref Unsafe.Add(ref data, starts[x]), ref high[p]);
                var b = Pair(ref Unsafe.Add(ref data, starts[x + 1]), ref high[p + 16]);
                var c = Pair(ref Unsafe.Add(ref data, starts[x + 2]), ref high[p + 32]);
                var d = Pair(ref Unsafe.Add(ref data, starts[x + 3]), ref high[p + 48]);
                Store(output, x, a, b, c, d, 14);
            }
        }
        if (_step == 16 && low != null)
        {
            for (; x <= starts.Length - 4; x += 4)
            {
                ref byte data = ref MemoryMarshal.GetReference(input);
                int p = x * 16;
                var a = Pair(ref Unsafe.Add(ref data, starts[x]), ref high[p], ref low[p]);
                var b = Pair(ref Unsafe.Add(ref data, starts[x + 1]), ref high[p + 16], ref low[p + 16]);
                var c = Pair(ref Unsafe.Add(ref data, starts[x + 2]), ref high[p + 32], ref low[p + 32]);
                var d = Pair(ref Unsafe.Add(ref data, starts[x + 3]), ref high[p + 48], ref low[p + 48]);
                Store(output, x, a, b, c, d, 20);
            }
        }
        if (_step == 32 && low != null)
        {
            for (; x <= starts.Length - 4; x += 4)
            {
                ref byte data = ref MemoryMarshal.GetReference(input);
                int p = x * 32;
                var a = Wide(ref Unsafe.Add(ref data, starts[x]), ref high[p], ref low[p]);
                var b = Wide(ref Unsafe.Add(ref data, starts[x + 1]), ref high[p + 32], ref low[p + 32]);
                var c = Wide(ref Unsafe.Add(ref data, starts[x + 2]), ref high[p + 64], ref low[p + 64]);
                var d = Wide(ref Unsafe.Add(ref data, starts[x + 3]), ref high[p + 96], ref low[p + 96]);
                Store(output, x, a, b, c, d, 20);
            }
        }
        for (; x < starts.Length; x++)
        {
            int sum = Dot(input.Slice(starts[x], _step), x * _step);
            output[x] = (byte)Math.Clamp((sum + Axis.Unit / 2) >> Axis.Bits, 0, 255);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Span<byte> output, int x, Vector256<int> a, Vector256<int> b,
        Vector256<int> c, Vector256<int> d, int bits)
    {
        var totals = (Reduce(a, b, c, d) + Vector128.Create(1 << (bits - 1))) >> bits;
        var words = Sse2.PackSignedSaturate(totals, totals);
        WriteUInt32LittleEndian(output[x..],
            Sse2.PackUnsignedSaturate(words, words).AsUInt32().ToScalar());
    }

    private int Dot(ReadOnlySpan<byte> samples, int offset)
    {
        var total = Vector256<int>.Zero;
        int j = 0;
        ref byte data = ref MemoryMarshal.GetReference(samples);
        for (; j <= samples.Length - 16; j += 16)
        {
            total += _low == null
                ? Pair(ref Unsafe.Add(ref data, j), ref _high[offset + j]) << Shift
                : Pair(ref Unsafe.Add(ref data, j), ref _high[offset + j], ref _low[offset + j]);
        }
        var sum = total.GetLower() + total.GetUpper();
        if (samples.Length == 4)
        {
            int value = 0;
            for (int k = 0; k < 4; k++)
            {
                value += samples[k] * ((_high[offset + k] << Shift) + (_low?[offset + k] ?? 0));
            }
            return value;
        }
        if (j < samples.Length)
        {
            var values = Vector128.WidenLower(Vector64.LoadUnsafe(ref data, (nuint)j).ToVector128()).AsInt16();
            sum += Sse2.MultiplyAddAdjacent(values, Vector128.LoadUnsafe(ref _high[offset + j])) << Shift;
            if (_low != null)
            {
                sum += Sse2.MultiplyAddAdjacent(values, Vector128.LoadUnsafe(ref _low[offset + j]));
            }
        }
        return Vector128.Sum(sum);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WideWeighted(ReadOnlySpan<byte> samples, ReadOnlySpan<byte> alpha, int x, int p,
        out Vector256<int> high, out Vector256<int> low)
    {
        var a = Load(samples, alpha, x);
        var b = Load(samples, alpha, x + 16);
        high = Avx2.MultiplyAddAdjacent(a, Vector256.LoadUnsafe(ref _high[p])) +
            Avx2.MultiplyAddAdjacent(b, Vector256.LoadUnsafe(ref _high[p + 16]));
        low = _low == null ? default :
            Avx2.MultiplyAddAdjacent(a, Vector256.LoadUnsafe(ref _low[p])) +
            Avx2.MultiplyAddAdjacent(b, Vector256.LoadUnsafe(ref _low[p + 16]));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Reduce(Vector256<int> a, Vector256<int> b, Vector256<int> c, Vector256<int> d)
    {
        var pairs = Avx2.HorizontalAdd(Avx2.HorizontalAdd(a, b), Avx2.HorizontalAdd(c, d));
        return pairs.GetLower() + pairs.GetUpper();
    }

    internal void Weighted(ReadOnlySpan<byte> samples, ReadOnlySpan<byte> alpha, Span<byte> result)
    {
        if (samples.Length != _width || (!alpha.IsEmpty && alpha.Length != _width) || result.Length != _starts.Length * 4)
        {
            throw new ArgumentException("Incompatible weighted row.");
        }
        if (!Avx2.IsSupported)
        {
            int i = _pairs == null ? 0 : Groups128(samples, alpha, result, _pairs, weighted: true);
            if (_step == 16 && (Ssse3.IsSupported || AdvSimd.Arm64.IsSupported))
            {
                ref byte data = ref MemoryMarshal.GetReference(samples);
                for (; i <= _starts.Length - 4; i += 4)
                {
                    if (_residual != null && _residual[i / 4])
                    {
                        for (int k = i; k < i + 4; k++)
                        {
                            var mask = alpha.IsEmpty ? default : alpha.Slice(_starts[k], 16);
                            long sum = Dot128(samples.Slice(_starts[k], 16), mask, k * 16);
                            WriteSingleLittleEndian(result[(k * 4)..], (float)sum / Axis.Unit);
                        }
                        continue;
                    }
                    var totals = Four128(ref data, alpha, i);
                    if (!alpha.IsEmpty) { totals += Vector128.Create(32768 << 14); }
                    var values = Vector128.ConvertToSingle(totals) * (1f / 16384);
                    values.AsByte().CopyTo(result[(i * 4)..]);
                }
            }
            for (; i < _starts.Length; i++)
            {
                var mask = alpha.IsEmpty ? default : alpha.Slice(_starts[i], _step);
                long sum = Dot128(samples.Slice(_starts[i], _step), mask, i * _step);
                WriteSingleLittleEndian(result[(i * 4)..], (float)sum / Axis.Unit);
            }
            return;
        }
        var output = MemoryMarshal.Cast<byte, float>(result);
        int x = _pairs == null ? 0 : WeightedGroups(samples, alpha, output, _pairs);
        if (_step == 32)
        {
            for (; x <= output.Length - 4; x += 4)
            {
                int p = x * 32;
                WideWeighted(samples, alpha, _starts[x], p, out var a, out var aLow);
                WideWeighted(samples, alpha, _starts[x + 1], p + 32, out var b, out var bLow);
                WideWeighted(samples, alpha, _starts[x + 2], p + 64, out var c, out var cLow);
                WideWeighted(samples, alpha, _starts[x + 3], p + 96, out var d, out var dLow);
                StoreFloat(output[x..], Reduce(a, b, c, d), Reduce(aLow, bLow, cLow, dLow), alpha.IsEmpty);
            }
        }
        if (_step == 16)
        {
            for (; x <= output.Length - 4; x += 4)
            {
                var a = Load(samples, alpha, _starts[x]);
                var b = Load(samples, alpha, _starts[x + 1]);
                var c = Load(samples, alpha, _starts[x + 2]);
                var d = Load(samples, alpha, _starts[x + 3]);
                int p = x * 16;
                var high = Combine(a, b, c, d, ref _high[p]);
                var totals = Avx.ConvertToVector256Double(high) * 64;
                if (_low != null)
                {
                    totals += Avx.ConvertToVector256Double(Combine(a, b, c, d, ref _low[p]));
                }
                if (!alpha.IsEmpty) { totals += Vector256.Create(32768.0 * Axis.Unit); }
                Avx.ConvertToVector128Single(totals * (1.0 / Axis.Unit)).CopyTo(output[x..]);
            }
        }
        for (; x < output.Length; x++)
        {
            int start = _starts[x];
            int p = x * _step;
            if (_step == 4)
            {
                long sum = 0;
                for (int j = 0; j < 4; j++)
                {
                    int value = samples[start + j] * (alpha.IsEmpty ? 1 : alpha[start + j]);
                    sum += (long)value * ((_high[p + j] << Shift) + (_low?[p + j] ?? 0));
                }
                output[x] = (float)sum / Axis.Unit;
                continue;
            }
            var upper = Vector256<int>.Zero;
            var lower = Vector256<int>.Zero;
            int k = 0;
            for (; k <= _step - 16; k += 16)
            {
                var values = Load(samples, alpha, start + k);
                upper += Avx2.MultiplyAddAdjacent(values, Vector256.LoadUnsafe(ref _high[p + k]));
                if (_low != null) { lower += Avx2.MultiplyAddAdjacent(values, Vector256.LoadUnsafe(ref _low[p + k])); }
            }
            var hi = upper.GetLower() + upper.GetUpper();
            var lo = lower.GetLower() + lower.GetUpper();
            if (k < _step)
            {
                var values = Vector128.WidenLower(Vector64.Create(samples[(start + k)..]).ToVector128()).AsInt16();
                if (!alpha.IsEmpty)
                {
                    var weights = Vector128.WidenLower(Vector64.Create(alpha[(start + k)..]).ToVector128()).AsInt16();
                    values = (values.AsUInt16() * weights.AsUInt16()).AsInt16() ^ Vector128.Create(short.MinValue);
                }
                hi += Sse2.MultiplyAddAdjacent(values, Vector128.LoadUnsafe(ref _high[p + k]));
                if (_low != null) { lo += Sse2.MultiplyAddAdjacent(values, Vector128.LoadUnsafe(ref _low[p + k])); }
            }
            long total = (long)Vector128.Sum(hi) * 64 + Vector128.Sum(lo);
            if (!alpha.IsEmpty) { total += 32768L * Axis.Unit; }
            output[x] = (float)total / Axis.Unit;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Load(ReadOnlySpan<byte> samples, ReadOnlySpan<byte> alpha, int x)
    {
        var values = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(samples), (nuint)x));
        if (alpha.IsEmpty) { return values; }
        var weights = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(alpha), (nuint)x));
        // Rebase the unsigned product at 32768 so signed pair multiplies preserve all sixteen bits.
        return (values.AsUInt16() * weights.AsUInt16()).AsInt16() ^ Vector256.Create(short.MinValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Combine(Vector256<short> a, Vector256<short> b, Vector256<short> c, Vector256<short> d, ref short start)
    {
        var first = Avx2.HorizontalAdd(Avx2.MultiplyAddAdjacent(a, Vector256.LoadUnsafe(ref start)),
            Avx2.MultiplyAddAdjacent(b, Vector256.LoadUnsafe(ref start, 16)));
        var second = Avx2.HorizontalAdd(Avx2.MultiplyAddAdjacent(c, Vector256.LoadUnsafe(ref start, 32)),
            Avx2.MultiplyAddAdjacent(d, Vector256.LoadUnsafe(ref start, 48)));
        var pairs = Avx2.HorizontalAdd(first, second);
        return pairs.GetLower() + pairs.GetUpper();
    }

    // Each shuffle places eight adjacent sample pairs in output order.
    private readonly record struct TapPairs(int Start, Vector128<byte> Mask, Vector256<short> High, Vector256<short> Low);
    private readonly TapPairs[]? _pairs;
    private int PairCount => _step / 2;

    private TapPairs[]? Group(int source)
    {
        if (_step > 8 || _starts.Length < 8) { return null; }
        var result = new TapPairs[(_starts.Length / 8) * PairCount];
        Span<byte> mask = stackalloc byte[16];
        Span<short> high = stackalloc short[16];
        Span<short> low = stackalloc short[16];
        int p = 0;
        for (int x = 0; x <= _starts.Length - 8; x += 8)
        {
            for (int k = 0; k < PairCount * 2; k += 2)
            {
                int start = Math.Min(source - 16, _starts[x] + k);
                for (int i = 0; i < 16; i++)
                {
                    int sample = x + i / 2;
                    int relative = _starts[sample] + k + (i & 1) - start;
                    if ((uint)relative >= 16) { return null; }
                    mask[i] = (byte)relative;
                    int index = sample * _step + k + (i & 1);
                    high[i] = _high[index];
                    low[i] = _low?[index] ?? 0;
                }
                result[p++] = new(start, Vector128.Create((ReadOnlySpan<byte>)mask),
                    Vector256.Create((ReadOnlySpan<short>)high), Vector256.Create((ReadOnlySpan<short>)low));
            }
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Gather(ref byte data, in TapPairs pair)
    {
        var bytes = Vector128.LoadUnsafe(ref data, (nuint)pair.Start);
        return Avx2.ConvertToVector256Int16(Ssse3.Shuffle(bytes, pair.Mask));
    }

    private int Groups128(ReadOnlySpan<byte> input, ReadOnlySpan<byte> alpha, Span<byte> output, TapPairs[] pairs,
        bool weighted = false)
    {
        int x = 0;
        ref byte data = ref MemoryMarshal.GetReference(input);
        ref byte mask = ref MemoryMarshal.GetReference(alpha);
        for (int p = 0; p < pairs.Length;)
        {
            var a = Vector128<int>.Zero;
            var b = Vector128<int>.Zero;
            var c = Vector128<int>.Zero;
            var d = Vector128<int>.Zero;
            for (int k = 0; k < PairCount; k++)
            {
                ref readonly var pair = ref pairs[p++];
                var samples = Shuffle(ref data, in pair);
                var first = Vector128.WidenLower(samples).AsInt16();
                var second = Vector128.WidenUpper(samples).AsInt16();
                if (!alpha.IsEmpty)
                {
                    var weights = Shuffle(ref mask, in pair);
                    first = (first.AsUInt16() * Vector128.WidenLower(weights)).AsInt16() ^ Vector128.Create(short.MinValue);
                    second = (second.AsUInt16() * Vector128.WidenUpper(weights)).AsInt16() ^ Vector128.Create(short.MinValue);
                }
                a += Pair128(first, pair.High.GetLower());
                b += Pair128(second, pair.High.GetUpper());
                c += Pair128(first, pair.Low.GetLower());
                d += Pair128(second, pair.Low.GetUpper());
            }
            if (weighted)
            {
                Store128(output[(4 * x)..], a, c, alpha.IsEmpty);
                Store128(output[(4 * x + 16)..], b, d, alpha.IsEmpty);
            }
            else
            {
                var bias = Vector128.Create(Axis.Unit / 2);
                var lo = ((a << Shift) + c + bias) >> Axis.Bits;
                var hi = ((b << Shift) + d + bias) >> Axis.Bits;
                if (Sse2.IsSupported)
                {
                    var words = Sse2.PackSignedSaturate(lo, hi);
                    Sse2.PackUnsignedSaturate(words, words).GetLower().CopyTo(output[x..]);
                }
                else
                {
                    var words = Vector128.Narrow(Vector128.Clamp(lo, Vector128<int>.Zero, Vector128.Create(255)),
                        Vector128.Clamp(hi, Vector128<int>.Zero, Vector128.Create(255))).AsUInt16();
                    Vector128.Narrow(words, words).GetLower().CopyTo(output[x..]);
                }
            }
            x += 8;
        }
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Shuffle(ref byte data, in TapPairs pair)
    {
        var bytes = Vector128.LoadUnsafe(ref data, (nuint)pair.Start);
        return Ssse3.IsSupported ? Ssse3.Shuffle(bytes, pair.Mask) : AdvSimd.Arm64.VectorTableLookup(bytes, pair.Mask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store128(Span<byte> output, Vector128<int> hi, Vector128<int> lo, bool coverage)
    {
        var bias = Vector128.Create(coverage ? 0.0 : 32768.0 * Axis.Unit);
        if (Sse2.IsSupported)
        {
            var first = Sse2.ConvertToVector128Double(hi) * 64 + Sse2.ConvertToVector128Double(lo) + bias;
            var second = Sse2.ConvertToVector128Double(Sse2.Shuffle(hi, 0x4e)) * 64 +
                Sse2.ConvertToVector128Double(Sse2.Shuffle(lo, 0x4e)) + bias;
            (Vector128.Narrow(first, second) * (1f / Axis.Unit)).AsByte().CopyTo(output);
            return;
        }
        var a = Vector128.ConvertToDouble(Vector128.WidenLower(hi)) * 64 +
            Vector128.ConvertToDouble(Vector128.WidenLower(lo)) + bias;
        var b = Vector128.ConvertToDouble(Vector128.WidenUpper(hi)) * 64 +
            Vector128.ConvertToDouble(Vector128.WidenUpper(lo)) + bias;
        (Vector128.Narrow(a, b) * (1f / Axis.Unit)).AsByte().CopyTo(output);
    }

    private int FilterGroups(ReadOnlySpan<byte> input, Span<byte> output, TapPairs[] pairs)
    {
        int x = 0;
        ref byte data = ref MemoryMarshal.GetReference(input);
        for (int p = 0; p < pairs.Length;)
        {
            var hi = Vector256<int>.Zero;
            var lo = Vector256<int>.Zero;
            for (int k = 0; k < PairCount; k++)
            {
                ref readonly var pair = ref pairs[p++];
                var samples = Gather(ref data, in pair);
                hi += Avx2.MultiplyAddAdjacent(samples, pair.High);
                lo += Avx2.MultiplyAddAdjacent(samples, pair.Low);
            }
            var sums = ((hi << Shift) + lo + Vector256.Create(Axis.Unit / 2)) >> Axis.Bits;
            var words = Sse2.PackSignedSaturate(sums.GetLower(), sums.GetUpper());
            Sse2.PackUnsignedSaturate(words, words).GetLower().CopyTo(output[x..]);
            x += 8;
        }
        return x;
    }

    private int WeightedGroups(ReadOnlySpan<byte> input, ReadOnlySpan<byte> alpha, Span<float> output, TapPairs[] pairs)
    {
        int x = 0;
        ref byte data = ref MemoryMarshal.GetReference(input);
        ref byte mask = ref MemoryMarshal.GetReference(alpha);
        for (int p = 0; p < pairs.Length;)
        {
            var hi = Vector256<int>.Zero;
            var lo = Vector256<int>.Zero;
            for (int k = 0; k < PairCount; k++)
            {
                ref readonly var pair = ref pairs[p++];
                var samples = Gather(ref data, in pair);
                if (!alpha.IsEmpty)
                {
                    samples = (samples.AsUInt16() * Gather(ref mask, in pair).AsUInt16()).AsInt16() ^ Vector256.Create(short.MinValue);
                }
                hi += Avx2.MultiplyAddAdjacent(samples, pair.High);
                lo += Avx2.MultiplyAddAdjacent(samples, pair.Low);
            }
            StoreFloat(output[x..], hi.GetLower(), lo.GetLower(), alpha.IsEmpty);
            StoreFloat(output[(x + 4)..], hi.GetUpper(), lo.GetUpper(), alpha.IsEmpty);
            x += 8;
        }
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreFloat(Span<float> output, Vector128<int> hi, Vector128<int> lo, bool coverage)
    {
        var totals = Avx.ConvertToVector256Double(hi) * 64 + Avx.ConvertToVector256Double(lo);
        if (!coverage) { totals += Vector256.Create(32768.0 * Axis.Unit); }
        Avx.ConvertToVector128Single(totals * (1.0 / Axis.Unit)).CopyTo(output);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector128<int> Four128(ref byte data, ReadOnlySpan<byte> mask, int index)
    {
        var a = Products128(ref data, mask, index);
        var b = Products128(ref data, mask, index + 1);
        var c = Products128(ref data, mask, index + 2);
        var d = Products128(ref data, mask, index + 3);
        return AddPairs(AddPairs(a, b), AddPairs(c, d));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector128<int> Products128(ref byte data, ReadOnlySpan<byte> mask, int index)
    {
        var samples = Vector128.LoadUnsafe(ref data, (nuint)_starts[index]);
        var first = Vector128.WidenLower(samples).AsInt16();
        var second = Vector128.WidenUpper(samples).AsInt16();
        if (!mask.IsEmpty)
        {
            var alpha = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(mask), (nuint)_starts[index]);
            first = (first.AsUInt16() * Vector128.WidenLower(alpha)).AsInt16() ^ Vector128.Create(short.MinValue);
            second = (second.AsUInt16() * Vector128.WidenUpper(alpha)).AsInt16() ^ Vector128.Create(short.MinValue);
        }
        int offset = index * 16;
        return Pair128(first, Vector128.LoadUnsafe(ref _high[offset])) +
            Pair128(second, Vector128.LoadUnsafe(ref _high[offset + 8]));
    }

    private static Vector128<int> AddPairs(Vector128<int> a, Vector128<int> b) =>
        Ssse3.IsSupported ? Ssse3.HorizontalAdd(a, b) : AdvSimd.Arm64.AddPairwise(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Pair128(Vector128<short> samples, Vector128<short> weights)
    {
        if (Sse2.IsSupported) { return Sse2.MultiplyAddAdjacent(samples, weights); }
        var lo = AdvSimd.MultiplyWideningLower(samples.GetLower(), weights.GetLower());
        var hi = AdvSimd.MultiplyWideningUpper(samples, weights);
        return AdvSimd.Arm64.AddPairwise(lo, hi);
    }

    private long Dot128(ReadOnlySpan<byte> samples, ReadOnlySpan<byte> mask, int offset)
    {
        bool hasResidual = _residual != null && _residual[offset / _step / 4];
        var upper = Vector128<int>.Zero;
        var lower = Vector128<int>.Zero;
        for (int j = 0; j < samples.Length; j += 8)
        {
            var values = Vector128.WidenLower(Vector64.Create(samples[j..]).ToVector128());
            if (!mask.IsEmpty)
            {
                var alpha = Vector128.WidenLower(Vector64.Create(mask[j..]).ToVector128());
                values = (values * alpha) ^ Vector128.Create((ushort)32768);
            }
            upper += Pair128(values.AsInt16(), Vector128.LoadUnsafe(ref _high[offset + j]));
            if (hasResidual)
            {
                lower += Pair128(values.AsInt16(), Vector128.LoadUnsafe(ref _low![offset + j]));
            }
        }
        long total = (long)Vector128.Sum(upper) * 64 + Vector128.Sum(lower);
        return mask.IsEmpty ? total : total + 32768L * Axis.Unit;
    }
}
