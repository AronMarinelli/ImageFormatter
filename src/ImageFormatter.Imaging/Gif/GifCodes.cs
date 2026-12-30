using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace ImageFormatter.Imaging.Gif;

internal sealed class GifCodes
{
    private readonly int[] _phrases = new int[16384];
    private int _entries;
    private readonly byte[] _block = new byte[252];
    private readonly IBufferWriter<byte> _output;
    private readonly int _clear;
    private int _size;
    private int _phrase = -1;
    private ulong _bits;
    private int _count;
    private int _length;

    public GifCodes(IBufferWriter<byte> output, int minimum)
    {
        _output = output;
        _clear = 1 << minimum;
        _size = minimum + 1;
        Put(_clear);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Append(byte index)
    {
        if (_phrase < 0)
        {
            _phrase = index;
            return;
        }
        int key = _phrase << 8 | index;
        int slot = (int)((uint)key * 2654435769u >> 18);
        while (_phrases[slot] != 0)
        {
            int entry = _phrases[slot];
            if (entry >>> 12 == key)
            {
                _phrase = entry & 4095;
                return;
            }
            slot = (slot + 1) & 16383;
        }
        int free = EmitPhrase();
        if (free < 4096)
        {
            _phrases[slot] = key << 12 | free;
            _entries++;
        }
        else
        {
            Put(_clear);
            Array.Clear(_phrases);
            _entries = 0;
            _size = System.Numerics.BitOperations.Log2((uint)_clear) + 1;
        }
        _phrase = index;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int EmitPhrase()
    {
        Put(_phrase);
        int free = _clear + 2 + _entries;
        // The reader learns the last phrase only after receiving this code.
        if (free == 1 << _size && _size < 12)
        {
            _size++;
        }
        return free;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Put(int code)
    {
        _bits |= (ulong)code << _count;
        _count += _size;
        if (_count >= 32)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(_block.AsSpan(_length), (uint)_bits);
            _length += 4;
            if (_length == _block.Length)
            {
                Flush();
            }
            _bits >>= 32;
            _count -= 32;
        }
    }

    private void Flush()
    {
        var target = _output.GetSpan(_length + 1);
        target[0] = (byte)_length;
        _block.AsSpan(0, _length).CopyTo(target[1..]);
        _output.Advance(_length + 1);
        _length = 0;
    }

    public void Finish()
    {
        EmitPhrase();
        Put(_clear + 1);
        while (_count > 0)
        {
            _block[_length++] = (byte)_bits;
            _bits >>= 8;
            _count -= 8;
        }
        if (_length != 0)
        {
            Flush();
        }
        Flush();
    }
}
