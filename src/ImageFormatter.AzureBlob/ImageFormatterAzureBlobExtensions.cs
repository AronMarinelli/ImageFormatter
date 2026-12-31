using Azure.Core;
using Azure.Storage.Blobs;
using ImageFormatter.AspNetCore;

namespace Microsoft.Extensions.DependencyInjection;

public static class ImageFormatterAzureBlobExtensions
{
    /// <remarks>
    /// Up to three attempts about 200 ms apart, each with a three-second network timeout.
    /// Supply a client for other settings. Use folder for a subdirectory.
    /// Host-controlled SDK logs can include account and blob names and, with
    /// IsLoggingContentEnabled, response bodies.
    /// </remarks>
    public static ImageFormatterBuilder AddAzureBlobContainer(this ImageFormatterBuilder builder,
        string prefix, string connectionString, string containerName, string? folder = null) =>
        Register(builder, prefix, folder, _ =>
        {
            ValidateContainer(prefix, containerName);
            return Configure(prefix, "connection string", () => new BlobContainerClient(connectionString, containerName, Options()));
        });

    /// <remarks>
    /// Up to three attempts about 200 ms apart, each with a three-second network timeout.
    /// Supply a client for other settings. Use folder for a subdirectory.
    /// Host-controlled SDK logs can include account and blob names and, with
    /// IsLoggingContentEnabled, response bodies.
    /// </remarks>
    public static ImageFormatterBuilder AddAzureBlobContainer(this ImageFormatterBuilder builder,
        string prefix, Uri containerUri, TokenCredential credential, string? folder = null) =>
        Register(builder, prefix, folder, _ =>
        {
            ValidateAddress(prefix, containerUri);
            if (credential is null)
            {
                throw Invalid(prefix, "credential");
            }

            return Configure(prefix, "address", () => new BlobContainerClient(containerUri, credential, Options()));
        });

    /// <remarks>
    /// Up to three attempts about 200 ms apart, each with a three-second network timeout.
    /// Supply a client for other settings. Use folder for a subdirectory.
    /// Host-controlled SDK logs can include account and blob names and, with
    /// IsLoggingContentEnabled, response bodies.
    /// </remarks>
    public static ImageFormatterBuilder AddAzureBlobContainer(this ImageFormatterBuilder builder,
        string prefix, Uri containerUri, string? folder = null) =>
        Register(builder, prefix, folder, _ =>
        {
            ValidateAddress(prefix, containerUri);
            return Configure(prefix, "address", () => new BlobContainerClient(containerUri, Options()));
        });

    /// <remarks>
    /// The host controls retries, timeouts and SDK logging. Logs can include account and
    /// blob names and, with IsLoggingContentEnabled, response bodies. Use folder for a subdirectory.
    /// </remarks>
    public static ImageFormatterBuilder AddAzureBlobContainer(this ImageFormatterBuilder builder,
        string prefix, BlobContainerClient containerClient, string? folder = null) =>
        builder.AddAzureBlobContainer(prefix, _ => containerClient, folder);

    /// <remarks>
    /// The host controls retries, timeouts and SDK logging. Logs can include account and
    /// blob names and, with IsLoggingContentEnabled, response bodies. Use folder for a subdirectory.
    /// </remarks>
    public static ImageFormatterBuilder AddAzureBlobContainer(this ImageFormatterBuilder builder,
        string prefix, Func<IServiceProvider, BlobContainerClient> containerClientFactory, string? folder = null)
    {
        if (containerClientFactory is null)
        {
            throw Invalid(prefix, "client factory");
        }

        return Register(builder, prefix, folder, provider => Configure(prefix, "client factory", () => containerClientFactory(provider)));
    }

    internal static BlobClientOptions Options() => new()
    {
        Retry =
        {
            Mode = RetryMode.Fixed,
            MaxRetries = 2,
            Delay = TimeSpan.FromMilliseconds(200),
            NetworkTimeout = TimeSpan.FromSeconds(3)
        }
    };

    private static ImageFormatterBuilder Register(ImageFormatterBuilder builder, string prefix, string? folder,
        Func<IServiceProvider, BlobContainerClient> factory)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddSource(prefix, provider =>
        {
            if (!string.IsNullOrEmpty(folder) && (folder.Length > 1022 || folder.Split('/').Any(part =>
                part is "" or "." or ".." || part.Contains('\\') || part.Any(char.IsControl))))
            {
                throw Invalid(prefix, "folder");
            }

            var client = factory(provider);
            ValidateAddress(prefix, Configure(prefix, "address", () => client.Uri));
            return new BlobSource(client, folder);
        });
    }

    private static void ValidateAddress(string prefix, Uri address)
    {
        if (address is not { IsAbsoluteUri: true })
        {
            throw Invalid(prefix, "address");
        }

        var parsed = Configure(prefix, "address", () => new BlobUriBuilder(address));
        if (address.Scheme is not ("http" or "https") || address.Fragment.Length != 0 ||
            address.UserInfo.Length != 0 || !string.IsNullOrEmpty(parsed.BlobName) ||
            address.AbsolutePath.Contains("//", StringComparison.Ordinal) ||
            address.AbsolutePath.Contains("%2F", StringComparison.OrdinalIgnoreCase))
        {
            throw Invalid(prefix, "address");
        }

        ValidateContainer(prefix, parsed.BlobContainerName);
    }

    private static void ValidateContainer(string prefix, string name)
    {
        if (name is "$root" or "$web" or "$logs" or "$blobchangefeed")
        {
            return;
        }

        if (string.IsNullOrEmpty(name) || name.Length is < 3 or > 63 || name[0] == '-' || name[^1] == '-' ||
            name.Contains("--", StringComparison.Ordinal) ||
            name.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
        {
            throw Invalid(prefix, "container name");
        }
    }

    private static T Configure<T>(string prefix, string part, Func<T> create) where T : class
    {
        T result;
        try
        {
            result = create();
        }
        catch (Exception)
        {
            throw Invalid(prefix, part);
        }

        return result ?? throw Invalid(prefix, part);
    }

    private static InvalidOperationException Invalid(string prefix, string part) =>
        new($"Invalid Azure Blob {part} for prefix '{prefix}'." +
            (part == "address" ? " Specify a subdirectory with the separate folder argument." : ""));
}
