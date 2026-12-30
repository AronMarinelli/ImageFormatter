using System.Globalization;
using ImageFormatter.Benchmarks;
using ImageFormatter.Imaging.WebP;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const string Help = """
    jobs <folder> <count> <seed> <output file>
      Recursively samples JPEGs without replacement by picture and size.
      UTF-8 lines without header: relative/path.jpg<TAB>width<TAB>height
      Width and height are equal integers from 200 through 1100 inclusive.
      Both commands require portable paths with Windows-compatible components.
      All listed sources must exist before warm-up.
    run <folder> <job file> [--workers 4] [--seconds 300] [--warmup 4]
        [--quality 75] [--effort Fast|Thorough] [--decode-ratio 1.5]
        [--output folder] [--json]
      Warm-up runs first. Measurement restarts at line one and cycles until
      the deadline, allowing in-flight jobs to finish. Output names are
      one-based line numbers (.webp), written once per line during measurement.
      Contain on white, enlarging when needed, with nearest even offsets.
      Decode ratio (>= 1) sets minimum decoded pixels per fitted pixel,
      capped at full resolution. Larger values trade speed for detail.
      CPU time and allocations cover the whole process including garbage
      collection and JIT compilation. Failures consume time and allocations
      but only successful pictures count toward throughput and per-image divisors.
      Peak resident memory includes startup and warm-up through measurement end.
    """;
try
{
    if (args is [] or ["--help"] or ["-h"])
    {
        Console.WriteLine(Help);
        return 0;
    }
    if (args is ["jobs", var folder, var count, var seed, var output])
    {
        Job.Generate(folder, int.Parse(count, CultureInfo.InvariantCulture),
            int.Parse(seed, CultureInfo.InvariantCulture), output);
        return 0;
    }
    if (args is ["run", var root, var file, .. var options])
    {
        return Benchmark.Run(Job.Read(root, file), Settings.Parse(options));
    }
    throw new ArgumentException(Help);
}
catch (Exception error) when (error is IOException or ArgumentException or FormatException
    or OverflowException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(error.Message);
    return 2;
}

internal sealed record Settings(int Workers = 4, int Seconds = 300, int Warmup = 4,
    int Quality = 75, WebPEffort Effort = WebPEffort.Fast, string? Output = null, bool Json = false,
    decimal DecodeRatio = ImageFormatter.Imaging.Composition.DecodeRatio)
{
    internal static Settings Parse(string[] options)
    {
        var settings = new Settings();
        for (int i = 0; i < options.Length; i++)
        {
            string key = options[i];
            if (key == "--json")
            {
                settings = settings with { Json = true };
                continue;
            }
            if (++i == options.Length)
            {
                throw new ArgumentException($"Missing value for {key}");
            }
            string value = options[i];
            int Number(int min, int max = int.MaxValue) =>
                int.TryParse(value, CultureInfo.InvariantCulture, out int n) && n >= min && n <= max
                    ? n : throw new ArgumentException($"Invalid value for {key}");
            settings = key switch
            {
                "--workers" => settings with { Workers = Number(1, 1024) },
                "--seconds" or "--duration" => settings with { Seconds = Number(1) },
                "--warmup" => settings with { Warmup = Number(0) },
                "--quality" => settings with { Quality = Number(0, 100) },
                "--decode-ratio" when decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture,
                    out decimal ratio) && ratio >= 1 => settings with { DecodeRatio = ratio },
                "--output" => settings with { Output = value },
                "--effort" when Enum.TryParse<WebPEffort>(value, true, out var effort) && Enum.IsDefined(effort)
                    => settings with { Effort = effort },
                _ => throw new ArgumentException($"Invalid option or value for {key}")
            };
        }
        return settings;
    }
}
