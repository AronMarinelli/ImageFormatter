using System.Buffers;

namespace ImageFormatter.Imaging.WebP;

internal sealed class Tokens : IDisposable
{
    private readonly int[] _total = ArrayPool<int>.Shared.Rent(1056);
    private readonly int[] _ones = ArrayPool<int>.Shared.Rent(1056);
    private readonly byte[] _probability = ArrayPool<byte>.Shared.Rent(1056);
    private Partition? _output;
    internal bool IsWriting => _output != null;

    private readonly int[] _prices = ArrayPool<int>.Shared.Rent(96 * 13);
    private static readonly int[] LogCost = Enumerable.Range(0, 257).Select(x => (int)Math.Round(-16 * Math.Log2(Math.Max(1, x) / 256.0))).ToArray();
    private static readonly int[] ExtraCost = Enumerable.Range(0, 2049).Select(MagnitudeCost).ToArray();

    internal static int BitCost(int probability, bool one) => LogCost[one ? 256 - probability : probability];

    private static int MagnitudeCost(int v)
    {
        if (v < 5)
        {
            return v == 0 ? 0 : 16;
        }
        int category = System.Numerics.BitOperations.Log2((uint)(v - 3)) - 1;
        category = Math.Min(category, 5);
        int extra = v - (2 << category) - 3;
        int offset = category * (category + 1) / 2;
        int cost = 16;
        for (int i = category == 5 ? 10 : category; i >= 0; i--)
        {
            cost += BitCost(Extra[offset++], ((extra >> i) & 1) != 0);
        }
        return cost;
    }

    // RFC 6386 13.2–13.3. Price the same branches as Block in sixteenths of a bit.
    private void PriceTree()
    {
        for (int i = 0; i < 96; i++)
        {
            int b = i * 11, p = i * 13;
            int Zero(int node) => BitCost(_probability[b + node], false);
            int One(int node) => BitCost(_probability[b + node], true);
            _prices[p + 11] = Zero(0);
            _prices[p + 12] = One(0);
            _prices[p] = Zero(1);
            _prices[p + 1] = One(1) + Zero(2);
            int common = One(1) + One(2);
            _prices[p + 2] = common + Zero(3) + Zero(4);
            _prices[p + 3] = common + Zero(3) + One(4) + Zero(5);
            _prices[p + 4] = common + Zero(3) + One(4) + One(5);
            common += One(3);
            _prices[p + 5] = common + Zero(6) + Zero(7);
            _prices[p + 6] = common + Zero(6) + One(7);
            _prices[p + 7] = common + One(6) + Zero(8) + Zero(9);
            _prices[p + 8] = common + One(6) + Zero(8) + One(9);
            _prices[p + 9] = common + One(6) + One(8) + Zero(10);
            _prices[p + 10] = common + One(6) + One(8) + One(10);
        }
    }

    internal int Cost(ReadOnlySpan<int> levels, int type, int context, out byte nonzero)
    {
        ReadOnlySpan<byte> bands = [0, 1, 2, 3, 6, 4, 5, 6, 6, 6, 6, 6, 6, 6, 6, 7];
        int start = type == 0 ? 1 : 0;
        int end = 16;
        while (end > start && levels[end - 1] == 0)
        {
            end--;
        }
        nonzero = (byte)(end > start ? 1 : 0);
        int total = 0;
        for (int i = start; i < 16; i++)
        {
            int p = ((type * 8 + bands[i]) * 3 + context) * 13;
            if (i == end)
            {
                return total + _prices[p + 11];
            }
            if (i == start || context != 0)
            {
                total += _prices[p + 12];
            }
            int v = Math.Abs(levels[i]);
            int token = v < 5 ? v : Math.Min(10, 4 + System.Numerics.BitOperations.Log2((uint)(v - 3)));
            total += _prices[p + token] + ExtraCost[v];
            context = Math.Min(2, v);
        }
        return total;
    }

