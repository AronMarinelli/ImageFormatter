using System.Buffers.Binary;

namespace ImageFormatter.Imaging.Gif;

internal readonly record struct GifLimits(long MaximumPixels, long MaximumWorkingBytes, long MaximumWork, int MaximumFrames);

/// <summary>Keep the source immutable. The decoder owns Current until the next MoveNext or disposal.</summary>
internal sealed class GifDecoder : IDisposable
{
    private readonly ReadOnlyMemory<byte> _source;
    private readonly GifLimits _limits;
    private readonly ReadOnlyMemory<byte> _global;
    private bool _truncated;
    private bool _completed;
    private CancellationToken _token;
    private long _pixels;
    private long _work;
    private int _offset;
    private int _frames;
    private int _transparent = -1;
    private int _disposal;
    private PlanarImage? _canvas;
    private PlanarImage? _saved;
    private Rectangle _area;
    private bool _ended;

    private readonly record struct Rectangle(int X, int Y, int Width, int Height);

    public GifDecoder(ReadOnlyMemory<byte> source, GifLimits limits)
    {
        _source = source;
        _limits = limits;
        _pixels = limits.MaximumPixels;
        _work = limits.MaximumWork;
        var signature = Take(6).Span;
        Require(signature.SequenceEqual("GIF89a"u8) || signature.SequenceEqual("GIF87a"u8));
        Width = Word();
        Height = Word();
        int flags = Next();
        Next();
        Next();
        _global = Table(flags);
        if (Width == 0 || Height == 0)
        {
            Require(FindImage());
            var first = Descriptor();
            Width = Width == 0 ? first.X + first.Width : Width;
            Height = Height == 0 ? first.Y + first.Height : Height;
            _offset -= 9;
        }
        CheckCanvas(1);
    }

    public int Width { get; }
    public int Height { get; }
    public int? Repetitions { get; private set; }
    public int DelayHundredths { get; private set; }
    public PlanarImage Current { get; private set; } = null!;

    private static void Require(bool valid)
    {
        if (!valid)
        {
            throw new InvalidImageException("Malformed GIF.");
        }
    }

    private void CheckCanvas(int copies)
    {
        long stride = (Width + Plane.StrideAlignment - 1) / Plane.StrideAlignment * Plane.StrideAlignment;
        long length = stride * Height;
        Require(length > 0);
        InvalidImageException.RequireLimit((long)Width * Height <= _pixels && _frames < _limits.MaximumFrames);
        InvalidImageException.RequireMemory(length <= Array.MaxLength && length * 4 * copies <= _limits.MaximumWorkingBytes);
    }

    private ReadOnlyMemory<byte> Take(int length)
    {
        if (length > _source.Length - _offset)
        {
            _truncated = true;
            throw new InvalidImageException("Truncated GIF.");
        }
        var result = _source.Slice(_offset, length);
        _offset += length;
        return result;
    }

