using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ImageFormatter.AspNetCore.Tests;

public sealed partial class ServerTests
{
    private sealed class Capture : ILogger, ILoggerProvider
    {
        internal Exception? Error;
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Dispose() { }
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error && exception != null)
            {
                Error = exception;
            }
        }
    }

    [TestMethod]
    [DataRow("/img/throws")]
    [DataRow("/img/throws?width=15")]
    public async Task SourceDetailsStayInLogsWithErrorPages(string path)
    {
        using var capture = new Capture();
        var source = new Source();
        using var server = new HostBuilder().ConfigureLogging(logging => logging.AddProvider(capture))
            .ConfigureWebHost(web => web.UseTestServer()
                .ConfigureServices(s => s.AddImageFormatter(o =>
                {
                    o.Cache.Enabled = false;
                    o.CacheControl = "public, max-age=3600";
                }).AddSource("/img", source))
                .Configure(app =>
                {
                    app.UseExceptionHandler(handler => handler.Run(context =>
                    {
                        context.Response.Headers.CacheControl = "public";
                        return context.Response.WriteAsync(context.Features.Get<IExceptionHandlerFeature>()!.Error.ToString());
                    }));
                    app.UseStatusCodePages(async status =>
                    {
                        status.HttpContext.Response.Headers.CacheControl = "public";
                        await status.HttpContext.Response.WriteAsync("Alternative error page");
                    });
                    app.UseImageFormatter();
                })).Start();
        using var client = server.GetTestClient();
        using var response = await client.GetAsync(path);
        Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl!.NoStore);
        Assert.IsNull(response.Headers.ETag);
        Assert.AreEqual("The image source is unavailable.", await response.Content.ReadAsStringAsync());
        Assert.AreEqual("Origin failed", capture.Error?.Message);
        using var retry = await client.GetAsync(path);
        Assert.AreEqual(HttpStatusCode.InternalServerError, retry.StatusCode);
        Assert.AreEqual(2, source.Calls);
    }

    private sealed class LateStream(byte[] content, int first) : MemoryStream(content)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == first)
            {
                await Task.Delay(50, cancellationToken);
            }
            int count = Position < first ? Math.Min(buffer.Length, first - (int)Position) : buffer.Length;
            return await base.ReadAsync(buffer[..count], cancellationToken);
        }
    }

    private sealed class MismatchedSource(long length) : IImageSource
    {
        public ValueTask<ImageOriginal?> OpenAsync(string path, CancellationToken cancellationToken) =>
            ValueTask.FromResult<ImageOriginal?>(new(new LateStream(Photo, (int)Math.Min(length, Photo.Length)), length));
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(1)]
    [DataRow(-10000)]
    public async Task WrongLengthNeverCompletesAnOriginal(int difference)
    {
        using var server = Server(register: b => b.AddSource("/wrong", new MismatchedSource(Photo.Length + difference)));
        using var client = server.GetTestClient();
        int received = 0;
        await Assert.ThrowsAsync<Exception>(async () =>
        {
            using var response = await client.GetAsync("/wrong/photo", HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            using var body = await response.Content.ReadAsStreamAsync();
            var buffer = new byte[1024];
            for (int read; (read = await body.ReadAsync(buffer)) != 0;)
            {
                received += read;
            }
        });
        Assert.IsLessThan(Photo.Length + difference, received);
    }

    [TestMethod]
    [DataRow("GET", 0)]
    [DataRow("HEAD", 0)]
    [DataRow("GET", 11)]
    [DataRow("HEAD", 11)]
    public async Task ImpossibleLengthFailsBeforeTheResponse(string method, int length)
    {
        using var server = Server(register: b => b.AddSource("/wrong", new MismatchedSource(length)));
        using var client = server.GetTestClient();
        using var request = new HttpRequestMessage(new(method), "/wrong/photo");
        using var response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl!.NoStore);
        Assert.IsNull(response.Headers.ETag);
    }
}
