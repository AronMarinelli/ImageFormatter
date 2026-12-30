# 0020. Read originals with the Azure Blob client

## Registration and ownership

Following 0003, 0013 and 0019, the extension references the ASP.NET Core
adapter. Register AddAzureBlobContainer in ImageFormatter.AspNetCore with
a prefix and one of the following.

- Connection string and container name
- Container URI and TokenCredential
- Container URI including its SAS
- BlobContainerClient
- A factory from IServiceProvider to BlobContainerClient

The optional final folder is a decoded relative path without a trailing
slash. The SDK can discard a path after a container, unintentionally
exposing its whole contents. Check the original URI and the URI exposed by
the client with BlobUriBuilder. This distinguishes a path-style account
from a subdirectory. Refuse an extra path at startup and direct the host to
the folder argument. Diagnostics identify the prefix and failing setting
without printing the supplied value or the underlying exception.

The factory runs when the host resolves its sources. Local validation needs
no network. A host factory must itself avoid network calls for offline startup.

## Waiting for storage

A page can need several pictures at once. A long retry schedule holds a
read slot while other pictures wait, but storage services expect clients to
repeat a request after a brief refusal or a dropped connection. For clients
created from a connection string or URI, allow two retries about 200 ms apart
and set Retry.NetworkTimeout to three seconds. A persistent refusal then adds
about 400 ms unless the service asks for a longer wait. A storage endpoint
that never answers is given up after three attempts, in about ten seconds.
Errors that repetition cannot solve, such as a missing blob or a denied
request, use one attempt.
The timeout applies per network operation. Credential acquisition, queuing
and a large body that keeps making progress have no overall deadline.
Supply a client or factory to choose different timeouts or retries.

## Transfers

The middleware enforces the IImageSource path contract. The disk source
rechecks it to protect the filesystem. The blob source joins the configured
folder to that validated relative path.
Bound the combined name to 1024 UTF-16 code units. Pass it to the SDK once
so literal percent sequences remain literal. DownloadStreamingAsync supplies
both metadata and a forward-only stream. The caller disposes ImageOriginal.
A normal read takes one GET. SDK retries can issue additional requests.

Missing containers, missing blobs and rejected names return null.
Keep only the HTTP status on failure because service bodies and underlying
exceptions can disclose credentials. This applies during reads as well.
A short response fails even when the transport reports an ordinary EOF.
The host controls Azure SDK logging separately. Its logs can include
account and blob names and, with IsLoggingContentEnabled, response bodies.

## Checks

BlobTests supplies an in-memory HTTP transport. The Azurite category runs
a private, disposable emulator on a random loopback port with a temporary
account using Azurite 3.37.0. Probe the server OS through Docker or Podman.
Without a running Linux engine the test is inconclusive locally. The Ubuntu
CI job requires it with REQUIRE_AZURITE=1 and the other jobs exclude it.
The emulator accepts newer SDK version headers. A SAS read of 5,242,880
bytes matched the upload byte for byte, including length and last modified
time. This checks the storage boundary without a live cloud account.

## Dependencies

NuGet resolved the following packages for net10.0. Azure.Core and
Azure.Storage.Blobs are direct references at the latest stable versions
checked. Azure.Core brings Microsoft.Identity.Client.Extensions.Msal,
which requests System.Security.Cryptography.ProtectedData 4.5.0 or later
for Windows token cache protection. With no other constraint NuGet picks
that old minimum. Reference 10.0.16 directly, the current .NET 10 servicing
version. It adds no packages to the graph and avoids requiring the next
major version. Hosts pinning an older version directly must update it.
Other versions follow SDK dependency resolution. ILLink.Tasks
is a build dependency. NuGet reported no deprecated packages or known
vulnerabilities including transitive dependencies.

| Package | Version |
| --- | --- |
| Apache.Arrow | 22.1.0 |
| Azure.Core | 1.65.1 |
| Azure.Storage.Blobs | 12.30.2 |
| Azure.Storage.Common | 12.29.1 |
| Microsoft.Bcl.AsyncInterfaces | 10.0.16 |
| Microsoft.Extensions.Configuration.Abstractions | 10.0.10 |
| Microsoft.Extensions.DependencyInjection.Abstractions | 10.0.10 |
| Microsoft.Extensions.Diagnostics.Abstractions | 10.0.10 |
| Microsoft.Extensions.FileProviders.Abstractions | 10.0.10 |
| Microsoft.Extensions.Hosting.Abstractions | 10.0.10 |
| Microsoft.Extensions.Logging.Abstractions | 10.0.10 |
| Microsoft.Extensions.Options | 10.0.10 |
| Microsoft.Extensions.Primitives | 10.0.10 |
| Microsoft.Identity.Client | 4.92.0 |
| Microsoft.Identity.Client.Extensions.Msal | 4.92.0 |
| Microsoft.IdentityModel.Abstractions | 8.14.0 |
| Microsoft.NET.ILLink.Tasks | 10.0.15 |
| System.ClientModel | 1.17.1 |
| System.IO.Hashing | 10.0.9 |
| System.Memory.Data | 10.0.10 |
| System.Security.Cryptography.ProtectedData | 10.0.16 |
