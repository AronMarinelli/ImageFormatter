namespace ImageFormatter.Imaging.Processing;

internal sealed class Axis
{
    internal const int Bits = 20;
    internal const int Unit = 1 << Bits;

    internal readonly record struct Window(int First, int Offset, int Count);

    internal Window[] Windows { get; }
    internal int[] Weights { get; }
    internal int Support { get; }

    internal Axis(double sourceExtent, double destinationExtent)
    {
        int source = (int)Math.Ceiling(sourceExtent);
        int destination = (int)Math.Ceiling(destinationExtent);
        bool symmetric = source == sourceExtent && destination == destinationExtent;
        double ratio = sourceExtent / destinationExtent;
        double scale = Math.Max(1, ratio);
        Support = (int)Math.Min(source, Math.Ceiling(4 * scale) + 1);
        if (destination > Array.MaxLength / Support)
        {
            throw new ArgumentOutOfRangeException(nameof(destinationExtent), "Coefficient table exceeds array capacity.");
        }
        Windows = new Window[destination];
        Weights = new int[destination * Support];

        int windows = symmetric ? (destination - 1) / 2 + 1 : destination;
        for (int i = 0; i < windows; i++)
        {
            double center = symmetric
                ? ((2L * i + 1) * source - destination) / (2.0 * destination)
                : Math.Min(source - .5, (i + .5) * ratio - .5);
            int first = (int)Math.Max(0, Math.Floor(center - 2 * scale) + 1);
            int last = (int)Math.Min(source - 1, Math.Ceiling(center + 2 * scale) - 1);
            int count = last - first + 1;
            int opposite = symmetric ? destination - 1 - i : -1;
            Windows[i] = new(first, i * Support, count);
            if (symmetric)
            {
                Windows[opposite] = new(source - last - 1, opposite * Support, count);
            }

            double total = 0;
            for (int j = first; j <= last; j++)
            {
                total += Cubic(Math.Abs(j - center) / scale);
            }

            double sum = 0;
            int previous = 0;
            int unique = i == opposite ? count / 2 : count;
            for (int j = 0; j < unique; j++)
            {
                sum += Cubic(Math.Abs(first + j - center) / scale);
                int cumulative = i == opposite && 2 * (j + 1) == count
                    ? Unit / 2
                    : (int)Math.Round(sum * Unit / total);
                int weight = cumulative - previous;
                Weights[i * Support + j] = weight;
                if (symmetric)
                {
                    Weights[opposite * Support + count - 1 - j] = weight;
                }
                previous = cumulative;
            }
            if (i == opposite && count % 2 != 0)
            {
                Weights[i * Support + unique] = Unit - 2 * previous;
            }

            long magnitude = 0;
            foreach (int weight in Weights.AsSpan(i * Support, count))
            {
                magnitude += Math.Abs((long)weight);
            }
            if (magnitude > (int.MaxValue - Unit / 2) / byte.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(sourceExtent), "Filter exceeds accumulator capacity.");
            }
        }
    }

    // Keys (1981), a = -1/2.
    private static double Cubic(double t) => t < 1
        ? 1 + t * t * (1.5 * t - 2.5)
        : -0.5 * (t - 1) * (t - 2) * (t - 2);
}
