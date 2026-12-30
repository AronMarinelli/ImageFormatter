using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Configuration;

namespace ImageFormatter.Tests;

[TestClass]
public sealed class StorageTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        internal long Timestamp { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Timestamp;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _time = new();
    private readonly ConcurrentQueue<Exception> _errors = new();
    private readonly ImageCacheOptions _options = new()
    {
        Folder = Directory.CreateTempSubdirectory().FullName,
        MinFreeSpaceBytes = 0
    };

    private static CacheKey Key(int id) => CacheKey.Create(CacheKey.Hash("one"), "/a", "v1:" + id);
    private string CacheRoot => Path.Combine(Root, CacheKey.Hash("one"));
    private string Root => _options.Folder;
    private DiskCache Create() => new(_options, "one", _time, _errors.Enqueue);
    private static Task Put(DiskCache cache, int id) => cache.StoreAsync(Key(id), ImageFileFormat.Png, new byte[] { (byte)id });

    [TestCleanup]
    public void Cleanup() => Directory.Delete(Root, true);

    [TestMethod]
    public async Task Disabled()
    {
        _options.Enabled = false;
        using var cache = Create();
        await Put(cache, 1);
        await cache.ClearAsync();
        Assert.IsNull(await cache.ReadAsync(Key(1)));
        Assert.IsFalse(Directory.EnumerateFileSystemEntries(Root).Any());
    }

    [TestMethod]
    public async Task ApplicationsShareOnlyTheParent()
    {
        using var first = Create();
        using var second = new DiskCache(_options, "two", _time, _errors.Enqueue);
        var key = second.CreateKey("/a", "v1:1");
        await Put(first, 1);
        Assert.AreNotEqual(first.CreateKey("/a", "v1:1").Result, key.Result);
        Assert.IsNull(await second.ReadAsync(key));
        Assert.IsNull(await second.ReadAsync(Key(1)));
        await second.StoreAsync(key, ImageFileFormat.Gif, new byte[] { 9 });
        await first.ClearAsync();
        Assert.AreEqual(9, (await second.ReadAsync(key))!.Bytes![0]);
        Assert.AreEqual(2, Directory.GetDirectories(Root).Length);
    }

