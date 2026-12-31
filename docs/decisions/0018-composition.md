# 0018. Compose in the stored colour model

Status: accepted.

## Boundary

Composition.Identify reads signatures, headers and metadata. Unsupported is a
format result. A broken recognised header throws InvalidImageException.
HasAlpha means signalled or possible transparency. A header cannot establish
that any pixel actually uses it, particularly with the advisory VP8L bit
(RFC 9649 §3). GIF inspection skips length-prefixed sub-blocks to count
images and locate transparency and loop extensions (GIF89a §§18–23, 26).
Damage after the start of an image ends the count without an error, because
only the decoder knows which frames are usable.
PNG inspection includes tRNS and acTL before IDAT (PNG third edition §11).

Composition.Encode borrows immutable bytes and the destination writer for
the call. False means unsupported. Layout is already in oriented pixels.
The caller supplies the background, including the matte RGB for JPEG,
quality, format choices and limits. The destination owns encoded bytes and
must discard partial output on failure. GIF to GIF preflights block lengths
and loop count, then reads one displayed frame per AddFrame. Other GIF
conversions stop after one MoveNext. Animated WebP uses the existing first
frame reader. No metadata is passed to the encoders.

## Sampling and colour

Exchange target sides before decoding for orientations 5–8 (CIPA DC-008,
tag 274). Use the decoded component extents, including fractional JPEG
edges. With opaque full-range YCbCr or gray, aligned origin and no required
colour transform, resize directly into the final 4:2:0 planes. A trailing
sample shared with padding gets half the picture weight, or a quarter at a
shared corner. Otherwise work at target luma resolution before rotation and
placement. For RGB destinations this lets the cubic filter reconstruct
chroma before ImageColor sees it. Only a colour transform that requires RGB
takes YCbCr through RGB for a YCbCr destination. Convert video levels to full
range for composition and map to video levels on VP8 output (BT.601-7 §2.5,
T.871). VP8 with transparency uses a bare frame and ALPH (RFC 9649 §3.4).

For nonopaque resizing apply the same Keys kernel as decision 0005 to
coverage and coverage times each sample. Keep both signed sums as floats
between passes so a low alpha cannot round a saturated colour to black.
Divide once after the second pass. Unchanged dimensions skip this operation.
For straight sample f over b with byte alphas a and d, the weights are
255a and (255−a)d. Divide the weighted samples by their sum and divide the
sum by 255 for output alpha. For an unaligned canvas, average each actual
2×2 chroma footprint with the resulting coverage as weight. Invisible
padding therefore cannot stain the visible edge. Only actual nonopaque
output gets an alpha plane.

Filtering stored values darkens fine black lettering, fences and highlights
against dark backgrounds. Reducing equal black and white halves from 32×32
to one pixel measured 128. Encoding the linear-light mean of 0.5 in sRGB
would give 188, a difference of 60 codes. Retain stored-value filtering to
avoid a full-resolution colour conversion.

## JPEG scale

Use 1.5 times each requested side, rounded up, for the minimum inverse
transform size (decision 0006). The benchmark can override this for
experiments. Compare against full decode followed by the same filter,
using uncompressed PNG output to exclude lossy encoding. Ten local
photographic samples, nine 1200×600 and one 2000×500, were saved as JPEG
at quality 95. Five included added text and closely spaced diagonal lines.
Output width was 410, preserving aspect ratio.

| Minimum ratio | Mean SSIMULACRA2 | Lowest | Median elapsed ms |
| --- | ---: | ---: | ---: |
| 1 | 87.42 | 78.00 | 16.07 |
| 1.5 | 99.37 | 93.74 | 23.09 |
| 2 | 99.37 | 93.74 | 22.66 |
| Full | 100 | 100 | 23.62 |

At 1 the diagonal strokes showed a changing pattern and small text looked
softer. At 1.5 and 2 the strokes matched the reference on the building
crop. Both chose full decode on nine images and half on one. On a separate
mixed set of ten backgrounds the respective scores were 90.11, 95.39
and 95.53. The higher minimum can double both decoded sides for a small
additional gain. These short single-machine timings are indicative only.

One worker, 410 square contain, quality 75 fast, ten warmup jobs, two
six-second runs per version in reversed order gave 38.59 and 39.41 images/s
before, 32.06 and 31.68 after. The roughly 18% throughput cost coincides
with moving nine pictures from half to full decode and one from quarter
to half. At the old minimum a five-second control gave 41.06 images/s.
There were no failed jobs. Scheduling noise precludes small speed claims.

