using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using Azure.Storage.Blobs;
using Azure.Storage.Sas;
using ImageFormatter.AspNetCore;

namespace ImageFormatter.AzureBlob.Tests;

[TestClass]
public sealed class AzuriteTests
{
    private static async Task<string> Run(string engine, string arguments, bool probe = false)
    {
        using var process = Process.Start(new ProcessStartInfo(engine, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        })!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(probe ? 10 : 40));
        try
        {
            string output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            if (probe && process.ExitCode != 0)
            {
                return "";
            }

            Assert.AreEqual(0, process.ExitCode, $"{engine} exited with {process.ExitCode}");
            return output.Trim();
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            if (probe)
            {
                return "";
            }

            throw;
        }
    }

    private static async Task<string> Engine()
    {
        foreach (string engine in new[] { "docker", "podman" })
        {
            try
            {
                string format = engine == "docker" ? "{{.OSType}}" : "{{.Host.OS}}";
                if (await Run(engine, $"info --format {format}", probe: true) == "linux")
                {
                    return engine;
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 2)
            {
                continue;
            }
        }

        const string Message = "Azurite requires a running Linux container engine (Docker or Podman).";
        if (Environment.GetEnvironmentVariable("REQUIRE_AZURITE") == "1")
        {
            Assert.Fail(Message);
        }

        Assert.Inconclusive(Message);
        return "";
    }

    [TestMethod]
    [TestCategory("Azurite")]
    public async Task DownloadFromPrivateContainer()
    {
        string engine = await Engine();
        string name = "imageformatter-" + Guid.NewGuid().ToString("N");
        string key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        try
        {
            await Run(engine, $"run -d --rm --cpus 1 --name {name} -p 127.0.0.1::10000 " +
                $"-e AZURITE_ACCOUNTS=testaccount:{key} mcr.microsoft.com/azure-storage/azurite:3.37.0 " +
                "azurite-blob --blobHost 0.0.0.0 --skipApiVersionCheck --inMemoryPersistence");
            string address = await Run(engine, $"port {name} 10000/tcp");
            string connection = $"BlobEndpoint=http://{address}/testaccount;AccountName=testaccount;AccountKey={key}";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var token = timeout.Token;
            var client = new BlobContainerClient(connection, "images");
            await client.CreateAsync(cancellationToken: token);
            byte[] data = RandomNumberGenerator.GetBytes(5 * 1024 * 1024);
            var uploaded = await client.GetBlobClient("folder/" + BlobTests.Path).UploadAsync(new BinaryData(data), token);
            var sas = client.GenerateSasUri(BlobContainerSasPermissions.Read, DateTimeOffset.UtcNow.AddMinutes(2));
            var source = new BlobSource(new BlobContainerClient(sas), "folder");
            using var original = await source.OpenAsync(BlobTests.Path, token);
            Assert.IsNotNull(original);
            Assert.AreEqual(data.LongLength, original.Length);
            Assert.AreEqual(uploaded.Value.LastModified, original.LastModified);
            using var buffer = new MemoryStream();
            await original.Content.CopyToAsync(buffer, token);
            Assert.IsTrue(data.AsSpan().SequenceEqual(buffer.ToArray()));
            Assert.IsNull(await source.OpenAsync("missing", token));
            Assert.IsNull(await new BlobSource(new BlobContainerClient(connection, "missing")).OpenAsync("file", token));
        }
        finally
        {
            await Run(engine, $"rm -f {name}");
        }
    }
}
