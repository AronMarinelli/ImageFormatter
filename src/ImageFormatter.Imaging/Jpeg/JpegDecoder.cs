using System.Buffers.Binary;

namespace ImageFormatter.Imaging.Jpeg;

internal readonly record struct JpegHeader(int Width, int Height, int ComponentCount, bool IsProgressive);

/// <summary>What the frame header says. Factors are the horizontal and vertical sampling of each component.</summary>
internal readonly record struct JpegFrame(int Width, int Height, (int H, int V)[] Components, bool IsProgressive)
{
    /// <summary>The planes that Decode returns for these minima, and the coefficients that it holds until then.</summary>
    internal (long Planes, long Coefficients) WorkingBytes(int minimumWidth, int minimumHeight)
    {
        int scale = JpegDecoder.Scale(Width, Height, minimumWidth, minimumHeight);
        int maxH = Components.Max(c => c.H), maxV = Components.Max(c => c.V);
        long planes = 0, coefficients = 0;
        foreach (var (h, v) in Components)
        {
            int stride = JpegDecoder.Ceil(JpegDecoder.Ceil(Width * h, scale * maxH), Plane.StrideAlignment) * Plane.StrideAlignment;
            planes += ImageChunks.Capacity(JpegDecoder.Ceil(Height * v, scale * maxV), stride);
            if (IsProgressive)
            {
                coefficients += ImageChunks.PaddedCapacity(JpegDecoder.Ceil(Width * h, 8 * maxH) * JpegDecoder.Ceil(Height * v, 8 * maxV),
                    JpegDecoder.BlockBytes(scale));
            }
        }
        return (planes, coefficients);
    }
}

internal static partial class JpegDecoder
{
    /// <summary>Null when the source ends before its frame header. Damage throws InvalidImageException.</summary>
    internal static JpegFrame? ReadFrame(ReadOnlySpan<byte> source, CancellationToken cancellationToken)
    {
        var reader = new Reader(source, cancellationToken);
        return reader.TryFrame();
    }

    public static JpegHeader ReadHeader(ReadOnlySpan<byte> source, CancellationToken cancellationToken = default)
    {
        var reader = new Reader(source, cancellationToken);
        return reader.Frame(headerOnly: true);
    }

    /// <summary>Zero leaves a dimension unconstrained. Two zero minima request full size.</summary>
    public static PlanarImage Decode(ReadOnlySpan<byte> source, int minimumWidth, int minimumHeight,
        DecodeLimits limits, CancellationToken cancellationToken)
    {
        var reader = new Reader(source, cancellationToken);
        var header = reader.Frame();
        InvalidImageException.RequireLimit((long)header.Width * header.Height <= limits.MaximumPixels);

        return reader.DecodeScans(Scale(header.Width, header.Height, minimumWidth, minimumHeight), limits);
    }

    internal static int Scale(int width, int height, int minimumWidth, int minimumHeight)
    {
        int scale = minimumWidth == 0 && minimumHeight == 0 ? 1 : 8;
        while (scale > 1 && (Ceil(width, scale) < minimumWidth || Ceil(height, scale) < minimumHeight))
        {
            scale /= 2;
        }
        return scale;
    }

    internal static int BlockBytes(int scale) => BlockLayout.For(scale).Bytes;

    internal static int Ceil(int n, int d) => (n + d - 1) / d;

    private static void Require(bool valid)
    {
        if (!valid)
        {
            throw new InvalidImageException("Malformed JPEG data.");
        }
    }

    private sealed class BlockLayout
    {
        // Averaging cancels frequency 4 in pairs and all even AC terms in groups of four.
        public static readonly BlockLayout Full = new([0, 1, 2, 3, 4, 5, 6, 7]);
        public static readonly BlockLayout Half = new([0, 1, 2, 3, 5, 6, 7]);
        public static readonly BlockLayout Quarter = new([0, 1, 3, 5, 7]);
        public static readonly BlockLayout Eighth = new([0]);

        internal static BlockLayout For(int scale) => scale switch
        {
            2 => Half,
            4 => Quarter,
            8 => Eighth,
            _ => Full
        };

