using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace ImageFormatter.AspNetCore.Tests;

public sealed partial class ServerTests
{
    private sealed class PausedWrite : MemoryStream
    {
        internal readonly TaskCompletionSource Writing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writing.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(2), cancellationToken);
            }
            finally
            {
                Cancelled.TrySetResult(cancellationToken.IsCancellationRequested);
            }
        }
    }

    [TestMethod]
    [DataRow("/img/photo")]
    [DataRow("/img/stream")]
    [DataRow("/img/photo?preset=small")]
    [DataRow("/img/missing")]
    public async Task DisconnectWhileSending(string path)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var stream = new PausedWrite();
            var source = new Source();
            using var host = Server(o =>
            {
                o.Cache.Enabled = true;
                o.Cache.Folder = folder.FullName;
                o.Cache.MinFreeSpaceBytes = 0;
                o.Placeholder.Enabled = true;
            }, source, responseBody: stream);
            using var client = host.GetTestClient();
            using var visitor = new CancellationTokenSource();
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("Pause", "true");
            var response = client.SendAsync(request, visitor.Token);
            await stream.Writing.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await visitor.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => response);
            Assert.IsTrue(await stream.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30)));
            if (path.Contains('?'))
            {
                using var second = await client.GetAsync(path);
                Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
                Assert.AreEqual(1, source.Calls);
            }
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [TestMethod]
    public async Task BareOriginalStreamsWithoutLimitsOrLength()
    {
        using var host = Server(o =>
        {
            o.MaxSourceBytes = 1;
            o.MaxSourcePixels = 1;
        });
        using var client = host.GetTestClient();
        using var response = await client.GetAsync("/img/stream", HttpCompletionOption.ResponseHeadersRead);
        Assert.IsNull(response.Content.Headers.ContentLength);
        CollectionAssert.AreEqual(Photo, await response.Content.ReadAsByteArrayAsync());
        using var head = new HttpRequestMessage(HttpMethod.Head, "/img/stream");
        using var headers = await client.SendAsync(head, HttpCompletionOption.ResponseHeadersRead);
        Assert.IsNull(headers.Content.Headers.ContentLength);
        CollectionAssert.AreEqual(Photo, await client.GetByteArrayAsync("/img/photo"));
        CollectionAssert.AreEqual(new byte[] { 255, 216, 1 }, await client.GetByteArrayAsync("/img/bad"));
        using var resized = await client.GetAsync("/img/photo?width=1");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, resized.StatusCode);
    }

    [TestMethod]
    public async Task WildcardAndDelegatedResponses()
    {
        var source = new Source();
        using var host = Server(o => o.UnsupportedFiles = UnsupportedFilePolicy.NextMiddleware, source);
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.IfNoneMatch.Add(System.Net.Http.Headers.EntityTagHeaderValue.Any);
        using var image = await client.GetAsync("/img/photo");
        Assert.AreEqual(HttpStatusCode.OK, image.StatusCode);
        foreach (var path in new[] { "missing", "unknown", "CON", "a//b" })
        {
            using var response = await client.GetAsync("/img/" + path);
            Assert.AreEqual(HttpStatusCode.Gone, response.StatusCode);
            Assert.IsNull(response.Headers.CacheControl);
        }
        Assert.AreEqual(3, source.Calls);
    }

    [TestMethod]
    public async Task MissingAddressesShareTransparentField()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using (var host = Server(o =>
            {
                o.Placeholder.Enabled = true;
                o.Placeholder.Background = "transparent";
                o.Cache.Enabled = true;
                o.Cache.Folder = directory.FullName;
                o.Cache.MinFreeSpaceBytes = 0;
            }))
            {
                using var client = host.GetTestClient();
                async Task<byte[]> Missing(string path)
                {
                    using var response = await client.GetAsync("/img/" + path);
                    Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
                    Assert.AreEqual("image/png", response.Content.Headers.ContentType!.MediaType);
                    return await response.Content.ReadAsByteArrayAsync();
                }
                var images = await Task.WhenAll(Missing("missing"), Missing("fallback"), Missing("CON"));
                Assert.IsTrue(images.All(bytes => images[0].SequenceEqual(bytes)));
                const int colorType = 25;
                Assert.AreEqual((byte)4, images[0][colorType]);
                var opaque = await Missing("fallback?background=fff");
                Assert.AreEqual((byte)0, opaque[colorType]);
            }
            Assert.AreEqual(2, directory.GetFiles("*", SearchOption.AllDirectories).Count(f => f.Name.Length == 64));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    public void CodeAndFileConfigureTheSameOptions()
    {
        const string json = """
            {"ImageFormatter":{
              "MaxSourceBytes":12345678,"MaxSourcePixels":123456,"MaxWorkingBytes":9876543,"MaxTotalWorkingBytes":19876543,
              "MaxJpegScans":42,"MaxAnimationFrames":70,"MaxAnimationPixels":7654321,"MaxProfileBytes":54321,
              "Effort":"Thorough","GifDithering":false,"GifAlphaThreshold":77,"AllowTruncatedJpeg":true,"MaxParallelReads":5,"MaxParallelResizes":7,
              "MaxOutputWidth":801,"MaxOutputHeight":601,"CacheControl":"private",
              "UnsupportedFiles":"NextMiddleware","FailedImages":"Original","MissingImagePath":"/img/fallback",
              "Placeholder":{"Enabled":true,"Text":"Missing","Background":"transparent","TextColor":"red","Width":321,"Height":234},
              "Signatures":"Always","SigningKeys":["AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="],
              "PassThroughTypes":{".svg":"image/svg+xml"},"PassThroughContentSecurityPolicy":"sandbox",
              "Folders":{"/disk":"."},"ParameterNames":{"Width":"size"},"ParameterAliases":{"bg":"Background"},
              "AllowedParameters":"Preset, Background",
              "Cache":{"Enabled":false,"Folder":"cache","MaxSizeBytes":5000000,"MinFreeSpaceBytes":17,
                       "MinAge":"00:00:20","MaxAge":"00:10:00","RetryDelay":"00:00:02","MaxPendingWrites":3},
              "Presets":{"card":{"Width":35,"Height":40}},
              "Defaults":{"Width":19,"Height":20,"MaxWidth":101,"MaxHeight":102,"Fit":"Inside","Enlarge":true,
                          "Background":"blue","Format":"WebP","JpegQuality":80,"WebPQuality":83,"Quality":77,"Lossless":true}
            }}
            """;
        static void Configure(ImageFormatterOptions o)
        {
            o.MaxSourceBytes = 12345678;
            o.MaxSourcePixels = 123456;
            o.MaxWorkingBytes = 9876543;
            o.MaxTotalWorkingBytes = 19876543;
            o.MaxJpegScans = 42;
            o.MaxAnimationFrames = 70;
            o.MaxAnimationPixels = 7654321;
            o.MaxProfileBytes = 54321;
            o.Effort = EncodingEffort.Thorough;
            o.GifDithering = false;
            o.GifAlphaThreshold = 77;
            o.AllowTruncatedJpeg = true;
            o.Cache.MaxPendingWrites = 3;
            o.MaxParallelReads = 5;
            o.MaxParallelResizes = 7;
            o.MaxOutputWidth = 801;
            o.MaxOutputHeight = 601;
            o.CacheControl = "private";
            o.UnsupportedFiles = UnsupportedFilePolicy.NextMiddleware;
            o.FailedImages = FailedImagePolicy.Original;
            o.PassThroughTypes[".svg"] = "image/svg+xml";
            o.PassThroughContentSecurityPolicy = "sandbox";
            o.MissingImagePath = "/img/fallback";
            o.Placeholder.Enabled = true;
            o.Placeholder.Text = "Missing";
            o.Placeholder.Background = "transparent";
            o.Placeholder.TextColor = "red";
            o.Placeholder.Width = 321;
            o.Placeholder.Height = 234;
            o.Signatures = SignatureMode.Always;
            o.SigningKeys = [Key];
            o.Folders["/disk"] = ".";
            o.ParameterNames[ImageParameters.Width] = "size";
            o.ParameterAliases["bg"] = ImageParameters.Background;
            o.AllowedParameters = ImageParameters.Preset | ImageParameters.Background;
            o.Cache.Enabled = false;
            o.Cache.Folder = "cache";
            o.Cache.MaxSizeBytes = 5000000;
            o.Cache.MinFreeSpaceBytes = 17;
            o.Cache.MinAge = TimeSpan.FromSeconds(20);
            o.Cache.MaxAge = TimeSpan.FromMinutes(10);
            o.Cache.RetryDelay = TimeSpan.FromSeconds(2);
            o.Presets["card"] = new() { Width = 35, Height = 40 };
            o.Defaults.Width = 19;
            o.Defaults.Height = 20;
            o.Defaults.MaxWidth = 101;
            o.Defaults.MaxHeight = 102;
            o.Defaults.Fit = ImageFit.Inside;
            o.Defaults.Enlarge = true;
            o.Defaults.Background = "blue";
            o.Defaults.Format = ImageFileFormat.WebP;
            o.Defaults.JpegQuality = 80;
            o.Defaults.WebPQuality = 83;
            o.Defaults.Quality = 77;
            o.Defaults.Lossless = true;
        }

        static string Settings(IHost host)
        {
            var options = host.Services.GetRequiredService<IOptions<ImageFormatterOptions>>().Value;
            return JsonSerializer.Serialize(options);
        }

        using var code = Server(Configure, useDefaults: false);
        using var file = Server(json: json, useDefaults: false);
        using var both = Server(Configure, json: json.Replace("12345678", "1", StringComparison.Ordinal), useDefaults: false);
        Assert.AreEqual(Settings(code), Settings(file));
        Assert.AreEqual(Settings(code), Settings(both));
    }
}
