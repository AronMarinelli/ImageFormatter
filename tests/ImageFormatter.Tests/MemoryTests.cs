using System.Collections.Concurrent;
using ImageFormatter.Imaging;

namespace ImageFormatter.Tests;

[TestClass]
public sealed class MemoryTests
{
    private const int Total = 1000;

    /// <summary>The path of a picture is the memory that it needs. Hidden comes on top of it and shows at the end of the file only.</summary>
    private sealed class Pictures : IImageSource, IConversion
    {
        internal readonly ConcurrentQueue<string> Opened = [];
        internal readonly ConcurrentDictionary<int, TaskCompletionSource> Encoding = [];
        internal readonly ConcurrentDictionary<int, ManualResetEventSlim> Holds = [];
        internal int Active, Streams, Most, Later;
        internal bool Known = true;
        internal int Hidden;
        internal Exception? Error;

        private sealed class File(Pictures owner, byte[] content) : MemoryStream(content)
        {
            private int _closed;
            protected override void Dispose(bool disposing)
            {
                if (Interlocked.Exchange(ref _closed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner.Streams);
                }
                base.Dispose(disposing);
            }
        }

        public ValueTask<ImageOriginal?> OpenAsync(string path, CancellationToken cancellationToken)
        {
            int size = int.Parse(path, System.Globalization.CultureInfo.InvariantCulture);
            if (Opened.Contains(path))
            {
                size += Later;
            }
            Opened.Enqueue(path);
            Interlocked.Increment(ref Streams);
            byte[] content = [255, 216, 0, 0, .. BitConverter.GetBytes(size), .. new byte[Hidden == 0 ? 4 : 100_000]];
            return new(new ImageOriginal(new File(this, content), Known ? content.Length : null));
        }

        private static int Size(ReadOnlyMemory<byte> data) => BitConverter.ToInt32(data.Span[4..]);

        public SourceInfo? Read(ReadOnlyMemory<byte> data, CancellationToken token) => new SourceInfo(4, 4, ImageFileFormat.Jpeg);

        public byte[]? RemoveMetadata(ReadOnlyMemory<byte> data, CancellationToken token) => null;

        public long? Estimate(ReadOnlyMemory<byte> start, long length, ImageRequest request, ImageRequestParser parser, CancellationToken token) =>
            Size(start) - length + (start.Length == length ? Hidden : 0);

        internal TaskCompletionSource Started(int size) =>
            Encoding.GetOrAdd(size, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        internal ManualResetEventSlim Hold(int size) => Holds.GetOrAdd(size, _ => new());

        public byte[]? Encode(ReadOnlyMemory<byte> data, ImageRequest request, OutputLayout layout, CancellationToken token)
        {
            int size = Size(data);
            int sum = Interlocked.Add(ref Active, size);
            lock (Encoding)
            {
                Most = Math.Max(Most, sum);
            }
            try
            {
                Started(size).TrySetResult();
                if (Holds.TryGetValue(size, out var hold))
                {
                    Assert.IsTrue(hold.Wait(TimeSpan.FromSeconds(30), token));
                }
                return Error == null ? [42] : throw Error;
            }
            finally
            {
                Interlocked.Add(ref Active, -size);
            }
        }
    }

    private static ImageService Service(Pictures pictures, int reads = 1, int resizes = 2, int scale = 1)
    {
        var options = new ImageFormatterOptions
        {
            MaxTotalWorkingBytes = Total * scale,
            MaxParallelReads = reads,
            MaxParallelResizes = resizes,
            MaxSourceBytes = 100 + (Total * (scale - 1))
        };
        options.Cache.Enabled = false;
        var cache = new DiskCache(options.Cache, "memory", TimeProvider.System, _ => Assert.Fail());
        // The time limit has tests of its own with another clock. Here a slow machine would let it end halfway.
        return new(options, new(options), new ResultStorage(cache), pictures, (_, _, _) => { }, () => Assert.Fail())
        {
            MemoryPatience = TimeSpan.FromHours(1)
        };
    }

    private static Task<Picture> Run(ImageService service, Pictures pictures, int size, CancellationToken token = default)
    {
        string path = FormattableString.Invariant($"{size}");
        return service.GetAsync(pictures, path, CacheKey.Create("memory", path, "small"), new() { Width = 2 }, token);
    }

    private static Task Soon(Task task) => task.WaitAsync(TimeSpan.FromSeconds(30));

    private static void Eventually(Func<bool> condition) => Assert.IsTrue(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(30)));