    [TestMethod]
    public async Task PersistentFailures()
    {
        using var cache = new DiskCache(_options, "one", _time, _errors.Enqueue)
        {
            BeforePublish = _ => throw new IOException("Full disk")
        };
        for (int period = 1; period <= 3; period++)
        {
            await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Put(cache, i)));
            Assert.AreEqual(period, _errors.Count);
            _time.Now -= TimeSpan.FromDays(1);
            _time.Timestamp += _options.RetryDelay.Ticks;
        }
    }

    [TestMethod]
    public async Task ClockRollback()
    {
        _time.Now += TimeSpan.FromDays(10);
        _options.MaxSizeBytes = 10 * CacheVolume.AllocationUnit(Root);
        _options.MaxAge = TimeSpan.FromMinutes(2);
        using var cache = Create();
        for (int i = 0; i < 10; i++)
        {
            await Put(cache, i);
        }

        var created = _time.Now;
        _time.Now -= TimeSpan.FromDays(5);
        Assert.IsNotNull(await cache.ReadAsync(Key(1)));
        string path = Path.Combine(CacheRoot, Key(1).Original, Key(1).Result);
        Assert.IsTrue(File.GetLastWriteTimeUtc(path) >= created.UtcDateTime);
        await Put(cache, 10);
        Assert.IsNull(await cache.ReadAsync(Key(10)));
        _time.Timestamp += _options.MinAge.Ticks;
        await Put(cache, 10);
        Assert.IsNotNull(await cache.ReadAsync(Key(10)));
        _time.Timestamp += _options.MaxAge.Value.Ticks;
        for (int i = 0; i < 10; i++)
        {
            Assert.IsNull(await cache.ReadAsync(Key(i)));
        }
    }

    [TestMethod]
    public async Task LargeEntriesStayReadableAfterRemoval()
    {
        using var cache = Create();
        var content = new byte[CacheEntry.LargeSize + 1];
        new Random(1).NextBytes(content);
        await cache.StoreAsync(Key(1), ImageFileFormat.Png, content);
        using var large = await cache.ReadAsync(Key(1));
        Assert.AreEqual(content.LongLength, large!.Length);
        Assert.AreEqual(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)), large.Hash);
        Assert.AreEqual(1, await cache.ClearAsync());
        var received = new byte[content.Length];
        large.File!.ReadExactly(received);
        CollectionAssert.AreEqual(content, received);
        Assert.IsNull(await cache.ReadAsync(Key(1)));
        await cache.StoreAsync(Key(2), ImageFileFormat.Png, content);
        string path = Path.Combine(CacheRoot, Key(2).Original, Key(2).Result);
        using (var file = File.OpenWrite(path))
        {
            file.Position = 150_000;
            file.WriteByte((byte)~content[150_000 - CacheEntry.HeaderSize]);
        }
        Assert.IsNull(await cache.ReadAsync(Key(2)));
        Assert.IsInstanceOfType<InvalidDataException>(_errors.Single());
    }

    [TestMethod]
    public async Task RemovalReportsWhatRemains()
    {
        using var cache = Create();
        await Put(cache, 1);
        await Put(cache, 2);
        if (OperatingSystem.IsWindows())
        {
            string path = Path.Combine(CacheRoot, Key(1).Original, Key(1).Result);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var error = await Assert.ThrowsExactlyAsync<IOException>(() => cache.RemoveAsync("/a"));
                Assert.Contains("1 stored results could not be removed, 1 were.", error.Message);
            }
            Assert.IsNotNull(await cache.ReadAsync(Key(1)));
            Assert.AreEqual(1, await cache.RemoveAsync("/a"));
        }
        using (File.Open(Path.Combine(CacheRoot, "writer.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsExactlyAsync<IOException>(() => cache.ClearAsync());
        }
        await Put(cache, 3);
        Assert.IsNotNull(await cache.ReadAsync(Key(3)));
        Assert.IsTrue(_errors.IsEmpty);
    }

    [TestMethod]
    public async Task OutdatedResultIsNotStored()
    {
        using var cache = Create();
        await cache.StoreAsync(Key(1), ImageFileFormat.Png, new byte[] { 1 }, () => false);
        Assert.IsNull(await cache.ReadAsync(Key(1)));
        await cache.StoreAsync(Key(1), ImageFileFormat.Png, new byte[] { 1 }, () => true);
        Assert.IsNotNull(await cache.ReadAsync(Key(1)));
    }

    [TestMethod]
    public async Task FreeSpaceIsOnlyMeasuredWhenItMatters()
    {
        using (var cache = new DiskCache(_options, "one", _time, _errors.Enqueue, () => throw new IOException("Unknown")))
        {
            await Put(cache, 1);
            Assert.IsNotNull(await cache.ReadAsync(Key(1)));
        }
        Assert.IsTrue(_errors.IsEmpty);
        string deep = Directory.CreateDirectory(Path.Combine(Root, new string('a', 150), new string('b', 150))).FullName;
        Assert.IsGreaterThan(260, deep.Length);
        Assert.IsGreaterThan(0L, CacheVolume.FreeBytes(Root));
        Assert.IsGreaterThan(0L, CacheVolume.FreeBytes(deep));
        if (OperatingSystem.IsWindows())
        {
            Assert.IsGreaterThan(0L, CacheVolume.FreeBytes(@"\\?\" + Root));
            Assert.AreEqual(@"\\?\UNC\server\" + deep, CacheVolume.Extended(@"\\server\" + deep));
        }
    }

    [TestMethod]
    public void DefaultFolderBelongsToTheAccount()
    {
        string folder = new ImageCacheOptions().Folder;
        Assert.AreNotEqual("ImageFormatter", Path.GetFileName(folder));
        if (!OperatingSystem.IsWindows())
        {
            using var cache = new DiskCache(new ImageCacheOptions { MinFreeSpaceBytes = 0 }, "test", _time, _errors.Enqueue);
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
        }
    }

    [TestMethod]
    public async Task PrivateFolderStaysWithItsAccount()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        const UnixFileMode everyone = (UnixFileMode)0b111_111_111;
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.SetUnixFileMode(Root, everyone);
        DiskCache CreatePrivate() => new(_options, "one", _time, _errors.Enqueue, privateFolder: Root);
        using var cache = CreatePrivate();
        await cache.Ready;
        Assert.AreEqual(owner, File.GetUnixFileMode(Root));
        Directory.Delete(Root, true);
        await Put(cache, 1);
        Assert.IsNotNull(await cache.ReadAsync(Key(1)));
        Assert.AreEqual(owner, File.GetUnixFileMode(Root));
        if (!OperatingSystem.IsLinux() || CacheVolume.UserId() != 0)
        {
            return;
        }
        // Only root can give a folder away, and root can also change the mode of any folder.
        using (var process = Process.Start(new ProcessStartInfo("chown") { ArgumentList = { "12345", Root } })!)
        {
            await process.WaitForExitAsync();
            Assert.AreEqual(0, process.ExitCode);
        }
        Assert.AreEqual(12345u, CacheVolume.Owner(Root));
        Assert.IsNull(await cache.ReadAsync(Key(1)));
        var before = Directory.GetFiles(Root, "*", SearchOption.AllDirectories);
        await Put(cache, 2);
        await Assert.ThrowsExactlyAsync<IOException>(() => cache.ClearAsync());
        CollectionAssert.AreEquivalent(before, Directory.GetFiles(Root, "*", SearchOption.AllDirectories));
        using (var process = Process.Start(new ProcessStartInfo("mkfifo") { ArgumentList = { Path.Combine(CacheRoot, "removals") } })!)
        {
            await process.WaitForExitAsync();
        }
        Assert.IsTrue(await Task.Run(() => cache.Watch()()).WaitAsync(TimeSpan.FromSeconds(30)));
        File.Delete(Path.Combine(CacheRoot, "removals"));
        Assert.Contains("does not belong", Assert.ThrowsExactly<ArgumentException>(CreatePrivate).Message);
        using var shared = Create();
        Assert.IsNotNull(await shared.ReadAsync(Key(1)));
    }

    [TestMethod]
    public async Task StoringLeavesTheLockUntouched()
    {
        using var cache = Create();
        await Put(cache, 1);
        string path = Path.Combine(CacheRoot, "writer.lock");
        var before = DateTime.UnixEpoch.AddDays(1);
        File.SetLastWriteTimeUtc(path, before);
        await Put(cache, 2);
        Assert.AreEqual(before, File.GetLastWriteTimeUtc(path));
        using var other = Create();
        await Put(other, 3);
        Assert.AreNotEqual(before, File.GetLastWriteTimeUtc(path));
    }

    [TestMethod]
    public async Task ExpiredResultIsReplacedWhileAVisitorReceivesIt()
    {
        _options.MaxAge = TimeSpan.FromMinutes(2);
        using var cache = Create();
        await cache.StoreAsync(Key(1), ImageFileFormat.Png, new byte[CacheEntry.LargeSize + 1]);
        using var received = await cache.ReadAsync(Key(1));
        Assert.IsNotNull(received!.File);
        _time.Now += TimeSpan.FromMinutes(3);
        Assert.IsNull(await cache.ReadAsync(Key(1)));
        await Put(cache, 1);
        CollectionAssert.AreEqual(new byte[] { 1 }, (await cache.ReadAsync(Key(1)))?.Bytes);
        Assert.AreEqual(0, received.File.ReadByte());
        Assert.IsTrue(_errors.IsEmpty, string.Join(Environment.NewLine, _errors));
    }

    [TestMethod]
    public async Task RemovalIsSeenByOtherCaches()
    {
        using var first = Create();
        using var second = Create();
        var unchanged = first.Watch();
        await Put(second, 1);
        Assert.IsTrue(unchanged());
        await second.RemoveAsync("/absent");
        Assert.IsFalse(unchanged());
        unchanged = first.Watch();
        Assert.IsTrue(unchanged());
        await second.ClearAsync();
        Assert.IsFalse(unchanged());

        await Put(second, 1);
        string removals = Path.Combine(CacheRoot, "removals");
        File.Delete(removals);
        Directory.CreateDirectory(removals);
        var error = await Assert.ThrowsExactlyAsync<IOException>(() => second.ClearAsync());
        Assert.Contains("were removed", error.Message);
        Assert.IsNull(await second.ReadAsync(Key(1)));
    }

    [TestMethod]
    public void ClosingReleasesTheFolderAndMayBeRepeated()
    {
        var cache = Create();
        cache.Dispose();
        cache.Dispose();
        Assert.IsTrue(cache.Ready.IsCompleted);
        Directory.Delete(CacheRoot, true);
    }

    [TestMethod]
    public async Task BusyLeaseDropsQueuedStores()
    {
        using var cache = Create();
        await cache.Ready;
        using (File.Open(Path.Combine(CacheRoot, "writer.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Task.WhenAll(Enumerable.Range(0, 100).Select(i => Put(cache, i))).WaitAsync(TimeSpan.FromSeconds(30));
        }

        Assert.AreEqual(1, _errors.Count);
        _time.Now += TimeSpan.FromDays(1);
        await Put(cache, 101);
        Assert.IsNull(await cache.ReadAsync(Key(101)));
        _time.Timestamp += _options.RetryDelay.Ticks;
        await Put(cache, 101);
        Assert.IsNotNull(await cache.ReadAsync(Key(101)));
    }

    [TestMethod]
    public async Task Original()
    {
        var source = new FolderImageSource(Root);
        Directory.CreateDirectory(Path.Combine(Root, "nested"));
        string path = Path.Combine(Root, "nested", "é");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        var result = await source.OpenAsync("nested/é", default);
        Assert.IsNotNull(result);
        await using (result)
        {
            Assert.AreEqual(3L, result.Length);
            Assert.AreEqual(File.GetLastWriteTimeUtc(path), result.LastModified?.UtcDateTime);
            result.Content.Position = 1;
            Assert.AreEqual(2, result.Content.ReadByte());
        }

        Assert.IsFalse(result.Content.CanRead);
        Assert.IsNull(await source.OpenAsync("absent", default));
        Assert.ThrowsExactly<ArgumentException>(() => new FolderImageSource(Path.Combine(Root, "absent")));
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
            await source.OpenAsync("nested/é", new CancellationToken(true)));
    }

    [TestMethod]
    public async Task Paths()
    {
        var source = new FolderImageSource(Root);
        foreach (string part in new[] { "", ".", "..", "C:", "x:y", "a\\b", "LPT¹", "Com9.foo", "nul .txt",
            "CON", "a.", "a ", "b\u0080", "a\0", "\ud800", "PRN", "aux.jpg", "CONOUT$", "a*" })
        {
            Assert.IsFalse(FolderImageSource.ValidSegment(part), part);
            Assert.IsNull(await source.OpenAsync(part + "/file", default));
        }

        File.WriteAllText(Path.Combine(Root, "item"), "ok");
        foreach (string path in new[] { "/item", "./item", "../item", "a//item", "C:/item", "item.", "item " })
        {
            Assert.IsNull(await source.OpenAsync(path, default));
        }

        string inner = Directory.CreateDirectory(Path.Combine(Root, "inner")).FullName;
        string link = Path.Combine(inner, "link");
        await LinkDirectory(link, Root);
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(inner, "leaf"), Path.Combine(Root, "item"));
            Assert.IsNull(await new FolderImageSource(inner).OpenAsync("leaf", default));
        }

        Assert.IsNull(await new FolderImageSource(inner).OpenAsync("link/item", default));
        Directory.Delete(link);
    }

    [TestMethod]
    [DataRow("photo", "PHOTO")]
    [DataRow("\u00e9", "\u00c9")]
    [DataRow("\u00b5", "\u039c")]
    [DataRow("\u00b5", "\u03bc")]
    [DataRow("\u03c2", "\u03c3")]
    [DataRow("\u017f", "s")]
    [DataRow("\u0131", "I")]
    [DataRow("\u1e9e", "\u00df")]
    [DataRow("\u1c80", "\u0412")]
    [DataRow("\ud801\udc28", "\ud801\udc00")]
    public void NamesAreJoinedOnlyWhenTheyOpenTheSameFile(string name, string other)
    {
        File.WriteAllText(Path.Combine(Root, name), "");
        bool same = File.Exists(Path.Combine(Root, other));
        bool joined = FolderImageSource.Canonical(name) == FolderImageSource.Canonical(other);
        Assert.IsTrue(same || !joined);
        if (!OperatingSystem.IsMacOS())
        {
            Assert.AreEqual(same, joined);
        }
    }

    [TestMethod]
    public async Task GeneratedNamesAreNotServed()
    {
        var source = new FolderImageSource(Root);
        foreach (string name in new[] { "a~1.jpg", "~", "photograph-with-a-long-name.jpg" })
        {
            string path = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, "some ~ folder")).FullName, name);
            File.WriteAllText(path, "ok");
            await using var item = await source.OpenAsync("some ~ folder/" + name, default);
            Assert.IsNotNull(item, name);
        }
        if (OperatingSystem.IsWindows())
        {
            char[] buffer = new char[32768];
            uint length = ShortName(Path.Combine(Root, "some ~ folder", "photograph-with-a-long-name.jpg"), buffer, (uint)buffer.Length);
            var parts = new string(buffer, 0, (int)length).Split('\\')[^2..];
            // A volume can be set up without generated names.
            if (parts[1].Contains('~'))
            {
                Assert.IsNull(await source.OpenAsync("some ~ folder/" + parts[1], default));
            }
            if (parts[0] != "some ~ folder")
            {
                Assert.IsNull(await source.OpenAsync(parts[0] + "/a~1.jpg", default));
            }
            string pictures = Directory.CreateDirectory(Path.Combine(Root, "sites", "shop")).FullName;
            File.Copy(Path.Combine(Root, "some ~ folder", "photograph-with-a-long-name.jpg"), Path.Combine(pictures, "photograph ~ with a long name.jpg"));
            length = ShortName(Path.Combine(pictures, "photograph ~ with a long name.jpg"), buffer, (uint)buffer.Length);
            string shortened = new string(buffer, 0, (int)length).Split('\\')[^1];
            var sites = new DirectoryInfo(Path.Combine(Root, "sites"));
            var denied = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
                System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
            var access = sites.GetAccessControl();
            access.AddAccessRule(denied);
            sites.SetAccessControl(access);
            try
            {
                Assert.Throws<UnauthorizedAccessException>(() => sites.GetFiles());
                var hidden = new FolderImageSource(pictures);
                await using var item = await hidden.OpenAsync("photograph ~ with a long name.jpg", default);
                Assert.IsNotNull(item);
                if (shortened.StartsWith("PHOTOG~", StringComparison.OrdinalIgnoreCase))
                {
                    Assert.IsNull(await hidden.OpenAsync(shortened, default));
                }
            }
            finally
            {
                access.RemoveAccessRule(denied);
                sites.SetAccessControl(access);
            }
        }
    }

    private static async Task LinkDirectory(string link, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe")
            {
                ArgumentList = { "/d", "/c", "mklink", "/J", link, target },
                CreateNoWindow = true
            })!;
            await process.WaitForExitAsync();
            Assert.AreEqual(0, process.ExitCode);
        }
        else
        {
            Directory.CreateSymbolicLink(link, target);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint ShortName(string path, [Out] char[] buffer, uint size);

    [TestMethod]
    public async Task ResolvedRoots()
    {
        string actual = Directory.CreateDirectory(Path.Combine(Root, "original-directory")).FullName;
        string folder = Directory.CreateDirectory(Path.Combine(actual, "nested")).FullName;
        string alias = Path.Combine(Root, "alias");
        await LinkDirectory(alias, actual);
        await LinkDirectory(Path.Combine(actual, "inside"), folder);
        string outside = Directory.CreateDirectory(actual + "-other").FullName;
        await LinkDirectory(Path.Combine(actual, "outside"), outside);
        File.WriteAllText(Path.Combine(folder, "item"), "ok");
        File.WriteAllText(Path.Combine(outside, "item"), "no");
        var source = new FolderImageSource(alias);
        await using var item = await source.OpenAsync("inside/item", default);
        Assert.IsNotNull(item);
        Assert.AreEqual((int)'o', item.Content.ReadByte());
        Assert.IsNull(await source.OpenAsync("outside/item", default));
        if (OperatingSystem.IsWindows())
        {
            char[] buffer = new char[32768];
            uint length = ShortName(actual, buffer, (uint)buffer.Length);
            Assert.IsGreaterThan(0u, length);
            string shortened = new(buffer, 0, (int)length);
            await using var fromShortName = await new FolderImageSource(shortened).OpenAsync("nested/item", default);
            Assert.IsNotNull(fromShortName);
        }

        Directory.Delete(alias);
        Directory.Delete(Path.Combine(actual, "inside"));
        Directory.Delete(Path.Combine(actual, "outside"));
    }

    [TestMethod]
    public async Task RefusePipeWithoutWaitingForWriter()
    {
        if (OperatingSystem.IsLinux())
        {
            string path = Path.Combine(Root, "pipe");
            using var process = Process.Start(new ProcessStartInfo("mkfifo") { ArgumentList = { path } })!;
            await process.WaitForExitAsync();
            Assert.AreEqual(0, process.ExitCode);
            var source = new FolderImageSource(Root);
            Assert.IsNull(await Task.Run(async () => await source.OpenAsync("pipe", default))
                .WaitAsync(TimeSpan.FromSeconds(30)));
        }
    }

    [TestMethod]
    public async Task OldEntriesNeedNoHeaderRead()
    {
        using var cache = Create();
        await Put(cache, 1);
        _time.Now += _options.MinAge;
        using var held = File.Open(Path.Combine(CacheRoot, Key(1).Original, Key(1).Result),
            FileMode.Open, FileAccess.Read, FileShare.None);
        using var next = Create();
        await next.Ready;
        Assert.IsTrue(_errors.IsEmpty, string.Join(Environment.NewLine, _errors));
    }

    [TestMethod]
    public void Configuration()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:MaxSizeBytes"] = "40960",
            ["Cache:MinAge"] = "00:00:02",
            ["Cache:MaxAge"] = "01:00:00",
            ["Cache:Enabled"] = "false"
        }).Build().Get<ImageFormatterOptions>()!.Cache;
        Assert.AreEqual(40960L, config.MaxSizeBytes);
        Assert.AreEqual(TimeSpan.FromSeconds(2), config.MinAge);
        Assert.AreEqual(TimeSpan.FromHours(1), config.MaxAge);
        Assert.IsFalse(config.Enabled);
        config.MaxAge = TimeSpan.FromSeconds(1);
        Assert.Contains("Cache.MaxAge", Assert.ThrowsExactly<ArgumentException>(() => config.Snapshot()).Message);
        config.MaxSizeBytes = 0;
        Assert.Contains("Cache.MaxSizeBytes", Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => config.Snapshot()).Message);
        string file = Path.Combine(Root, "file");
        File.WriteAllText(file, "x");
        Assert.Contains("Cache.Folder", Assert.ThrowsExactly<ArgumentException>(() =>
            new DiskCache(new ImageCacheOptions { Folder = file }, "one", _time, _errors.Enqueue)).Message);
    }

    [TestMethod]
    public async Task IntegrityExpiryAndRemoval()
    {
        _options.MaxAge = TimeSpan.FromMinutes(2);
        var cache = Create();
        var other = CacheKey.Create(CacheKey.Hash("one"), "/b", "v1:1");
        await Put(cache, 1);
        await Put(cache, 2);
        await cache.StoreAsync(other, ImageFileFormat.Gif, new byte[] { 7 });
        Assert.AreEqual("1176F24FB8297D3A8B96EE092472607F6B1C7ECB22A9BBA8C4C6AE94E9F3C1CB", Key(1).Result);
        Assert.AreNotEqual(Key(1).Result, other.Result);
        Assert.IsNull(await cache.ReadAsync(CacheKey.Create(CacheKey.Hash("one"), "/a", "v2:1")));
        Assert.AreEqual(ImageFileFormat.Gif, (await cache.ReadAsync(other))!.Format);
        string first = Path.Combine(CacheRoot, Key(1).Original, Key(1).Result);
        File.Copy(first, Path.Combine(CacheRoot, Key(2).Original, Key(2).Result), true);
        Assert.IsNull(await cache.ReadAsync(Key(2)));
        byte[] bytes = File.ReadAllBytes(first);
        bytes[^1]++;
        File.WriteAllBytes(first, bytes);
        Assert.IsNull(await cache.ReadAsync(Key(1)));
        Assert.AreEqual(2, _errors.Count);
        await Put(cache, 1);
        await cache.RemoveAsync("/a");
        Assert.IsNull(await cache.ReadAsync(Key(1)));
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(first)));
        _time.Now += TimeSpan.FromMinutes(2);
        Assert.IsNotNull(await cache.ReadAsync(other));
        _time.Now += TimeSpan.FromSeconds(1);
        Assert.IsNull(await cache.ReadAsync(other));
        await Put(cache, 3);
        await cache.ClearAsync();
        Assert.AreEqual(0, Directory.GetDirectories(CacheRoot).Length);
    }

    [TestMethod]
    public async Task DiskBudgetAndRestart()
    {
        long unit = CacheVolume.AllocationUnit(Root);
        _options.MaxSizeBytes = 20 * unit;
        var cache = Create();
        for (int i = 0; i < 20; i++)
        {
            await Put(cache, i);
            _time.Now += TimeSpan.FromSeconds(1);
        }

        await Put(cache, 20);
        Assert.IsNull(await cache.ReadAsync(Key(20)));
        _time.Now += TimeSpan.FromMinutes(1);
        Assert.IsNotNull(await cache.ReadAsync(Key(0)));
        cache = Create();
        await Put(cache, 21);
        Assert.IsNotNull(await cache.ReadAsync(Key(21)));
        Assert.IsNotNull(await cache.ReadAsync(Key(0)));
        Assert.IsNull(await cache.ReadAsync(Key(1)));
        Assert.IsNull(await cache.ReadAsync(Key(2)));
        Assert.IsNotNull(await cache.ReadAsync(Key(3)));
        await cache.StoreAsync(Key(22), ImageFileFormat.Png, new byte[2 * unit]);
        Assert.IsNull(await cache.ReadAsync(Key(22)));
        Assert.IsTrue(_errors.IsEmpty);
    }

    [TestMethod]
    public async Task FreeSpaceAndRecovery()
    {
        long free = long.MaxValue;
        _options.MinFreeSpaceBytes = 100;
        var cache = new DiskCache(_options, "one", _time, _errors.Enqueue, () => free);
        await Put(cache, 1);
        _time.Now += _options.MinAge;
        free = 99;
        await Put(cache, 2);
        Assert.IsNull(await cache.ReadAsync(Key(1)));
        Assert.IsNull(await cache.ReadAsync(Key(2)));
        Assert.IsFalse(_errors.IsEmpty);
        _errors.Clear();
        Directory.Delete(Root, true);
        Assert.IsNull(await cache.ReadAsync(Key(1)));
        Assert.IsNull(await cache.ReadAsync(Key(2)));
        Assert.AreEqual(1, _errors.Count);
        free = long.MaxValue;
        _time.Timestamp += _options.RetryDelay.Ticks;
        await Put(cache, 3);
        Assert.IsNotNull(await cache.ReadAsync(Key(3)));
        int calls = 0;
        cache = new DiskCache(_options, "one", _time, _errors.Enqueue)
        {
            BeforePublish = _ =>
            {
                if (++calls == 1)
                {
                    throw new IOException("Full disk");
                }
            }
        };
        await Put(cache, 4);
        await Put(cache, 4);
        Assert.AreEqual(1, calls);
        Assert.IsNull(await cache.ReadAsync(Key(4)));
        _time.Timestamp += _options.RetryDelay.Ticks;
        await Put(cache, 4);
        Assert.IsNotNull(await cache.ReadAsync(Key(4)));
    }

    [TestMethod]
    public async Task ConcurrentOperations()
    {
        var first = Create();
        var second = Create();
        await Task.WhenAll(Enumerable.Range(0, 100).Select(async i =>
        {
            var cache = i % 2 == 0 ? first : second;
            if (i % 7 == 0)
            {
                await cache.RemoveAsync("/a");
            }
            else
            {
                await Put(cache, i % 3);
            }

            var result = await second.ReadAsync(Key(i % 3));
            if (result != null)
            {
                CollectionAssert.AreEqual(new byte[] { (byte)(i % 3) }, result.Bytes);
            }
        }));
        await Put(first, 9);
        Assert.IsNotNull(await second.ReadAsync(Key(9)), string.Join(Environment.NewLine, _errors.Take(3)));
        Assert.IsTrue(_errors.IsEmpty, string.Join(Environment.NewLine, _errors));
    }

    [TestMethod]
    public async Task BusyEntry()
    {
        using var cache = Create();
        await Put(cache, 1);
        string path = Directory.EnumerateFiles(CacheRoot, "*", SearchOption.AllDirectories)
            .Single(file => Path.GetFileName(file).Length == 64);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            await Put(cache, 1);
            await Put(cache, 2);
        }

        Assert.IsNotNull(await cache.ReadAsync(Key(1)));
        Assert.IsNotNull(await cache.ReadAsync(Key(2)));
        Assert.IsTrue(_errors.IsEmpty, string.Join(Environment.NewLine, _errors));
    }

    [TestMethod]
    public async Task KilledWriter()
    {
        const string variable = "IMAGEFORMATTER_CRASH_TEST";
        if (Environment.GetEnvironmentVariable(variable) is { } folder)
        {
            Directory.Delete(Root);
            _options.Folder = folder;
            var writer = new DiskCache(_options, "one", _time, _errors.Enqueue)
            {
                BeforePublish = stream =>
                {
                    stream.Flush();
                    Thread.Sleep(TimeSpan.FromMinutes(3));
                }
            };
            await Put(writer, 1);
            Assert.Fail("Writer was not stopped.");
        }

        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(StorageTests).Assembly.Location, "--filter", "FullyQualifiedName~StorageTests.KilledWriter",
                "--results-directory", Path.Combine(Root, "results") },
            Environment = { [variable] = Root },
            WorkingDirectory = Root,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var child = Process.Start(start)!;
        string pending = Path.Combine(CacheRoot, "pending.tmp");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            while (!child.HasExited && !(new FileInfo(pending) is { Exists: true, Length: > 0 }))
            {
                await Task.Delay(20, timeout.Token);
            }

            Assert.IsFalse(child.HasExited);
            Assert.IsFalse(File.Exists(Path.Combine(CacheRoot, Key(1).Original, Key(1).Result)));
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
            }

            await child.WaitForExitAsync();
        }

        var cache = Create();
        await cache.Ready;
        Assert.IsFalse(File.Exists(pending));
        Assert.IsNull(await cache.ReadAsync(Key(1)));
        await Put(cache, 1);
        Assert.IsNotNull(await cache.ReadAsync(Key(1)));
    }
}
