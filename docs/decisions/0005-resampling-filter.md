# 0005. Resample with cubic convolution

We use the piecewise kernel from R. G. Keys, *Cubic Convolution Interpolation
for Digital Image Processing* (1981), DOI 10.1109/TASSP.1981.1163711,
with parameter −1/2. For absolute distance t the inner polynomial is
1 − 2.5t² + 1.5t³ up to 1. The outer polynomial is −(t−1)(t−2)²/2
up to 2. Beyond that the kernel vanishes.

The four interpolation weights reproduce constants and first moments in
the interior. A three-lobe windowed sinc requires six samples at this
scale. The cubic keeps the footprint smaller and the ramp tests at
256 to 111 and 377 samples stay within one level including the edges.
Its negative lobes can ring near strong transitions. Like other finite
filters it attenuates frequencies above the new Nyquist limit without
eliminating all aliasing.

## Evidence

The generated landscape includes grain, textured slopes, a sky gradient
and sharp fruit silhouettes. At 360 × 240 to 137 × 91, absolute differences
from an independent implementation were as follows (maximum / mean in
8-bit levels, 12,467 samples per plane).

| Filter | Y | Cb | Cr |
|---|---|---|---|
| Three-lobe windowed sinc | 7 / 0.42191 | 3 / 0.14173 | 7 / 0.24930 |
| Bicubic | 0 / 0 | 0 / 0 | 1 / 0.00008 |

This supports the shorter filter for photographic content on this example.
Fine text and line patterns still need the visual comparison of the load test.
Run `tests/fixtures/processing/generate.py` to regenerate the planar fixture.

## Coordinates and arithmetic

For ratio r = input picture extent / output picture extent in plane
samples, sample i maps to (i + 0.5)r − 0.5. For example, 101 to 81
pixels gives the same ratio as 50.5 to 40.5 chroma samples. A final
partial output sample can put its centre beyond the source array.
Limit that coordinate to the outer edge of the last stored sample.
Truncate support at the edges and normalize the remaining weights.
Only whole extents allow reflection of the left windows to the right.

Widening for reduction is our design. Output samples are r input
samples apart, so the new Nyquist frequency is 1/(2r) cycles per input
sample. Scaling a kernel K to K(t/r)/r compresses its frequency response
from H(f) to H(rf) while conserving the integral. The factor 1/r
cancels in discrete normalization. We therefore divide distances by
max(1, r), retaining the original interpolation kernel for enlargement.

Round cumulative normalized weights in Q20 and difference adjacent sums.
The last sum is exactly 2²⁰. Mirrored pairs share the centre window's
budget equally, with any remainder on the central tap.

For each window sum the absolute integer weights in 64 bits. Even
2³¹ terms of magnitude 2³¹ fit. Require this sum to be at most
floor((2³¹ − 1 − 2¹⁹) / 255). Every partial sum, including any SIMD
lane or horizontal reduction, is then bounded by 255 times that sum,
leaving room for rounding. Mirroring preserves the bound. Check the
product of window count and support against array capacity by division
before allocating. The whole-extent centre numerator fits in a signed
64-bit integer since only the first half of the windows is evaluated.
Identical axes skip coefficient generation entirely.

## Pass order and storage

Filter horizontally first so contiguous input samples feed the dot
products and every intermediate row has the output width, usually
smaller than the input width. Round and saturate after each pass.
During vertical reduction each source row contributes to all currently
open output windows before we discard it. Window starts and ends are
nondecreasing. Count the maximum overlap at window starts and reuse
that many accumulator rows cyclically. The kernel spans four output
spacings regardless of reduction, so overlap stays bounded. During
enlargement many outputs can overlap but each needs only a few inputs.
Cache those horizontal rows cyclically and accumulate one output at a
time. Both paths use pooled storage and filter each input row once.
Accumulator width times overlap fits because overlap cannot exceed
output height and the destination plane already holds at least that
many samples. For enlargement the cached row count cannot exceed
source height, which in turn cannot exceed output height.

## Range conversion

ITU-T T.871 defines the full-range input. ITU-R BT.601-7 section 2.5.3
and Annex 1, Table 3, item 8 give nominal intervals 16–235 for luma
and 16–240 for chroma.
Map both full-range endpoints linearly and round to nearest. Neutral
chroma 128 remains 128. Independent output ownership also preserves alpha.

## Paired arithmetic