    [TestMethod]
    public async Task WaitingJobHoldsNothingAndSmallOnesGoAhead()
    {
        var pictures = new Pictures();
        using var service = Service(pictures);
        var first = pictures.Hold(600);
        var running = Run(service, pictures, 600);
        await Soon(pictures.Started(600).Task);
        var waiting = Run(service, pictures, 700);
        Eventually(() => pictures.Opened.Count == 2 && Volatile.Read(ref pictures.Streams) == 0);
        Assert.AreEqual(600, service.ReservedMemory);
        // One read slot and the second resize slot are all there is.
        for (int size = 100; size < 110; size++)
        {
            Assert.AreEqual(Failure.None, (await Run(service, pictures, size).WaitAsync(TimeSpan.FromSeconds(30))).Failure);
        }
        Assert.IsFalse(waiting.IsCompleted);
        first.Set();
        Assert.AreEqual(Failure.None, (await running).Failure);
        Assert.AreEqual(Failure.None, (await waiting.WaitAsync(TimeSpan.FromSeconds(30))).Failure);
        Assert.AreEqual(2, pictures.Opened.Count(p => p == "700"));
        Assert.IsLessThanOrEqualTo(Total, pictures.Most);
        Assert.AreEqual(0, service.ReservedMemory);
    }

    [TestMethod]
    public async Task PictureLargerThanTheTotalRunsAlone()
    {
        var pictures = new Pictures();
        using var service = Service(pictures, reads: 4, resizes: 4);
        var held = pictures.Hold(100);
        var before = Run(service, pictures, 100);
        await Soon(pictures.Started(100).Task);
        var huge = pictures.Hold(5000);
        var large = Run(service, pictures, 5000);
        Eventually(() => pictures.Opened.Contains("5000") && Volatile.Read(ref pictures.Streams) == 0);
        Assert.IsFalse(pictures.Started(5000).Task.IsCompleted);
        held.Set();
        await Soon(pictures.Started(5000).Task);
        await before;
        Assert.AreEqual(Total, service.ReservedMemory);
        var after = Run(service, pictures, 20);
        Eventually(() => pictures.Opened.Contains("20") && Volatile.Read(ref pictures.Streams) == 0);
        Assert.IsFalse(after.IsCompleted);
        Assert.AreEqual(5000, Volatile.Read(ref pictures.Active));
        huge.Set();
        Assert.AreEqual(Failure.None, (await large).Failure);
        Assert.AreEqual(Failure.None, (await after.WaitAsync(TimeSpan.FromSeconds(30))).Failure);
        Assert.AreEqual(0, service.ReservedMemory);
    }

    [TestMethod]
    public async Task MemoryReturnsAfterDamageAnErrorAndADeparture()
    {
        var pictures = new Pictures { Error = new InvalidImageException("damage") };
        using var service = Service(pictures);
        Assert.AreEqual(Failure.Damaged, (await Run(service, pictures, 300)).Failure);
        Assert.AreEqual(0, service.ReservedMemory);
        pictures.Error = new InvalidOperationException();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Run(service, pictures, 301));
        Assert.AreEqual(0, service.ReservedMemory);
        pictures.Error = null;

