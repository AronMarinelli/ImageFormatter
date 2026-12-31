using System.Security.Cryptography;
using ImageFormatter.Imaging;
using ImageFormatter.Imaging.Metadata;

namespace ImageFormatter;

internal sealed class ImageSourceException(Exception cause) : IOException("The image source failed. " + cause.Message, cause)
{
    internal static IOException WrongLength() => new("The image source stream does not match its declared content length.");
}

internal enum Failure { None, Missing, Bare, Unsupported, Damaged, Limit, Memory, Size }

/// <summary>Holds its content in one of three forms: in memory, in the cache, or as the original with its first bytes in Bytes.
/// The receiver disposes the last two. Hash identifies the content and is null when the source says too little about it.</summary>
internal sealed record Picture(Failure Failure = Failure.None, ImageFileFormat? Format = null,
    byte[]? Bytes = null, ImageOriginal? Stream = null, string? Message = null, bool Generated = false) : IAsyncDisposable
{
    internal CacheEntry? Stored { get; init; }
    /// <summary>The cache probably has this picture as a file. Bytes is then null or a substitute for it.</summary>
    internal bool OnDisk { get; init; }
    internal string? Hash { get; init; }
    /// <summary>Why this is the original and not the result that was asked for.</summary>
    internal Failure Fallback { get; init; }
    /// <summary>The content type of a file that is passed on as it is. Format is then null.</summary>
    internal string? Type { get; init; }

    public ValueTask DisposeAsync()
    {
        Stored?.Dispose();
        return Stream?.DisposeAsync() ?? default;
    }
}

internal interface IResultStorage
{
    public Task<CacheEntry?> ReadAsync(CacheKey key, CancellationToken token);
    public Task StoreAsync(CacheKey key, ImageFileFormat format, byte[] content, Func<bool> current);
    /// <summary>The result tells whether nothing was removed since this call, by this process or another.</summary>
    public Task<Func<bool>> WatchAsync();
}

internal sealed class ResultStorage(DiskCache cache) : IResultStorage
{
    public Task<CacheEntry?> ReadAsync(CacheKey key, CancellationToken token) => cache.ReadAsync(key, token);
    public Task StoreAsync(CacheKey key, ImageFileFormat format, byte[] content, Func<bool> current) =>
        cache.StoreAsync(key, format, content, current);
    public Task<Func<bool>> WatchAsync() => Task.Run(cache.Watch);
}

