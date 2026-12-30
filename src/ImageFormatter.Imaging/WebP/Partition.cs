using System.Buffers;
using System.Numerics;

namespace ImageFormatter.Imaging.WebP;

internal sealed class Partition : IDisposable
{
    private byte[] _bytes = ArrayPool<byte>.Shared.Rent(4096);
    private int _range = 255;
    private int _low;
    private int _pending;
    internal int Length { get; private set; }

    internal void Reset()
    {
        _range = 255;
        _low = _pending = Length = 0;
    }

    // RFC 6386 7.3.
    internal void Bit(bool one, int probability = 128)
    {
        int split = 1 + ((_range - 1) * probability >> 8);
        if (one)
        {
            _low += split;
            _range -= split;
        }
        else
        {
            _range = split;
        }

        int shift = BitOperations.LeadingZeroCount((uint)_range) - 24;
        _range <<= shift;
        _low <<= shift;
        _pending += shift;
        if (_pending >= 8)
        {
            _pending -= 8;
            int value = _low >> (8 + _pending);
            _low &= (256 << _pending) - 1;
            if (value >= 256)
            {
                int i = Length;
                while (++_bytes[--i] == 0) { }
            }

            if (Length == _bytes.Length)
            {
                byte[] next = ArrayPool<byte>.Shared.Rent(Length * 2);
                _bytes.CopyTo(next, 0);
                ArrayPool<byte>.Shared.Return(_bytes);
                _bytes = next;
            }

            _bytes[Length++] = (byte)value;
        }
    }

    internal void Literal(int value, int bits)
    {
        for (int i = bits - 1; i >= 0; i--)
        {
            Bit(((value >> i) & 1) != 0);
        }
    }

    internal ReadOnlySpan<byte> Finish()
    {
        Literal(0, 32);
        return _bytes.AsSpan(0, Length);
    }

    public void Dispose() => ArrayPool<byte>.Shared.Return(_bytes);
}