        using var visitor = new CancellationTokenSource();
        pictures.Hold(900);
        var running = Run(service, pictures, 900, visitor.Token);
        await Soon(pictures.Started(900).Task);
        using var second = new CancellationTokenSource();
        var waiting = Run(service, pictures, 800, second.Token);
        Eventually(() => pictures.Opened.Contains("800") && Volatile.Read(ref pictures.Streams) == 0);
        await second.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => waiting);
        Assert.AreEqual(900, service.ReservedMemory);
        await visitor.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => running);
        Eventually(() => service.ReservedMemory == 0);
        Assert.AreEqual(1, pictures.Opened.Count(p => p == "800"));
        Assert.AreEqual(Failure.None, (await Run(service, pictures, 1000)).Failure);
    }

    [TestMethod]
    public async Task PictureThatGrewWhileItWaitedWaitsAgain()
    {
        var pictures = new Pictures();
        using var service = Service(pictures, resizes: 3);
        var first = pictures.Hold(500);
        var second = pictures.Hold(400);
        var running = Run(service, pictures, 500);
        var other = Run(service, pictures, 400);
        await Soon(pictures.Started(500).Task);
        await Soon(pictures.Started(400).Task);
        pictures.Later = 300;
        var waiting = Run(service, pictures, 501);
        Eventually(() => pictures.Opened.Contains("501") && Volatile.Read(ref pictures.Streams) == 0);
        first.Set();
        await running;
        Eventually(() => pictures.Opened.Count(p => p == "501") == 2 && Volatile.Read(ref pictures.Streams) == 0);
        Assert.IsFalse(waiting.IsCompleted);
        Eventually(() => service.ReservedMemory == 400);
        second.Set();
        await other;
        Assert.AreEqual(Failure.None, (await waiting.WaitAsync(TimeSpan.FromSeconds(30))).Failure);
        Assert.IsLessThanOrEqualTo(Total, pictures.Most);
        Assert.AreEqual(0, service.ReservedMemory);
    }

    [TestMethod]
    public async Task NeedThatShowsAtTheEndOfTheFileIsWaitedForOnce()
    {
        var pictures = new Pictures { Hidden = 400_000 };
        using var service = Service(pictures, scale: 1000);
        var hold = pictures.Hold(200_000);
        var running = Run(service, pictures, 200_000);
        await Soon(pictures.Started(200_000).Task);
        Assert.AreEqual(600_000, service.ReservedMemory);
        var waiting = Run(service, pictures, 300_000);
        Eventually(() => pictures.Opened.Contains("300000") && Volatile.Read(ref pictures.Streams) == 0 && service.ReservedMemory == 600_000);
        Assert.IsFalse(pictures.Started(300_000).Task.IsCompleted);
        var second = pictures.Hold(300_000);
        hold.Set();
        await running;
        await Soon(pictures.Started(300_000).Task);
        Assert.AreEqual(700_000, service.ReservedMemory);
        second.Set();
        Assert.AreEqual(Failure.None, (await waiting).Failure);
        Assert.AreEqual(2, pictures.Opened.Count(p => p == "300000"));
        Assert.AreEqual(0, service.ReservedMemory);
    }

    [TestMethod]
    public async Task UnknownLengthCountsAsTheLimitUntilItIsRead()
    {
        var pictures = new Pictures { Known = false };
        using var service = Service(pictures);
        var hold = pictures.Hold(500);
        var running = Run(service, pictures, 500);
        await Soon(pictures.Started(500).Task);
        // A buffer that grows starts at 256 bytes.
        Assert.AreEqual(500 - 12 + 256, service.ReservedMemory);
        hold.Set();
        await running;
        Assert.AreEqual(0, service.ReservedMemory);
    }

    [TestMethod]
    public async Task OnlyJobsThatMakeAResultWait()
    {
        var pictures = new Pictures();
        using var service = Service(pictures, resizes: 3);
        var hold = pictures.Hold(1000);
        var running = Run(service, pictures, 1000);
        await Soon(pictures.Started(1000).Task);
        await using (var original = await service.GetAsync(pictures, "7", CacheKey.Create("memory", "7", ""), new() { IsOriginal = true }, default)
            .WaitAsync(TimeSpan.FromSeconds(30)))
        {
            Assert.IsNotNull(original.Stream);
        }
        bool drawn = false;
        var drawing = service.GetOrCreateAsync(CacheKey.Create("memory", "placeholder", ""), 10, _ =>
        {
            drawn = true;
            Assert.AreEqual(10, service.ReservedMemory);
            return Task.FromResult(new Picture());
        }, default);
        await Task.Delay(50, CancellationToken.None);
        Assert.IsFalse(drawn);
        hold.Set();
        await running;
        await Soon(drawing);
        Assert.AreEqual(0, service.ReservedMemory);
    }

    [TestMethod]
    public async Task HeaderFarIntoTheFileIsStillFound()
    {
        byte[] picture = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "day.jpg"));
        foreach (int kilobytes in new[] { 0, 60, 300, 1400 })
        {
            byte[] segment = [255, 0xEF, 4, 0, .. new byte[1022]];
            byte[] file = [255, 216, .. Enumerable.Repeat(segment, kilobytes).SelectMany(s => s), .. picture.AsSpan(2)];
            var options = new ImageFormatterOptions { MaxTotalWorkingBytes = 64 << 20 };
            options.Cache.Enabled = false;
            using var cache = new DiskCache(options.Cache, "memory", TimeProvider.System, _ => Assert.Fail());
            using var service = new ImageService(options, new(options), new ResultStorage(cache), new Conversion(options), (_, _, _) => { }, () => Assert.Fail());
            foreach (long? length in new long?[] { file.Length, null })
            {
                var result = await service.GetAsync(new Single(file, length), "a", CacheKey.Create("memory", "a", "small"), new() { Width = 9 }, default);
                Assert.AreEqual(Failure.None, result.Failure);
                Assert.AreEqual(0, service.ReservedMemory);
            }
        }
    }

    [TestMethod]
    public void WholeFileWithoutAHeaderNeedsNothing()
    {
        var options = new ImageFormatterOptions();
        var conversion = new Conversion(options);
        byte[] cut = [255, 216, 255, 0xC0, 0, 17];
        Assert.IsNull(conversion.Estimate(cut, 100, new() { Width = 9 }, new(options), default));
        Assert.AreEqual(0, conversion.Estimate(cut, cut.Length, new() { Width = 9 }, new(options), default));
    }

    private sealed class Single(byte[] file, long? length) : IImageSource
    {
        public ValueTask<ImageOriginal?> OpenAsync(string path, CancellationToken cancellationToken) =>
            new(new ImageOriginal(new MemoryStream(file), length));
    }
}
