namespace ImageFormatter;

internal sealed class DiskCache : IDisposable
{
    private readonly ImageCacheOptions _options;
    private readonly TimeProvider _clock;
    private readonly Action<Exception> _log;
    private readonly Func<long> _free;
    private readonly string _root;
    private readonly string _application;
    private readonly Lock _reportLock = new();
    private long? _lastStorageReport;
    private long? _lastMissingReport;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private long _unit;
    private long _used;
    private long? _failure;
    private int _failureGeneration;
    private readonly Lock _timeLock = new();
    private DateTimeOffset _previousUtc;
    private long _epoch;
    private readonly Guid _writer = Guid.NewGuid();
    private readonly bool _private;
    private bool _dirty = true;

    private readonly CancellationTokenSource _stop = new();
    private bool _closed;

    internal Task Ready { get; }
    internal Action<FileStream>? BeforePublish { get; init; }

    /// <summary>A private folder is one that the library chose and not the host, so no other account may prepare it.</summary>
    internal DiskCache(ImageCacheOptions options, string applicationId, TimeProvider clock, Action<Exception> log, Func<long>? free = null,
        string? privateFolder = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationId);
        _application = CacheKey.Hash(applicationId);
        _options = options.Snapshot();
        _clock = clock;
        _epoch = clock.GetTimestamp();
        _log = log;
        _root = Path.Combine(_options.Folder, _application);
        _free = free ?? (() => CacheVolume.FreeBytes(_root));
        if (!_options.Enabled)
        {
            Ready = Task.CompletedTask;
            return;
        }

        try
        {
            _root = Path.GetFullPath(_root);
            _options.Folder = Path.GetFullPath(_options.Folder);
            _private = !OperatingSystem.IsWindows() && _options.Folder == (privateFolder ?? ImageCacheOptions.DefaultFolder);
            EnsureFolder();
            using (var probe = new FileStream(Path.Combine(_root, Path.GetRandomFileName()), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                probe.WriteByte(1);
            }
        }
        catch (Exception error)
        {
            throw new ArgumentException($"Cannot use Cache.Folder '{_root}'. {error.Message}", nameof(options), error);
        }

        Ready = Task.Run(() => Mutate(() => MakeRoom(0, _stop.Token), Purpose.Tidy, _stop.Token));
    }

