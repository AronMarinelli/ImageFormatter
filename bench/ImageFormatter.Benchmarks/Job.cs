using System.Buffers;
using System.Globalization;

namespace ImageFormatter.Benchmarks;

internal sealed record Job(string FileName, int Size)
{
    private const int Minimum = 200;
    private const int Maximum = 1100;
    private static readonly SearchValues<char> Forbidden = SearchValues.Create("<>:\"\\|?*");

    internal static void Generate(string root, int count, int seed, string output)
    {
        var files = Directory.EnumerateFiles(root, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        }).Where(path => Path.GetExtension(path).ToUpperInvariant() is ".JPG" or ".JPEG" or ".JPE")
            .Select(path => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal).ToArray();
        const int Sizes = Maximum - Minimum + 1;
        long remaining = (long)files.Length * Sizes;
        foreach (var path in files)
        {
            ValidateName(path);
        }
        if (count < 1 || count > remaining)
        {
            throw new ArgumentException($"Expected 1 to {remaining} jobs.");
        }

        // Sparse Fisher-Yates keeps storage proportional to the requested sample.
        var swaps = new Dictionary<long, long>();
        var random = new Random(seed);
        using var writer = new StreamWriter(output) { NewLine = "\n" };
        for (int i = 0; i < count; i++)
        {
            long index = random.NextInt64(remaining);
            long choice = swaps.GetValueOrDefault(index, index);
            remaining--;
            swaps[index] = swaps.GetValueOrDefault(remaining, remaining);
            long size = Minimum + choice % Sizes;
            writer.WriteLine(FormattableString.Invariant($"{files[choice / Sizes]}\t{size}\t{size}"));
        }
    }

    private static void ValidateName(string name)
    {
        foreach (string part in name.Split('/'))
        {
            if (part.Length == 0 || part[^1] is '.' or ' ' || part.Any(char.IsControl) ||
                part.AsSpan().ContainsAny(Forbidden) || IsDevice(part))
            {
                throw new FormatException($"Nonportable job path: {name}");
            }
        }
    }

    private static bool IsDevice(string part)
    {
        int dot = part.IndexOf('.');
        string stem = (dot < 0 ? part : part[..dot]).TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && stem[..3] is "COM" or "LPT" && "123456789¹²³".Contains(stem[3]));
    }

    internal static Job[] Read(string root, string file)
    {
        var jobs = new List<Job>();
        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(file))
        {
            if (line.Split('\t') is not [var name, var width, var height] || width != height ||
                !int.TryParse(width, CultureInfo.InvariantCulture, out int size) || size is < Minimum or > Maximum)
            {
                throw new FormatException($"Invalid job on line {jobs.Count + 1}: {line}");
            }
            string path = Path.Combine(root, name);
            if (sources.Add(name))
            {
                ValidateName(name);
                if (!File.Exists(path))
                {
                    throw new FileNotFoundException($"Missing job source: {path}", path);
                }
            }
            jobs.Add(new Job(path, size));
        }
        return jobs.Count > 0 ? jobs.ToArray() : throw new FormatException("Empty job file.");
    }
}
