# ImageFormatter

![The ImageFormatter icon: a picture and a small copy of it](https://raw.githubusercontent.com/AronMarinelli/ImageFormatter/main/assets/icon.png)

Resize and convert images on request in ASP.NET Core. JPEG, PNG, GIF and WebP are implemented in managed C#, so there are no native libraries to install and the core has no package dependencies.

```
/images/photo.jpg?width=400&height=300&format=webp
/images/photo.jpg?preset=small
```

> **Status: preview.** The public API can still change before version 10.0.0. See the [roadmap](https://github.com/AronMarinelli/ImageFormatter/blob/main/docs/roadmap.md).

## Quick start

Requires .NET 10.

```
dotnet add package ImageFormatter.AspNetCore --prerelease
```

```csharp
using ImageFormatter;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddImageFormatter(options =>
{
    options.Presets["small"] = new() { Width = 320, Format = ImageFileFormat.WebP };
    options.CacheControl = "public, max-age=604800";
})
.AddFolder("/images", "media");

var app = builder.Build();
app.UseImageFormatter();
app.UseStaticFiles();
app.Run();
```

This example takes its images from a folder `media` in the root of the application. `/images/logos/a.png` returns `media/logos/a.png` as it is, and `/images/logos/a.png?preset=small` returns a WebP file of 320 pixels wide.

The names `/images` and `media` are only examples. `AddFolder` accepts any folder, relative to the root of the application or absolute, as long as it exists when the application starts. Without `AddFolder` no folder is needed, for example when the images are in Azure Blob Storage. See [where images come from](#where-images-come-from).

Put `UseImageFormatter` before `UseStaticFiles`. Otherwise a folder that both serve gives the original and ignores the parameters.

## Packages

| Package | Use |
|---|---|
| `ImageFormatter.AspNetCore` | The middleware. Install this one |
| `ImageFormatter.AzureBlob` | Originals from Azure Blob Storage |
| `ImageFormatter.Signing` | Sign addresses in an application that only creates links. Also for .NET Standard 2.0 |
| `ImageFormatter`, `ImageFormatter.Imaging` | Parts of the above, installed automatically |

`ImageFormatter.AzureBlob` has a version number of its own and works with later versions of `ImageFormatter.AspNetCore` too. It installs the version that it was made with, so reference `ImageFormatter.AspNetCore` as well if you want a newer one.

## Parameters

| Parameter | Values | Default |
|---|---|---|
| `preset` | A name from the options | |
| `width`, `height` | Pixels. With one of them, the other follows from the aspect ratio | |
| `max-width`, `max-height` | Pixels. Upper bounds | |
| `fit` | `contain` fills the rest of the box with the background, `inside` leaves it out. Both show the whole image | `contain` |
| `enlarge` | `true` or `false`. Without it, a small image keeps its own size | `false` |
| `background` | `f5f5f5`, `fff`, `rrggbbaa` or a colour name | transparent, white for JPEG |
| `format` | `webp`, `jpeg`, `png` or `gif` | the format of the original |
| `quality`, `jpeg-quality`, `webp-quality` | 0 to 100 | 75 |
| `lossless` | `true` or `false`, for WebP | `false` |
| `signature` | See [signed addresses](#signed-addresses) | |

- A value in the address replaces the same value of the preset.
- Names are not case-sensitive, and the hyphen is optional.
- Unknown parameters are ignored. An invalid value gives a 400.
- An address without parameters returns the original file, unchanged and with its metadata. `AllowOriginals` can refuse it.
- An original that already has the requested size and format is not encoded again if the request sets no quality or background. A JPEG only loses its metadata, unless it has to be turned or has a colour profile other than sRGB. Other formats are passed on if they hold no metadata or colour profile, and encoded otherwise.
- An animated GIF stays animated when the result is a GIF. For other results, and for an animated WebP, the first frame is used.
- The orientation from EXIF is applied, colours are converted to sRGB, and metadata is removed.

## Where images come from

```csharp
builder.Services.AddImageFormatter()
    .AddFolder("/generic", "media/generic")
    .AddAzureBlobContainer("/photos", connectionString, "photos")
    .AddSource("/other", new MySource());
```

Each prefix has its own source. The rest of the address is the path within that source.

- A prefix such as `/images` takes every GET and HEAD request below it, so do not use it for pages of your own. `/` cannot be a prefix.
- File names with a backslash or one of `: * ? " < > |`, names that end in a dot or a space, and device names of Windows such as `CON` are refused for every source and on every system.
- On Windows and macOS, the case of a file name in a folder is ignored. Short names that Windows generates, such as `PHOTOG~1.JPG`, are refused.

`AddAzureBlobContainer` is in `ImageFormatter.AzureBlob`. It accepts a connection string, an address with a SAS, an address with a `TokenCredential` such as a managed identity, or a `BlobContainerClient` of your own. It retries twice, briefly. Supply your own client for other settings.

For anything else, implement `IImageSource`. Its method returns a stream, or null when the image does not exist. Give the time of the last change with the stream if you know it, because an original gets its `ETag` from that, and an image that cannot be processed is then not tried again until it changes. All visitors share the results, so a source must not look at who asks: give each group of visitors its own prefix. `Identity` can name the place that the images come from, so that results stay usable when the application moves.

An original is expected not to change once it is published, because stored results are used without asking the source. Give a new image a new address, or remove the old results with `IImageCache`.

### Other files

Files such as SVG and TIFF are not processed. List their extensions to serve them unchanged from the same source, with and without parameters:

```csharp
options.PassThroughTypes[".svg"] = "image/svg+xml";
options.PassThroughTypes[".tiff"] = "image/tiff";
```

In a settings file: `"PassThroughTypes": { ".svg": "image/svg+xml" }`. The period is optional. Leave it out in the name of an environment variable or an app setting on Azure App Service, as in `ImageFormatter__PassThroughTypes__svg`.

- A preset or another valid parameter has no effect on such a file. Rules for parameters and signatures still apply. With `ExceptBarePreset`, an address with only a preset therefore gives the original without a signature.
- An SVG can contain scripts, and a browser runs them when someone opens its address. These files therefore get the header `Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; sandbox`. It also hides pictures inside an SVG when someone opens the address, but not when a page shows the SVG with `<img>`, and it can keep a browser from showing a PDF. Change it with `PassThroughContentSecurityPolicy`. A misspelled directive is an error at start, because browsers ignore it without a warning. Null in code, or `"none"` in a settings file, leaves the header out.
- They are streamed without limits and not stored in the cache on disk.
- A JPEG, PNG, GIF or WebP with a listed extension is processed as usual.
- Files with other extensions follow `UnsupportedFiles`.

## Settings file

Every option can also be set in the section `ImageFormatter`. If both set the same option, the code wins. A misspelled setting is an error at start. Durations have the form `hours:minutes:seconds`, such as `00:00:30`.

```json
{
  "ImageFormatter": {
    "Folders": { "/images": "media" },
    "Presets": {
      "small": { "Width": 320, "Format": "WebP" },
      "card": { "Width": 400, "Height": 300, "Background": "f5f5f5" }
    },
    "Defaults": { "Quality": 80 },
    "AllowedParameters": "Preset, Background",
    "CacheControl": "public, max-age=604800",
    "Cache": { "Folder": "/var/cache/images", "MaxSizeBytes": 5368709120 }
  }
}
```

## Options

| Option | Meaning | Default |
|---|---|---|
| `Presets` | Named sets of parameters | none |
| `Defaults` | Values for parameters that neither the address nor the preset sets. An address without any parameter still returns the original | none |
| `AllowedParameters` | Parameters that visitors may use. Others give a 403. `ImageParameters.Preset` makes a site that serves presets only | all |
| `AddAlias`, `ParameterAliases` | Extra names for parameters, for example `bgcolor` for `background` | none |
| `ReplaceName`, `ParameterNames` | Another name in place of the standard one | none |
| `Folders` | Prefixes and local folders | none |
| `CacheControl` | The header `Cache-Control` for images | none |
| `AllowOriginals` | `false` refuses an address without parameters, so visitors cannot get the originals and their metadata. [Other files](#other-files) are still sent. Keep the originals outside `wwwroot` too, because `UseStaticFiles` sends them as they are. Cannot be combined with `FailedImages` set to `Original` | `true` |
| `UnsupportedFiles` | `NotFound`, or `NextMiddleware` to leave them to the rest of the application, such as `UseStaticFiles`. For files that are not JPEG, PNG, GIF or WebP, with and without parameters | `NotFound` |
| `FailedImages` | For an image that is damaged, exceeds a limit or needs too much memory: `Error` gives a 422, `Original` sends the original unchanged. That can be a large file, holds its metadata, and with `ExceptBarePreset` needs no signature if the address has only a preset | `Error` |
| `PassThroughTypes`, `PassThroughContentSecurityPolicy` | See [other files](#other-files) | none, a policy that blocks scripts |
| `MissingImagePath` | Path of the image to show for a missing one, such as `/images/none.png` | none |
| `Placeholder` | Draw an image for a missing one: `Enabled`, `Text`, `TextColor`, `Background`, `Width`, `Height` | off, "Image Not Found" |
| `Signatures`, `SigningKeys` | See [signed addresses](#signed-addresses) | off |
| `Effort` | `Fast`, or `Thorough` for slightly smaller files that take longer to make. No effect on GIF | `Fast` |
| `GifDithering` | Imitate missing colours in a GIF with patterns. Gives smoother gradients and larger files | `true` |
| `GifAlphaThreshold` | Opacity from 1 to 255 from which a pixel in a GIF is visible | 128 |
| `AllowTruncatedJpeg` | Show a JPEG of which the end is missing, with grey in the missing part, instead of a 422. Results are kept, so leave this off if an image can be requested while it is still being uploaded, or if a source of your own does not give the length of its files | `false` |

### Limits

These protect the server against images and addresses that would take too much memory or time. In code, null switches a limit off. In a settings file, use `"unlimited"`.

| Option | Default |
|---|---|
| `MaxOutputWidth`, `MaxOutputHeight` | 4096 |
| `MaxSourceBytes` | 32 MiB |
| `MaxSourcePixels`, per frame | 64 million |
| `MaxAnimationPixels`, all frames of an animation together | 256 million |
| `MaxAnimationFrames` | 1000 |
| `MaxWorkingBytes`, per image. Lossless WebP needs 96 bytes per pixel of the result, so the default stops at 4.3 million pixels | 400 MiB |
| `MaxTotalWorkingBytes`, for all images that are being made together. One that does not fit waits for its turn while smaller ones go ahead, and one that is larger than the whole amount is made alone. See [Running in production](#running-in-production) | none |
| `MaxProfileBytes`, for colour profiles. A larger one is ignored | 4 MiB |
| `MaxJpegScans` | 128 |
| `MaxParallelReads`, for each source | 4 |
| `MaxParallelResizes` | number of processors |

Originals without parameters are streamed and have no limits. The same goes for [other files](#other-files).

### Cache on disk

Results are kept on local disk, so an image is made only once.

| Option in `Cache` | Meaning | Default |
|---|---|---|
| `Enabled` | | `true` |
| `Folder` | Absolute, or relative to the root of the application | `ImageFormatter-` and the account, in the temporary folder of the system |
| `MaxSizeBytes` | The least recently used files are removed first | 1 GiB |
| `MinFreeSpaceBytes` | Space to leave on the disk | 512 MiB |
| `MinAge` | A younger file is not removed to make room | 1 minute |
| `MaxAge` | An older result is made again | none |
| `MaxPendingWrites` | Results that may wait to be written. Further ones are served without storing them. Null, or `"unlimited"` in a settings file, removes the limit | 4 |
| `RetryDelay` | Pause after a problem with the disk. Images are served without the cache in the meantime | 30 seconds |

The service `IImageCache` removes the results of one original, or everything:

```csharp
int removed = await cache.RemoveAsync("/images/my photo.jpg");
```

Give the path of the original: decoded, so with a space and not `%20`, and without parameters or path base.

This works on the server that runs it. Browsers and content delivery networks keep their copies until they ask again. They then get a 304 only if the image is still the same.

Applications with the same name and account share a folder and its maximum size. Give each its own `Folder` if you do not want that.

## Signed addresses

Without signatures, anyone can request thousands of sizes of one image. Signatures stop that: only addresses made with your key work.

```csharp
options.SigningKeys = [builder.Configuration["ImageKey"]!];
options.Signatures = SignatureMode.ExceptBarePreset;
```

```csharp
using ImageFormatter.Signing;

var signer = ImageUrlSigner.FromBase64(key);
string url = signer.Sign("/images/photo.jpg?width=400&format=webp");
```

- `Always` requires a signature for every address. `ExceptBarePreset` also accepts an address with nothing but a preset.
- A key is at least 32 random bytes in Base64, for example from `openssl rand -base64 32`. Keep it out of the settings file.
- With several keys, the first signs and all are accepted. This allows a key to be replaced.
- Sign the address as the visitor requests it, including a path base such as `/shop`.
- While `Signatures` is `Off`, a signature in an address is ignored.
- A signature proves who made the address. It does not hide the image from anyone who has the address.

## Responses

| Situation | Response |
|---|---|
| Invalid value, unknown preset, or the address or preset asks for a larger size than allowed | 400 |
| Parameter not allowed, signature missing or wrong, or no parameters while `AllowOriginals` is `false` | 403 |
| Image does not exist | `MissingImagePath`, else the placeholder with status 404, else the next middleware. A placeholder that needs more memory than `MaxWorkingBytes` is skipped |
| File is not a supported image | The file itself if `PassThroughTypes` has its extension, else 404 or the next middleware |
| Image is damaged, exceeds a limit, needs more memory than `MaxWorkingBytes`, or is too large for a request that names no size | 422 with a text that says which, or the original if `FailedImages` is `Original` |
| The source fails, for example because storage cannot be reached | 500 |

Images have an `ETag` that follows their content, and `If-None-Match` gives a 304.

## Running in production

- Set `CacheControl`, and put a content delivery network in front if you can.
- Let that network keep a separate copy for each query string. Otherwise the first size that someone requests is shown for every size. On Azure Front Door, switch on caching for the route and choose *Use Query String*. After replacing an image under the same address, purge it there too.
- Restrict what visitors can request, with `AllowedParameters` or with signatures.
- Memory use follows the number and the size of the images that are made at the same time. On a small server, set `MaxTotalWorkingBytes`, for example to 200 MB, and count on 100 MB for .NET and your application on top of it. The process keeps most of this memory when it has nothing to do. Large images then wait for each other, while small ones go ahead. Leave `MaxParallelResizes` as it is, because lowering it makes small images wait too.
- Do not use the setting `DOTNET_GCHeapHardLimit` of .NET in place of `MaxTotalWorkingBytes`. When large images reach it, requests fail with a 500. Next to `MaxTotalWorkingBytes` it saves nothing in our measurements. If you want it as a safety net, make it at least 100 MB higher, and mind that its value is hexadecimal.
- With a filled cache, two cores serve thousands of images per second. With an empty one, they make about 50 thumbnails per second from photographs of 1600 by 1200, and visitors wait for them. If many visitors can arrive right after a start, request the images of your busiest pages once beforehand, or let a content delivery network keep them.
- Arm64 works as well as x64, with the same results. Thumbnails take about as long to make, but results in JPEG and originals in WebP take two to three times as long.
- On Azure App Service, keep the cache folder on the local disk of the instance, which is the default. It is emptied at a restart. Leave room for the other applications in the plan.

## Building

```
dotnet test --solution ImageFormatter.slnx -c Release
```

## Documentation

- [Requirements](https://github.com/AronMarinelli/ImageFormatter/blob/main/docs/requirements.md)
- [Roadmap](https://github.com/AronMarinelli/ImageFormatter/blob/main/docs/roadmap.md)
- [Decisions](https://github.com/AronMarinelli/ImageFormatter/blob/main/docs/decisions)
- [Provenance](https://github.com/AronMarinelli/ImageFormatter/blob/main/docs/provenance.md): how the codecs were written
- [Security](https://github.com/AronMarinelli/ImageFormatter/blob/main/SECURITY.md): how to report a vulnerability

## Licence

[MIT](https://github.com/AronMarinelli/ImageFormatter/blob/main/LICENSE)
