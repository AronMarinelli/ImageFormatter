using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ImageFormatter.AspNetCore.Tests;

public sealed partial class ServerTests
{
    private const string Small = "?preset=small";

    /// <summary>A folder with originals, a cache, and servers that use both.</summary>
    private sealed class Site : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
        internal string Originals => _root.CreateSubdirectory("originals").FullName;
        internal string Cache => _root.CreateSubdirectory("cache").FullName;
        internal string[] Stored => [.. Directory.GetFiles(Cache, "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f).Length == 64)];
        public void Dispose() => _root.Delete(true);

        /// <summary>A visitor receives a new picture before it is stored.</summary>
        internal void AwaitStored(int count) =>
            Assert.IsTrue(SpinWait.SpinUntil(() => Stored.Length == count, TimeSpan.FromSeconds(30)));

        internal void Put(string name, byte[] content) => File.WriteAllBytes(Path.Combine(Originals, name), content);

        internal IHost Start(string? folder = null, Action<ImageFormatterOptions>? configure = null, Action<ImageFormatterBuilder>? register = null) =>
            Server(o =>
            {
                o.Cache.Enabled = true;
                o.Cache.Folder = Cache;
                o.Cache.MinFreeSpaceBytes = 0;
                configure?.Invoke(o);
            }, register: builder =>
            {
                builder.AddFolder("/disk", folder ?? Originals);
                register?.Invoke(builder);
            });
    }

    private static async Task<HttpResponseMessage> Conditional(HttpClient client, string path, EntityTagHeaderValue tag)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.IfNoneMatch.Add(tag);
        return await client.SendAsync(request);
    }

