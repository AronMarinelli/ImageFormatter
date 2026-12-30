using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace ImageFormatter.Imaging.Gif;

/// <summary>Finish writes the pending frame and trailer. The caller owns the writer and input images.</summary>
internal sealed class GifEncoder : IDisposable
{
    private readonly IBufferWriter<byte> _output;
    private readonly byte _threshold;
    private readonly byte _tolerance;
    private readonly bool _dither;
    private readonly int? _repetitions;
    private readonly GifFrequentColors _frequent = new();
    private readonly GifPalette _palette = new();
    private PlanarImage? _pending;
    private PlanarImage? _screen;
    private bool _opaque;
    private bool _repainting;
    private const byte Retained = 1;
    private const byte Restore = 2;
    private const byte Changed = 255;
    private ushort _delay;
    private bool _first = true;
    private bool _finished;
    private CancellationToken _token;

    public GifEncoder(IBufferWriter<byte> output, int? repetitions, byte alphaThreshold, bool dither, byte tolerance = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(repetitions.GetValueOrDefault());
        ArgumentOutOfRangeException.ThrowIfGreaterThan(repetitions.GetValueOrDefault(), 65535);
        _output = output;
        _threshold = alphaThreshold;
        _dither = dither;
        _repetitions = repetitions;
        _tolerance = tolerance;
    }

