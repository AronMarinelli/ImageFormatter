# 0003: A core without dependencies, and extensions

Status: accepted.

| Package | Contents |
|---|---|
| `ImageFormatter.Signing` | Signing and checking addresses, for applications that only create links as well as for the server |
| `ImageFormatter.Imaging` | Codecs, resizer, colour conversion. Knows nothing about HTTP or presets |
| `ImageFormatter` | Parameters, presets, pipeline, limits, file system source, local disk source, disk cache, source interface |
| `ImageFormatter.AspNetCore` | Middleware, options, response headers |
| `ImageFormatter.AzureBlob` | Blob Storage source (extension) |
| `ImageFormatter.S3` | S3 source (extension), after the first release |

All but the extensions are the core and have no package dependencies. An extension exists to isolate a dependency: whoever does not use Azure does not get the Azure packages. The disk cache and the local disk source need nothing beyond the base library, so they are part of the core.

`ImageFormatter.AzureBlob` uses `Azure.Storage.Blobs`, which Microsoft maintains and which brings `Azure.Core` along. That gives connection strings, SAS and managed identity without security-sensitive code of our own. The host passes the credential, so the choice of identity stays with the host. `ImageFormatter.S3` uses `AWSSDK.S3` from Amazon for the same reasons.

`ImageFormatter.Signing` is also built for .NET Standard 2.0, so that older applications, including those on .NET Framework, can create links. The other packages need .NET 10: the codecs depend on its vector instructions and the server on ASP.NET Core.

An extension uses only the public API of the core, and its package accepts every later version of the core, which stays compatible within a major version. It can therefore be released by itself: a new or corrected extension needs no new release of the core, and the other way round. [Decision 0021](0021-version-numbers.md) describes how.

The project of an extension gives the lowest version of the core that it works with as `CoreVersion`, and gets its reference to the core from that.

The build enforces the split: a package in the core is an error, and so is a package with a known vulnerability anywhere.
