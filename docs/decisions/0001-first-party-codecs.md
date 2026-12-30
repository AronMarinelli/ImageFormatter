# 0001: Write the codecs ourselves

Status: accepted, on the condition that a load test shows comparable performance.

## Context

The core of ImageFormatter must not rely on external packages, must be free to use in closed-source products, and must perform comparably to servers built on native codecs. .NET has no cross-platform image codecs: `System.Drawing.Common` works on Windows only. Without a package, JPEG, PNG, GIF and WebP have to be implemented here.

## Decision

Implement the codecs, the resizer and the colour conversions in managed C# from public specifications. Deflate comes from `System.IO.Compression`.

## Consequences

- No native library to ship, patch or license, and no native allocator behind the unexplained memory growth that long-running image servers show on Linux.
- Decoders for untrusted input are bounds-checked by the runtime. That removes most memory-corruption risk, not the risk of excessive memory or time, which limits and fuzzing must cover.
- This is the largest and riskiest part of the project. The VP8 encoder matters most: the specification describes decoding only, so rate control and mode selection are our own design and decide both speed and file size.
- We own the maintenance and security response for these formats.

## If the codecs are too slow

The choice is then between a lower target and an optional, separate package that wraps a maintained native codec. The codecs stay behind an internal seam, so either is possible without changing the public API.
