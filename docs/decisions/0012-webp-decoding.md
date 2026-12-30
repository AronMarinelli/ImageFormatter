# 0012. Decode the first WebP frame in its stored colour model

Status: proposed.

The internal WebPDecoder.ReadHeader scans the RIFF chunks without allocating
pixel storage. WebPHeader borrows the input for IccProfile and Exif. Copy those
spans before releasing the source if the metadata must outlive it. They are the
first chunks of their kind (RFC 9649 section 2.7.1.4 and 2.7.1.5), and orientation
and colour are taken from here so that no second reader can disagree. HasAlpha
reports the header indication or a partial canvas. VP8L can contain transparency
even when the hint is clear, so Decode checks the samples in that case.

Decode takes the source span, DecodeLimits and a cancellation token. The caller
owns the returned PlanarImage. The pixel limit applies to the canvas. Working
storage includes padded rows, output planes, block contexts and filters,
transform maps, entropy groups and caches. Reserve variable storage as the
stream describes it. Only the main lossless image may introduce a prefix map.
The scan limit is specific to multi-scan codecs.

RFC 9649 sections 2 and 3 define the container and lossless coding. Use the
first ANMF rectangle at twice the stored offsets on transparent black. The
animation background colour and subsequent frames have no effect. Even offsets
preserve chroma alignment. Outside a lossy frame that is smaller than the
canvas, repeat the chroma of its edge. Enlarging the chroma planes reads past
the frame, and any other value there would tint the visible border. Compressed ALPH uses the green samples of a
lossless stream with implicit dimensions. Undo the alpha filter and leave
level-reduced values as encoded. Lossless colour stays in RGB. A packed
temporary plane permits overlapping copies and neighbour prediction before
splitting channels. Reverse green subtraction adds bytes modulo 256, so a
vector byte addition and the scalar tail agree even at overflow.

RFC 6386 sections 7–16 define the key-frame syntax, residuals, reconstruction
and filtering. Use the coded dimensions and ignore the VP8 display scaling
bits as usual for WebP. Reconstruct full macroblocks before filtering so the
next prediction sees unfiltered edges. Crop to the visible area after filtering.
Return video-range YCbCr with half-resolution chroma and fractional extents
for odd dimensions. No reduced decode is offered.

The fixture generator writes length-prefixed pairs of container bytes and
planar reference samples. Run generate.py with the shared encoder path as its
argument to include the filter configuration matrix. Lossy reference planes
come directly from an independent decode without an RGB conversion. Lossless
and alpha references are the generated samples. The tests compare every byte.

## Reader compatibility

An odd chunk can have a nonzero alignment byte. At the end of the file that
byte may be absent whether or not RIFF counts it. An unknown chunk before
a simple image can be skipped without changing the interpretation of the
image. VP8X declares the canvas and must occur at most once, as the first
chunk. These exceptions do not permit missing payload bytes. The reader
still rejects chunks that overrun their container, conflicting dimensions,
duplicate image data, incomplete prefix trees and a lone symbol whose code
length exceeds one (RFC 9649 section 3.7.2.1). Only the first animation
frame is decoded. Later frame payloads are skipped.

## Working storage and throughput

Three bands of macroblocks suffice for VP8. While the current band needs
the unfiltered samples above it, filtering the preceding band can change
the bottom edge of the band before that. Once those edges are final, copy
the visible rows to the output and reuse the oldest band. Both filter types
process eight adjacent edges at once, transposing a square for vertical
edges. A 64-bit arithmetic window keeps the high byte aligned with the
normalised range. Count leading zeros to compute each shift.

VP8L uses a low-bit-first window. Each prefix group needs at least 20 bits
for five simple codes. Check that bound before reserving group storage.
A table of up to nine bits resolves short codes and the canonical counts
resolve longer ones. Charge both to the working limit. Overlapping copies
double the completed prefix within a row. Cache updates follow the final
period in stream order because different colours can share a slot.

The final packed VP8L plane groups complete logical rows into pool-sized
bands when the ordinary stride leaves a partial chunk. At 4000 pixels wide,
four rows occupy 64000 bytes of a 64512-byte band. Keeping the remaining
512 bytes lets the pool reuse the band after disposal. Charge the complete
bands including the last one to the working limit. If they would exceed the
remaining budget, keep the compact layout.

Run compare.py to generate the optional extra.bin comparison corpus and
the committed overlap.bin regression case. Only the small case belongs in
version control. The test reader includes extra.bin when present.