## Limits and memory

Let S be the source pixel limit and T the maximum canvas area. The source
byte limit bounds scanning, independently of S. A GIF that
becomes a GIF has its own total for all frames, counting the larger of source
and canvas, plus a frame limit and four decoded samples of work per pixel of
that total. Any other result reads one frame against S. Profile limits bound
ICC input separately. Codec working limits apply per stage and are not an
aggregate process RSS cap. The caller must budget encoded input, queued
output and concurrent jobs separately. Decision 0019 does so for all jobs
together, with the sums of WorkingSet.

Release the decoded original as soon as the canvas is drawn. The encoders
do not need it, and for a photograph it is the largest part.

A byte plane costs P(w,h) = 64 ceil(w/64) h bytes before pool overhead.
P is at most 64 times the pixel count even for narrow strips. Decode has
its own working limit. Scaling checks live source and target plane bytes.
For transparency charge what the resizer holds: one row per vertical tap of
four-byte sums for each channel, split into tiles when that is large, or one
row of accumulators when the vertical pass comes first. The filter tables
are linear in the sums of side lengths. Rotation, colour conversion and
composition retain a constant number of target planes. GIF retains a
bounded number of canvases independent of frame count. Lossless WebP
checks 2 MiB plus 96 bytes per output pixel. VP8 with alpha checks at
most 6 MiB plus 6 bytes per output pixel and also buffers one compressed frame. See decisions 0004, 0006 and 0011–0017 for codec
storage. Pool retention, fixed tables, runtime and writer growth are extra.

Fresh processes converting one 4000×3000 source to 410×308 uncompressed
PNG at the original 1× minimum gave the following measurements. Allocations
are managed bytes during the call, including cold start. Peak working set
includes runtime and source bytes. The JPEG decode was one eighth.

| Source | Allocated bytes | Peak process bytes |
| --- | ---: | ---: |
| JPEG | 2,289,200 | 32,374,784 |
| PNG | 38,594,256 | 74,321,920 |
| GIF | 50,673,384 | 100,626,432 |
| WebP lossy | 20,719,024 | 56,655,872 |

## Independent check

A separate program generated 32×32 two-colour stills with an opaque or
transparent right half, decoded the results and compared against its
bicubic resize over RGB (40,100,170). JPEG used opaque input only. Seven
inputs times five outputs at sides 17, 32 and 39 gave 105 cases. Maximum
per-image mean absolute RGB differences in byte levels were 1.23 for PNG,
GIF and lossless WebP, 6.48 for JPEG and 6.50 for lossy WebP. Bounds of 2
and 7 respectively allow for different cubic rounding and, in the latter
case, a subsampled saturated edge plus quantization at quality 90. These
are checks on those patterns, not general fidelity guarantees.

For three-frame GIF and WebP inputs, 30 conversions at the same sizes
produced 36 displayed frames. The GIF outputs kept 70, 230 and 110 ms and
loop count 3. Other outputs had a single frame. An independent decoder
presented the uncovered area of the first WebP frame as opaque black. This
gave up to 73.79 codes of mean error against the coloured matte. Comparing
with the known transparent source outside the 10×32 frame as specified in
decision 0012 instead gave maxima across the animation cases of 0.40 for
GIF, 0.18 for PNG and lossless WebP, 5.97 for JPEG and 5.94 for lossy WebP.

## Shared coverage and bounded scratch space

Use the original pass order, choosing vertical first only when the
intermediate with target height and source width is smaller. A change
of order can affect division by nearly cancelled coverage. Compute
coverage once for all colour components. A stored byte times alpha is
an exact unsigned 16-bit value from 0 to 65,025. Flipping the sign bit
subtracts 32,768 for signed paired multiplication. Add 32,768 times
the unit sum back before the first rounding. This retains the full
colour even at alpha 1.

With the bounds of decision 0005, the two absolute dot sums are at most
32,768 × 24,832 and 32,768 × 16,384, both below 2³¹. Recombine
them in 64-bit integers or binary64. For longer windows split the
unsigned product into high and low bytes. Each byte dot obeys the
original Q20 bound. The unsplit result has magnitude at most 65,025
times the absolute coefficient sum, below 2⁴⁰ and exactly representable
in binary64. Round the first pass to binary32 as before and add second
pass terms in tap order in binary64. Divide by positive coverage before
rounding to bytes. Nonpositive coverage gives zero. Tests compare against
the original arithmetic, including faint magenta beside invisible green
and constant saturated colour at every alpha from 1 through 8.