Keep Q20 for both axes. Discarding six bits trades a little precision for
a smaller coefficient, but errors near a half-integer can reverse a rounding
decision. The negative lobes of the second pass can amplify that difference.
Instead split each integer coefficient w exactly into 64h + l, with
h = floor((w + 32)/64) and −32 ≤ l ≤ 31. The two signed 16-bit streams
feed paired multiply-adds. Integral reductions often have zero residuals
in the interior. Constant planes retain the exact weight sum 2²⁰.

Use this representation only for windows of at most 512 taps with
sum |w| ≤ 1.5 × 2²⁰. Thus sum |h| ≤ 24,576 + 256 = 24,832 and
sum |l| ≤ 16,384. Both coefficients and both partial dots fit, even
with the centred 16-bit inputs in decision 0018. For bytes,
255 × (64 × 24,832 + 16,384) is below 2³¹, including room for
the half-unit rounding term. Other windows use the original Q20 path
with its checked absolute sum. This includes a 65,535-to-1 reduction,
where most individual weights are small and rounding them to Q14
could remove many taps. Neither the support nor the filter changes.

Pad with zero weights to match a vector load, shifting the whole window
left at the right boundary. The last sample read is at most source width
minus one. Decline packing when the padded width cannot fit. For short
windows on AVX2, shuffle eight sample pairs into output order and keep
eight independent sums. For 16 and 32 taps combine four outputs per
horizontal reduction. With 128-bit lanes use signed pair products on
x64 and widening multiplies with pairwise addition on Arm64. The scalar
reference uses unsplit weights. Vertical accumulation still uses Q20
and streams contiguous lanes. Saturating packs put the bytes back in
spatial order, including at the end of an inset destination row.

A trial of the eight-output shuffle on 2400×1600 to 1600 wide changed
the opaque old/new time ratio from about 2.2 to 7.7. For 400 wide,
grouping four padded 32-tap windows raised the ratio from about 4.6 to
10.7. These short trials informed the choice. The table below uses
longer comparisons.

## One-thread measurements

Release build on an i7-12700H, Windows x64, AVX2, tiered compilation
disabled. Each case warmed both versions, then alternated the previous
and current implementations nine times each in one process. Entries
are median elapsed milliseconds. Dimensions are width × height.
Each input was three full byte planes filled from a seeded generator (seed 1981).
Target height rounds to the nearest pixel with halves rounded up.
The timer covers allocation, filter planning and scaling. It excludes
source generation, decoding, encoding, disposal and comparison. The
machine was shared, so compare paired columns within a row. Decision
0018 reports the corresponding alpha and composition measurements.

| Source | Target | Old opaque | New opaque | Old / new |
| --- | --- | ---: | ---: | ---: |
| 4000×3000 | 1600×1200 | 457.216 | 59.617 | 7.67× |
| 4000×3000 | 600×450 | 243.731 | 12.398 | 19.66× |
| 4000×3000 | 400×300 | 218.374 | 22.080 | 9.89× |
| 4000×3000 | 100×75 | 219.768 | 13.980 | 15.72× |
| 2400×1600 | 1600×1067 | 94.057 | 10.517 | 8.94× |
| 2400×1600 | 600×400 | 96.109 | 5.918 | 16.24× |
| 2400×1600 | 400×267 | 101.735 | 5.438 | 18.71× |
| 2400×1600 | 100×67 | 91.293 | 10.968 | 8.32× |
| 800×600 | 1600×1200 | 45.986 | 3.796 | 12.11× |
| 800×600 | 600×450 | 11.230 | 1.252 | 8.97× |
| 800×600 | 400×300 | 16.061 | 0.932 | 17.23× |
| 800×600 | 100×75 | 9.389 | 0.481 | 19.52× |
| 300×200 | 900×600 | 11.328 | 1.108 | 10.22× |

The maximum byte difference was zero. In a separate x64 check with
AVX disabled, 2400×1600 to 600×400 took 30.569 → 8.126 ms opaque
and 303.693 → 14.006 ms with alpha. At 1600×1067 the corresponding
times were 88.101 → 22.457 and 714.143 → 62.423 ms. The two
128-bit opaque ratios (3.76× and 3.92×) fell short of 4×. The
1600-wide alpha ratio was 2.78× the new opaque time. Neither input
showed a difference in samples. Decision 0018 has whole
conversions on Arm64.
