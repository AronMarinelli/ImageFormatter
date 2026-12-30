using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace ImageFormatter.Imaging.Jpeg.Encoding;

internal sealed class Huffman
{
    internal long[] Frequency { get; } = new long[256];
    internal int[] Length { get; } = new int[256];
    internal int[] Code { get; } = new int[256];
    internal List<int> Symbols { get; } = [];
    internal int[] Counts { get; } = new int[257];

    internal void Build()
    {
        var queue = new PriorityQueue<int, (long Weight, int Tie)>();
        for (int i = 0; i < 256; i++)
        {
            if (Frequency[i] > 0)
            {
                Symbols.Add(i);
                queue.Enqueue(i, (Frequency[i], -i));
            }
        }

        // T.81 K.2 reserves the all-ones code for fill bits.
        queue.Enqueue(256, (1, -256));
        Span<int> parent = stackalloc int[513];
        int root = 256;
        while (queue.Count > 1)
        {
            queue.TryDequeue(out int a, out var first);
            queue.TryDequeue(out int b, out var second);
            parent[a] = parent[b] = ++root;
            queue.Enqueue(root, (first.Weight + second.Weight, -root));
        }

        Symbols.Add(256);
        foreach (int leaf in Symbols)
        {
            int depth = 0;
            for (int i = leaf; i != root; i = parent[i])
            {
                depth++;
            }

            Counts[depth]++;
        }

        Symbols.RemoveAt(Symbols.Count - 1);
        for (int depth = 256; depth > 16; depth--)
        {
            while (Counts[depth] > 0)
            {
                int split = depth - 2;
                while (Counts[split] == 0)
                {
                    split--;
                }

                Counts[split]--;
                Counts[split + 1] += 2;
                Counts[depth] -= 2;
                Counts[depth - 1]++;
            }
        }

        Counts[Array.FindLastIndex(Counts, n => n > 0)]--;
        Symbols.Sort((a, b) => Frequency[a] == Frequency[b] ? a.CompareTo(b) : Frequency[b].CompareTo(Frequency[a]));
        int index = 0;
        int code = 0;
        for (int depth = 1; depth <= 16; depth++)
        {
            code *= 2;
            for (int j = 0; j < Counts[depth]; j++)
            {
                int symbol = Symbols[index++];
                Length[symbol] = depth;
                Code[symbol] = code++;
            }
        }
    }
}

internal sealed class JpegOutput(IBufferWriter<byte>? destination, byte[]? buffer)
{
    private readonly byte[] _buffer = buffer ?? new byte[4096];
    private int _used;
    private ulong _bits;
    private int _pending;
    internal long Size { get; private set; }

    internal void Flush()
    {
        destination?.Write(_buffer.AsSpan(0, _used));
        _used = 0;
    }

    internal void Put(int value)
    {
        Size++;
        if (buffer != null || destination != null)
        {
            _buffer[_used++] = (byte)value;
            if (_used == _buffer.Length)
            {
                Flush();
            }
        }
    }

    internal void Word(int value)
    {
        Put(value >> 8);
        Put(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Bits(int value, int count)
    {
        _bits = (_bits << count) | (uint)value;
        _pending += count;
        if (_pending >= 32)
        {
            _pending -= 32;
            EmitWord((uint)(_bits >> _pending));
        }
    }

    private void EmitWord(uint word)
    {
        uint inverted = ~word;
        if (((inverted - 0x01010101u) & ~inverted & 0x80808080u) == 0 && _used <= _buffer.Length - 4)
        {
            BinaryPrimitives.WriteUInt32BigEndian(_buffer.AsSpan(_used, 4), word);
            _used += 4;
            Size += 4;
            if (_used == _buffer.Length)
            {
                Flush();
            }
        }
        else
        {
            Stuff((byte)(word >> 24));
            Stuff((byte)(word >> 16));
            Stuff((byte)(word >> 8));
            Stuff((byte)word);
        }
    }

    private void Stuff(byte value)
    {
        Put(value);
        if (value == 255)
        {
            Put(0);
        }
    }

    internal void Align()
    {
        int pad = (8 - _pending) & 7;
        Bits((1 << pad) - 1, pad);
        while (_pending > 0)
        {
            _pending -= 8;
            Stuff((byte)(_bits >> _pending));
        }
    }
}
