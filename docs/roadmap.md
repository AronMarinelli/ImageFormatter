# Roadmap

What the library does today is in the [requirements](requirements.md). The version numbers follow .NET; see [decision 0021](decisions/0021-version-numbers.md).

## Planned

- `ImageFormatter.S3`: images from S3 and from services with the same interface. It is [released by itself](decisions/0003-package-layout.md), without a new version of the core
- Faster JPEG results and WebP originals on Arm64, which take two to three times as long as on x64. Thumbnails do not; see [decision 0018](decisions/0018-composition.md)

## Not planned

Left out until there is a need. None of these requires a change to the public API that would break existing code.

- Formats: JPEG XL and AVIF, and codecs supplied by an extension
- Parameters: filling the box by cutting off edges, choosing which part is kept, distorting to fit, rotation and mirroring, picture effects, and an output format chosen from what the browser accepts
- Cache: storage other than local disk, a layer in memory, and detecting that a source image has changed
- Signatures that expire
