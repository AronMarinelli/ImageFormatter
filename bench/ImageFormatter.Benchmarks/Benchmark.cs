using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Text.Json;
using ImageFormatter.Imaging;

namespace ImageFormatter.Benchmarks;

internal static class Benchmark
{
    private static readonly Composition.Limits Limits = new(128 << 20, new(100_000_000, 512L << 20, 256), 1100, 1100, new(4 << 20, 4096));

    private static void Convert(Job job, ArrayBufferWriter<byte> buffer, Settings settings)
    {
        buffer.ResetWrittenCount();
        using var input = File.OpenRead(job.FileName);
        long length = input.Length;
        if (length > Limits.SourceBytes)
        {
            throw new InvalidImageException("JPEG exceeds the byte limit.");
        }
        byte[] bytes = ArrayPool<byte>.Shared.Rent((int)length);
        try
        {
            var jpeg = bytes.AsMemory(0, (int)length);
            input.ReadExactly(jpeg.Span);

            var info = Composition.Identify(jpeg, Limits, default);
            if (info.Format != FileFormat.Jpeg) { throw new InvalidImageException("Expected JPEG."); }
            int size = job.Size, side = Math.Max(info.Width, info.Height);
            int w = Math.Max(1, (size * info.Width + side / 2) / side);
            int h = Math.Max(1, (size * info.Height + side / 2) / side);
            Composition.Encode(jpeg, new(size, size, (size - w + 1) / 4 * 2, (size - h + 1) / 4 * 2, w, h),
                new(255, 255, 255, 255), new(FileFormat.WebP, settings.Quality, false, settings.Effort),
                Limits, buffer, default, settings.DecodeRatio);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    private static long Resident(Process process, bool peak)
    {
        if (OperatingSystem.IsLinux())
        {
            string key = peak ? "VmHWM:" : "VmRSS:";
            string line = File.ReadLines("/proc/self/status").First(s => s.StartsWith(key, StringComparison.Ordinal));
            return long.Parse(line.AsSpan(key.Length, line.Length - key.Length - 2), CultureInfo.InvariantCulture) * 1024;
        }
        process.Refresh();
        return peak ? process.PeakWorkingSet64 : process.WorkingSet64;
    }

    internal static int Run(Job[] jobs, Settings settings)
    {
        if (settings.Output != null)
        {
            Directory.CreateDirectory(settings.Output);
        }

        var failures = new ConcurrentDictionary<(int Line, bool Warmup), (long Count, string Error)>();
        var saved = new int[jobs.Length];
        var times = new List<double>[settings.Workers];
        long outputBytes = 0;
        long cursor = -1;
        var clock = new Stopwatch();
        using var ready = new CountdownEvent(settings.Workers);
        using var start = new ManualResetEventSlim();

        void Worker(int worker)
        {
            var buffer = new ArrayBufferWriter<byte>();
            var samples = times[worker] = new List<double>();
            long bytes = 0;
            void Execute(int index, bool warmup)
            {
                long before = Stopwatch.GetTimestamp();
                try
                {
                    Convert(jobs[index], buffer, settings);
                    if (!warmup)
                    {
                        if (settings.Output != null && Interlocked.Exchange(ref saved[index], 1) == 0)
                        {
                            File.WriteAllBytes(Path.Combine(settings.Output, $"{index + 1}.webp"), buffer.WrittenSpan);
                        }
                        samples.Add(Stopwatch.GetElapsedTime(before).TotalMilliseconds);
                        bytes += buffer.WrittenCount;
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidImageException or UnauthorizedAccessException)
                {
                    failures.AddOrUpdate((index + 1, warmup), (1, ex.Message), (_, old) => (old.Count + 1, old.Error));
                }
            }

            try
            {
                for (long i = worker; i < settings.Warmup; i += settings.Workers)
                {
                    Execute((int)(i % jobs.Length), true);
                }
            }
            finally
            {
                ready.Signal();
            }
            start.Wait();
            while (clock.Elapsed.TotalSeconds < settings.Seconds)
            {
                Execute((int)(Interlocked.Increment(ref cursor) % jobs.Length), false);
            }
            Interlocked.Add(ref outputBytes, bytes);
        }

        var workers = Enumerable.Range(0, settings.Workers).Select(i => Task.Factory.StartNew(
            () => Worker(i), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        ready.Wait();
        using var process = Process.GetCurrentProcess();
        var memory = new List<(double Seconds, long Bytes)>();
        void Sample() => memory.Add((clock.Elapsed.TotalSeconds, Resident(process, false)));
        Sample();
        int[] collections = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
        long allocated = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        clock.Start();
        start.Set();
        while (!Task.WaitAll(workers, TimeSpan.FromSeconds(5)))
        {
            Sample();
        }
        clock.Stop();
        cpu = process.TotalProcessorTime - cpu;
        allocated = GC.GetTotalAllocatedBytes(true) - allocated;
        for (int i = 0; i < collections.Length; i++)
        {
            collections[i] = GC.CollectionCount(i) - collections[i];
        }
        if (memory.Count == 1 || memory[^1].Seconds < settings.Seconds)
        {
            Sample();
        }
        long peak = Math.Max(Resident(process, true), memory.Max(m => m.Bytes));
        var sorted = times.SelectMany(list => list).ToArray();
        Array.Sort(sorted);
        int n = sorted.Length;
        double? Mean(double total) => n == 0 ? null : total / n;
        double? Percentile(double p) => n == 0 ? null : sorted[(int)Math.Ceiling(n * p) - 1];
        var report = new
        {
            settings.Workers,
            settings.DecodeRatio,
            ServerGC = GCSettings.IsServerGC,
            Images = n,
            Seconds = clock.Elapsed.TotalSeconds,
            ImagesPerSecond = n / clock.Elapsed.TotalSeconds,
            CpuMsPerImage = Mean(cpu.TotalMilliseconds),
            MedianMs = n == 0 ? (double?)null : (sorted[(n - 1) / 2] + sorted[n / 2]) / 2,
            P95Ms = Percentile(.95),
            P99Ms = Percentile(.99),
            MeanOutputBytes = Mean(outputBytes),
            AllocatedBytesPerImage = Mean(allocated),
            Collections = collections,
            Resident = memory.Select(m => new { m.Seconds, m.Bytes }),
            PeakResidentBytes = peak,
            Failed = failures.Where(f => !f.Key.Warmup).Sum(f => f.Value.Count),
            WarmupFailed = failures.Where(f => f.Key.Warmup).Sum(f => f.Value.Count),
            Failures = failures.OrderBy(f => f.Key.Line).Select(f => new
            {
                f.Key.Line,
                f.Key.Warmup,
                jobs[f.Key.Line - 1].FileName,
                f.Value.Count,
                f.Value.Error
            })
        };
        if (settings.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(report, JsonSerializerOptions.Web));
        }
        else
        {
            Console.WriteLine($"Decode ratio {settings.DecodeRatio}.");
            Console.WriteLine("CPU time and allocations cover the whole process including garbage collection and JIT compilation.");
            Console.WriteLine("Failed jobs consume time and allocations. Only successful pictures count toward throughput and per-image divisors.");
            Console.WriteLine("Peak RSS includes startup and warm-up through measurement end.");
            Console.WriteLine($"{n} images in {report.Seconds:F2} s, {report.ImagesPerSecond:F2} images/s, {settings.Workers} workers, server GC {report.ServerGC}");
            Console.WriteLine($"ms/image: CPU {report.CpuMsPerImage:F3}, median {report.MedianMs:F3}, p95 {report.P95Ms:F3}, p99 {report.P99Ms:F3}");
            Console.WriteLine($"Bytes/image: output {report.MeanOutputBytes:F1}, allocated {report.AllocatedBytesPerImage:F1}");
            Console.WriteLine($"Collections (gen 0/1/2): {string.Join('/', collections)}");
            foreach (var m in memory)
            {
                Console.WriteLine($"RSS at {m.Seconds:F2} s: {m.Bytes} bytes");
            }
            Console.WriteLine($"Peak RSS: {peak} bytes. Failed: {report.Failed}, warm-up: {report.WarmupFailed}");
            foreach (var f in report.Failures)
            {
                Console.WriteLine($"Line {f.Line} ({f.FileName}), warm-up {f.Warmup}, {f.Count} failures: {f.Error}");
            }
        }
        return failures.IsEmpty ? 0 : 1;
    }
}
