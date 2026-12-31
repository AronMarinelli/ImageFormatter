using System.Net;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using ImageFormatter.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace ImageFormatter.AzureBlob.Tests;

[TestClass]
public sealed class BlobTests
{
    internal const string Path = "sub/a +%23%#猫.png";
    private const string Secret = "sensitive-value";
    private static readonly Uri Address = new("https://storage.invalid/images?sig=" + Secret);

    private sealed class OfflineCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(Secret);

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(Secret);
    }

    private sealed class Transport(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal readonly List<Uri> Requests = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond());
        }
    }

    private static BlobSource Source(HttpClient http) => new(new BlobContainerClient(Address,
        new BlobClientOptions { Transport = new HttpClientTransport(http), Retry = { MaxRetries = 0 } }), "folder");

    private static HttpResponseMessage Picture(Stream stream, long length)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentLength = length;
        response.Content.Headers.LastModified = DateTimeOffset.UnixEpoch;
        response.Headers.ETag = new("\"version\"");
        return response;
    }

    [TestMethod]
    public async Task SingleRequestStreamsAndOwnsResponse()
    {
        using var body = new MemoryStream(new byte[16 * 1024 * 1024]);
        using var transport = new Transport(() => Picture(body, body.Length));
        using var http = new HttpClient(transport);
        using (var original = await Source(http).OpenAsync(Path, default))
        {
            Assert.IsNotNull(original);
            Assert.AreEqual(body.Length, original.Length);
            Assert.AreEqual(DateTimeOffset.UnixEpoch, original.LastModified);
            Assert.AreEqual(0L, body.Position);
            Assert.AreEqual(0, original.Content.ReadByte());
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await original.Content.ReadExactlyAsync(new byte[1], cancel.Token));
            await original.Content.CopyToAsync(Stream.Null);
            Assert.AreEqual(body.Length, body.Position);
        }

        Assert.IsFalse(body.CanRead);
        Assert.AreEqual("/images/folder/" + Path, Uri.UnescapeDataString(transport.Requests.Single().AbsolutePath));
    }

    [TestMethod]
    public async Task RefusedBeforeTransport()
    {
        using var transport = new Transport(() => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var http = new HttpClient(transport);
        var client = new BlobContainerClient(Address, new BlobClientOptions { Transport = new HttpClientTransport(http) });
        var host = Host.CreateApplicationBuilder();
        host.Services.AddImageFormatter().AddAzureBlobContainer("/img", client, "folder");
        using var app = host.Build();
        var pipeline = new ApplicationBuilder(app.Services).UseImageFormatter().Build();

        async Task Missing(string path)
        {
            var context = new DefaultHttpContext { RequestServices = app.Services };
            context.Request.Method = HttpMethods.Get;
            context.Request.Path = "/img/" + path;
            await pipeline(context);
            Assert.AreEqual(StatusCodes.Status404NotFound, context.Response.StatusCode);
        }

        foreach (string path in new[] { "", "/a", "a/", "a//b", ".", "a/../b", "b.", "a ", "C:a", "a\\b",
            "x/aux.jpg", "com¹", "a\0", "\ud800", new string('a', 1018) })
        {
            await Missing(path);
        }

        Assert.IsEmpty(transport.Requests);
        await Missing(new string('a', 1017));
        Assert.HasCount(1, transport.Requests);
    }

    [TestMethod]
    [DataRow(404, "BlobNotFound")]
    [DataRow(404, "ContainerNotFound")]
    [DataRow(400, "InvalidResourceName")]
    [DataRow(403, "AuthorizationFailure")]
    [DataRow(503, "ServerBusy")]
    [DataRow(400, "InvalidHeaderValue")]
    public async Task ServiceErrors(int status, string code)
    {
        using var transport = new Transport(() => new HttpResponseMessage((HttpStatusCode)status)
        {
            Headers = { { "x-ms-error-code", code } },
            Content = new StringContent(Secret)
        });
        using var http = new HttpClient(transport);
        var source = Source(http);
        if (status == 404 || code == "InvalidResourceName")
        {
            Assert.IsNull(await source.OpenAsync(Path, default));
            return;
        }

        var error = await Assert.ThrowsAsync<IOException>(() => source.OpenAsync(Path, default).AsTask());
        Assert.DoesNotContain(Secret, error.ToString());
    }

    [TestMethod]
    public async Task ConnectionClosedBeforeOrDuringBody()
    {
        using var transport = new Transport(() => throw new HttpRequestException(Secret));
        using var http = new HttpClient(transport);
        var error = await Assert.ThrowsAsync<IOException>(() => Source(http).OpenAsync(Path, default).AsTask());
        Assert.DoesNotContain(Secret, error.ToString());

        using var truncated = new Transport(() => Picture(new MemoryStream([1]), 20));
        using var client = new HttpClient(truncated);
        using var original = await Source(client).OpenAsync(Path, default);
        Assert.IsNotNull(original);
        await Assert.ThrowsAsync<IOException>(() => original.Content.CopyToAsync(Stream.Null));
    }

    [TestMethod]
    [DataRow("bad=sensitive-value", "images", "connection string")]
    [DataRow("UseDevelopmentStorage=true", "a--b", "container name")]
    [DataRow("UseDevelopmentStorage=true", "Bad", "container name")]
    public void ChecksConfigurationAtStartup(string connection, string container, string part) =>
        Invalid(builder => builder.AddAzureBlobContainer("/img", connection, container), part);

    private static void Invalid(Action<ImageFormatterBuilder> register, string part)
    {
        var host = Host.CreateApplicationBuilder();
        register(host.Services.AddImageFormatter());
        using var app = host.Build();
        var error = Assert.Throws<InvalidOperationException>(() => app.Services.GetRequiredService<IImageCache>());
        Assert.Contains("/img", error.Message);
        Assert.Contains(part, error.Message);
        Assert.DoesNotContain(Secret, error.ToString());
        if (part == "address")
        {
            Assert.Contains("folder argument", error.Message);
        }
    }

    [TestMethod]
    [DataRow("https://storage.invalid/images/extra")]
    [DataRow("http://127.0.0.1:10000/account/images/extra")]
    public void RejectsSubdirectoriesInAddresses(string address)
    {
        var uri = new Uri(address + "?sig=" + Secret);
        Invalid(builder => builder.AddAzureBlobContainer("/img", uri), "address");
        Invalid(builder => builder.AddAzureBlobContainer("/img", new Uri(address), new OfflineCredential()), "address");
        var client = new BlobContainerClient(uri);
        Invalid(builder => builder.AddAzureBlobContainer("/img", client), "address");
        Invalid(builder => builder.AddAzureBlobContainer("/img", _ => client), "address");
    }

    [TestMethod]
    public void DistinguishesFolderAndContainerErrors()
    {
        Invalid(builder => builder.AddAzureBlobContainer("/img", Address, "../a"), "folder");
        Invalid(builder => builder.AddAzureBlobContainer("/img", new Uri("https://storage.invalid/Bad")), "container name");
        Invalid(builder => builder.AddAzureBlobContainer("/img", new Uri("relative", UriKind.Relative)), "address");
        Invalid(builder => builder.AddAzureBlobContainer("/img", _ => throw new IOException(Secret)), "client factory");
    }

    [TestMethod]
    [DataRow(503, 2, true)]
    [DataRow(503, 3, false)]
    [DataRow(403, 1, false)]
    public async Task BriefFailuresAreRetried(int status, int failures, bool succeeds)
    {
        int sent = 0;
        using var transport = new Transport(() => ++sent <= failures
            ? new HttpResponseMessage((HttpStatusCode)status)
            : Picture(new MemoryStream([1]), 1));
        using var http = new HttpClient(transport);
        var options = ImageFormatterAzureBlobExtensions.Options();
        options.Transport = new HttpClientTransport(http);
        var source = new BlobSource(new BlobContainerClient(Address, options));
        if (succeeds)
        {
            using var original = await source.OpenAsync("image", default);
            Assert.IsNotNull(original);
            Assert.AreEqual(1, original.Content.ReadByte());
            Assert.AreEqual(failures + 1, sent);
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => source.OpenAsync("image", default).AsTask());
            Assert.AreEqual(failures, sent);
        }
    }

    private sealed class SilentTransport : HttpMessageHandler
    {
        internal int Attempts;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++;
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    [TestMethod]
    public async Task StorageSilenceIsBounded()
    {
        using var transport = new SilentTransport();
        using var http = new HttpClient(transport);
        var options = ImageFormatterAzureBlobExtensions.Options();
        Assert.AreEqual(TimeSpan.FromSeconds(3), options.Retry.NetworkTimeout);
        options.Retry.NetworkTimeout = TimeSpan.FromMilliseconds(100);
        options.Transport = new HttpClientTransport(http);
        var source = new BlobSource(new BlobContainerClient(Address, options));
        await Assert.ThrowsAsync<IOException>(() => source.OpenAsync("image", default).AsTask());
        Assert.AreEqual(3, transport.Attempts);
    }

    [TestMethod]
    public void ResolvesWithoutStorage()
    {
        var host = Host.CreateApplicationBuilder();
        var client = new BlobContainerClient(Address);
        host.Services.AddSingleton(client);
        host.Services.AddImageFormatter()
            .AddAzureBlobContainer("/one", Address)
            .AddAzureBlobContainer("/local", new Uri("http://127.0.0.1:10000/account/images"), "sub/folder")
            .AddAzureBlobContainer("/two", client)
            .AddAzureBlobContainer("/three", sp => sp.GetRequiredService<BlobContainerClient>())
            .AddAzureBlobContainer("/four", "UseDevelopmentStorage=true", "images")
            .AddAzureBlobContainer("/five", new Uri(Address.GetLeftPart(UriPartial.Path)), new OfflineCredential());
        using var app = host.Build();
        Assert.IsNotNull(app.Services.GetRequiredService<IImageCache>());
    }
}