    internal Tokens()
    {
        _total.AsSpan(0, 1056).Clear();
        _ones.AsSpan(0, 1056).Clear();
        Tables.Defaults.CopyTo(_probability);
        PriceTree();
    }

    public void Dispose()
    {
        ArrayPool<int>.Shared.Return(_total);
        ArrayPool<int>.Shared.Return(_ones);
        ArrayPool<byte>.Shared.Return(_probability);
        ArrayPool<int>.Shared.Return(_prices);
    }

    internal void WriteUpdates(Partition header)
    {
        for (int i = 0; i < Tables.Defaults.Length; i++)
        {
            bool change = _probability[i] != Tables.Defaults[i];
            header.Bit(change, Tables.Updates[i]);
            if (change)
            {
                header.Literal(_probability[i], 8);
            }
        }
    }

    internal void Start(Partition output, double scale)
    {
        _output = output;
        Tables.Defaults.CopyTo(_probability);
        for (int i = 0; i < Tables.Defaults.Length; i++)
        {
            int n = _total[i], ones = _ones[i], zeros = n - ones;
            int p = (int)Math.Clamp((zeros * 256L + n / 2) / Math.Max(1, n), 1, 255);
            int old = _probability[i], update = Tables.Updates[i];
            double saving = zeros * Math.Log2((double)p / old) + ones * Math.Log2((256.0 - p) / (256 - old));
            bool change = saving * scale > 8 + Math.Log2((double)update / (256 - update));
            if (change)
            {
                _probability[i] = (byte)p;
            }
        }
        PriceTree();
    }

    private bool Branch(int index, bool one)
    {
        if (_output is null)
        {
            _total[index]++;
            _ones[index] += one ? 1 : 0;
        }
        else
        {
            _output.Bit(one, _probability[index]);
        }

        return one;
    }

    private static ReadOnlySpan<byte> Extra => [159, 165,145, 173,148,140, 176,155,140,135,
        180,157,141,134,130, 254,254,243,230,196,177,153,140,133,130,129];

    // RFC 6386 13.2 and 13.3.
    internal byte Block(ReadOnlySpan<int> levels, int type, int context)
    {
        ReadOnlySpan<byte> bands = [0, 1, 2, 3, 6, 4, 5, 6, 6, 6, 6, 6, 6, 6, 6, 7];
        int start = type == 0 ? 1 : 0;
        int end = 16;
        while (end > start && levels[end - 1] == 0)
        {
            end--;
        }

        for (int i = start; i < 16; i++)
        {
            int b = ((type * 8 + bands[i]) * 3 + context) * 11;
            if ((i == start || context != 0) && !Branch(b, i < end))
            {
                break;
            }

            int v = Math.Abs(levels[i]);
            context = Math.Min(2, v);
            if (!Branch(b + 1, v != 0))
            {
                continue;
            }

            if (Branch(b + 2, v > 1))
            {
                if (!Branch(b + 3, v > 4))
                {
                    if (Branch(b + 4, v > 2))
                    {
                        Branch(b + 5, v == 4);
                    }
                }
                else
                {
                    int pair = !Branch(b + 6, v >= 11) ? 0 : Branch(b + 8, v >= 35) ? 2 : 1;
                    int category = 2 * pair + (Branch(b + (pair == 0 ? 7 : 8 + pair), v >= (4 << (2 * pair)) + 3) ? 1 : 0);
                    if (_output != null)
                    {
                        int extra = v - (2 << category) - 3;
                        int bits = category == 5 ? 11 : category + 1;
                        int offset = category * (category + 1) / 2;
                        for (int k = bits - 1; k >= 0; k--)
                        {
                            _output.Bit(((extra >> k) & 1) != 0, Extra[offset++]);
                        }
                    }
                }
            }

            _output?.Bit(levels[i] < 0);
        }

        return (byte)(end > start ? 1 : 0);
    }
}