        public readonly int[] Frequencies;
        public readonly int[] ByteOffsets = new int[64];
        public int Bytes => sizeof(ulong) + Frequencies.Length * sizeof(short);

        private BlockLayout(ReadOnlySpan<int> axis)
        {
            Frequencies = new int[axis.Length * axis.Length];
            Span<int> offsets = stackalloc int[64];
            offsets.Fill(-1);
            int next = 0;
            foreach (int u in axis)
            {
                foreach (int v in axis)
                {
                    int frequency = u * 8 + v;
                    offsets[frequency] = sizeof(ulong) + next * sizeof(short);
                    Frequencies[next++] = frequency;
                }
            }

            for (int k = 0; k < 64; k++)
            {
                ByteOffsets[k] = offsets[Zigzag[k]];
            }
        }
    }

    private sealed class Component(int id, int h, int v, int table)
    {
        public readonly int Id = id;
        public readonly int H = h;
        public readonly int V = v;
        public readonly int Table = table;
        public readonly byte[] Progress = new byte[64];
        public int Columns;
        public int Rows;
        public int Predictor;
        public Plane Output = null!;
        public ImageChunks? Blocks;
        public ImageChunks? NegativeLimits;
        public PlaneExtent Extent;
        public Quantizer? Quantization;
        public Huffman? Dc;
        public Huffman? Ac;
    }

