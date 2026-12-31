using ImageFormatter.Imaging;

namespace ImageFormatter.Tests;

[TestClass]
public sealed class ServiceTests
{
    private sealed class Fake : IConversion
    {
        internal int Calls;
        internal int Frames = 1;
        internal byte[] Result = [42];
        internal Action<CancellationToken>? DuringEncode;
        public SourceInfo? Read(ReadOnlyMemory<byte> data, CancellationToken token) =>
            new SourceInfo(4, 4, Frames > 1 ? ImageFileFormat.Gif : ImageFileFormat.Jpeg) { Frames = Frames };
        public byte[] Encode(ReadOnlyMemory<byte> data, ImageRequest request, OutputLayout layout, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            DuringEncode?.Invoke(token);
            return Result;
        }
        public byte[]? RemoveMetadata(ReadOnlyMemory<byte> data, CancellationToken token) => null;
        public long? Estimate(ReadOnlyMemory<byte> start, long length, ImageRequest request, ImageRequestParser parser, CancellationToken token) => null;
    }

    private sealed class Origin : IImageSource
    {
        internal int Opens;
        internal int Active;
        internal int Peak;
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal MemoryStream? Stream;
        internal long? Length;
        internal DateTimeOffset? Modified;

        public async ValueTask<ImageOriginal?> OpenAsync(string path, CancellationToken cancellationToken)
        {
            lock (Started)
            {
                Opens++;
                Peak = Math.Max(Peak, ++Active);
                Started.TrySetResult();
            }
            try
            {
                await Resume.Task.WaitAsync(cancellationToken);
                return new(Stream ?? new MemoryStream([255, 216, 0, 0, 0, 0, 0, 0]), Length, Modified);
            }
            finally
            {
                lock (Started)
                {
                    Active--;
                    Stopped.TrySetResult();
                }
            }
        }
    }

    private sealed class Pipeline : IDisposable
    {
        internal readonly Origin Source = new();
        internal readonly Fake Converter = new();
        private readonly DiskCache _cache;
        private readonly ImageService _service;

        internal Pipeline(int limit = 100)
        {
            var options = new ImageFormatterOptions { MaxSourceBytes = limit, MaxParallelReads = 2, MaxParallelResizes = 2 };
            options.Cache.Enabled = false;
            _cache = new(options.Cache, "test", TimeProvider.System, _ => Assert.Fail());
            _service = new(options, new(options), new ResultStorage(_cache), Converter, (_, _, _) => { }, () => Assert.Fail());
        }

        internal Task<Picture> Run(string path, CancellationToken token = default) =>
            _service.GetAsync(Source, path, _cache.CreateKey(path, "small"), new() { Width = 2 }, token);

        internal void Expire() => _service.Expire();

        public void Dispose()
        {
            _service.Dispose();
            _cache.Dispose();
        }
    }