    private static readonly byte[] Other = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "orientation.jpg"));

    [TestMethod]
    public async Task ValidatorFollowsTheContentAndNotTheAddress()
    {
        using var site = new Site();
        site.Put("a.jpg", Photo);
        using var host = site.Start();
        using var client = host.GetTestClient();
        using var first = await client.GetAsync("/disk/a.jpg" + Small);
        var tag = first.Headers.ETag!;
        using var same = await Conditional(client, "/disk/a.jpg" + Small, tag);
        Assert.AreEqual(HttpStatusCode.NotModified, same.StatusCode);
        Assert.AreEqual(0, (await same.Content.ReadAsByteArrayAsync()).Length);

        var cache = host.Services.GetRequiredService<IImageCache>();
        site.AwaitStored(1);
        Assert.AreEqual(1, await cache.RemoveAsync("/DISK/a.jpg"));
        using var remade = await Conditional(client, "/disk/a.jpg" + Small, tag);
        Assert.AreEqual(HttpStatusCode.NotModified, remade.StatusCode);

        site.Put("a.jpg", Other);
        site.AwaitStored(1);
        Assert.AreEqual(1, await cache.ClearAsync());
        using var replaced = await Conditional(client, "/disk/a.jpg" + Small, tag);
        Assert.AreEqual(HttpStatusCode.OK, replaced.StatusCode);
        Assert.AreNotEqual(tag, replaced.Headers.ETag);

        File.Delete(Path.Combine(site.Originals, "a.jpg"));
        site.AwaitStored(1);
        Assert.AreEqual(1, await cache.RemoveAsync("/disk/a.jpg"));
        using var deleted = await Conditional(client, "/disk/a.jpg" + Small, tag);
        Assert.AreEqual(HttpStatusCode.Gone, deleted.StatusCode);
        Assert.AreEqual(0, await cache.RemoveAsync("/disk/a.jpg"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => cache.RemoveAsync("/elsewhere/a.jpg"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => cache.RemoveAsync("disk/a.jpg"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => cache.RemoveAsync("/disk/a.jpg" + Small));
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(() => cache.RemoveAsync(null!));
    }

    [TestMethod]
    public async Task AnotherFolderForAPrefixGivesItsOwnPictures()
    {
        using var site = new Site();
        site.Put("a.jpg", Photo);
        using var second = new Site();
        second.Put("a.jpg", Other);
        byte[][] pictures = new byte[2][];
        for (int i = 0; i < 2; i++)
        {
            using var host = site.Start(i == 0 ? site.Originals : second.Originals);
            using var client = host.GetTestClient();
            pictures[i] = await client.GetByteArrayAsync("/disk/a.jpg" + Small);
        }
        Assert.IsFalse(pictures[0].SequenceEqual(pictures[1]));
        Assert.HasCount(2, site.Stored);
        Assert.HasCount(1, Directory.GetDirectories(site.Cache));
    }

    [TestMethod]
    public async Task AnotherProfileLimitGivesItsOwnPictures()
    {
        using var site = new Site();
        site.Put("a.jpg", Photo);
        for (int i = 0; i < 2; i++)
        {
            using var host = site.Start(configure: o => o.MaxProfileBytes = i == 0 ? 1 : null);
            using var client = host.GetTestClient();
            await client.GetByteArrayAsync("/disk/a.jpg" + Small);
            site.AwaitStored(i + 1);
        }
    }

    [TestMethod]
    public async Task CutJpegFollowsTheOptionAndNotTheCache()
    {
        using var site = new Site();
        byte[] cut = Photo[..(Photo.Length / 2)];
        site.Put("cut.jpg", cut);
        site.Put("header.jpg", Photo[..100]);
        foreach (bool allowed in new[] { true, false })
        {
            using var host = site.Start(configure: o => o.AllowTruncatedJpeg = allowed);
            using var client = host.GetTestClient();
            using var small = await client.GetAsync("/disk/cut.jpg" + Small);
            Assert.AreEqual(allowed ? HttpStatusCode.OK : HttpStatusCode.UnprocessableEntity, small.StatusCode);
            using var whole = await client.GetAsync("/disk/cut.jpg?format=jpeg");
            Assert.AreEqual(small.StatusCode, whole.StatusCode);
            using var header = await client.GetAsync("/disk/header.jpg" + Small);
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, header.StatusCode);
            CollectionAssert.AreEqual(cut, await client.GetByteArrayAsync("/disk/cut.jpg"));
            if (allowed)
            {
                CollectionAssert.AreEqual(new byte[] { 255, 217 }, (await whole.Content.ReadAsByteArrayAsync())[^2..]);
                site.AwaitStored(2);
            }
        }
    }

    [TestMethod]
    public async Task SpellingsOfOneFileShareTheirResult()
    {
        using var site = new Site();
        site.Put("Photo.jpg", Photo);
        using (var host = site.Start())
        {
            using var client = host.GetTestClient();
            var expected = await client.GetByteArrayAsync("/disk/Photo.jpg" + Small);
            using var other = await client.GetAsync("/disk/pHOTO.jpg" + Small);
            Assert.AreEqual(OperatingSystem.IsLinux() ? HttpStatusCode.Gone : HttpStatusCode.OK, other.StatusCode);
            if (!OperatingSystem.IsLinux())
            {
                CollectionAssert.AreEqual(expected, await other.Content.ReadAsByteArrayAsync());
            }
        }
        Assert.HasCount(1, site.Stored);
    }

    [TestMethod]
    [DataRow("photo.jpg", true)]
    [DataRow("orientation.jpg", false)]
    public async Task OriginalInTheRightSizeIsPassedOnOnlyWithoutMetadata(string name, bool plain)
    {
        using var site = new Site();
        site.Put(name, plain ? Photo : Other);
        using (var host = site.Start())
        {
            using var client = host.GetTestClient();
            var bare = await client.GetByteArrayAsync("/disk/" + name);
            for (int i = 0; i < 2; i++)
            {
                var result = await client.GetByteArrayAsync("/disk/" + name + "?max-width=4000&format=jpeg");
                Assert.AreEqual(plain, bare.SequenceEqual(result));
                Assert.IsLessThan(0, result.AsSpan().IndexOf("Exif"u8));
            }
        }
        Assert.HasCount(1, site.Stored);
    }

    [TestMethod]
    [DataRow(1, "", true)]
    [DataRow(1, "&quality=75", false)]
    [DataRow(1, "&background=fff", false)]
    [DataRow(3, "", false)]
    public async Task JpegInTheRightSizeLosesItsMetadataWithoutBeingEncodedAgain(int orientation, string query, bool same)
    {
        using var site = new Site();
        byte[] exif = [255, 225, 0, 34, .. "Exif\0\0II*\0"u8, 8, 0, 0, 0, 1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, (byte)orientation, 0, 0, 0, 0, 0, 0, 0];
        site.Put("a.jpg", [255, 216, .. exif, .. Photo.AsSpan(2), 1, 2, 3]);
        using var host = site.Start();
        using var client = host.GetTestClient();
        for (int i = 0; i < 2; i++)
        {
            var result = await client.GetByteArrayAsync("/disk/a.jpg?max-width=4000" + query);
            Assert.AreEqual(same, Photo.SequenceEqual(result));
            Assert.IsLessThan(0, result.AsSpan().IndexOf("Exif"u8));
            site.AwaitStored(1);
        }
    }

    private sealed class LargestWrite : MemoryStream
    {
        internal int Size;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Size = Math.Max(Size, buffer.Length);
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LargePicturesAreSentInSlices(bool cached)
    {
        const string path = "/img/photo?width=2400&height=2400&enlarge=true&format=png";
        using var site = new Site();
        using var body = new LargestWrite();
        using var host = Server(o =>
        {
            o.Cache.Enabled = cached;
            o.Cache.Folder = site.Cache;
            o.Cache.MinFreeSpaceBytes = 0;
        }, responseBody: body);
        using var client = host.GetTestClient();
        var expected = await client.GetByteArrayAsync(path);
        // A result up to 256 KiB is not sent from its file.
        Assert.IsGreaterThan(262144, expected.Length);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Pause", "true");
        using var response = await client.SendAsync(request);
        if (cached && OperatingSystem.IsWindows())
        {
            // Before anything that needs much memory, because a garbage collection would also close the file.
            Assert.IsTrue(SpinWait.SpinUntil(() => IsClosed(site.Stored.Single()), TimeSpan.FromSeconds(30)));
        }
        Assert.IsTrue(expected.AsSpan().SequenceEqual(body.ToArray()));
        Assert.IsLessThanOrEqualTo(65536, body.Size);
    }

    private static bool IsClosed(string path)
    {
        try
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RemovalKeepsLaterVisitorsFromAResultInTheMaking(bool everything)
    {
        using var site = new Site();
        var source = new PausedSource();
        using var host = site.Start(register: b => b.AddSource("/slow", source));
        using var client = host.GetTestClient();
        var cache = host.Services.GetRequiredService<IImageCache>();
        var before = client.GetByteArrayAsync("/slow/a" + Small);
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await (everything ? cache.ClearAsync() : cache.RemoveAsync("/slow/a"));
        var after = client.GetByteArrayAsync("/slow/a" + Small);
        try
        {
            Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref source.Calls) == 2, TimeSpan.FromSeconds(30)));
        }
        finally
        {
            source.Resume.SetResult();
        }
        await Task.WhenAll(before, after);
    }

    [TestMethod]
    public async Task RemovalKeepsLaterVisitorsFromAJobThatStartedDuringIt()
    {
        using var site = new Site();
        var source = new PausedSource();
        using var host = site.Start(register: b => b.AddSource("/slow", source));
        using var client = host.GetTestClient();
        var cache = host.Services.GetRequiredService<IImageCache>();
        await cache.ClearAsync();
        Task<int> removal;
        Task<byte[]> during;
        string busy = Directory.GetFiles(site.Cache, "writer.lock", SearchOption.AllDirectories).Single();
        using (File.Open(busy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            removal = cache.RemoveAsync("/slow/a");
            during = client.GetByteArrayAsync("/slow/a" + Small);
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        try
        {
            await removal;
        }
        catch (IOException)
        {
            // On a slow machine the removal gives up before the lock is free. That ends it as well.
        }
        var after = client.GetByteArrayAsync("/slow/a" + Small);
        try
        {
            Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref source.Calls) == 2, TimeSpan.FromSeconds(30)));
        }
        finally
        {
            source.Resume.SetResult();
        }
        await Task.WhenAll(during, after);
    }

    private sealed class StubbornSource(bool leaves) : IImageSource
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<ImageOriginal?> OpenAsync(string path, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            if (leaves)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw new IOException("The connection was closed.");
            }
            await Resume.Task;
            return null;
        }
    }

    [TestMethod]
    public async Task StoppingWaitsNoLongerThanTheHostAllows()
    {
        var source = new StubbornSource(false);
        var host = Server(register: b =>
        {
            b.AddSource("/slow", source);
            b.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromMilliseconds(100));
        });
        using var client = host.GetTestClient();
        using var visitor = new CancellationTokenSource();
        var waiting = client.GetAsync("/slow/a?width=10", visitor.Token);
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await visitor.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => waiting);
        try
        {
            await Task.Run(host.Dispose).WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            source.Resume.SetResult();
        }
    }

    [TestMethod]
    [DataRow("/slow/a", false)]
    [DataRow("/slow/a?width=10", false)]
    [DataRow("/slow/a", true)]
    [DataRow("/slow/a?width=10", true)]
    public async Task RequestTimeoutGivesItsOwnResponse(string path, bool closes)
    {
        IImageSource source = closes ? new StubbornSource(true) : new PausedSource();
        using var host = new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRequestTimeouts(o => o.DefaultPolicy = new() { Timeout = TimeSpan.FromMilliseconds(100) });
                services.AddImageFormatter(o => o.Cache.Enabled = false).AddSource("/slow", source);
            })
            .Configure(app =>
            {
                app.UseRequestTimeouts();
                app.UseImageFormatter();
            })).Start();
        using var client = host.GetTestClient();
        using var response = await client.GetAsync(path);
        Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
    }

    [TestMethod]
    public async Task CodeAddsToEarlierCallsAndWinsFromTheSettingsFile()
    {
        using var site = new Site();
        site.Put("a.jpg", Photo);
        const string json = """
            {"ImageFormatter":{"CacheControl":"no-cache","MaxOutputWidth":50,"Folders":{"/DISK":"absent"},"ParameterAliases":{"W":"Height"},"ParameterNames":{"Height":"h"}}}
            """;
        using var host = Server(o =>
        {
            o.CacheControl = "private";
            o.AddAlias(ImageParameters.Width, "w");
            o.ReplaceName(ImageParameters.Height, "high");
        }, json: json, register: builder =>
        {
            builder.AddFolder("/disk", site.Originals);
            builder.Services.AddImageFormatter(o => o.MaxOutputHeight = 60);
            Assert.ThrowsExactly<InvalidOperationException>(() => builder.Services.AddImageFormatter(new Microsoft.Extensions.Configuration.ConfigurationManager()));
            Assert.ThrowsExactly<ArgumentNullException>(() => builder.Services.AddImageFormatter((Microsoft.Extensions.Configuration.IConfiguration)null!));
        });
        using var client = host.GetTestClient();
        using var response = await client.GetAsync("/disk/a.jpg?w=20&high=20");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl!.Private);
        using var wide = await client.GetAsync("/disk/a.jpg?w=51&high=20&enlarge=true");
        Assert.AreEqual(HttpStatusCode.BadRequest, wide.StatusCode);
        using var high = await client.GetAsync("/disk/a.jpg?w=20&high=61&enlarge=true");
        Assert.AreEqual(HttpStatusCode.BadRequest, high.StatusCode);
    }

    [TestMethod]
    public async Task CodeWinsFromAnotherSpellingInTheSettingsFile()
    {
        const string json = """
            {"ImageFormatter":{"ParameterAliases":{"big-w":"Height","H":"Width","other":"Fit"},"ParameterNames":{"Quality":"tall"}}}
            """;
        using var host = Server(o =>
        {
            o.AddAlias(ImageParameters.Width, "BigW");
            o.AddAlias(ImageParameters.Height, "Tall");
            o.ReplaceName(ImageParameters.Background, "h");
        }, json: json);
        using var direct = Server(o =>
        {
            o.ParameterAliases["BigW"] = ImageParameters.Width;
            o.ParameterAliases["Tall"] = ImageParameters.Height;
            o.ParameterNames[ImageParameters.Background] = "h";
        }, json: json);
        foreach (var server in new[] { host, direct })
        {
            using var client = server.GetTestClient();
            using var response = await client.GetAsync("/img/a?big-w=20&tall=10&h=fff&other=contain&format=png&quality=50");
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var png = await response.Content.ReadAsByteArrayAsync();
            Assert.AreEqual(20, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)));
            Assert.AreEqual(10, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
        }

        Assert.Throws<Exception>(() => Server(o =>
        {
            o.AddAlias(ImageParameters.Width, "big-w");
            o.AddAlias(ImageParameters.Height, "bigw");
        }, json: json));
    }

    [TestMethod]
    public void SetupMistakesNameTheirCause()
    {
        var twice = Assert.ThrowsExactly<InvalidOperationException>(() => Server(register: b => b.AddSource("/IMG", new Source())));
        Assert.Contains("/IMG", twice.Message);
        var absent = Assert.ThrowsExactly<InvalidOperationException>(() => Server(register: b => b.AddFolder("/x", "no-such-folder")));
        Assert.Contains("no-such-folder", absent.Message);
        Assert.Contains("/x", absent.Message);
        Assert.ThrowsExactly<ArgumentNullException>(() => Server(register: b => b.AddSource("/x", (IImageSource)null!)));
        Assert.ThrowsExactly<ArgumentNullException>(() => Server(register: b => b.AddSource("/x", (Func<IServiceProvider, IImageSource>)null!)));
        var forgotten = Assert.ThrowsExactly<InvalidOperationException>(() => new HostBuilder().ConfigureWebHost(web =>
            web.UseTestServer().Configure(app => app.UseImageFormatter())).Start());
        Assert.Contains("AddImageFormatter", forgotten.Message);
    }

    [TestMethod]
    public async Task LogNamesTheImage()
    {
        using var capture = new Messages();
        using var host = Server(register: b => b.Services.AddLogging(logging => logging.AddProvider(capture)));
        using var client = host.GetTestClient();
        using var damaged = await client.GetAsync("/img/bad?width=10");
        using var failed = await client.GetAsync("/img/throws?width=10");
        Assert.IsTrue(capture.All.Any(m => m.Contains("/img/bad is damaged", StringComparison.Ordinal)));
        Assert.IsTrue(capture.All.Any(m => m.Contains("failed for /img/throws", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow("/img/bad?width=10", "damaged")]
    [DataRow("/img/x?width=1000&enlarge=true&format=webp", "memory")]
    [DataRow("/img/x?width=10", "limit")]
    public async Task RefusalNamesTheProblem(string path, string expected)
    {
        using var capture = new Messages();
        using var server = Server(o =>
        {
            o.MaxWorkingBytes = 1 << 20;
            o.MaxSourcePixels = expected == "limit" ? 1000 : null;
        }, register: b => b.Services.AddLogging(logging => logging.AddProvider(capture)));
        using var client = server.GetTestClient();
        for (int i = 0; i < 2; i++)
        {
            using var response = await client.GetAsync(path);
            Assert.AreEqual(422, (int)response.StatusCode);
            Assert.Contains(expected, await response.Content.ReadAsStringAsync());
        }
        string[] logged = [.. capture.All.Where(m => m.StartsWith("/img/", StringComparison.Ordinal))];
        CollectionAssert.AreEqual(expected switch
        {
            "damaged" => ["/img/bad is damaged"],
            "memory" => ["/img/x needs more working memory than MaxWorkingBytes or .NET allows"],
            _ => Array.Empty<string>()
        }, logged);
    }

    [TestMethod]
    [DataRow("/img/bad", "/img/bad is damaged")]
    [DataRow("/img/x", "/img/x needs more working memory than MaxWorkingBytes or .NET allows")]
    [DataRow("/img/x", "/img/x exceeds a limit, so the original is sent")]
    public async Task OriginalReplacesAFailedImageWhenAllowed(string path, string expected)
    {
        using var capture = new Messages();
        using var server = Server(o =>
        {
            o.FailedImages = FailedImagePolicy.Original;
            o.CacheControl = "public, max-age=60";
            o.MaxWorkingBytes = 1 << 20;
            o.MaxSourcePixels = expected.Contains("limit", StringComparison.Ordinal) ? 1000 : null;
        }, register: b => b.Services.AddLogging(logging => logging.AddProvider(capture)));
        using var client = server.GetTestClient();
        using var original = await client.GetAsync(path);
        byte[] content = await original.Content.ReadAsByteArrayAsync();
        string query = path + "?width=1000&enlarge=true&format=webp";
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
        {
            using var request = new HttpRequestMessage(method, query);
            using var response = await client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(original.Content.Headers.ContentType, response.Content.Headers.ContentType);
            Assert.AreEqual(content.Length, response.Content.Headers.ContentLength);
            Assert.AreEqual(original.Headers.ETag, response.Headers.ETag);
            Assert.AreEqual("no-cache", response.Headers.CacheControl!.ToString());
            CollectionAssert.AreEqual(method == HttpMethod.Get ? content : [], await response.Content.ReadAsByteArrayAsync());
        }
        Assert.AreEqual("public, max-age=60", original.Headers.CacheControl!.ToString());
        CollectionAssert.AreEqual(new[] { expected }, capture.All.Where(m => m.StartsWith("/img/", StringComparison.Ordinal)).ToArray());

        using var invalid = await client.GetAsync(path + "?width=bad");
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var missing = await client.GetAsync("/img/missing?width=10");
        Assert.AreEqual(HttpStatusCode.Gone, missing.StatusCode);
        using var failed = await client.GetAsync("/img/throws?width=10");
        Assert.AreEqual(HttpStatusCode.InternalServerError, failed.StatusCode);
    }

    [TestMethod]
    [DataRow(null, "no-cache")]
    [DataRow("no-store", "no-store,no-cache")]
    [DataRow("private, max-age=60", "no-cache,private")]
    [DataRow("private, no-store", "no-store,no-cache,private")]
    public async Task OriginalInPlaceOfAFailedImageKeepsTheRulesForStoring(string? host, string expected)
    {
        using var server = Server(o =>
        {
            o.FailedImages = FailedImagePolicy.Original;
            o.CacheControl = host;
        });
        using var client = server.GetTestClient();
        using var response = await client.GetAsync("/img/bad?width=10");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var sent = string.Join(',', response.Headers.GetValues("Cache-Control")).Split(',', StringSplitOptions.TrimEntries);
        CollectionAssert.AreEquivalent(expected.Split(','), sent);
    }

    [TestMethod]
    [DataRow(FailedImagePolicy.Error, 422)]
    [DataRow(FailedImagePolicy.Original, 200)]
    public async Task OriginalTooLargeForAPresetWithoutASizeCountsAsFailed(FailedImagePolicy policy, int status)
    {
        using var server = Server(o =>
        {
            o.FailedImages = policy;
            o.MaxOutputWidth = 10;
            o.Presets["webp"] = new() { Format = ImageFileFormat.WebP };
        });
        using var client = server.GetTestClient();
        using var response = await client.GetAsync("/img/x?preset=webp");
        Assert.AreEqual(status, (int)response.StatusCode);
        if (status == 200)
        {
            CollectionAssert.AreEqual(Photo, await response.Content.ReadAsByteArrayAsync());
        }
        else
        {
            Assert.Contains("dimensions", await response.Content.ReadAsStringAsync());
        }
        using var asked = await client.GetAsync("/img/x?width=11");
        Assert.AreEqual(HttpStatusCode.BadRequest, asked.StatusCode);
    }

    [TestMethod]
    public async Task PlaceholderWithoutEnoughMemoryLeavesTheRequestToTheHost()
    {
        using var capture = new Messages();
        using var server = Server(o =>
        {
            o.Placeholder.Enabled = true;
            o.MaxWorkingBytes = 1 << 20;
        }, register: b => b.Services.AddLogging(logging => logging.AddProvider(capture)));
        using var client = server.GetTestClient();
        foreach (var format in Enum.GetValues<ImageFileFormat>())
        {
            using var large = await client.GetAsync("/img/missing?width=4096&height=4096&format=" + format);
            Assert.AreEqual(HttpStatusCode.Gone, large.StatusCode);
        }
        Assert.AreEqual("The placeholder needs more working memory than MaxWorkingBytes or .NET allows",
            capture.All.Single(m => m.Contains("memory", StringComparison.Ordinal)));
        using var small = await client.GetAsync("/img/missing?width=40&height=40");
        Assert.AreEqual(HttpStatusCode.NotFound, small.StatusCode);
        Assert.AreEqual("image/png", small.Content.Headers.ContentType!.ToString());
    }

    private sealed class Messages : ILogger, ILoggerProvider
    {
        internal readonly System.Collections.Concurrent.ConcurrentQueue<string> All = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Dispose() { }
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => All.Enqueue(formatter(state, exception));
    }
}
