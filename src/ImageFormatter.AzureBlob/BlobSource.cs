using Azure;
using Azure.Storage.Blobs;

namespace ImageFormatter.AspNetCore;

internal sealed class BlobSource : IImageSource
{
    private readonly BlobContainerClient _client;
    private readonly string _prefix;

    internal BlobSource(BlobContainerClient client, string? folder = null)
    {
        _client = client;
        _prefix = string.IsNullOrEmpty(folder) ? "" : folder + "/";
        // The query can hold a shared access signature.
        Identity = client.Uri.GetLeftPart(UriPartial.Path) + "/" + _prefix;
    }

    public string? Identity { get; }

    public async ValueTask<ImageOriginal?> OpenAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (path.Length > 1024 - _prefix.Length)
        {
            return null;
        }

        try
        {
            var blob = _client.GetBlobClient(_prefix + path);
            var result = (await blob.DownloadStreamingAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Value;
            var details = result.Details;
            return new ImageOriginal(new BlobStream(result.Content, details.ContentLength),
                details.ContentLength, details.LastModified);
        }
        catch (RequestFailedException ex) when (ex.Status == 404 ||
            (ex.Status == 400 && ErrorCode(ex) is "InvalidResourceName" or "OutOfRangeInput" or "InvalidUri"))
        {
            return null;
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Failure(ex);
        }
    }

    private static string? ErrorCode(RequestFailedException error) =>
        error.GetRawResponse()?.Headers.TryGetValue("x-ms-error-code", out string? code) == true
            ? code : error.ErrorCode;

    internal static IOException Failure(Exception error) =>
        error is RequestFailedException { Status: >= 100 and <= 599 } failure
            ? new IOException($"Azure Blob request failed (HTTP {failure.Status}).")
            : new IOException("Azure Blob transfer failed.");
}
