using System.Net;
using ImageFormatter.Signing;
using Microsoft.AspNetCore.TestHost;

namespace ImageFormatter.AspNetCore.Tests;

public sealed partial class ServerTests
{
    private const string Policy = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
    private static readonly byte[] Drawing = """
        <svg xmlns="http://www.w3.org/2000/svg" width="40" height="30" onload="alert(1)"><script>alert(2)</script><rect width="9" height="9"/></svg>
        """u8.ToArray();
    private static readonly byte[] Scan = [73, 73, 42, 0, .. Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7))];

    /// <summary>Behaves like a remote source: no seeking, small pieces, and each file has to be opened again.</summary>
    private sealed class Files : IImageSource
    {
        internal int Calls;
        internal int Open;
        internal long Read;
        internal bool KnowsLength = true;
        internal int LengthError;
        internal DateTimeOffset? Modified = DateTimeOffset.UnixEpoch;

        public ValueTask<ImageOriginal?> OpenAsync(string path, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            byte[]? content = path.ToUpperInvariant() switch
            {
                "LOGO.SVG" or "DEEP/LOGO.SVG" or "LOGO.SVG.HTML" or "LOGO" or "LOGO.SVG/X" => Drawing,
                "SCAN.TIFF" or "SCAN.BIN" => Scan,
                "PHOTO.SVG" => Photo,
                "EMPTY.SVG" => [],
                _ => null
            };
            if (content == null)
            {
                return ValueTask.FromResult<ImageOriginal?>(null);
            }
            Interlocked.Increment(ref Open);
            return ValueTask.FromResult<ImageOriginal?>(new(new Transfer(this, content), KnowsLength ? content.Length + LengthError : null, Modified));
        }

        private sealed class Transfer(Files owner, byte[] content) : MemoryStream(content)
        {
            private bool _closed;
            public override bool CanSeek => false;
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                int read = await base.ReadAsync(buffer[..Math.Min(buffer.Length, 5000)], cancellationToken);
                Interlocked.Add(ref owner.Read, read);
                return read;
            }

            protected override void Dispose(bool disposing)
            {
                if (!_closed)
                {
                    _closed = true;
                    Interlocked.Decrement(ref owner.Open);
                }
                base.Dispose(disposing);
            }
        }
    }

    private static void Listed(ImageFormatterOptions options)
    {
        options.PassThroughTypes[".svg"] = "image/svg+xml";
        options.PassThroughTypes[".tiff"] = "image/tiff";
        options.CacheControl = "public, max-age=60";
        options.MaxSourceBytes = 100;
    }

    private static string? PolicyOf(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Content-Security-Policy", out var values) ? string.Join('|', values) : null;

    [TestMethod]
    [DataRow("/remote/logo.svg", "image/svg+xml")]
    [DataRow("/remote/LOGO.SVG", "image/svg+xml")]
    [DataRow("/remote/deep/logo.svg", "image/svg+xml")]
    [DataRow("/remote/scan.tiff", "image/tiff")]
    [DataRow("/remote/empty.svg", "image/svg+xml")]
    [DataRow("/folder/logo.svg", "image/svg+xml")]
    [DataRow("/folder/scan.tiff", "image/tiff")]
    public async Task ListedFilesPassUnchangedWithAndWithoutParameters(string path, string type)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string media = folder.CreateSubdirectory("media").FullName;
            await File.WriteAllBytesAsync(Path.Combine(media, "logo.svg"), Drawing);
            await File.WriteAllBytesAsync(Path.Combine(media, "scan.tiff"), Scan);
            var files = new Files();
            using (var server = Server(o =>
            {
                Listed(o);
                o.Cache.Enabled = true;
                o.Cache.Folder = Path.Combine(folder.FullName, "cache");
                o.Cache.MinFreeSpaceBytes = 0;
            }, register: b => b.AddSource("/remote", files).AddFolder("/folder", media)))
            {
                using var client = server.GetTestClient();
                byte[] expected = path.Contains("scan", StringComparison.Ordinal) ? Scan
                    : path.Contains("empty", StringComparison.Ordinal) ? [] : Drawing;
                string? tag = null;
                foreach (string query in new[] { "", "?preset=small", "?width=20&height=9000&format=webp", "?enlarge=true", "?unknown=1" })
                {
                    using var response = await client.GetAsync(path + query);
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    CollectionAssert.AreEqual(expected, await response.Content.ReadAsByteArrayAsync());
                    tag ??= response.Headers.ETag!.Tag;

                    using var head = new HttpRequestMessage(HttpMethod.Head, path + query);
                    using var headers = await client.SendAsync(head);
                    Assert.AreEqual(HttpStatusCode.OK, headers.StatusCode);
                    Assert.IsEmpty(await headers.Content.ReadAsByteArrayAsync());

                    using var again = new HttpRequestMessage(HttpMethod.Get, path + query);
                    again.Headers.TryAddWithoutValidation("If-None-Match", $"\"other\", W/{tag}");
                    using var unchanged = await client.SendAsync(again);
                    Assert.AreEqual(HttpStatusCode.NotModified, unchanged.StatusCode);
                    Assert.IsEmpty(await unchanged.Content.ReadAsByteArrayAsync());

                    foreach (var answer in new[] { response, headers, unchanged })
                    {
                        Assert.AreEqual(tag, answer.Headers.ETag!.Tag);
                        Assert.AreEqual(Policy, PolicyOf(answer));
                        Assert.AreEqual("nosniff", answer.Headers.GetValues("X-Content-Type-Options").Single());
                        Assert.AreEqual("public, max-age=60", answer.Headers.CacheControl!.ToString());
                        if (answer != unchanged)
                        {
                            Assert.AreEqual(type, answer.Content.Headers.ContentType!.ToString());
                            Assert.AreEqual(expected.Length, answer.Content.Headers.ContentLength);
                        }
                    }
                }
            }
            Assert.AreEqual(0, files.Open);
            Assert.IsFalse(folder.GetFiles("*", SearchOption.AllDirectories).Any(f => f.Name.Length == 64));
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [TestMethod]
    [DataRow("svg", null, Policy)]
    [DataRow(".svg", "none", null)]
    [DataRow("SVG", "NONE", null)]
    [DataRow("svg", "script-src 'none'", "script-src 'none'")]
    [DataRow("svg", "Sandbox", "Sandbox")]
    public async Task SettingsFileListsTypesAndPolicy(string name, string? policy, string? expected)
    {
        string setting = policy == null ? "" : $",\"PassThroughContentSecurityPolicy\":\"{policy}\"";
        using var server = Server(json: $"{{\"ImageFormatter\":{{\"PassThroughTypes\":{{\"{name}\":\"image/svg+xml\"}}{setting}}}}}",
            register: b => b.AddSource("/remote", new Files()));
        using var client = server.GetTestClient();
        foreach (string query in new[] { "", "?width=20" })
        {
            using var response = await client.GetAsync("/remote/logo.svg" + query);
            Assert.AreEqual("image/svg+xml", response.Content.Headers.ContentType!.ToString());
            Assert.AreEqual(expected, PolicyOf(response));
        }
        using var bare = await client.GetAsync("/remote/logo");
        Assert.AreEqual(HttpStatusCode.NotFound, bare.StatusCode);
    }

    [TestMethod]
    [DataRow("/remote/logo.svg?width=bad", 400)]
    [DataRow("/remote/logo.svg?preset=secret", 400)]
    [DataRow("/remote/logo.svg?width=10&size=20", 400)]
    [DataRow("/remote/logo.svg?quality=5", 403)]
    [DataRow("/remote/logo.svg?width=20", 200)]
    [DataRow("/signed/logo.svg?width=20", 403)]
    [DataRow("/signed/logo.svg", 403)]
    [DataRow("/signed/logo.svg?width=bad", 403)]
    public async Task ListedFilesFollowTheRulesForRequests(string path, int status)
    {
        var files = new Files();
        using var server = Server(o =>
        {
            Listed(o);
            o.AllowedParameters &= ~ImageParameters.Quality;
            o.AddAlias(ImageParameters.Width, "size");
            o.SigningKeys = [Key];
            o.Signatures = path.StartsWith("/signed", StringComparison.Ordinal) ? SignatureMode.Always : SignatureMode.Off;
        }, register: b => b.AddSource("/remote", files).AddSource("/signed", files));
        using var client = server.GetTestClient();
        using var response = await client.GetAsync(path);
        Assert.AreEqual(status, (int)response.StatusCode);
        Assert.AreEqual(status == 200 ? 1 : 0, files.Calls);
        Assert.AreEqual(status == 200 ? Policy : null, PolicyOf(response));
        if (status != 200)
        {
            Assert.IsTrue(response.Headers.CacheControl!.NoStore);
            using var signed = await client.GetAsync(ImageUrlSigner.FromBase64(Key).Sign("/remote/logo.svg?width=20"));
            Assert.AreEqual(HttpStatusCode.OK, signed.StatusCode);
        }
    }

    [TestMethod]
    [DataRow(UnsupportedFilePolicy.NotFound, HttpStatusCode.NotFound)]
    [DataRow(UnsupportedFilePolicy.NextMiddleware, HttpStatusCode.Gone)]
    public async Task OtherExtensionsKeepFollowingTheirPolicy(UnsupportedFilePolicy policy, HttpStatusCode status)
    {
        var files = new Files();
        using var server = Server(o =>
        {
            Listed(o);
            o.UnsupportedFiles = policy;
        }, register: b => b.AddSource("/remote", files));
        using var client = server.GetTestClient();
        foreach (string name in new[] { "scan.bin", "logo.svg.html", "logo", "logo.svg/x", "absent.svg", "scan.bin?.svg", "logo.svg%01", "logo.svg.", "logo.svg::$DATA" })
        {
            foreach (string query in new[] { "", "width=20" })
            {
                using var response = await client.GetAsync($"/remote/{name}{(name.Contains('?') ? "&" : "?")}{query}");
                bool found = !name.StartsWith("absent", StringComparison.Ordinal) && !name.Contains('%') && !name.EndsWith('.') && !name.Contains(':');
                Assert.AreEqual(found ? status : HttpStatusCode.Gone, response.StatusCode, name + query);
                Assert.IsNull(PolicyOf(response));
            }
        }
        Assert.AreEqual(5 * 2 * 12, files.Read);
        Assert.AreEqual(0, files.Open);
        using var listed = await client.GetAsync("/remote/logo.svg?width=20");
        Assert.AreEqual(HttpStatusCode.OK, listed.StatusCode);
    }

    [TestMethod]
    public async Task MissingListedFileGetsThePlaceholder()
    {
        using var server = Server(o =>
        {
            Listed(o);
            o.Placeholder.Enabled = true;
        }, register: b => b.AddSource("/remote", new Files()));
        using var client = server.GetTestClient();
        using var response = await client.GetAsync("/remote/absent.svg?width=20&height=20");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual("image/png", response.Content.Headers.ContentType!.MediaType);
        Assert.IsNull(PolicyOf(response));
    }

    [TestMethod]
    public async Task SupportedImageUnderAListedExtensionIsProcessed()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var files = new Files();
            using (var server = Server(o =>
            {
                Listed(o);
                o.MaxSourceBytes = null;
                o.Cache.Enabled = true;
                o.Cache.Folder = folder.FullName;
                o.Cache.MinFreeSpaceBytes = 0;
            }, register: b => b.AddSource("/remote", files)))
            {
                using var client = server.GetTestClient();
                using var original = await client.GetAsync("/remote/photo.svg");
                Assert.AreEqual("image/jpeg", original.Content.Headers.ContentType!.MediaType);
                Assert.IsNull(PolicyOf(original));
                CollectionAssert.AreEqual(Photo, await original.Content.ReadAsByteArrayAsync());
                files.Calls = 0;
                async Task<byte[]> Small()
                {
                    using var response = await client.GetAsync("/remote/photo.svg?preset=small");
                    Assert.AreEqual("image/webp", response.Content.Headers.ContentType!.MediaType);
                    Assert.IsNull(PolicyOf(response));
                    return await response.Content.ReadAsByteArrayAsync();
                }
                byte[] small = await Small();
                Assert.AreEqual(2, files.Calls);
                for (int wait = 0; wait < 600 && !folder.EnumerateFiles("*", SearchOption.AllDirectories).Any(f => f.Name.Length == 64); wait++)
                {
                    await Task.Delay(50);
                }
                CollectionAssert.AreEqual(small, await Small());
                Assert.AreEqual(2, files.Calls);
            }
            Assert.AreEqual(0, files.Open);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [TestMethod]
    public async Task ListedFileWithoutLengthOrTimeHasNeitherHeader()
    {
        var files = new Files { KnowsLength = false, Modified = null };
        using var server = Server(Listed, register: b => b.AddSource("/remote", files));
        using var client = server.GetTestClient();
        using var response = await client.GetAsync("/remote/scan.tiff?width=20", HttpCompletionOption.ResponseHeadersRead);
        Assert.IsNull(response.Content.Headers.ContentLength);
        Assert.IsNull(response.Headers.ETag);
        CollectionAssert.AreEqual(Scan, await response.Content.ReadAsByteArrayAsync());
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(1)]
    [DataRow(-299_995)]
    public async Task WrongLengthNeverCompletesAListedFile(int difference)
    {
        var files = new Files { LengthError = difference };
        using var server = Server(Listed, register: b => b.AddSource("/remote", files));
        using var client = server.GetTestClient();
        if (Scan.Length + difference < 12)
        {
            using var refused = await client.GetAsync("/remote/scan.tiff?width=20");
            Assert.AreEqual(HttpStatusCode.InternalServerError, refused.StatusCode);
            Assert.IsNull(PolicyOf(refused));
            Assert.IsNull(refused.Headers.ETag);
        }
        else
        {
            await Assert.ThrowsAsync<Exception>(async () => await client.GetByteArrayAsync("/remote/scan.tiff?width=20"));
        }
        Assert.AreEqual(0, files.Open);
    }

    [TestMethod]
    public async Task SlowReceiverOfAListedFileHoldsNoSlot()
    {
        using var body = new PausedWrite();
        var files = new Files();
        using var server = Server(o =>
        {
            Listed(o);
            o.MaxSourceBytes = null;
            o.MaxParallelReads = 1;
            o.MaxParallelResizes = 1;
        }, register: b => b.AddSource("/remote", files), responseBody: body);
        using var client = server.GetTestClient();
        using var visitor = new CancellationTokenSource();
        using var slow = new HttpRequestMessage(HttpMethod.Get, "/remote/scan.tiff?width=20");
        slow.Headers.Add("Pause", "true");
        var pending = client.SendAsync(slow, visitor.Token);
        await body.Writing.Task.WaitAsync(TimeSpan.FromSeconds(30));

        using var image = await client.GetAsync("/remote/photo.svg?width=20").WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual(HttpStatusCode.OK, image.StatusCode);
        byte[][] copies = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => client.GetByteArrayAsync("/remote/scan.tiff?width=20")))
            .WaitAsync(TimeSpan.FromSeconds(60));
        Assert.IsTrue(copies.All(copy => copy.AsSpan().SequenceEqual(Scan)));

        await visitor.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
        Assert.IsTrue(await body.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30)));
        for (int wait = 0; wait < 600 && Volatile.Read(ref files.Open) != 0; wait++)
        {
            await Task.Delay(50);
        }
        Assert.AreEqual(0, files.Open);
    }

    [TestMethod]
    [DataRow("sandbox", "sandbox")]
    [DataRow("Default-SRC 'none';", "Default-SRC 'none';")]
    [DataRow("script-src 'none', style-src 'self'; frame-ancestors 'self'", "script-src 'none', style-src 'self'; frame-ancestors 'self'")]
    [DataRow(null, "default-src 'self'")]
    public async Task HostChoosesThePolicyForListedFiles(string? policy, string expected)
    {
        using var server = Server(o =>
        {
            Listed(o);
            o.PassThroughContentSecurityPolicy = policy;
        }, register: b => b.AddSource("/remote", new Files()));
        var context = await server.GetTestServer().SendAsync(request =>
        {
            request.Request.Method = "GET";
            request.Request.Path = "/remote/logo.svg";
            request.Response.Headers.ContentSecurityPolicy = "default-src 'self'";
        });
        Assert.AreEqual(200, context.Response.StatusCode);
        Assert.AreEqual(expected, context.Response.Headers.ContentSecurityPolicy.ToString());
    }

    [TestMethod]
    [DataRow("/remote/photo.jpg", 403, 0)]
    [DataRow("/remote/photo.jpg?unknown=1", 403, 0)]
    [DataRow("/remote/photo.jpg?width=", 403, 0)]
    [DataRow("/remote/missing.jpg", 403, 0)]
    [DataRow("/remote/scan.bin", 403, 0)]
    [DataRow("/remote/photo.svg", 403, 1)]
    [DataRow("/remote/logo.svg", 200, 1)]
    [DataRow("/remote/logo.svg?preset=small", 200, 1)]
    [DataRow("/remote/photo.svg?preset=small", 200, 2)]
    [DataRow("/remote/missing.svg", 410, 1)]
    [DataRow("/remote/scan.bin?width=20", 404, 1)]
    public async Task OriginalsCanBeKeptFromVisitors(string path, int status, int calls)
    {
        var files = new Files();
        using var server = Server(o =>
        {
            Listed(o);
            o.MaxSourceBytes = null;
            o.AllowOriginals = false;
        }, register: b => b.AddSource("/remote", files));
        using var client = server.GetTestClient();
        foreach (var method in new[] { HttpMethod.Head, HttpMethod.Get })
        {
            files.Calls = 0;
            using var request = new HttpRequestMessage(method, path);
            using var response = await client.SendAsync(request);
            Assert.AreEqual(status, (int)response.StatusCode);
            Assert.AreEqual(calls, files.Calls);
            if (status == 403)
            {
                Assert.IsTrue(response.Headers.CacheControl!.NoStore);
                Assert.IsNull(response.Headers.ETag);
            }
            if (method == HttpMethod.Get)
            {
                CollectionAssert.AreNotEqual(Photo, await response.Content.ReadAsByteArrayAsync());
            }
        }
        Assert.AreEqual(0, files.Open);
    }

    [TestMethod]
    [DataRow("/remote/missing.svg", "/remote/none.png", 410)]
    [DataRow("/remote/missing.svg?width=20", "/remote/none.png", 302)]
    [DataRow("/remote/missing.svg", "/remote/logo.svg", 302)]
    public async Task MissingFileIsNotRedirectedToARefusedImage(string path, string replacement, int status)
    {
        using var server = Server(o =>
        {
            Listed(o);
            o.AllowOriginals = false;
            o.MissingImagePath = replacement;
        }, register: b => b.AddSource("/remote", new Files()));
        using var client = server.GetTestClient();
        using var response = await client.GetAsync(path);
        Assert.AreEqual(status, (int)response.StatusCode);
    }

    [TestMethod]
    [DataRow(".svg", "SVG")]
    [DataRow("svg", ".svg")]
    public async Task CodeWinsFromAnExtensionInAnotherSpelling(string file, string code)
    {
        using var server = Server(o =>
        {
            Assert.AreEqual("image/x-file", o.PassThroughTypes[code]);
            o.PassThroughTypes[code] = "image/svg+xml";
        }, json: "{\"ImageFormatter\":{\"PassThroughTypes\":{\"" + file + "\":\"image/x-file\"}}}", register: b => b.AddSource("/remote", new Files()));
        using var client = server.GetTestClient();
        using var drawing = await client.GetAsync("/remote/logo.svg");
        Assert.AreEqual("image/svg+xml", drawing.Content.Headers.ContentType!.ToString());
    }

    [TestMethod]
    public async Task ASettingWithoutThePeriodReplacesOneOfTheFile()
    {
        using var server = Server(json: """
            {"ImageFormatter":{ "PassThroughTypes":{ "svg":"image/svg+xml", ".svg":"image/x-file" } }}
            """, register: b => b.AddSource("/remote", new Files()));
        using var client = server.GetTestClient();
        using var drawing = await client.GetAsync("/remote/logo.svg");
        Assert.AreEqual("image/svg+xml", drawing.Content.Headers.ContentType!.ToString());
    }

    [TestMethod]
    public async Task SettingsFileListsTypesAndCodeWins()
    {
        using var server = Server(o => o.PassThroughTypes[".TIFF"] = "image/x-code", json: """
            {"ImageFormatter":{ "PassThroughTypes":{ ".svg":"image/svg+xml; charset=utf-8", ".tiff":"image/x-file" },
              "PassThroughContentSecurityPolicy":"default-src 'none'" }}
            """, register: b => b.AddSource("/remote", new Files()));
        using var client = server.GetTestClient();
        using var drawing = await client.GetAsync("/remote/logo.svg?preset=small");
        Assert.AreEqual("image/svg+xml; charset=utf-8", drawing.Content.Headers.ContentType!.ToString());
        Assert.AreEqual("default-src 'none'", PolicyOf(drawing));
        using var scan = await client.GetAsync("/remote/scan.tiff");
        Assert.AreEqual("image/x-code", scan.Content.Headers.ContentType!.ToString());
    }
}
