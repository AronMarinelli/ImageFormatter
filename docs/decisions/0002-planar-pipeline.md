# 0002: Keep pixels in planes

Status: accepted.

## Context

The most common job is a photographic JPEG that becomes a smaller WebP. Both formats store luma and subsampled chroma separately. Converting to interleaved RGB and back costs time and memory, and gains nothing.

## Decision

`PlanarImage` is the only pixel format between stages. Each colour component is a `Plane` of bytes, and chroma planes may be smaller than the image. Aligned opaque YCbCr can resize directly to the final chroma grid. RGB output and unaligned composition reconstruct chroma at target luma resolution.

JPEG decoding uses reduced-size inverse transforms (1/2, 1/4, 1/8) where possible. Decision 0018 gives the target margin and measurements.

## Consequences

- Opaque planes use the single-channel kernel. Transparent pictures reuse a single coverage calculation across colour planes. Decision 0018 gives the scratch-space bounds for both pass orders.
- JPEG can require full resolution when the target and margin exceed half the stored size.
- PNG pixels must be split into planes when read and joined when written.
- Resampling uses stored values. High-contrast fine detail can appear darker than with linear-light filtering.
- CMYK and profiles requiring a colour transform use RGB. Transparency alone does not require RGB.