    [TestMethod]
    public async Task DrawingSharesOneJobAndTheResizeLimit()
    {
        var options = new ImageFormatterOptions { MaxParallelResizes = 1 };
        options.Cache.Enabled = false;
        using var cache = new DiskCache(options.Cache, "draw", TimeProvider.System, _ => Assert.Fail());
        using var service = new ImageService(options, new(options), new ResultStorage(cache), new Fake(), (_, _, _) => { }, () => Assert.Fail());
        var source = new Origin();
        source.Resume.SetResult();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        async Task<Picture> Draw(CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromMinutes(2), token);
            return new(Format: ImageFileFormat.Png, Bytes: [42], Generated: true);
        }
        using var visitor = new CancellationTokenSource();
        var key = cache.CreateKey("placeholder", "field");
        var first = service.GetOrCreateAsync(key, 1, Draw, visitor.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var others = Enumerable.Range(0, 49).Select(_ => service.GetOrCreateAsync(key, 1, Draw, CancellationToken.None)).ToArray();
        await visitor.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);
        var resize = service.GetAsync(source, "a", cache.CreateKey("/a", "small"), new() { Width = 2 }, CancellationToken.None);
        Assert.IsFalse(source.Started.Task.IsCompleted);
        release.SetResult();
        var pictures = await Task.WhenAll(others);
        Assert.IsTrue(pictures.All(p => p == pictures[0]));
        Assert.AreEqual(1, calls);
        Assert.AreEqual(Failure.None, (await resize).Failure);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(7)]
    [DataRow(9)]
    public async Task LengthMismatchIsASourceFailure(int declared)
    {
        using var pipeline = new Pipeline();
        pipeline.Source.Length = declared;
        pipeline.Source.Resume.SetResult();
        var error = await Assert.ThrowsExactlyAsync<ImageSourceException>(() => pipeline.Run("a"));
        StringAssert.Contains(error.Message, "declared content length");
        Assert.AreEqual(0, pipeline.Converter.Calls);
        pipeline.Source.Length = 8;
        Assert.AreEqual(Failure.None, (await pipeline.Run("a")).Failure);
        Assert.AreEqual(2, pipeline.Source.Opens);
    }

    [TestMethod]
    public async Task PublicationPrecedesReporting()
    {
        var options = new ImageFormatterOptions { MaxParallelResizes = 1 };
        var cache = new SlowCache(CacheKey.Create("test", "/other", "x"));
        var key = CacheKey.Create("test", "/a", "small");
        var reporting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var converter = new Fake();
        using var service = new ImageService(options, new(options), cache, converter, (_, _, _) =>
        {
            reporting.TrySetResult();
            release.Wait(TimeSpan.FromMinutes(2));
        }, () => Assert.Fail());
        var source = new Origin();
        source.Resume.SetResult();
        try
        {
            var first = service.GetAsync(source, "a", key, new() { Width = 2 }, CancellationToken.None);
            await reporting.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var result = await first.WaitAsync(TimeSpan.FromSeconds(30));
            var second = service.GetAsync(source, "a", key, new() { Width = 2 }, CancellationToken.None);
            Assert.AreSame(result, await second.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.AreEqual(1, converter.Calls);
        }
        finally
        {
            release.Set();
        }
    }

    [TestMethod]
    public async Task SlowReadLeavesResizeSlotFreeAndQueuedInputsKeepReadSlots()
    {
        var options = new ImageFormatterOptions { MaxParallelReads = 2, MaxParallelResizes = 1 };
        var cache = new SlowCache(CacheKey.Create("test", "/other", "x"));
        using var service = new ImageService(options, new(options), cache, new Fake(), (_, _, _) => { }, () => Assert.Fail());
        var stalled = new Origin();
        var fast = new Origin();
        fast.Resume.SetResult();
        Task<Picture> Run(Origin source, string path) => service.GetAsync(source, path,
            CacheKey.Create("test", path, "small"), new() { Width = 2 }, CancellationToken.None);
        var slow = Run(stalled, "slow");
        var drawing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<Picture>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await stalled.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual(Failure.None, (await Run(fast, "fast").WaitAsync(TimeSpan.FromSeconds(30))).Failure);
            var field = service.GetOrCreateAsync(CacheKey.Create("test", "placeholder", "a"), 1, _ =>
            {
                drawing.SetResult();
                return release.Task;
            }, CancellationToken.None);
            await drawing.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var jobs = Enumerable.Range(0, 20).Select(i => Run(fast, FormattableString.Invariant($"queued{i}"))).ToArray();
            Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref fast.Opens) == 3, TimeSpan.FromSeconds(30)));
            stalled.Resume.SetResult();
            await stalled.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual(3, Volatile.Read(ref fast.Opens));
            release.SetResult(new());
            await field;
            await Task.WhenAll(jobs);
            await slow;
            Assert.AreEqual(21, fast.Opens);
        }
        finally
        {
            stalled.Resume.TrySetResult();
            release.TrySetResult(new());
        }
    }

    [TestMethod]
    public async Task StuckSourceDoesNotDelayOtherSources()
    {
        var options = new ImageFormatterOptions { MaxParallelReads = 1 };
        var cache = new SlowCache(CacheKey.Create("test", "/other", "x"));
        using var service = new ImageService(options, new(options), cache, new Fake(), (_, _, _) => { }, () => Assert.Fail());
        using var visitor = new CancellationTokenSource();
        var stuck = new Origin();
        var waiting = service.GetAsync(stuck, "a", CacheKey.Create("test", "a", ""), new() { Width = 2 }, visitor.Token);
        await stuck.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var other = new Origin();
        other.Resume.SetResult();
        var result = await service.GetAsync(other, "b", CacheKey.Create("test", "b", ""), new() { Width = 2 }, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual(Failure.None, result.Failure);
        await visitor.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => waiting);
    }

    [TestMethod]
    public async Task LargeResultWaitsOnDiskForItsVisitors()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var options = new ImageFormatterOptions();
            options.Cache.Folder = folder.FullName;
            options.Cache.MinFreeSpaceBytes = 0;
            using var cache = new DiskCache(options.Cache, "large", TimeProvider.System, _ => Assert.Fail());
            var converter = new Fake { Result = new byte[3 << 20] };
            using var service = new ImageService(options, new(options), new ResultStorage(cache), converter, (_, _, _) => { }, () => Assert.Fail())
            {
                StoreLimit = TimeSpan.FromMinutes(2)
            };
            var source = new Origin();
            source.Resume.SetResult();
            foreach (bool large in new[] { true, false })
            {
                converter.Result = large ? converter.Result : [42];
                await using var picture = await service.GetAsync(source, "a", cache.CreateKey("/a", large ? "large" : "small"),
                    new() { Width = 2 }, CancellationToken.None);
                Assert.AreEqual(large, picture.Bytes == null);
                Assert.AreEqual(large, picture.Stored?.File != null);
            }
        }
        finally
        {
            folder.Delete(true);
        }
    }

    private sealed class HungCache : IResultStorage
    {
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<CacheEntry?> ReadAsync(CacheKey key, CancellationToken token) => Task.FromResult<CacheEntry?>(null);
        public Task StoreAsync(CacheKey key, ImageFileFormat format, byte[] content, Func<bool> current) => Release.Task;
        public Task<Func<bool>> WatchAsync() => Task.FromResult<Func<bool>>(() => true);
    }

    [TestMethod]
    public async Task HungCacheDoesNotKeepALargeResultFromItsVisitors()
    {
        var options = new ImageFormatterOptions();
        var cache = new HungCache();
        var converter = new Fake { Result = new byte[3 << 20] };
        using var service = new ImageService(options, new(options), cache, converter, (_, _, _) => { }, () => Assert.Fail())
        {
            StoreLimit = TimeSpan.FromMilliseconds(50)
        };
        var source = new Origin();
        source.Resume.SetResult();
        try
        {
            var picture = await service.GetAsync(source, "a", CacheKey.Create("test", "/a", "large"), new() { Width = 2 },
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreSame(converter.Result, picture.Bytes);
        }
        finally
        {
            cache.Release.SetResult();
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RemovalByAnotherProcessKeepsTheRunningJobFromStoring(bool removed)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var options = new ImageFormatterOptions();
            options.Cache.Folder = folder.FullName;
            options.Cache.MinFreeSpaceBytes = 0;
            using var cache = new DiskCache(options.Cache, "removal", TimeProvider.System, _ => Assert.Fail());
            using var other = new DiskCache(options.Cache, "removal", TimeProvider.System, _ => Assert.Fail());
            var source = new Origin();
            var key = cache.CreateKey("/a", "small");
            using (var service = new ImageService(options, new(options), new ResultStorage(cache), new Fake(), (_, _, _) => { },
                () => Assert.Fail(), TimeSpan.FromSeconds(30)))
            {
                var running = service.GetAsync(source, "a", key, new() { Width = 2 }, CancellationToken.None);
                await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
                if (removed)
                {
                    await other.RemoveAsync("/a");
                }
                source.Resume.SetResult();
                await running;
            }
            using var stored = await cache.ReadAsync(key);
            Assert.AreEqual(removed, stored == null);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [TestMethod]
    public async Task RemovalOutdatesTheRunningJob()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var options = new ImageFormatterOptions();
            options.Cache.Folder = folder.FullName;
            options.Cache.MinFreeSpaceBytes = 0;
            using var cache = new DiskCache(options.Cache, "removal", TimeProvider.System, _ => Assert.Fail());
            var source = new Origin();
            var converter = new Fake();
            var key = cache.CreateKey("/a", "small");
            using (var service = new ImageService(options, new(options), new ResultStorage(cache), converter, (_, _, _) => { },
                () => Assert.Fail(), TimeSpan.FromSeconds(30)))
            {
                Task<Picture> Run() => service.GetAsync(source, "a", key, new() { Width = 2 }, CancellationToken.None);
                var before = Run();
                await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
                service.Expire();
                Assert.AreEqual(0, await cache.RemoveAsync("/a"));
                var after = Run();
                Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref source.Opens) == 2, TimeSpan.FromSeconds(30)));
                service.Expire();
                source.Resume.SetResult();
                await Task.WhenAll(before, after);
            }
            Assert.AreEqual(2, converter.Calls);
            Assert.IsNull(await cache.ReadAsync(key));
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [TestMethod]
    public async Task ClosingWaitsNoLongerThanAllowed()
    {
        var options = new ImageFormatterOptions();
        var stubborn = new TaskCompletionSource<Picture>();
        var cache = new SlowCache(CacheKey.Create("test", "/other", "x"));
        var service = new ImageService(options, new(options), cache, new Fake(), (_, _, _) => { }, () => { }, TimeSpan.FromMilliseconds(50));
        using var visitor = new CancellationTokenSource();
        var started = new TaskCompletionSource();
        var waiting = service.GetOrCreateAsync(CacheKey.Create("test", "a", ""), 1, _ =>
        {
            started.SetResult();
            return stubborn.Task;
        }, visitor.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await visitor.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => waiting);
        await Task.Run(service.Dispose).WaitAsync(TimeSpan.FromSeconds(30));
        stubborn.SetResult(new(Failure.Missing));
    }

    [TestMethod]
    public async Task AnimationLimitPrecedesConversion()
    {
        using var pipeline = new Pipeline();
        pipeline.Source.Resume.SetResult();
        pipeline.Converter.Frames = 1001;
        Assert.AreEqual(Failure.Limit, (await pipeline.Run("a")).Failure);
        Assert.AreEqual(0, pipeline.Converter.Calls);
    }

    [TestMethod]
    public async Task FailedImageIsNotTriedAgainUntilItChanges()
    {
        using var pipeline = new Pipeline();
        pipeline.Source.Resume.SetResult();
        pipeline.Converter.DuringEncode = _ => throw new InvalidImageException("Damaged");
        async Task Try(int conversions, string path = "a")
        {
            Assert.AreEqual(Failure.Damaged, (await pipeline.Run(path)).Failure);
            Assert.AreEqual(conversions, pipeline.Converter.Calls);
        }

        await Try(1);
        await Try(2);
        pipeline.Source.Modified = DateTimeOffset.UnixEpoch;
        await Try(3);
        await Try(3);
        await Try(4, "b");
        await Try(3 + 1);
        pipeline.Source.Modified = DateTimeOffset.UnixEpoch.AddTicks(1);
        await Try(5);
        await Try(5);
        pipeline.Source.Length = 8;
        await Try(6);
        await Try(6);
        pipeline.Expire();
        await Try(7);
        await Try(7);

        pipeline.Converter.DuringEncode = null;
        Assert.AreEqual(Failure.Damaged, (await pipeline.Run("a")).Failure);
        pipeline.Source.Modified = DateTimeOffset.UnixEpoch.AddDays(1);
        Assert.AreEqual(Failure.None, (await pipeline.Run("a")).Failure);
    }

    [TestMethod]
    public async Task FailureDuringARemovalIsNotKept()
    {
        using var pipeline = new Pipeline();
        pipeline.Source.Resume.SetResult();
        pipeline.Source.Modified = DateTimeOffset.UnixEpoch;
        pipeline.Converter.DuringEncode = _ =>
        {
            pipeline.Expire();
            throw new InvalidImageException("Damaged");
        };
        await pipeline.Run("a");
        await pipeline.Run("a");
        Assert.AreEqual(2, pipeline.Converter.Calls);
    }

    [TestMethod]
    public async Task RememberedFailuresAreBounded()
    {
        using var pipeline = new Pipeline();
        pipeline.Source.Resume.SetResult();
        pipeline.Source.Modified = DateTimeOffset.UnixEpoch;
        pipeline.Converter.Frames = 1001;
        for (int i = 0; i <= 4096; i++)
        {
            await pipeline.Run(FormattableString.Invariant($"{i}"));
        }
        pipeline.Converter.Frames = 1;
        Assert.AreEqual(Failure.None, (await pipeline.Run("0")).Failure);
        Assert.AreEqual(Failure.Limit, (await pipeline.Run("4096")).Failure);
    }

    private sealed class SlowCache(CacheKey slow) : IResultStorage
    {
        internal readonly TaskCompletionSource Reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CacheEntry?> ReadAsync(CacheKey key, CancellationToken token)
        {
            if (key == slow)
            {
                Reading.SetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(2), token);
                }
                finally
                {
                    Cancelled.SetResult();
                }
            }
            return null;
        }

        public Task StoreAsync(CacheKey key, ImageFileFormat format, byte[] content, Func<bool> current) => Task.CompletedTask;
        public Task<Func<bool>> WatchAsync() => Task.FromResult<Func<bool>>(() => true);
    }

    [TestMethod]
    public async Task DisconnectDuringCacheReadDoesNotDelayOtherKeys()
    {
        var slow = CacheKey.Create("test", "/slow", "small");
        var cache = new SlowCache(slow);
        var options = new ImageFormatterOptions { MaxParallelResizes = 1 };
        using var service = new ImageService(options, new(options), cache, new Fake(), (_, _, _) => { }, () => Assert.Fail());
        using var visitor = new CancellationTokenSource();
        var source = new Origin();
        source.Resume.SetResult();
        var first = service.GetAsync(source, "slow", slow, new() { Width = 2 }, visitor.Token);
        await cache.Reading.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var second = await service.GetAsync(source, "fast", CacheKey.Create("test", "/fast", "small"),
            new() { Width = 2 }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual(Failure.None, second.Failure);
        await visitor.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);
        await cache.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual(1, source.Opens);
    }

    private sealed class PausedRead : MemoryStream
    {
        internal readonly TaskCompletionSource Reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reading.SetResult();
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(2), cancellationToken);
                return 0;
            }
            finally
            {
                Cancelled.SetResult();
            }
        }
    }

    [TestMethod]
    public async Task DisconnectDuringSourceRead()
    {
        using var pipeline = new Pipeline();
        using var visitor = new CancellationTokenSource();
        using var stream = new PausedRead();
        pipeline.Source.Stream = stream;
        pipeline.Source.Resume.SetResult();
        var first = pipeline.Run("a", visitor.Token);
        await stream.Reading.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await visitor.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);
        await stream.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual(0, pipeline.Converter.Calls);
    }

    [TestMethod]
    public async Task DisconnectDuringEncode()
    {
        using var pipeline = new Pipeline();
        using var visitor = new CancellationTokenSource();
        var encoding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.Converter.DuringEncode = token =>
        {
            encoding.SetResult();
            Assert.IsTrue(token.WaitHandle.WaitOne(TimeSpan.FromSeconds(30)));
            token.ThrowIfCancellationRequested();
        };
        var first = pipeline.Run("a", token: visitor.Token);
        await pipeline.Source.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        pipeline.Source.Resume.SetResult();
        await encoding.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await visitor.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);
    }

    [TestMethod]
    public async Task DisconnectDuringStorageKeepsResultAndBoundsBacklog()
    {
        var folder = Directory.CreateTempSubdirectory();
        using var release = new ManualResetEventSlim();
        using var visitor = new CancellationTokenSource();
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var warning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new ImageFormatterOptions { MaxParallelResizes = 1 };
        options.Cache.MaxPendingWrites = 1;
        options.Cache.Folder = folder.FullName;
        options.Cache.MinFreeSpaceBytes = 0;
        var source = new Origin();
        source.Resume.SetResult();
        int warnings = 0;
        try
        {
            using var cache = new DiskCache(options.Cache, "storage", TimeProvider.System, ex => writing.TrySetException(ex))
            {
                BeforePublish = _ =>
                {
                    writing.TrySetResult();
                    release.Wait(TimeSpan.FromMinutes(2));
                }
            };
            using var service = new ImageService(options, new(options), new ResultStorage(cache), new Fake(), (_, _, _) => { }, () =>
            {
                Interlocked.Increment(ref warnings);
                warning.TrySetResult();
            });
            Task<Picture> Run(string path, CancellationToken token = default) =>
                service.GetAsync(source, path, cache.CreateKey(path, "small"), new() { Width = 2 }, token);
            try
            {
                var first = await Run("a", visitor.Token).WaitAsync(TimeSpan.FromSeconds(30));
                await writing.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await visitor.CancelAsync();
                Assert.AreSame(first, await Run("a").WaitAsync(TimeSpan.FromSeconds(30)));
                Assert.AreEqual(1, source.Opens);
                Assert.AreEqual(Failure.None, (await Run("b").WaitAsync(TimeSpan.FromSeconds(30))).Failure);
                Assert.AreEqual(Failure.None, (await Run("c").WaitAsync(TimeSpan.FromSeconds(30))).Failure);
                await warning.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally
            {
                release.Set();
            }
        }
        finally
        {
            folder.Delete(true);
        }
        Assert.AreEqual(1, warnings);
    }

    [TestMethod]
    public async Task FiftyVisitorsShareOneConversion()
    {
        using var pipeline = new Pipeline();
        using var visitor = new CancellationTokenSource();
        var first = pipeline.Run("a", token: visitor.Token);
        var others = Enumerable.Range(1, 49).Select(_ => pipeline.Run("a")).ToArray();
        await pipeline.Source.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await visitor.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);
        Assert.IsFalse(pipeline.Source.Stopped.Task.IsCompleted);
        pipeline.Source.Resume.SetResult();
        var results = await Task.WhenAll(others);
        Assert.IsTrue(results.All(p => p.Bytes is [42]));
        Assert.AreEqual(1, pipeline.Source.Opens);
        Assert.AreEqual(1, pipeline.Converter.Calls);
    }

    [TestMethod]
    public async Task LastDisconnectStopsWorkAndAllowsRetry()
    {
        using var pipeline = new Pipeline();
        using var visitor = new CancellationTokenSource();
        var first = pipeline.Run("a", token: visitor.Token);
        await pipeline.Source.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await visitor.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);
        await pipeline.Source.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        pipeline.Source.Resume.SetResult();
        Assert.AreEqual(Failure.None, (await pipeline.Run("a")).Failure);
        Assert.AreEqual(2, pipeline.Source.Opens);
    }

    [TestMethod]
    public async Task QueuedVisitorsDoNotOpenSources()
    {
        using var pipeline = new Pipeline();
        var jobs = Enumerable.Range(0, 20).Select(i => pipeline.Run(FormattableString.Invariant($"p{i}"))).ToArray();
        Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref pipeline.Source.Opens) == 2, TimeSpan.FromSeconds(30)));
        using var visitor = new CancellationTokenSource();
        var last = pipeline.Run("last", token: visitor.Token);
        await visitor.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => last);
        pipeline.Source.Resume.SetResult();
        await Task.WhenAll(jobs);
        Assert.AreEqual(2, pipeline.Source.Peak);
        Assert.AreEqual(20, pipeline.Source.Opens);
    }

    private sealed class TokenCache(string path) : IResultStorage
    {
        private readonly CacheKey _key = CacheKey.Create("test", path, "small");
        internal readonly TaskCompletionSource<CancellationToken> Token = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<CacheEntry?> ReadAsync(CacheKey key, CancellationToken token)
        {
            if (key == _key)
            {
                Token.SetResult(token);
            }
            return Task.FromResult<CacheEntry?>(null);
        }
        public Task StoreAsync(CacheKey key, ImageFileFormat format, byte[] content, Func<bool> current) => Task.CompletedTask;
        public Task<Func<bool>> WatchAsync() => Task.FromResult<Func<bool>>(() => true);
    }

    [TestMethod]
    public async Task ReadSlotOfADepartedVisitorDoesNotOpenTheSource()
    {
        var options = new ImageFormatterOptions { MaxParallelReads = 1 };
        var cache = new TokenCache("departed");
        using var service = new ImageService(options, new(options), cache, new Fake(), (_, _, _) => { }, () => Assert.Fail());
        var source = new Origin();
        Task<Picture> Run(string path, CancellationToken token = default) => service.GetAsync(source, path,
            CacheKey.Create("test", path, "small"), new() { Width = 2 }, token);
        var first = Run("first");
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        using var visitor = new CancellationTokenSource();
        var departed = Run("departed", visitor.Token);
        var token = await cache.Token.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(100, CancellationToken.None);
        using var hold = new ManualResetEventSlim();
        // Callbacks run from the newest to the oldest, so this one keeps the departed visitor in the queue.
        using var last = token.Register(() => hold.Wait(TimeSpan.FromSeconds(30)));
        try
        {
            await visitor.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => departed);
            source.Resume.SetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(30));
            await Run("next").WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual(2, source.Opens);
        }
        finally
        {
            hold.Set();
        }
    }

    [TestMethod]
    public async Task UnknownLengthStopsAtLimit()
    {
        using var pipeline = new Pipeline(20);
        using var stream = new CountingStream(255, 216);
        pipeline.Source.Stream = stream;
        pipeline.Source.Resume.SetResult();
        Assert.AreEqual(Failure.Limit, (await pipeline.Run("a")).Failure);
        Assert.AreEqual(20, stream.ReadCount);
        Assert.AreEqual(0, pipeline.Converter.Calls);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(4096)]
    public async Task OtherFilesAreNotReadPastTheirStart(int? length)
    {
        using var pipeline = new Pipeline();
        using var stream = new CountingStream(60, 115);
        pipeline.Source.Stream = stream;
        pipeline.Source.Length = length;
        pipeline.Source.Resume.SetResult();
        Assert.AreEqual(Failure.Unsupported, (await pipeline.Run("a.svg")).Failure);
        Assert.AreEqual(12, stream.ReadCount);
    }

    private sealed class CountingStream(byte first, byte second) : MemoryStream([first, second, .. new byte[4094]])
    {
        internal int ReadCount;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer, cancellationToken);
            ReadCount += read;
            return read;
        }
    }
}