internal sealed class ImageService(ImageFormatterOptions options, ImageRequestParser parser,
    IResultStorage cache, IConversion conversion, Action<CacheKey, Picture, TimeSpan> made,
    Action backlog, TimeSpan? patience = null) : IDisposable
{
    private readonly Dictionary<CacheKey, Job> _jobs = [];
    private readonly Lock _sync = new();
    private readonly Dictionary<IImageSource, SemaphoreSlim> _reads = new(ReferenceEqualityComparer.Instance);
    private readonly SemaphoreSlim _slots = new(options.MaxParallelResizes ?? int.MaxValue);
    private readonly MemoryBudget? _memory = options.MaxTotalWorkingBytes is { } total ? new(total) : null;
    private readonly SemaphoreSlim _writes = new(options.Cache.MaxPendingWrites ?? int.MaxValue);
    private readonly CountdownEvent _running = new(1);
    private readonly Dictionary<string, Refusal> _refusals = [];
    private long? _lastWarning;
    private int _version;

    /// <summary>An original that could not be processed, recognised by its time and length.</summary>
    private readonly record struct Refusal(int Version, DateTimeOffset Modified, long? Length, Picture Result);

    /// <summary>Time to store a large result before it is served from memory after all.</summary>
    internal TimeSpan StoreLimit { get; init; } = TimeSpan.FromSeconds(1);

    internal TimeSpan MemoryPatience
    {
        init => _memory?.Patience = value;
    }

    internal long ReservedMemory => _memory?.Used ?? 0;

    private sealed class Job(int version) : IDisposable
    {
        internal readonly int Version = version;
        internal readonly CancellationTokenSource Stop = new();
        internal readonly TaskCompletionSource<Picture> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Visitors;
        internal Task Cancellation = Task.CompletedTask;
        public void Dispose() => Stop.Dispose();
    }

    public void Dispose()
    {
        _running.Signal();
        if (!_running.Wait(patience ?? Timeout.InfiniteTimeSpan))
        {
            // A source that ignores cancellation still uses these.
            return;
        }
        _running.Dispose();
        foreach (var reads in _reads.Values)
        {
            reads.Dispose();
        }
        _slots.Dispose();
        _writes.Dispose();
    }

    /// <summary>Keeps the jobs of this moment from storing their result or sharing it with later visitors, and forgets refusals.</summary>
    internal void Expire() => Interlocked.Increment(ref _version);

    private bool IsListed(string path, out string? type)
    {
        string extension = Path.GetExtension(path);
        type = null;
        return extension.Length != 0 && (options.PassThroughTypes.TryGetValue(extension, out type) ||
            options.PassThroughTypes.TryGetValue(extension[1..], out type));
    }

    /// <summary>True when the answer is certain without asking the source.</summary>
    internal bool Refuses(string path, ImageRequest request) => request.IsOriginal && !options.AllowOriginals && !IsListed(path, out _);

    internal async Task<Picture> GetAsync(IImageSource source, string path, CacheKey key, ImageRequest request,
        CancellationToken token)
    {
        bool listed = IsListed(path, out string? type);
        if (Refuses(path, request))
        {
            return new(Failure.Bare);
        }
        if (request.IsOriginal || listed)
        {
            // The extension can be wrong, so there can be a result after all.
            if (!request.IsOriginal && await cache.ReadAsync(key, token).ConfigureAwait(false) is { } entry)
            {
                return FromCache(entry);
            }
            // A stream has one reader, so this is not a job that visitors share.
            var original = await FromSourceAsync(() => StreamAsync(source, path, key, !(request.IsOriginal && options.AllowOriginals), type, token), token)
                .ConfigureAwait(false);
            if (request.IsOriginal && original is { Format: not null, Stream: null })
            {
                return new(Failure.Bare);
            }
            if (request.IsOriginal || original.Format == null)
            {
                return original;
            }
        }
        var result = await ShareAsync(key, ct => ResizeAsync(source, path, key, request, ct), token).ConfigureAwait(false);
        if (options.FailedImages != FailedImagePolicy.Original || result.Failure is not (Failure.Damaged or Failure.Limit or Failure.Memory))
        {
            return result;
        }
        var substitute = await FromSourceAsync(() => StreamAsync(source, path, key, false, type, token), token).ConfigureAwait(false);
        return substitute with { Fallback = result.Failure };
    }

    private static Picture FromCache(CacheEntry entry) =>
        new(Format: entry.Format, Bytes: entry.Bytes) { Hash = entry.Hash, Stored = entry };

    internal Task<Picture> GetOrCreateAsync(CacheKey key, long memory, Func<CancellationToken, Task<Picture>> create,
        CancellationToken token) => ShareAsync(key, async ct =>
        {
            using var share = _memory == null ? null : await _memory.TakeAsync(memory, ct).ConfigureAwait(false);
            await _slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await create(ct).ConfigureAwait(false);
            }
            finally
            {
                _slots.Release();
            }
        }, token);

    private async Task<Picture> ShareAsync(CacheKey key, Func<CancellationToken, Task<Picture>> create,
        CancellationToken token)
    {
        while (true)
        {
            var result = await JoinAsync(key, create, token).ConfigureAwait(false);
            if (!result.OnDisk)
            {
                return result;
            }
            // Visitors receive at their own pace, so each opens the file for itself.
            if (await cache.ReadAsync(key, token).ConfigureAwait(false) is { } entry)
            {
                return FromCache(entry);
            }
            if (result.Bytes != null)
            {
                return result;
            }
        }
    }

    private async Task<Picture> JoinAsync(CacheKey key, Func<CancellationToken, Task<Picture>> create,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Job job;
        bool start;
        lock (_sync)
        {
            int version = Volatile.Read(ref _version);
            start = !_jobs.TryGetValue(key, out var current) || current.Version != version ||
                current.Result.Task.IsFaulted || current.Result.Task.IsCanceled;
            job = start ? new(version) : current!;
            if (start)
            {
                _running.AddCount();
                _jobs[key] = job;
            }
            job.Visitors++;
        }
        if (start)
        {
            _ = RunAsync(job, key, create);
        }
        try
        {
            return await job.Result.Task.WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (--job.Visitors == 0 && !job.Result.Task.IsCompleted)
                {
                    if (_jobs.GetValueOrDefault(key) == job)
                    {
                        _jobs.Remove(key);
                    }
                    job.Cancellation = job.Stop.CancelAsync();
                }
            }
        }
    }

    private async Task RunAsync(Job job, CacheKey key, Func<CancellationToken, Task<Picture>> create)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var token = job.Stop.Token;
        try
        {
            using (var hit = await cache.ReadAsync(key, token).ConfigureAwait(false))
            {
                if (hit != null)
                {
                    job.Result.SetResult(new(Format: hit.Format, Bytes: hit.Bytes) { Hash = hit.Hash, OnDisk = hit.Bytes == null });
                    return;
                }
            }

            var unchanged = await cache.WatchAsync().ConfigureAwait(false);
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var result = await create(token).ConfigureAwait(false);
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start);
            if (!result.Generated)
            {
                job.Result.SetResult(result);
                return;
            }

            bool large = options.Cache.Enabled && result.Bytes!.Length > CacheEntry.LargeSize;
            result = result with { Hash = Convert.ToHexString(SHA256.HashData(result.Bytes!)) };
            if (!large)
            {
                job.Result.SetResult(result);
            }
            var storing = options.Cache.Enabled
                ? StoreAsync(key, result, () => job.Version == Volatile.Read(ref _version) && unchanged()) : Task.CompletedTask;
            if (large)
            {
                await storing.WaitAsync(StoreLimit).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                job.Result.SetResult(result with { OnDisk = storing.IsCompletedSuccessfully });
            }
            await storing.ConfigureAwait(false);
            made(key, result, elapsed);
        }
        catch (OperationCanceledException ex)
        {
            job.Result.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            job.Result.TrySetException(ex);
        }
        finally
        {
            lock (_sync)
            {
                if (_jobs.GetValueOrDefault(key) == job)
                {
                    _jobs.Remove(key);
                }
            }
            await job.Cancellation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            job.Dispose();
            _running.Signal();
        }
    }

    private async Task StoreAsync(CacheKey key, Picture result, Func<bool> current)
    {
        if (!_writes.Wait(0))
        {
            lock (_sync)
            {
                if (_lastWarning is long previous && System.Diagnostics.Stopwatch.GetElapsedTime(previous) < options.Cache.RetryDelay)
                {
                    return;
                }
                _lastWarning = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            backlog();
            return;
        }

        try
        {
            await cache.StoreAsync(key, result.Format!.Value, result.Bytes!, current).ConfigureAwait(false);
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>With formatOnly, a supported image gives its format without the stream.</summary>
    private static async Task<Picture> StreamAsync(IImageSource source, string path, CacheKey key, bool formatOnly, string? type,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var original = await source.OpenAsync(path, token).ConfigureAwait(false);
        if (original == null)
        {
            return new(Failure.Missing);
        }
        bool transfer = false;
        try
        {
            var (start, format) = await StartAsync(original, token).ConfigureAwait(false);
            if (format == null && type == null)
            {
                return new(Failure.Unsupported);
            }
            if (format != null && formatOnly)
            {
                return new(Format: format);
            }
            type = format == null ? type : null;
            transfer = true;
            return new(Format: format, Bytes: start, Stream: original)
            {
                Type = type,
                Hash = original.LastModified is { } time
                    ? CacheKey.Hash(FormattableString.Invariant($"{key.Original}:{time.UtcTicks}:{original.Length}:{type}")) : null
            };
        }
        finally
        {
            if (!transfer)
            {
                await original.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Reads no more than the format needs. A file of another kind can have any size.</summary>
    private static async Task<(byte[] Start, ImageFileFormat? Format)> StartAsync(ImageOriginal original, CancellationToken token)
    {
        byte[] start = new byte[12];
        int read = await original.Content.ReadAtLeastAsync(start, start.Length, false, token).ConfigureAwait(false);
        if (original.Length < read)
        {
            throw ImageSourceException.WrongLength();
        }
        return (start[..read], Conversion.Recognize(start.AsSpan(0, read)));
    }

    private static async Task<T> FromSourceAsync<T>(Func<Task<T>> read, CancellationToken token)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            throw new ImageSourceException(ex);
        }
    }

    private readonly record struct Input(byte[]? Data, int Length, Picture? Refused = null)
    {
        internal DateTimeOffset? Modified { get; init; }
        internal long? Declared { get; init; }
        /// <summary>The memory that the job has to wait for. There is no data then.</summary>
        internal long? Missing { get; init; }
    }

    private async Task<Picture> ResizeAsync(IImageSource source, string path, CacheKey key, ImageRequest request, CancellationToken token)
    {
        long memory = 0;
        while (true)
        {
            using var share = _memory == null ? null : await _memory.TakeAsync(memory, token).ConfigureAwait(false);
            var (result, missing) = await TryResizeAsync(source, path, key, request, share, token).ConfigureAwait(false);
            if (result != null)
            {
                return result;
            }
            memory = missing;
        }
    }

    /// <summary>Without a result it holds nothing any more and tells how much memory the job needs.</summary>
    private async Task<(Picture? Result, long Missing)> TryResizeAsync(IImageSource source, string path, CacheKey key, ImageRequest request,
        MemoryBudget.Share? share, CancellationToken token)
    {
        int version = Volatile.Read(ref _version);
        Input input;
        SemaphoreSlim reads;
        lock (_sync)
        {
            if (!_reads.TryGetValue(source, out reads!))
            {
                _reads.Add(source, reads = new(options.MaxParallelReads ?? int.MaxValue));
            }
        }
        await reads.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // A released slot can still reach a job that was cancelled while it waited.
            token.ThrowIfCancellationRequested();
            input = await FromSourceAsync(() => ReadAsync(source, path, key, request, share, token), token).ConfigureAwait(false);
            if (input.Missing is { } missing)
            {
                return (null, missing);
            }
            if (input.Refused is { } refused)
            {
                return (refused, 0);
            }
            await _slots.WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            reads.Release();
        }
        try
        {
            var data = input.Data!;
            var result = Process(data.AsMemory(0, input.Length), request, token, data.Length == input.Length ? data : null);
            if (result.Failure != Failure.None && input.Modified is { } modified)
            {
                lock (_sync)
                {
                    if (_refusals.Count == 4096)
                    {
                        _refusals.Clear();
                    }
                    _refusals[key.Result] = new(version, modified, input.Declared, result);
                }
            }
            return (result, 0);
        }
        finally
        {
            _slots.Release();
        }
    }

    /// <summary>Reserves memory before it reads more than the start of the file.</summary>
    private async Task<Input> ReadAsync(IImageSource source, string path, CacheKey key, ImageRequest request, MemoryBudget.Share? share,
        CancellationToken token)
    {
        await using var original = await source.OpenAsync(path, token).ConfigureAwait(false);
        if (original == null)
        {
            return new(null, 0, new(Failure.Missing));
        }

        var (start, format) = await StartAsync(original, token).ConfigureAwait(false);
        if (format == null)
        {
            return new(null, 0, new(Failure.Unsupported));
        }
        lock (_sync)
        {
            if (_refusals.TryGetValue(key.Result, out var refusal) && refusal.Version == Volatile.Read(ref _version) &&
                refusal.Modified == original.LastModified && refusal.Length == original.Length)
            {
                return new(null, 0, refusal.Result);
            }
        }
        int limit = (int)Math.Min(options.MaxSourceBytes ?? long.MaxValue, Array.MaxLength);
        if (original.Length > limit)
        {
            return new(null, 0, new(Failure.Limit));
        }
        if (share != null)
        {
            (start, var working) = await EstimateAsync(original, start, limit, request, token).ConfigureAwait(false);
            // A buffer that grows takes up to one and a half times the limit.
            long memory = Sum(working ?? long.MaxValue, original.Length ?? (limit * 3L / 2));
            // It never shrinks here, because the whole file can show that more is needed.
            if (memory > share.Size && !share.TryResize(memory))
            {
                return new(null, 0) { Missing = memory };
            }
        }
        var input = await ReadAsync(original, start, limit, token).ConfigureAwait(false);
        if (share != null && input.Data is { } all)
        {
            // The length and the rotation can be known only now.
            long working = conversion.Estimate(all.AsMemory(0, input.Length), input.Length, request, parser, token) ?? 0;
            long memory = Sum(working, all.Length);
            if (!share.TryResize(memory))
            {
                return new(null, 0) { Missing = memory };
            }
        }
        return input;
    }

    private static long Sum(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;

    /// <summary>Reads on until the header is complete. Null when even a large part does not contain it.</summary>
    private async Task<(byte[] Start, long? Working)> EstimateAsync(ImageOriginal original, byte[] start, int limit, ImageRequest request,
        CancellationToken token)
    {
        const int First = 64 << 10, Last = 1 << 20;
        for (int size = First; ; size *= 4)
        {
            int target = (int)Math.Min(size, original.Length ?? limit);
            int read = start.Length;
            if (target > read)
            {
                Array.Resize(ref start, target);
                read += await original.Content.ReadAtLeastAsync(start.AsMemory(read), target - read, false, token).ConfigureAwait(false);
            }
            bool ended = read < target;
            if (ended)
            {
                Array.Resize(ref start, read);
            }
            var working = conversion.Estimate(start, ended ? read : original.Length ?? limit, request, parser, token);
            if (working != null || size == Last || ended || target < size)
            {
                return (start, working);
            }
        }
    }

    private static async Task<Input> ReadAsync(ImageOriginal original, byte[] start, int limit, CancellationToken token)
    {
        if (original.Length is long length)
        {
            byte[] data = new byte[length];
            start.CopyTo(data, 0);
            var rest = data.AsMemory(start.Length);
            int read = await original.Content.ReadAtLeastAsync(rest, rest.Length, false, token).ConfigureAwait(false);
            if (read != rest.Length || await original.Content.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0)
            {
                throw ImageSourceException.WrongLength();
            }
            return new(data, data.Length) { Modified = original.LastModified, Declared = length };
        }

        using var buffer = new MemoryStream();
        buffer.Write(start);
        while (buffer.Length < limit)
        {
            token.ThrowIfCancellationRequested();
            int offset = (int)buffer.Length;
            int size = Math.Min(65536, limit - offset);
            if (buffer.Capacity < offset + size)
            {
                buffer.Capacity = (int)Math.Min(limit, Math.Max(offset + size, 2L * buffer.Capacity));
            }
            buffer.SetLength(offset + size);
            int read = await original.Content.ReadAsync(buffer.GetBuffer().AsMemory(offset, size), token).ConfigureAwait(false);
            if (read == 0)
            {
                return new(buffer.GetBuffer(), offset) { Modified = original.LastModified };
            }
            buffer.SetLength(offset + read);
        }
        return new(null, 0, new(Failure.Limit));
    }

    private Picture Process(ReadOnlyMemory<byte> data, ImageRequest request, CancellationToken token, byte[]? owned = null)
    {
        try
        {
            if (conversion.Read(data, token) is not { } info)
            {
                return new(Failure.Unsupported);
            }
            long pixels = (long)info.Width * info.Height;
            if (pixels > options.MaxSourcePixels)
            {
                return new(Failure.Limit);
            }
            if (!parser.TryGetOutput(request, info.Width, info.Height, info.Format, out var layout, out var error))
            {
                return new(error.Kind == RequestErrorKind.Original ? Failure.Limit : Failure.Size, Message: error.Message);
            }
            if (layout.IsOriginal && PlainImage.Matches(data.Span))
            {
                return new(Format: info.Format, Bytes: owned ?? data.ToArray(), Generated: true);
            }
            if (layout.IsOriginal && conversion.RemoveMetadata(data, token) is { } picture)
            {
                return new(Format: info.Format, Bytes: picture, Generated: true);
            }
            if (layout.Format == ImageFileFormat.Gif && info.Frames > 1 && (info.Frames > options.MaxAnimationFrames ||
                Math.Max(pixels, (long)layout.Width * layout.Height) > options.MaxAnimationPixels / info.Frames))
            {
                return new(Failure.Limit);
            }
            var bytes = conversion.Encode(data, request, layout, token);
            return bytes == null ? new(Failure.Unsupported) : new(Format: layout.Format, Bytes: bytes, Generated: true);
        }
        catch (InvalidImageException ex)
        {
            return new(ex.Problem switch
            {
                ImageProblem.Limit => Failure.Limit,
                ImageProblem.Memory => Failure.Memory,
                _ => Failure.Damaged
            });
        }
    }
}