    private readonly record struct Bounds(int Left, int Top, int Right, int Bottom)
    {
        public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void AddFrame(PlanarImage image, ushort delayHundredths, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        _token = cancellationToken;
        _token.ThrowIfCancellationRequested();
        int width = image.Width, height = image.Height;
        if (image.ColorModel != ColorModel.Rgb || width > 65535 || height > 65535 ||
            (_pending != null && (_pending.Width != width || _pending.Height != height)))
        {
            throw new ArgumentException("Expected equally sized GIF-compatible RGB frames.", nameof(image));
        }
        foreach (var plane in image.ColorPlanes)
        {
            if (plane.Width < width || plane.Height < height)
            {
                throw new ArgumentException("Expected full resolution planes.", nameof(image));
            }
        }

        Bounds cleared = default;
        if (_pending == null)
        {
            _pending = new(width, height, ColorModel.Rgb,
                [new(width, height), new(width, height), new(width, height)], new(width, height));
            _output.Write("GIF89a"u8);
            Word(width);
            Word(height);
            _output.Write<byte>([0x70, 0, 0]);
            if (_repetitions is int repeats)
            {
                _output.Write<byte>([33, 255, 11]);
                _output.Write("NETSCAPE2.0"u8);
                _output.Write<byte>([3, 1]);
                Word(repeats);
                Byte(0);
            }
        }
        else
        {
            _screen ??= new(width, height, ColorModel.Rgb,
                [new(width, height), new(width, height), new(width, height)]);
            cleared = WriteFrame(_pending, image.Alpha);
            _first = false;
        }
        _delay = delayHundredths;
        _repainting = cleared != default;
        bool opaque = image.Alpha == null || _threshold == 0;
        for (int y = 0; y < height; y++)
        {
            _token.ThrowIfCancellationRequested();
            var old = new Row(_pending, y);
            var input = new Row(image, y);
            if (opaque && _opaque && input.Red.SequenceEqual(old.Red) &&
                input.Green.SequenceEqual(old.Green) && input.Blue.SequenceEqual(old.Blue))
            {
                old.Alpha.Fill(Retained);
                continue;
            }
            if (opaque && _first)
            {
                input.Red.CopyTo(old.Red);
                input.Green.CopyTo(old.Green);
                input.Blue.CopyTo(old.Blue);
                old.Alpha.Fill(Changed);
                continue;
            }
            if (opaque && _opaque && _tolerance == 0)
            {
                for (int x = 0; x < width; x++)
                {
                    int difference = (input.Red[x] ^ old.Red[x]) | (input.Green[x] ^ old.Green[x]) | (input.Blue[x] ^ old.Blue[x]);
                    old.Alpha[x] = difference == 0 ? Retained : Changed;
                }
                input.Red.CopyTo(old.Red);
                input.Green.CopyTo(old.Green);
                input.Blue.CopyTo(old.Blue);
                continue;
            }
            for (int x = 0; x < width; x++)
            {
                if (!input.Alpha.IsEmpty && input.Alpha[x] < _threshold)
                {
                    old.Alpha[x] = 0;
                    continue;
                }
                bool retain = old.Alpha[x] != 0 &&
                    Math.Abs(old.Red[x] - input.Red[x]) <= _tolerance &&
                    Math.Abs(old.Green[x] - input.Green[x]) <= _tolerance &&
                    Math.Abs(old.Blue[x] - input.Blue[x]) <= _tolerance;
                old.Alpha[x] = retain ? cleared.Contains(x, y) ? Restore : Retained : Changed;
                if (!retain)
                {
                    old.Red[x] = input.Red[x];
                    old.Green[x] = input.Green[x];
                    old.Blue[x] = input.Blue[x];
                }
            }
        }
        _opaque = opaque;
    }

    private readonly ref struct Row(PlanarImage image, int y)
    {
        public readonly Span<byte> Red = image.ColorPlanes[0].Row(y);
        public readonly Span<byte> Green = image.ColorPlanes[1].Row(y);
        public readonly Span<byte> Blue = image.ColorPlanes[2].Row(y);
        public readonly Span<byte> Alpha = image.Alpha == null ? default : image.Alpha.Row(y);
        public int Color(int x) => Red[x] << 16 | Green[x] << 8 | Blue[x];

        public void Set(int x, int color)
        {
            Red[x] = (byte)(color >> 16);
            Green[x] = (byte)(color >> 8);
            Blue[x] = (byte)color;
        }
    }

    private void Byte(int value)
    {
        _output.GetSpan(1)[0] = (byte)value;
        _output.Advance(1);
    }

    private void Word(int value)
    {
        Byte(value);
        Byte(value >> 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Bounds WriteFrame(PlanarImage frame, Plane? nextAlpha)
    {
        bool protect = _frequent.Collect(frame, _token);
        int left = frame.Width, top = frame.Height, right = 0, bottom = 0;
        bool clear = false, transparent = !_first;
        for (int y = 0; y < frame.Height; y++)
        {
            _token.ThrowIfCancellationRequested();
            var alpha = frame.Alpha!.Row(y);
            if (protect && !_first)
            {
                var source = new Row(frame, y);
                var screen = new Row(_screen!, y);
                for (int x = 0; x < frame.Width; x++)
                {
                    if ((alpha[x] is Retained or Restore) && _frequent.Contains(source.Color(x)) &&
                        source.Color(x) != screen.Color(x))
                    {
                        alpha[x] = Changed;
                    }
                }
            }
            if (nextAlpha == null)
            {
                if (_first)
                {
                    left = top = 0;
                    right = frame.Width;
                    bottom = frame.Height;
                    transparent |= !_opaque && alpha.Contains((byte)0);
                }
                else
                {
                    int start = alpha.IndexOfAny(Changed, Restore);
                    if (start >= 0)
                    {
                        left = Math.Min(left, start);
                        top = Math.Min(top, y);
                        right = Math.Max(right, alpha.LastIndexOfAny(Changed, Restore) + 1);
                        bottom = y + 1;
                    }
                }
                continue;
            }
            var next = nextAlpha.Row(y);
            for (int x = 0; x < frame.Width; x++)
            {
                transparent |= alpha[x] == 0;
                bool erase = alpha[x] != 0 && !next.IsEmpty && next[x] < _threshold;
                clear |= erase;
                if (_first || erase || alpha[x] is Changed or Restore)
                {
                    left = Math.Min(x, left);
                    top = Math.Min(y, top);
                    right = Math.Max(right, x + 1);
                    bottom = y + 1;
                }
            }
        }
        Bounds area = right == 0 ? new(0, 0, 1, 1) : new(left, top, right, bottom);
        var changes = _screen != null && !_repainting && !protect ? _frequent.Changes : default;
        if (!_palette.TryReuse(changes))
        {
            _palette.Reset(transparent);
            for (int y = area.Top; y < area.Bottom; y++)
            {
                _token.ThrowIfCancellationRequested();
                var row = new Row(frame, y);
                var displayed = _screen == null ? default : new Row(_screen, y);
                for (int x = area.Left; x < area.Right; x++)
                {
                    if (protect && (row.Alpha[x] is Changed or Restore) && _frequent.Contains(row.Color(x)))
                    {
                        _palette.Protect(row.Color(x));
                    }
                    else if (row.Alpha[x] == Changed)
                    {
                        _palette.Add(row.Color(x), 1);
                    }
                    else if (row.Alpha[x] == Restore)
                    {
                        _palette.Add(displayed.Color(x), 128);
                    }
                }
            }
            _palette.Build(_token, changes);
        }
        _output.Write<byte>([33, 249, 4, (byte)((clear ? 8 : 4) + (transparent ? 1 : 0))]);
        Word(_delay);
        _output.Write<byte>([0, 0, 44]);
        Word(area.Left);
        Word(area.Top);
        Word(area.Right - area.Left);
        Word(area.Bottom - area.Top);
        int depth = BitOperations.Log2((uint)(_palette.Count - 1)) + 1;
        Byte(127 + depth);
        Span<byte> table = stackalloc byte[3 << depth];
        table.Clear();
        for (int i = 0; i < _palette.Count; i++)
        {
            int color = _palette[i];
            table[3 * i] = (byte)(color >> 16);
            table[3 * i + 1] = (byte)(color >> 8);
            table[3 * i + 2] = (byte)color;
        }
        _output.Write(table);
        int minimum = Math.Max(2, depth);
        Byte(minimum);
        var writer = new GifCodes(_output, minimum);
        long[] errors = _dither ? new long[area.Right - area.Left] : [];
        for (int y = area.Top; y < area.Bottom; y++)
        {
            _token.ThrowIfCancellationRequested();
            var row = new Row(frame, y);
            var displayed = _screen == null ? default : new Row(_screen, y);
            if (!_dither && !_repainting && _screen != null)
            {
                for (int x = area.Left; x < area.Right; x++)
                {
                    if (row.Alpha[x] == Changed)
                    {
                        byte slot = _palette.Nearest(row.Color(x));
                        displayed.Set(x, _palette[slot]);
                        writer.Append(slot);
                    }
                    else
                    {
                        writer.Append(0);
                    }
                }
                continue;
            }
            long rightError = 0, down = 0, diagonal = 0;
            for (int x = area.Left; x < area.Right; x++)
            {
                int p = x - area.Left;
                long error = 0;
                bool restore = row.Alpha[x] == Restore;
                if (restore || row.Alpha[x] == Changed)
                {
                    int color = restore ? displayed.Color(x) : row.Color(x);
                    bool diffuse = _dither && !restore && !(protect && _frequent.Contains(color));
                    if (diffuse)
                    {
                        color = Adjust(color, errors[p] + rightError);
                    }
                    byte index = _palette.Nearest(color);
                    writer.Append(index);
                    int painted = _palette[index];
                    if (_screen != null)
                    {
                        displayed.Set(x, painted);
                    }
                    if (diffuse)
                    {
                        error = Pack(color) - Pack(painted);
                    }
                }
                else
                {
                    writer.Append(0);
                }
                if (_dither)
                {
                    if (p != 0)
                    {
                        errors[p - 1] = down + 3 * error;
                    }
                    down = diagonal + 5 * error;
                    diagonal = error;
                    rightError = 7 * error;
                }
            }
            if (_dither)
            {
                errors[^1] = down;
            }
        }
        writer.Finish();
        return clear ? area : default;
    }

    // Each signed diffusion sum is at most 16 * 255. Biasing before extraction
    // cancels borrows between base-65536 digits and rounds by half a sixteenth.
    private static long Pack(int color) =>
        ((long)(color & 0xff0000) << 16) + ((color & 0xff00) << 8) + (color & 255);

    private static int Adjust(int color, long error)
    {
        long biased = error + 4104L * 0x100010001;
        int red = (color >> 16) + ((int)(biased >> 36) & 511) - 256;
        int green = (color >> 8 & 255) + ((int)(biased >> 20) & 511) - 256;
        int blue = (color & 255) + ((int)(biased >> 4) & 511) - 256;
        return Math.Clamp(red, 0, 255) << 16 | Math.Clamp(green, 0, 255) << 8 | Math.Clamp(blue, 0, 255);
    }

    public void Finish(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        _token = cancellationToken;
        _token.ThrowIfCancellationRequested();
        WriteFrame(_pending ?? throw new InvalidOperationException("No frames."), null);
        Byte(59);
        Dispose();
    }

    public void Dispose()
    {
        _pending?.Dispose();
        _screen?.Dispose();
        _finished = true;
    }
}