For horizontal-first resizing keep a ring of filtered rows in a single
plane. Each row has one float strip per component and one for coverage.
A source row enters the ring only when needed. Tile over output columns
when the full ring and its double accumulators would exceed the original
eight-byte intermediate allowance. At least one column fits the minimum
64-byte stride. A single column requires at most five accumulator values of fixed overhead.
Reconstruct subsampled source rows into reusable scratch before weighting.
For vertical-first resizing keep one double accumulator per channel and
source column, then filter the result into 128-column output strips.
Charge the ring, twice the accumulators because the pool can round their
length up to a power of two, and one expanded source row. Check the sum
against the working limit before renting planes.

On AVX use registers through the division for RGB windows up to six
rows when the width is divisible by four. A four-row trial on 800×600
to 1600 wide reduced the alpha time from about 50 to 21 ms. Increasing
the window to eight hurt the 2400×1600 to 1600 case, so keep six.
Wider windows use vector accumulation in a reusable row buffer.

For an opaque matte, the numerator plus 128 and its high byte fits
in 16 bits. Shifting that sum right by eight implements rounded division
by 255. Chroma uses actual coverage over a 2×2 block, duplicating a
missing final row or column equally. The sum is at most 260,100 and
the weight at most 1,020. After adding half the weight, binary32
represents the numerator exactly and the distance of any nonintegral
quotient to an integer is at least 1/1,020. Truncating the quotient
therefore gives the scalar result. Zero total coverage gives neutral chroma.

For inverse range conversion subtract 16 with saturation and add a
rounded product using 5,386/32,768 for luma or 4,535/32,768 for chroma.
The test checks all 256 codes. RGB conversion uses the upper product
bits of 281,474,977, the ceiling of 2⁴⁸/1,000,000. For numerators
through 256,000,000 the error is less than one millionth, so the
integer quotient is exact.

## One-thread measurements with alpha

Decision 0005 gives the sampling protocol. Add a fourth independently
generated plane of uniform random byte values for alpha. The last two columns compare
alpha time with opaque time on the same input size. The earlier series
preceded changes to 128-bit kernels and tails. The final series partly
overlapped verification on the shared machine. All values except ratios are milliseconds.

| Source | Target | Old alpha | New alpha | Old / new | Alpha / opaque | Earlier ratio |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 4000×3000 | 1600×1200 | 1790.825 | 100.073 | 17.90× | 1.68× | 1.93× |
| 4000×3000 | 600×450 | 831.441 | 29.050 | 28.62× | 2.34× | 2.26× |
| 4000×3000 | 400×300 | 689.568 | 34.832 | 19.80× | 1.58× | 1.63× |
| 4000×3000 | 100×75 | 1057.482 | 21.879 | 48.33× | 1.57× | 1.31× |
| 2400×1600 | 1600×1067 | 699.587 | 32.853 | 21.29× | 3.12× | 2.18× |
| 2400×1600 | 600×400 | 347.048 | 14.632 | 23.72× | 2.47× | 1.38× |
| 2400×1600 | 400×267 | 426.879 | 15.015 | 28.43× | 2.76× | 1.92× |
| 2400×1600 | 100×67 | 517.250 | 15.257 | 33.90× | 1.39× | 1.47× |
| 800×600 | 1600×1200 | 217.649 | 9.951 | 21.87× | 2.62× | 1.72× |
| 800×600 | 600×450 | 52.687 | 2.740 | 19.23× | 2.19× | 2.03× |
| 800×600 | 400×300 | 41.073 | 1.931 | 21.27× | 2.07× | 2.34× |
| 800×600 | 100×75 | 29.082 | 0.924 | 31.47× | 1.92× | 1.88× |
| 300×200 | 900×600 | 46.536 | 2.499 | 18.62× | 2.26× | 1.98× |

These separate measurements use images already at the target size.
Each cell gives the old and new median in milliseconds. Range scales
three full planes from video to full levels. Colour converts RGB to
full-range YCbCr. Both include copying the input to owned output planes.
Matte composites over opaque black. Chroma composites over a transparent
background and halves two channels with coverage. It includes the canvas
copy and is independent of the matte timing.

