using System.Net;
using System.Text;
using ImageFormatter.Signing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace ImageFormatter.AspNetCore.Tests;

[TestClass]
public sealed partial class ServerTests
{
    private static readonly byte[] Photo = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "dawn.jpg"));
    private static readonly string Key = Convert.ToBase64String(new byte[32]);

    private sealed class Source : IImageSource
    {
        internal int Calls;
        internal string? Path;
        internal DateTimeOffset? Modified = DateTimeOffset.UnixEpoch;

        public ValueTask<ImageOriginal?> OpenAsync(string path, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Path = path;
            byte[]? bytes = path switch
            {
                "missing" or "fallback" => null,
                "bad" => [255, 216, 1],
                "unknown" => [1, 2, 3],
                "throws" => throw new InvalidOperationException("Origin failed"),
                _ => Photo
            };
            return ValueTask.FromResult(bytes == null ? null : new ImageOriginal(new MemoryStream(bytes), path == "stream" ? null : bytes.Length, Modified));
        }
    }

    private static IHost Server(Action<ImageFormatterOptions>? configure = null, Source? source = null,
        string json = "{}", Action<ImageFormatterBuilder>? register = null, PausedSource? paused = null,
        Stream? responseBody = null, bool useDefaults = true)
    {
        return new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureAppConfiguration(config => config.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))))
            .ConfigureServices(services =>
            {
                var builder = services.AddImageFormatter(o =>
                {
                    if (useDefaults)
                    {
                        o.Cache.Enabled = false;
                        o.Presets["small"] = new() { Width = 32, Height = 32, Format = ImageFileFormat.WebP };
                    }
                    configure?.Invoke(o);
                }).AddSource("/img", _ => source ?? new Source());
                register?.Invoke(builder);
            })
            .Configure(app =>
            {
                app.UsePathBase("/base");
                if (responseBody != null)
                {
                    app.Use((context, next) =>
                    {
                        if (context.Request.Headers.ContainsKey("Pause"))
                        {
                            context.Response.Body = responseBody;
                        }
                        return next(context);
                    });
                }
                if (paused != null)
                {
                    app.Use((context, next) =>
                    {
                        var pending = next(context);
                        if (Interlocked.Increment(ref paused.Requests) == 50)
                        {
                            paused.Arrived.TrySetResult();
                        }
                        return pending;
                    });
                }
                app.UseImageFormatter();
                app.Run(context =>
                {
                    context.Response.StatusCode = 410;
                    return Task.CompletedTask;
                });
            })).Start();
    }

    [TestMethod]
    [DataRow("MaxSourceBytes", "\"unlimited\"")]
    [DataRow("MaxSourcePixels", "\"unlimited\"")]
    [DataRow("MaxWorkingBytes", "\"unlimited\"")]
    [DataRow("MaxTotalWorkingBytes", "\"unlimited\"")]
    [DataRow("MaxJpegScans", "\"unlimited\"")]
    [DataRow("MaxAnimationFrames", "\"unlimited\"")]
    [DataRow("MaxAnimationPixels", "\"unlimited\"")]
    [DataRow("MaxProfileBytes", "\"unlimited\"")]
    [DataRow("MaxParallelReads", "\"unlimited\"")]
    [DataRow("MaxParallelResizes", "\"unlimited\"")]
    [DataRow("MaxOutputWidth", "\"unlimited\"")]
    [DataRow("MaxOutputHeight", "\"unlimited\"")]
    [DataRow("Cache", "{\"MaxPendingWrites\":\"unlimited\"}")]
    public void UnlimitedDisablesLimit(string name, string value)
    {
        using var server = Server(json: "{\"ImageFormatter\":{\"" + name + "\":" + value + "}}");
        var options = server.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ImageFormatterOptions>>().Value;
        long? limit = name switch
        {
            "MaxSourceBytes" => options.MaxSourceBytes,
            "MaxSourcePixels" => options.MaxSourcePixels,
            "MaxWorkingBytes" => options.MaxWorkingBytes,
            "MaxTotalWorkingBytes" => options.MaxTotalWorkingBytes,
            "MaxJpegScans" => options.MaxJpegScans,
            "MaxAnimationFrames" => options.MaxAnimationFrames,
            "MaxAnimationPixels" => options.MaxAnimationPixels,
            "MaxProfileBytes" => options.MaxProfileBytes,
            "MaxParallelReads" => options.MaxParallelReads,
            "MaxParallelResizes" => options.MaxParallelResizes,
            "MaxOutputWidth" => options.MaxOutputWidth,
            "Cache" => options.Cache.MaxPendingWrites,
            _ => options.MaxOutputHeight
        };
        Assert.IsNull(limit);
    }

    [TestMethod]
    public async Task CachedResponseBypassesOriginal()
    {
        var source = new Source();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var server = Server(o =>
            {
                o.Cache.Enabled = true;
                o.Cache.Folder = directory.FullName;
                o.Cache.MinFreeSpaceBytes = 0;
                o.AddAlias(ImageParameters.Preset, "choice");
            }, source);
            using var client = server.GetTestClient();
            var first = await client.GetByteArrayAsync("/img/photo?preset=small");
            var second = await client.GetByteArrayAsync("/IMG/photo?choice=small");
            CollectionAssert.AreEqual(first, second);
            Assert.AreEqual(1, source.Calls);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    public async Task ConfiguredFolderAndRotatedKeys()
    {
        var config = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes($$$"""
            {"Images":{
                "Cache":{"Enabled":false},
                "Folders":{"/disk":"."},
                "Signatures":"Always",
                "SigningKeys":["{{{Convert.ToBase64String(Enumerable.Repeat((byte)1, 64).ToArray())}}}","{{{Key}}}"],
                "Presets":{"tiny":{"Width":20,"Format":"WebP"}}
            }}
            """))).Build();
        using var host = new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .UseContentRoot(AppContext.BaseDirectory)
            .ConfigureServices(s => s.AddImageFormatter(config.GetSection("Images")))
            .Configure(app => app.UseImageFormatter())).Start();
        using var client = host.GetTestClient();
        using var response = await client.GetAsync(ImageUrlSigner.FromBase64(Key).Sign("/disk/dawn.jpg?preset=tiny"));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("image/webp", response.Content.Headers.ContentType!.MediaType);
    }

    [TestMethod]
    public async Task FiftyConcurrentVisitors()
    {
        var source = new PausedSource();
        using var server = Server(register: b => b.AddSource("/pause", source), paused: source);
        using var client = server.GetTestClient();
        using var visitor = new CancellationTokenSource();
        var first = client.GetAsync("/pause/a?preset=small", visitor.Token);
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var followers = Enumerable.Range(0, 49).Select(_ => client.GetByteArrayAsync("/pause/a?preset=small")).ToArray();
        await source.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await visitor.CancelAsync();
        source.Resume.SetResult();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);
        var pictures = await Task.WhenAll(followers);
        Assert.IsTrue(pictures.All(bytes => bytes.SequenceEqual(pictures[0])));
        Assert.AreEqual(1, source.Calls);
    }

    private sealed class PausedSource : IImageSource
    {
        internal int Calls;
        internal int Requests;
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<ImageOriginal?> OpenAsync(string path, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Started.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken);
            return new(new MemoryStream(Photo));
        }
    }

    [TestMethod]
    [DataRow("/img/x.png", 200, "image/jpeg")]
    [DataRow("/img/x?preset=small", 200, "image/webp")]
    [DataRow("/img/x?preset=small&background=f5f5f5", 200, "image/webp")]
    [DataRow("/img/x?WIDTH=400&height=300&format=webp", 200, "image/webp")]
    [DataRow("/img/x?width=900", 200, "image/jpeg")]
    [DataRow("/img/x?width=bad", 400, "text/plain")]
    [DataRow("/img/x?preset=secret", 400, "text/plain")]
    [DataRow("/img/x?width=9000&enlarge=true", 400, "text/plain")]
    [DataRow("/img/x?quality=5", 403, "text/plain")]
    [DataRow("/img/bad?width=10", 422, "text/plain")]
    [DataRow("/img/unknown", 404, "text/plain")]
    [DataRow("/img/missing", 410, null)]
    [DataRow("/img2/x", 410, null)]
    public async Task Requests(string path, int status, string? type)
    {
        using var server = Server(o =>
        {
            o.AllowedParameters &= ~ImageParameters.Quality;
            o.CacheControl = "public, max-age=60";
        });
        using var client = server.GetTestClient();
        using var response = await client.GetAsync(path);
        Assert.AreEqual(status, (int)response.StatusCode);
        Assert.AreEqual(type, response.Content.Headers.ContentType?.MediaType);
        if (type == null)
        {
            return;
        }
        byte[] body = await response.Content.ReadAsByteArrayAsync();
        Assert.AreEqual(body.LongLength, response.Content.Headers.ContentLength);
        Assert.AreEqual("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.AreEqual(status != 200, response.Headers.CacheControl!.NoStore);
        if (type == "image/jpeg")
        {
            CollectionAssert.AreEqual(Photo, body);
        }
        if (type == "image/webp")
        {
            Assert.IsTrue(body.AsSpan().StartsWith("RIFF"u8));
        }
        Assert.DoesNotContain("secret", Encoding.UTF8.GetString(body));
        using var head = new HttpRequestMessage(HttpMethod.Head, path);
        using var headers = await client.SendAsync(head);
        Assert.AreEqual(response.StatusCode, headers.StatusCode);
        Assert.AreEqual(response.Content.Headers.ContentLength, headers.Content.Headers.ContentLength);
        Assert.AreEqual(response.Headers.ETag, headers.Headers.ETag);
        Assert.IsEmpty(await headers.Content.ReadAsByteArrayAsync());
    }

    [TestMethod]
    public async Task RoutingAndValidators()
    {
        var source = new Source();
        using var server = Server(register: b => b.AddSource("/img/nested", source));
        using var client = server.GetTestClient();
        const string url = "/base/IMG/Nested/a%2520b.jpg";
        using var response = await client.GetAsync(url);
        Assert.AreEqual("a%20b.jpg", source.Path);
        client.DefaultRequestHeaders.TryAddWithoutValidation("If-None-Match", $"\"other\", W/{response.Headers.ETag}");
        using var conditional = await client.GetAsync(url);
        Assert.AreEqual(HttpStatusCode.NotModified, conditional.StatusCode);
        Assert.AreEqual(response.Headers.ETag, conditional.Headers.ETag);
        source.Modified = DateTimeOffset.UnixEpoch.AddTicks(1);
        using var changed = await client.GetAsync(url);
        Assert.AreEqual(HttpStatusCode.OK, changed.StatusCode);
        source.Modified = null;
        using var unknown = await client.GetAsync(url);
        Assert.IsNull(unknown.Headers.ETag);
        using var post = await client.PostAsync(url, null);
        Assert.AreEqual(HttpStatusCode.Gone, post.StatusCode);
    }

    [TestMethod]
    [DataRow(SignatureMode.Always)]
    [DataRow(SignatureMode.ExceptBarePreset)]
    public async Task SignedRedirect(SignatureMode mode)
    {
        var source = new Source();
        using var server = Server(o =>
        {
            o.Signatures = mode;
            o.SigningKeys = [Key];
            o.MissingImagePath = "/img/fallback";
            o.Placeholder.Enabled = true;
        }, source);
        using var client = server.GetTestClient();
        var signer = ImageUrlSigner.FromBase64(Key);
        const string url = "/base/img/missing?preset=small";
        using var invalid = await client.GetAsync(url + "&x=1");
        Assert.AreEqual(HttpStatusCode.Forbidden, invalid.StatusCode);
        Assert.AreEqual(0, source.Calls);
        using var redirect = await client.GetAsync(mode == SignatureMode.Always ? signer.Sign(url) : url);
        Assert.AreEqual(HttpStatusCode.Found, redirect.StatusCode);
        Assert.IsTrue(redirect.Headers.CacheControl!.NoStore);
        string target = redirect.Headers.Location!.OriginalString;
        Assert.IsTrue(signer.Verify(target));
        using var fallback = await client.GetAsync(target);
        Assert.AreEqual(HttpStatusCode.NotFound, fallback.StatusCode);
        Assert.AreEqual("image/webp", fallback.Content.Headers.ContentType!.MediaType);
    }

    [TestMethod]
    [DataRow(SignatureMode.Off)]
    [DataRow(SignatureMode.ExceptBarePreset)]
    public async Task RedirectStaysOnTheHost(SignatureMode mode)
    {
        using var server = Server(o =>
        {
            o.MissingImagePath = "/img/fallback";
            o.Signatures = mode;
            o.SigningKeys = [Key];
        });
        async Task<HttpContext> Get(string value) => await server.GetTestServer().SendAsync(context =>
        {
            context.Request.Method = "GET";
            context.Request.PathBase = value;
            context.Request.Path = "/img/missing";
            context.Request.QueryString = new("?preset=small");
        });
        var refused = await Get("//other.example");
        Assert.AreEqual(400, refused.Response.StatusCode);
        Assert.AreEqual(0, refused.Response.Headers.Location.Count);
        var local = await Get("/site");
        Assert.AreEqual(302, local.Response.StatusCode);
        Assert.StartsWith("/site/img/fallback?preset=small", local.Response.Headers.Location.ToString());
        var escaped = await Get("/\\other.example");
        Assert.AreEqual(mode == SignatureMode.Off ? "/%5Cother.example/img/fallback?preset=small" : "",
            escaped.Response.Headers.Location.ToString());
    }

    [TestMethod]
    [DataRow("", "png")]
    [DataRow("&format=gif", "gif")]
    [DataRow("&format=jpg", "jpeg")]
    [DataRow("&format=webp", "webp")]
    public async Task Field(string format, string media)
    {
        using var server = Server(o => o.Placeholder.Enabled = true);
        using var client = server.GetTestClient();
        using var response = await client.GetAsync("/img/missing?width=37&height=23&background=369" + format);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual("image/" + media, response.Content.Headers.ContentType!.MediaType);
        Assert.IsTrue(response.Headers.CacheControl!.NoStore);
        Assert.IsGreaterThan(20, (await response.Content.ReadAsByteArrayAsync()).Length);
    }

    [TestMethod]
    [DataRow("\"AllowedParameters\":\"Preset, 2\"")]
    [DataRow("\"AllowedParameters\":null")]
    [DataRow("\"ParameterAliases\":[\"Width\"]")]
    [DataRow("\"ParameterAliases\":{\"w\":\"Wrong\"}")]
    [DataRow("\"ParameterNames\":{\"42\":\"size\"}")]
    [DataRow("\"ParameterNames\":{\"Width\":\"height\"}")]
    [DataRow("\"MaxParallelReads\":0")]
    [DataRow("\"MaxParallelResizes\":0")]
    [DataRow("\"Cache\":{\"MaxPendingWrites\":0}")]
    [DataRow("\"UnsupportedFiles\":\"PassThrough\"")]
    [DataRow("\"MaxJpegScans\":0")]
    [DataRow("\"MaxWorkingBytes\":0")]
    [DataRow("\"MaxTotalWorkingBytes\":0")]
    [DataRow("\"MaxAnimationFrames\":0")]
    [DataRow("\"MaxAnimationPixels\":0")]
    [DataRow("\"MaxProfileBytes\":0")]
    [DataRow("\"Effort\":\"Best\"")]
    [DataRow("\"Effort\":0")]
    [DataRow("\"GifDithering\":\"no\"")]
    [DataRow("\"GifAlphaThreshold\":0")]
    [DataRow("\"GifAlphaThreshold\":256")]
    [DataRow("\"MaxSourcePixels\":-1")]
    [DataRow("\"MaxSourceBytes\":0")]
    [DataRow("\"Placeholder\":{\"Text\":\"🐠\"}")]
    [DataRow("\"Placeholder\":{\"TextColor\":\"invalid\"}")]
    [DataRow("\"MissingImagePath\":\"//invalid\"")]
    [DataRow("\"SigningKeys\":[\"secret\"]")]
    [DataRow("\"Signatures\":\"Always\"")]
    [DataRow("\"Folders\":{\"/img/\":\".\"}")]
    [DataRow("\"Cache\":{\"RetryDelay\":\"30\"}")]
    [DataRow("\"Folders\":{\"/folder\":\"non-existent-folder\"}")]
    [DataRow("\"CacheControl\":\"bad\\r\\nvalue\"")]
    [DataRow("\"PassThroughTypes\":{\"tar.gz\":\"application/gzip\"}")]
    [DataRow("\"PassThroughTypes\":{\"\":\"image/svg+xml\"}")]
    [DataRow("\"PassThroughTypes\":{\".\":\"image/svg+xml\"}")]
    [DataRow("\"PassThroughTypes\":{\".tar.gz\":\"application/gzip\"}")]
    [DataRow("\"PassThroughTypes\":{\".svg/a\":\"image/svg+xml\"}")]
    [DataRow("\"PassThroughTypes\":{\".svg \":\"image/svg+xml\"}")]
    [DataRow("\"PassThroughTypes\":{\".svg\":\"svg\"}")]
    [DataRow("\"PassThroughTypes\":{\".svg\":\"image/*\"}")]
    [DataRow("\"PassThroughTypes\":{\".svg\":\"image/svg+xml\\r\\nX: y\"}")]
    [DataRow("\"PassThroughTypes\":{\".svg\":null}")]
    [DataRow("\"PassThroughTypes\":[\".svg\"]")]
    [DataRow("\"PassThroughContentSecurityPolicy\":\"sandbox\\r\\nX: y\"")]
    [DataRow("\"PassThroughContentSecurityPolicy\":\"\"")]
    [DataRow("\"PassThroughContentSecurityPolicy\":\"unlimited\"")]
    [DataRow("\"PassThroughContentSecurityPolicy\":\" ; off;\"")]
    [DataRow("\"PassThroughContentSecurityPolicy\":\" ; ;\"")]
    [DataRow("\"PassThroughContentSecurityPolicy\":\"no policy\"")]
    [DataRow("\"PassThroughContentSecurityPolicy\":\"default_src 'none'\"")]
    [DataRow("\"PassThroughContentSecurityPolicy\":\"default-src: 'none'\"")]
    [DataRow("\"PassThroughContentSecurityPolicy\":\"style-src 'none'; scrpt-src 'none'\"")]
    [DataRow("\"PassThroughContentSecurityPolicy\":\"style-src 'none', scrpt-src 'none'\"")]
    [DataRow("\"MaxOutputWidth\":0")]
    [DataRow("\"AllowOriginals\":false,\"FailedImages\":\"Original\"")]
    [DataRow("\"ParameterAliases\":{\"width\":\"Height\"}")]
    [DataRow("\"Unknown\":true")]
    public void Startup(string property)
    {
        Exception? failure = null;
        try
        {
            using var server = Server(json: "{\"ImageFormatter\":{" + property + "}}");
        }
        catch (InvalidOperationException ex)
        {
            failure = ex;
        }
        Assert.IsNotNull(failure);
        Assert.DoesNotContain("secret", failure.ToString());
    }

    [TestMethod]
    public async Task SettingsAndCode()
    {
        using var server = Server(o => o.MaxSourceBytes = null, json: """
            {"ImageFormatter":{
              "MaxSourceBytes":1, "MaxSourcePixels":"unlimited", "MaxParallelResizes":1,
              "CacheControl":"private", "UnsupportedFiles":"NextMiddleware",
              "ParameterAliases":{"bg":"Background"}, "ParameterNames":{"Width":"size"},
              "Defaults":{"Format":"WebP"}, "AllowedParameters":"Width, Background",
              "Placeholder":{"Enabled":true,"Width":32,"Height":48,"Background":"red","Text":"Absent","TextColor":"black"}
            }}
            """);
        using var client = server.GetTestClient();
        using var image = await client.GetAsync("/img/photo?size=16&bg=fff");
        Assert.AreEqual("image/webp", image.Content.Headers.ContentType!.MediaType);
        Assert.IsTrue(image.Headers.CacheControl!.Private);
        using var pass = await client.GetAsync("/img/unknown");
        Assert.AreEqual(HttpStatusCode.Gone, pass.StatusCode);
        using var failed = await client.GetAsync("/img/throws");
        Assert.AreEqual(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.IsTrue(failed.Headers.CacheControl!.NoStore);
        Assert.DoesNotContain("Origin failed", await failed.Content.ReadAsStringAsync());
    }
}