    private ref partial struct Reader(ReadOnlySpan<byte> source, CancellationToken token)
    {
        private ReadOnlySpan<byte> _data = source;
        private readonly CancellationToken _token = token;
        private readonly ushort[][] _tables = new ushort[4][];
        private readonly Huffman[][] _codes = [new Huffman[4], new Huffman[4]];
        private Component[] _components = [];
        private int _width, _height, _maxH, _maxV, _interval, _size;
        private ulong _bits;
        private int _available, _eob, _start, _end, _low, _high;
        private bool _progressive, _rgb, _described, _ended;
        private Component[] _order = [];
        private int _unitColumns, _unit;

        private static int Word(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16BigEndian(bytes);

        /// <summary>Tells a file that stops from one that is wrong.</summary>
        private void RequireData(bool present)
        {
            _ended = !present;
            Require(present);
        }

        private int Marker()
        {
            _token.ThrowIfCancellationRequested();
            RequireData(!_data.IsEmpty);
            Require(_data[0] == 255);
            _data = _data.TrimStart((byte)255);
            RequireData(!_data.IsEmpty);
            int marker = _data[0];
            _data = _data[1..];
            return marker;
        }

        private ReadOnlySpan<byte> Segment()
        {
            RequireData(_data.Length >= 2);
            int length = Word(_data);
            Require(length >= 2);
            RequireData(length <= _data.Length);
            var payload = _data[2..length];
            _data = _data[length..];
            return payload;
        }

        internal JpegFrame? TryFrame()
        {
            try
            {
                var header = Frame(headerOnly: true);
                return new(header.Width, header.Height, [.. _components.Select(c => (c.H, c.V))], _progressive);
            }
            catch (InvalidImageException) when (_ended)
            {
                return null;
            }
        }

        public JpegHeader Frame(bool headerOnly = false)
        {
            Require(Marker() == 0xd8);
            int marker;
            while ((marker = Marker()) is not (0xc0 or 0xc1 or 0xc2))
            {
                if (headerOnly && marker == 0xc4)
                {
                    // Building thousands of unused tables would take longer than everything else in a header.
                    Segment();
                    continue;
                }
                Metadata(marker);
            }

            var frame = Segment();
            Require(frame.Length >= 6);
            if (frame[0] != 8)
            {
                throw new InvalidImageException("Only 8-bit JPEG samples are supported.");
            }

            _progressive = marker == 0xc2;
            _height = Word(frame[1..]);
            _width = Word(frame[3..]);
            int count = frame[5];
            if (count is not (1 or 3 or 4))
            {
                throw new InvalidImageException("Only one, three or four JPEG components are supported.");
            }

            Require(_width * (long)_height > 0 && frame.Length == 6 + 3 * count);
            _components = new Component[count];
            for (int i = 0; i < count; i++)
            {
                var spec = frame[(6 + 3 * i)..];
                int h = spec[1] >> 4, v = spec[1] & 15;
                Require(h is >= 1 and <= 4 && v is >= 1 and <= 4 && spec[2] < 4);
                for (int j = 0; j < i; j++)
                {
                    Require(_components[j].Id != spec[0]);
                }

                _components[i] = new Component(spec[0], h, v, spec[2]);
                _maxH = Math.Max(h, _maxH);
                _maxV = Math.Max(v, _maxV);
            }

            return new(_width, _height, count, _progressive);
        }

        private void Metadata(int marker)
        {
            switch (marker)
            {
                case 0xdb:
                    var q = Segment();
                    Require(!q.IsEmpty);
                    while (!q.IsEmpty)
                    {
                        int bytes = 1 + (q[0] >> 4);
                        int index = q[0] & 15;
                        Require(bytes <= 2 && index < 4 && q.Length >= 1 + 64 * bytes);
                        var values = new ushort[64];
                        q = q[1..];
                        foreach (int i in Zigzag)
                        {
                            int value = bytes == 1 ? q[0] : Word(q);
                            Require(value > 0);
                            values[i] = (ushort)value;
                            q = q[bytes..];
                        }

                        _tables[index] = values;
                    }

                    break;
                case 0xc4:
                    var d = Segment();
                    Require(!d.IsEmpty);
                    while (!d.IsEmpty)
                    {
                        int kind = d[0] >> 4, index = d[0] & 15;
                        Require(kind < 2 && index < 4 && d.Length >= 17);
                        var table = new Huffman(d[1..]);
                        _codes[kind][index] = table;
                        d = d[(17 + table.Symbols.Length)..];
                    }

                    break;
                case 0xdd:
                    var interval = Segment();
                    Require(interval.Length == 2);
                    _interval = Word(interval);
                    break;
                case >= 0xe0 and <= 0xef or 0xfe:
                    var app = Segment();
                    if (marker == 0xee && app.Length >= 12 && app.StartsWith("Adobe\0"u8))
                    {
                        _rgb = app[11] == 0;
                        _described = true;
                    }
                    _described |= marker == 0xe0 && app.StartsWith("JFIF\0"u8);
                    break;
                case 0xc3 or 0xcb:
                    throw new InvalidImageException("Lossless JPEG is unsupported.");
                case 0xc9 or 0xca or 0xcc:
                    throw new InvalidImageException("Arithmetic JPEG is unsupported.");
                case 0xc5 or 0xc6 or 0xc7 or 0xcd or 0xce or 0xcf or 0xde or 0xdf:
                    throw new InvalidImageException("Hierarchical JPEG is unsupported.");
                default:
                    throw new InvalidImageException("Unexpected JPEG marker.");
            }
        }

        private BlockLayout _layout = BlockLayout.Full;
        private long _remainingBytes;

        private void Allocate(int scale, long maximumBytes)
        {
            _layout = BlockLayout.For(scale);

            long bytes = 0;
            foreach (var c in _components)
            {
                c.Columns = Ceil(_width * c.H, 8 * _maxH);
                c.Rows = Ceil(_height * c.V, 8 * _maxV);
                int w = Ceil(_width * c.H, scale * _maxH);
                int h = Ceil(_height * c.V, scale * _maxV);
                c.Extent = new PlaneExtent((double)(_width * c.H) / (scale * _maxH),
                    (double)(_height * c.V) / (scale * _maxV));
                int stride = Ceil(w, Plane.StrideAlignment) * Plane.StrideAlignment;
                long pixels = (long)h * stride;
                int blocks = _progressive ? c.Columns * c.Rows : 0;
                InvalidImageException.RequireMemory(pixels <= Array.MaxLength && (long)blocks * _layout.Frequencies.Length <= Array.MaxLength);
                bytes += ImageChunks.Capacity(h, stride) + ImageChunks.PaddedCapacity(blocks, _layout.Bytes);
            }

            _remainingBytes = maximumBytes;
            Charge(bytes);
            foreach (var c in _components)
            {
                _token.ThrowIfCancellationRequested();
                c.Output = new Plane(Ceil(_width * c.H, scale * _maxH), Ceil(_height * c.V, scale * _maxV));
                if (_progressive)
                {
                    int blocks = c.Columns * c.Rows;
                    c.Blocks = new ImageChunks(blocks, _layout.Bytes, allowPadding: true);
                }
            }
        }

        private void Charge(long bytes)
        {
            InvalidImageException.RequireMemory(bytes <= _remainingBytes);
            _remainingBytes -= bytes;
        }

        // A unit of which only some blocks arrived has brightness without colour, so it counts as missing.
        private readonly void FillMissing()
        {
            foreach (var c in _components)
            {
                bool started = c.Progress[0] != 0;
                if (started && (_progressive || !_order.Contains(c)))
                {
                    continue;
                }

                int unit = started ? _unit : 0;
                int width = _size * (_order.Length == 1 ? 1 : c.H), height = _size * (_order.Length == 1 ? 1 : c.V);
                int left = unit % _unitColumns * width, top = unit / _unitColumns * height;
                for (int y = top; y < c.Output.Height; y++)
                {
                    _token.ThrowIfCancellationRequested();
                    int x = y < top + height ? Math.Min(left, c.Output.Width) : 0;
                    c.Output.Row(y)[x..].Fill(128);
                }
            }
        }

        public PlanarImage DecodeScans(int scale, DecodeLimits limits)
        {
            _size = 8 / scale;
            // With its end marker in place a file was not cut off, so a segment that reaches past the end is damage.
            bool closed = _data.EndsWith<byte>([255, 0xd9]);
            bool complete = false;
            int scans = 0;
            try
            {
                try
                {
                    while (true)
                    {
                        _ended = _data.TrimStart((byte)255).IsEmpty;
                        int marker = _ended ? 0xd9 : Marker();
                        if (marker == 0xd9)
                        {
                            Require(_components.All(c => c.Progress[0] != 0));
                            break;
                        }

                        if (marker != 0xda)
                        {
                            Metadata(marker);
                            continue;
                        }

                        var scan = Segment();
                        InvalidImageException.RequireLimit(++scans <= limits.MaximumScans);
                        if (scans == 1)
                        {
                            Allocate(scale, limits.MaximumWorkingBytes);
                        }

                        Scan(scan);
                    }
                }
                catch (InvalidImageException) when (_ended && !closed && limits.AllowTruncatedJpeg && (scans > 1 || _unit > 0))
                {
                    FillMissing();
                }

                if (_progressive)
                {
                    Span<short> expanded = stackalloc short[64];
                    expanded.Clear();
                    foreach (var c in _components.Where(c => c.Progress[0] != 0))
                    {
                        for (int y = 0; y < c.Rows; y++)
                        {
                            _token.ThrowIfCancellationRequested();
                            for (int x = 0; x < c.Columns; x++)
                            {
                                var block = c.Blocks![y * c.Columns + x][sizeof(ulong)..];
                                for (int i = 0; i < _layout.Frequencies.Length; i++)
                                {
                                    expanded[_layout.Frequencies[i]] = BinaryPrimitives.ReadInt16LittleEndian(block[(2 * i)..]);
                                }
                                Render(c, x, y, expanded);
                            }
                        }
                    }
                }

                var model = _components.Length switch
                {
                    1 => ColorModel.Gray,
                    4 => ColorModel.Cmyk,
                    _ => _rgb || (!_described && _components is [{ Id: 'R' }, { Id: 'G' }, { Id: 'B' }]) ? ColorModel.Rgb : ColorModel.YCbCrFullRange,
                };
                var result = new PlanarImage(Ceil(_width, scale), Ceil(_height, scale), model,
                    _components.Select(c => c.Output).ToArray(), colorExtents: _components.Select(c => c.Extent).ToArray());
                complete = true;
                return result;
            }
            finally
            {
                foreach (var c in _components)
                {
                    c.Blocks?.Dispose();
                    c.NegativeLimits?.Dispose();
                    if (!complete)
                    {
                        c.Output?.Dispose();
                    }
                }
            }
        }
    }
}