    private byte Next() => Take(1).Span[0];
    private int Word() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2).Span);
    private ReadOnlyMemory<byte> Table(int flags) => (flags & 128) == 0 ? default : Take(6 << (flags & 7));
    private Rectangle Descriptor() => new(Word(), Word(), Word(), Word());

    private bool FindImage()
    {
        while (_offset < _source.Length)
        {
            int marker = Next();
            if (marker == 0x3b)
            {
                break;
            }
            if (marker == 0x2c)
            {
                return true;
            }
            if (marker == 0)
            {
                // Some writers end a block twice.
                _token.ThrowIfCancellationRequested();
                continue;
            }
            Require(marker == 0x21);
            int label = Next();
            if (label == 0xf9)
            {
                Require(Next() == 4);
                int flags = Next();
                _disposal = (flags >> 2) & 7;
                DelayHundredths = Word();
                int index = Next();
                _transparent = (flags & 1) == 0 ? -1 : index;
                Require(Next() == 0);
                continue;
            }

            bool application = false;
            for (int block = 0; ; block++)
            {
                _token.ThrowIfCancellationRequested();
                var data = Take(Next()).Span;
                if (data.IsEmpty)
                {
                    break;
                }
                if (label == 255 && block == 0)
                {
                    application = data.SequenceEqual("NETSCAPE2.0"u8) || data.SequenceEqual("ANIMEXTS1.0"u8);
                }
                if (application && data.Length == 3 && data[0] == 1)
                {
                    Repetitions = BinaryPrimitives.ReadUInt16LittleEndian(data[1..]);
                }
            }
            if (label == 1)
            {
                ResetControl();
            }
        }
        return false;
    }

    private void ResetControl()
    {
        _transparent = -1;
        DelayHundredths = 0;
        _disposal = 0;
    }

    private PlanarImage NewCanvas() => new(Width, Height, ColorModel.Rgb,
        [new(Width, Height), new(Width, Height), new(Width, Height)], new(Width, Height));

    private void Clear(Rectangle area)
    {
        int end = Math.Min(Width, area.X + area.Width);
        if (end <= area.X)
        {
            return;
        }
        for (int y = area.Y; y < Math.Min(Height, area.Y + area.Height); y++)
        {
            _token.ThrowIfCancellationRequested();
            for (int c = 0; c < 3; c++)
            {
                _canvas!.ColorPlanes[c].Row(y)[area.X..end].Clear();
            }
            _canvas!.Alpha!.Row(y)[area.X..end].Clear();
        }
    }

    public bool MoveNext(CancellationToken cancellationToken = default)
    {
        _token = cancellationToken;
        _token.ThrowIfCancellationRequested();
        try
        {
            return ReadFrame();
        }
        catch (InvalidImageException) when (_truncated && _completed)
        {
            return false;
        }
    }

    private bool ReadFrame()
    {
        if (_ended)
        {
            return false;
        }
        _ended = true;
        if (_canvas != null)
        {
            if (_disposal == 3)
            {
                (_canvas, _saved) = (_saved!, _canvas);
            }
            else if (_disposal == 2)
            {
                Clear(_area);
            }
            ResetControl();
        }
        if (!FindImage())
        {
            Require(_frames != 0);
            return false;
        }

        _area = Descriptor();
        int flags = Next();
        var table = Table(flags);
        if (table.IsEmpty)
        {
            table = _global;
        }
        CheckCanvas(_disposal == 3 ? 2 : 1);
        long area = (long)_area.Width * _area.Height;
        Require(area > 0);
        InvalidImageException.RequireLimit(area <= _work);
        _work -= area;
        _pixels -= (long)Width * Height;
        _frames++;
        if (_canvas == null)
        {
            _canvas = NewCanvas();
        }
        if (_disposal == 3)
        {
            _saved ??= NewCanvas();
            for (int y = 0; y < Height; y++)
            {
                _token.ThrowIfCancellationRequested();
                for (int c = 0; c < 3; c++)
                {
                    _canvas.ColorPlanes[c].Row(y).CopyTo(_saved.ColorPlanes[c].Row(y));
                }
                _canvas.Alpha!.Row(y).CopyTo(_saved.Alpha!.Row(y));
            }
        }
        Span<byte> colors = stackalloc byte[768];
        colors.Clear();
        if (table.IsEmpty)
        {
            for (int i = 0; i < 256; i++)
            {
                colors.Slice(i * 3, 3).Fill((byte)i);
            }
        }
        else
        {
            table.Span.CopyTo(colors);
        }
        Decode(colors, (flags & 64) != 0);
        _completed = true;
        Current = _canvas;
        for (int y = 0; y < Height; y++)
        {
            _token.ThrowIfCancellationRequested();
            if (_canvas.Alpha!.Row(y).Contains((byte)0))
            {
                _ended = false;
                return true;
            }
        }
        Current = new(Width, Height, ColorModel.Rgb, _canvas.ColorPlanes.ToArray());
        _ended = false;
        return true;
    }

    private void Decode(ReadOnlySpan<byte> table, bool interlaced)
    {
        int minimum = Next();
        Require(minimum is >= 2 and <= 8);
        int clear = 1 << minimum;
        int size = minimum + 1;
        int free = clear + 2;
        int previous = -1;
        byte first = 0;
        Span<ushort> prefix = stackalloc ushort[4096];
        Span<byte> suffix = stackalloc byte[4096];
        Span<byte> stack = stackalloc byte[4096];
        int bits = 0, count = 0;
        ReadOnlySpan<byte> block = default;
        int position = 0;
        int x = 0, y = 0, pass = 0;
        ReadOnlySpan<int> starts = [0, 4, 2, 1];
        ReadOnlySpan<int> steps = [8, 8, 4, 2];
        Span<byte> red = default, green = default, blue = default, alpha = default;
        while (y < _area.Height)
        {
            while (count < size)
            {
                if (position == block.Length)
                {
                    block = Take(Next()).Span;
                    position = 0;
                    if (block.IsEmpty)
                    {
                        _truncated = true;
                        throw new InvalidImageException("Missing GIF samples.");
                    }
                }
                if (position + 1 < block.Length)
                {
                    bits |= BinaryPrimitives.ReadUInt16LittleEndian(block[position..]) << count;
                    position += 2;
                    count += 16;
                }
                else
                {
                    bits |= block[position++] << count;
                    count += 8;
                }
            }
            if ((_work & 4095) == 0)
            {
                _token.ThrowIfCancellationRequested();
            }
            InvalidImageException.RequireLimit(_work > 0);
            _work--;
            int code = bits & ((1 << size) - 1);
            bits >>= size;
            count -= size;
            if (code == clear)
            {
                size = minimum + 1;
                free = clear + 2;
                previous = -1;
                continue;
            }
            if (code == clear + 1)
            {
                _truncated = true;
                throw new InvalidImageException("Early GIF end code.");
            }
            Require(code <= free && (previous >= 0 || code < clear));
            int cursor = code, top = 0;
            if (cursor == free)
            {
                stack[top++] = first;
                cursor = previous;
            }
            while (cursor >= clear)
            {
                stack[top++] = suffix[cursor];
                cursor = prefix[cursor];
            }
            first = (byte)cursor;
            stack[top++] = first;
            if (previous >= 0 && free < 4096)
            {
                prefix[free] = (ushort)previous;
                suffix[free++] = first;
                if (free == 1 << size && size < 12)
                {
                    size++;
                }
            }
            previous = code;
            while (top > 0)
            {
                int index = stack[--top];
                int column = x + _area.X, row = y + _area.Y;
                if (x == 0)
                {
                    Require(y < _area.Height);
                    _token.ThrowIfCancellationRequested();
                    if (row < Height)
                    {
                        red = _canvas!.ColorPlanes[0].Row(row);
                        green = _canvas.ColorPlanes[1].Row(row);
                        blue = _canvas.ColorPlanes[2].Row(row);
                        alpha = _canvas.Alpha!.Row(row);
                    }
                }
                if (index != _transparent && column < Width && row < Height)
                {
                    int offset = index * 3;
                    red[column] = table[offset];
                    green[column] = table[offset + 1];
                    blue[column] = table[offset + 2];
                    alpha[column] = 255;
                }
                if (++x == _area.Width)
                {
                    x = 0;
                    y += interlaced ? steps[pass] : 1;
                    while (interlaced && y >= _area.Height && pass < 3)
                    {
                        y = starts[++pass];
                    }
                }
            }
        }
        int remaining;
        while (_offset < _source.Length && (remaining = Next()) != 0)
        {
            _token.ThrowIfCancellationRequested();
            Take(remaining);
        }
    }

    public void Dispose()
    {
        _ended = true;
        _canvas?.Dispose();
        _saved?.Dispose();
    }
}