    internal CacheKey CreateKey(string path, string requestKey) => CacheKey.Create(_application, path, requestKey);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, true))
        {
            return;
        }

        _stop.Cancel();
        ((IAsyncResult)Ready).AsyncWaitHandle.WaitOne();
        _gate.Dispose();
        _stop.Dispose();
    }

    private CacheTime Time()
    {
        lock (_timeLock)
        {
            var now = _clock.GetUtcNow();
            long timestamp = _clock.GetTimestamp();
            if (now < _previousUtc)
            {
                _epoch = timestamp;
            }

            _previousUtc = now;
            return new CacheTime(now, _clock.GetElapsedTime(_epoch, timestamp));
        }
    }

    /// <summary>Anyone can make a folder with this name in a shared temporary directory, before the first start or after a clean-up,
    /// and could then decide what is served. The owner of a folder with this mode is the only one who can write in it.</summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void Claim(string folder)
    {
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(folder, owner);
        RejectLink(folder);
        RejectOtherOwner(folder);
        File.SetUnixFileMode(folder, owner);
    }

    /// <summary>Precedes every use, because a clean-up can remove the folder and another account can then make it.</summary>
    private void Inspect()
    {
        RejectLink(_root);
        if (_private)
        {
            RejectOtherOwner(_options.Folder);
        }
    }

    private static void RejectOtherOwner(string folder)
    {
        // Root can change the mode of any folder, so only the owner tells whose it is.
        if (OperatingSystem.IsLinux() && CacheVolume.Owner(folder) != CacheVolume.UserId())
        {
            throw new IOException($"The folder '{folder}' does not belong to the account of this application.");
        }
    }

    private void EnsureFolder()
    {
        if (_private && !OperatingSystem.IsWindows())
        {
            Claim(_options.Folder);
        }
        Directory.CreateDirectory(_root);
        RejectLink(_root);
        _unit = CacheVolume.AllocationUnit(_root);
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("Unexpected link in cache.");
        }
    }

    private string Group(string hash) => Path.Combine(_root, hash);
    private string Pending => Path.Combine(_root, "pending.tmp");

    // Windows needs write access to set the time of last use. Elsewhere it would exclude files of another account.
    private static FileStream Open(string path) => new(path, FileMode.Open,
        OperatingSystem.IsWindows() ? FileAccess.ReadWrite : FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);

    private static FileStream OpenEntry(string path, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return Open(path);
            }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows() && attempt < 10)
            {
                // Windows denies access while an entry is being replaced or removed.
                token.ThrowIfCancellationRequested();
                Thread.Sleep(10);
            }
        }
    }

    internal Task<CacheEntry?> ReadAsync(CacheKey key, CancellationToken token = default) =>
        Task.Run(() => Read(key, token), token);

    private CacheEntry? Read(CacheKey key, CancellationToken token)
    {
        if (!_options.Enabled || key.Application != _application)
        {
            return null;
        }

        token.ThrowIfCancellationRequested();
        try
        {
            Inspect();
            string group = Group(key.Original);
            if (!Directory.Exists(group))
            {
                return null;
            }

            RejectLink(group);
            string path = Path.Combine(group, key.Result);
            RejectLink(path);
            FileStream file = OpenEntry(path, token);
            CacheEntry? entry = null;
            try
            {
                entry = CacheEntry.Read(file, key, Time(), _options, token);
                return entry;
            }
            finally
            {
                if (entry?.File != file)
                {
                    file.Dispose();
                }
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (error is not (FileNotFoundException or DirectoryNotFoundException) || !Directory.Exists(_root))
            {
                Report(error);
            }

            return null;
        }
    }

    private void Report(Exception error)
    {
        try
        {
            if (error is IOException and not EndOfStreamException or UnauthorizedAccessException)
            {
                lock (_reportLock)
                {
                    long now = _clock.GetTimestamp();
                    ref var previous = ref error is DirectoryNotFoundException ? ref _lastMissingReport : ref _lastStorageReport;
                    if (previous is { } last && _clock.GetElapsedTime(last, now) < _options.RetryDelay)
                    {
                        return;
                    }

                    previous = now;
                }
            }

            _log(error);
        }
        catch (Exception)
        {
            // Diagnostics must not prevent serving an image.
        }
    }

    /// <summary>Skips the result when it is no longer current once its turn to be written has come.</summary>
    internal async Task StoreAsync(CacheKey key, ImageFileFormat format, ReadOnlyMemory<byte> content,
        Func<bool>? current = null, CancellationToken token = default)
    {
        long length = CacheEntry.HeaderSize + (long)content.Length;
        if (!_options.Enabled || key.Application != _application || content.IsEmpty || length > _options.MaxSizeBytes / 10)
        {
            return;
        }

        int generation = Volatile.Read(ref _failureGeneration);
        await Ready.WaitAsync(token).ConfigureAwait(false);
        await Task.Run(() => Mutate(() =>
        {
            long cost = Charge(length);
            if (current?.Invoke() == false || cost > _options.MaxSizeBytes / 10 || !MakeRoom(cost, token))
            {
                return;
            }

            string group = Group(key.Original);
            Directory.CreateDirectory(group);
            RejectLink(group);
            string path = Path.Combine(group, key.Result);
            long previous = File.Exists(path) ? Charge(new FileInfo(path).Length) : 0;
            DateTimeOffset now = Time().Now;
            using (FileStream file = new(Pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(CacheEntry.Header(key, now, format, content.Span));
                BeforePublish?.Invoke(file);
                for (int offset = 0; offset < content.Length;)
                {
                    token.ThrowIfCancellationRequested();
                    int count = Math.Min(65536, content.Length - offset);
                    file.Write(content.Span.Slice(offset, count));
                    offset += count;
                }
            }

            File.SetLastWriteTimeUtc(Pending, now.UtcDateTime);
            token.ThrowIfCancellationRequested();
            if (Publish(path, key, token))
            {
                _used = Math.Max(0, _used - previous) + cost;
            }
        }, Purpose.Store, token, generation), token).ConfigureAwait(false);
    }

    private bool Publish(string path, CacheKey key, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(Pending, path, true);
                return true;
            }
            catch (UnauthorizedAccessException error) when (OperatingSystem.IsWindows() && (attempt < 10 || File.Exists(path)))
            {
                token.ThrowIfCancellationRequested();
                if (attempt < 10)
                {
                    // Windows does not replace a file that a visitor still receives, but it does release its name on removal.
                    if (!Released(path))
                    {
                        Thread.Sleep(10);
                    }
                    continue;
                }

                _dirty = true;
                // An entry in constant use says nothing about the volume, so other results can still be stored.
                using var entry = Read(key, token);
                if (entry == null)
                {
                    Report(error);
                }

                return false;
            }
        }
    }

    private static bool Released(string path)
    {
        try
        {
            File.Delete(path);
            return !File.Exists(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string Removals => Path.Combine(_root, "removals");

    /// <summary>The result tells whether no process that shares the folder has removed anything since this call.</summary>
    internal Func<bool> Watch()
    {
        if (!_options.Enabled)
        {
            return () => true;
        }
        var last = LastRemoval();
        return () => LastRemoval() == last;
    }

    private Guid? LastRemoval()
    {
        try
        {
            Inspect();
            using FileStream file = new(Removals, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            return Identifier(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void AnnounceRemoval()
    {
        using FileStream file = new(Removals, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1);
        file.Write(Guid.NewGuid().ToByteArray());
    }

    private enum Purpose { Tidy, Store, Remove }

    /// <summary>Only a removal passes its failure on. The others report it, because a picture can be served without them.</summary>
    private async Task Mutate(Action operation, Purpose purpose, CancellationToken token, int generation = 0)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (purpose == Purpose.Store && (generation != _failureGeneration ||
                (_failure is { } last && _clock.GetElapsedTime(last) < _options.RetryDelay)))
            {
                return;
            }

            try
            {
                if (!Directory.Exists(_root))
                {
                    Report(new DirectoryNotFoundException(_root));
                    EnsureFolder();
                    _dirty = true;
                }

                Inspect();
                using FileStream lease = await AcquireAsync(token).ConfigureAwait(false);
                if (Identifier(lease) != _writer)
                {
                    // Another process may have changed the contents. A virus scanner can hold a file after each write,
                    // so the lock is not written when its content is already right.
                    _dirty = true;
                    lease.Position = 0;
                    lease.Write(_writer.ToByteArray());
                    lease.Flush();
                }
                await DeletePendingAsync().ConfigureAwait(false);
                try
                {
                    operation();
                }
                finally
                {
                    await DeletePendingAsync().ConfigureAwait(false);
                }
            }
            catch (Exception error)
            {
                _dirty = true;
                if (error is OperationCanceledException)
                {
                    throw;
                }

                if (purpose == Purpose.Remove)
                {
                    throw;
                }

                RecordFailure();
                Report(error);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static Guid? Identifier(FileStream file)
    {
        Span<byte> value = stackalloc byte[16];
        return file.ReadAtLeast(value, value.Length, false) == value.Length ? new Guid(value) : null;
    }

    private void RecordFailure()
    {
        _failure = _clock.GetTimestamp();
        Interlocked.Increment(ref _failureGeneration);
    }

    private async Task DeletePendingAsync()
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Delete(Pending);
                return;
            }
            catch (Exception error) when (OperatingSystem.IsWindows() && attempt < 10 &&
                error is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10), _clock).ConfigureAwait(false);
            }
        }
    }

    private async Task<FileStream> AcquireAsync(CancellationToken token)
    {
        string path = Path.Combine(_root, "writer.lock");
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 50)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10), _clock, token).ConfigureAwait(false);
            }
        }
    }

    private long Charge(long length) => checked(((Math.Max(1, length) - 1) / _unit + 1) * _unit);

    private static bool IsHash(FileSystemInfo item) => item.Name.Length == 64 &&
        item.Name.All(char.IsAsciiHexDigit) && (item.Attributes & FileAttributes.ReparsePoint) == 0;

    private IEnumerable<DirectoryInfo> Groups() => new DirectoryInfo(_root).EnumerateDirectories().Where(IsHash);

    private bool MakeRoom(long incoming, CancellationToken token)
    {
        long maximum = _options.MaxSizeBytes;
        bool EnoughSpace() => _options.MinFreeSpaceBytes == 0 || _free() - incoming >= _options.MinFreeSpaceBytes;
        if (!_dirty && _used <= maximum - incoming && EnoughSpace())
        {
            return true;
        }

        long target = maximum - incoming;
        int batch = (int)Math.Clamp(maximum / _unit, 1, 4096);
        while (true)
        {
            var time = Time();
            _used = 0;
            SortedSet<(DateTime Used, string Path, long Cost)> oldest = new();
            foreach (DirectoryInfo group in Groups())
            {
                foreach (FileInfo file in group.EnumerateFiles().Where(IsHash))
                {
                    token.ThrowIfCancellationRequested();
                    long cost = Charge(file.Length);
                    _used = checked(_used + cost);
                    if (_options.MinAge > TimeSpan.Zero && time.Now - file.LastWriteTimeUtc < _options.MinAge
                        && TooYoung(file.FullName, time))
                    {
                        continue;
                    }

                    oldest.Add((file.LastWriteTimeUtc > time.Now ? time.Now.UtcDateTime : file.LastWriteTimeUtc, file.FullName, cost));
                    if (oldest.Count > batch)
                    {
                        oldest.Remove(oldest.Max);
                    }
                }
            }

            _dirty = false;
            if (_used > maximum - incoming)
            {
                target = maximum - 1 - (maximum - 1) / 10;
            }

            foreach (var item in oldest)
            {
                if (_used <= target && EnoughSpace())
                {
                    return true;
                }

                token.ThrowIfCancellationRequested();
                File.Delete(item.Path);
                _used -= item.Cost;
                RemoveEmpty(Path.GetDirectoryName(item.Path)!);
            }

            if (oldest.Count < batch || (_used <= target && EnoughSpace()))
            {
                if (!EnoughSpace())
                {
                    RecordFailure();
                    Report(new IOException("Cannot preserve Cache.MinFreeSpaceBytes."));
                    return false;
                }

                return _used <= maximum - incoming;
            }
        }
    }

    private bool TooYoung(string path, CacheTime time)
    {
        try
        {
            using FileStream stream = Open(path);
            return time.Age(CacheEntry.Created(stream)) < _options.MinAge;
        }
        catch (Exception error) when (error is EndOfStreamException or ArgumentOutOfRangeException)
        {
            Report(error);
            return false;
        }
    }

    private static void RemoveEmpty(string folder)
    {
        try
        {
            if (!Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }
        catch (IOException)
        {
            // Some file systems keep a removed file visible while a visitor still reads it.
        }
    }

    internal Task<int> RemoveAsync(string path, CancellationToken token = default) =>
        RemoveGroupsAsync(CacheKey.Hash(_application + path), token);

    internal Task<int> ClearAsync(CancellationToken token = default) => RemoveGroupsAsync(null, token);

    private async Task<int> RemoveGroupsAsync(string? original, CancellationToken token)
    {
        if (!_options.Enabled)
        {
            return 0;
        }

        await Ready.WaitAsync(token).ConfigureAwait(false);
        int removed = 0;
        int remaining = 0;
        Exception? failure = null;
        try
        {
            await Task.Run(() => Mutate(() =>
            {
                _dirty = true;
                IEnumerable<DirectoryInfo> groups = original == null ? Groups() :
                    new[] { new DirectoryInfo(Group(original)) }.Where(group => group.Exists && IsHash(group));
                try
                {
                    foreach (var group in groups)
                    {
                        foreach (var file in group.EnumerateFiles().Where(IsHash))
                        {
                            token.ThrowIfCancellationRequested();
                            try
                            {
                                file.Delete();
                                removed++;
                            }
                            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                            {
                                failure = error;
                                remaining++;
                            }
                        }

                        if (remaining == 0)
                        {
                            RemoveEmpty(group.FullName);
                        }
                    }
                }
                finally
                {
                    try
                    {
                        // A full disk has room for this only after the removal. No process stores before the lease is free.
                        AnnounceRemoval();
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        failure ??= error;
                    }
                }
            }, Purpose.Remove, token), token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new IOException("Stored results could not be removed. " + error.Message, error);
        }

        return failure == null ? removed : throw new IOException(remaining == 0
            ? "The stored results were removed, but another process that shares the folder can still add one it was making."
            : FormattableString.Invariant($"{remaining} stored results could not be removed, {removed} were."), failure);
    }
}
