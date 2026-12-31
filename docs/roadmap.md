# Roadmap

The first release is the pre-release 10.0.0-preview.1. The major version follows .NET; see [decision 0021](decisions/0021-version-numbers.md).

## In the first release

- Reading and writing JPEG, PNG, GIF with animation, and WebP with transparency and without loss; see the [requirements](requirements.md)
- Orientation from EXIF, colour profiles and CMYK
- Presets, parameters, signed addresses and limits
- A setting that refuses addresses without parameters, for a host that does not want to publish its originals
- Removing metadata from a JPEG that already has the right size without encoding it again
- Middleware for ASP.NET Core, with a redirect or a drawn placeholder for missing images
- Images from local folders, from Azure Blob Storage and from a source of your own
- A cache on local disk

## Before version 10.0.0

- A last test of the preview on a real site
- From then on, a check in the build that the public API stays compatible

## After the first release

- Faster JPEG results and WebP originals on Arm64, which take two to three times as long as on x64. Thumbnails do not; see [decision 0018](decisions/0018-composition.md)
- `ImageFormatter.S3`: images from S3 and from services with the same interface. It is [released by itself](decisions/0003-package-layout.md), without a new version of the core

## Not planned

Left out until there is a need. None of these requires a change to what is planned above.

- Formats: JPEG XL and AVIF, and codecs supplied by an extension
- Parameters: filling the box by cutting off edges, choosing which part is kept, distorting to fit, rotation and mirroring, picture effects, and an output format chosen from what the browser accepts
- Cache: storage other than local disk, a layer in memory, and detecting that a source image has changed
- Signatures that expire