| Source | Target | Range | Colour | Matte | Chroma |
| --- | --- | ---: | ---: | ---: | ---: |
| 4000×3000 | 1600×1200 | 21.351 → 1.213 | 8.846 → 2.542 | 13.793 → 1.229 | 67.508 → 2.620 |
| 4000×3000 | 600×450 | 2.601 → 0.222 | 1.080 → 0.358 | 3.883 → 0.481 | 7.332 → 0.288 |
| 4000×3000 | 400×300 | 1.004 → 0.076 | 0.400 → 0.126 | 0.621 → 0.059 | 2.853 → 0.093 |
| 4000×3000 | 100×75 | 0.063 → 0.008 | 0.036 → 0.013 | 0.045 → 0.008 | 0.221 → 0.015 |
| 2400×1600 | 1600×1067 | 26.800 → 2.351 | 10.254 → 3.309 | 24.619 → 2.109 | 105.607 → 4.192 |
| 2400×1600 | 600×400 | 2.549 → 0.233 | 0.996 → 0.337 | 2.121 → 0.219 | 8.584 → 0.290 |
| 2400×1600 | 400×267 | 1.039 → 0.083 | 0.584 → 0.406 | 0.743 → 0.076 | 3.241 → 0.114 |
| 2400×1600 | 100×67 | 0.085 → 0.011 | 0.041 → 0.017 | 0.087 → 0.013 | 0.330 → 0.025 |
| 800×600 | 1600×1200 | 19.705 → 1.219 | 7.434 → 2.579 | 21.758 → 1.845 | 55.727 → 2.461 |
| 800×600 | 600×450 | 2.545 → 0.217 | 1.031 → 0.342 | 2.919 → 0.277 | 9.655 → 0.313 |
| 800×600 | 400×300 | 0.999 → 0.079 | 0.407 → 0.131 | 0.631 → 0.064 | 2.781 → 0.107 |
| 800×600 | 100×75 | 0.059 → 0.007 | 0.029 → 0.011 | 0.046 → 0.007 | 0.183 → 0.016 |
| 300×200 | 900×600 | 5.155 → 0.312 | 2.057 → 0.625 | 3.150 → 0.296 | 13.319 → 0.527 |

The maximum observed difference across all planes and stages was
zero byte levels, including the edges. Alpha took more than 2.5 times
the opaque time in 3 of the 13 final cases. For light reductions,
more target pixels need a division for each channel. Scheduling makes
small differences especially difficult to interpret.

## Arm64

Whole conversions of one generated picture of 1600×1200, on one thread, in
median milliseconds. The machines are the shared ones of a build service with
two processors each: Arm Neoverse N2, AMD EPYC 9V74 and the older AMD EPYC
7763. Arm64 was measured twice, with differences of at most 3%. The last column
is Arm64 with all vector instructions switched off.

| Conversion | EPYC 9V74 | EPYC 7763 | Arm64 | Arm64, scalar |
| --- | ---: | ---: | ---: | ---: |
| JPEG to WebP, 320 wide | 21 | 30 | 22 | 26 |
| JPEG to WebP, 1200 wide | 70 | 149 | 98 | 143 |
| JPEG to JPEG, 1200 wide | 17 | 25 | 55 | 63 |
| JPEG to PNG, 640 wide | 40 | 49 | 58 | 76 |
| JPEG to lossless WebP, 640 wide | 27 | 36 | 54 | 57 |
| JPEG to GIF, 640 wide | 49 | 67 | 70 | 72 |
| PNG to WebP, 640 wide | 45 | 55 | 69 | 84 |
| Transparent PNG to WebP, 640 wide | 68 | 84 | 105 | 142 |
| WebP to WebP, 640 wide | 38 | 46 | 83 | 95 |

The 149 is probably a disturbance by other users of that machine: with vectors
limited to 128 bits it measured 112. Every result has the same bytes
on all three, with and without vector instructions.

Thumbnails and most other results take about as long as on x64, or half as long
again. Reading WebP and writing JPEG take two to three times as long, because the
JPEG transforms, the range and chroma steps and the reconstruction of WebP have
vector code for x64 only. Adding it for Arm64 changes no result and no API, so it
can follow after version 10.0.0.
