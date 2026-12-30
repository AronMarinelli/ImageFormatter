using System.Buffers;
using System.Diagnostics;
using ImageFormatter.Imaging;
using ImageFormatter.Imaging.WebP;
using ImageFormatter.Imaging.WebP.Lossless;

if (args is ["--cancel", var mode])
{
    var effort = Enum.Parse<WebPEffort>(mode);
    const int width = 10000;
    const int height = 5000;
    using var image = new PlanarImage(width, height, ColorModel.Rgb,
        [new(width, height), new(width, height), new(width, height)]);
    var random = new Random(317);
    foreach (var plane in image.ColorPlanes)
    {
        for (var y = 0; y < height; y++) { random.NextBytes(plane.Row(y)); }
    }
    foreach (var delay in new[] { 25, 300, 950, 2100, 4000, 7000 })
    {
        using var cancellation = new CancellationTokenSource();
        using var done = new ManualResetEventSlim();
        long requested = 0;
        var timer = new Thread(() =>
        {
            if (done.Wait(delay)) { return; }
            requested = Stopwatch.GetTimestamp();
            cancellation.Cancel();
        });
        var writer = new ArrayBufferWriter<byte>();
        timer.Start();
        try
        {
            WebPLossless.Encode(image, true, effort, 5_000_000_000, writer, cancellation.Token);
            Console.WriteLine($"{effort} finished before {delay} ms");
            break;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            var elapsed = Stopwatch.GetElapsedTime(requested);
            Console.WriteLine($"{effort} after {delay} ms, cancellation took {elapsed.TotalMilliseconds:F3} ms");
        }
        finally
        {
            done.Set();
            timer.Join();
        }
    }
    return;
}

using var input = new BinaryReader(Console.OpenStandardInput());
using var output = new BinaryWriter(Console.OpenStandardOutput());
while (input.ReadInt32() is int width && width > 0)
{
    var height = input.ReadInt32();
    var channels = input.ReadInt32();
    var planes = new Plane[channels];
    for (var c = 0; c < channels; c++)
    {
        planes[c] = new Plane(width, height);
        for (var y = 0; y < height; y++)
        {
            input.BaseStream.ReadExactly(planes[c].Row(y));
        }
    }
    using var image = new PlanarImage(width, height, channels <= 2 ? ColorModel.Gray : ColorModel.Rgb,
        planes[..(channels <= 2 ? 1 : 3)], channels % 2 == 0 ? planes[^1] : null);
    var vp8 = input.ReadBytes(input.ReadInt32());
    foreach (var effort in new[] { WebPEffort.Fast, WebPEffort.Thorough })
    {
        var writer = new ArrayBufferWriter<byte>();
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        WebPLossless.Encode(image, true, effort, 128_000_000, writer, default);
        output.Write(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        output.Write(GC.GetAllocatedBytesForCurrentThread() - allocated);
        output.Write(writer.WrittenCount);
        output.Write(writer.WrittenSpan);
        if (vp8.Length > 0)
        {
            writer.Clear();
            WebPLossless.WriteExtended(vp8, image.Alpha!, effort, 128_000_000, writer, default);
            output.Write(writer.WrittenCount);
            output.Write(writer.WrittenSpan);
        }
        output.Flush();
    }
}
