# 0015. Choose JPEG scans by encoded length

## Input and output

JpegEncoder.Encode accepts opaque Gray or full-range YCbCr, quality 0–100,
JpegEffort.Fast or Thorough, a byte buffer writer, cancellation and optional
JpegSampling.Yuv420 (default) or Yuv444. The caller supplies the chroma
planes at the chosen dimensions, rounding each half up. Keep the input
unchanged until return. A cancelled write can leave a prefix in the writer.
The API stays internal like PlanarImage.

Use JFIF 1.02 (T.871), unitless square pixels and no thumbnail. T.81
Annexes A and B specify block order and marker syntax. Extend partial
blocks by repeating edge samples. For whole dummy blocks in interleaved
scans, repeat the DC predictor with zero AC, avoiding an artificial jump.
Separate AC scans omit those blocks.

## Precision and levels

Apply the T.81 A.3 forward DCT as two transposing matrix products with
the same binary32 addition order in each lane. Round divided coefficients
to nearest, ties to even. For squared spatial frequency r = u² + v² use
5 + 0.62r on luma and 7 + 1.65r on chroma. A circular contour treats both
axes equally. The larger chroma slope spends less on fine colour variation.
The grids at quality 75 span 5–66 and 7–169, protecting the low frequencies
that set brightness and colour across a block. Multiply by (100 − q)/25
above quality 50 and 102/(q + 1) below it. Both meet at two. Round and
clamp to 1–255 for eight-bit tables. Quality 100 still loses precision.

Fast uses one rounding pass. Thorough prices the rounded sequential scan,
then sweeps AC backwards once. Decrementing a magnitude can save bits
at a power of two. Removing a unit also changes the following zero run
or requires an end marker. Include both effects, long zero runs and
amplitude bits, charging absent symbols the maximum 16 code bits.
For magnitude m and unrounded magnitude x in steps, the increase in
squared error is 2(x − m) + 1. Allow 0.064 squared steps per saved bit,
roughly half the high-rate slope ln(2)/6 from variance step²/12 and
rate proportional to −log₂(step). This conservative heuristic limits
loss of isolated details. Rebuild the final tables. The pilot prices
exclude stuffing, progressive grouping and later table changes. DC stays
at nearest rounding.

## Entropy and space

T.81 K.2 gives the extra leaf and length redistribution. Split a shorter
leaf to compensate for merging two overlong siblings. Assign shortest
lengths to most frequent symbols, breaking ties by symbol value, then
use canonical codes (Annex C). Every scan uses its own counts.

Compare sequential coding (Annex F) to spectral selection (Annex G).
Send interleaved DC, luma positions 1–5, each chroma AC band in full,
then luma 6–63. The first five positions complete the first two AC
diagonals. Their dense distribution gets separate prices from the
sparse tail, where runs of empty bands often compensate for the extra
headers. Skip chroma scans for Gray. Prefer sequential on ties.

## Avoiding repeated passes

The DC prediction order is the same in both layouts. Count it once.
Walk set bits of a 64-bit AC map in zigzag order to count both AC
histograms together. At the luma split the sequential zero count
continues across the boundary while the spectral count starts afresh.
Only sequential AC includes end markers for whole dummy blocks. Include
them when pricing the pilot too, since even a single occurrence can
change the code lengths. Traverse the map backwards for refinement.

For each layout add the headers and the sum over symbols of frequency
times code length plus payload bits, rounding up separately for each
scan. This is a lower bound because stuffing can only add bytes. Encode
the smaller bound first. If it still wins against the other bound, the
result is exact. Otherwise count the second candidate including stuffing
and apply the same tie rule. The bit reservoir emits four bytes together
when none equals 255. Inverting the word turns 255 into zero. Subtracting
one per byte sets the high bit of a zero byte, and a borrow into the next
byte can occur only if at least one zero was already present.

Keep the first candidate when its bound is at most 512 KiB. Even if
every byte needs stuffing, one MiB suffices. For larger bounds count
and replay the winner. Only the chosen stream reaches the writer, in
chunks of at most 4096 bytes.

Each block occupies 136 bytes including its AC map. Rent typed pages of
256 blocks (34 KiB), the largest power of two below the plane chunk
size, with a shorter final rental where possible. This keeps indexing
simple and avoids a single array length limit. Storage now grows with
the supplied plane dimensions, including beyond 131072 blocks. Account
for about 3.2 bytes per pixel for 4:2:0 or 6.4 for 4:4:4, plus edge and
page rounding, when setting host output limits.

Fast transforms each block once. Thorough also saves unrounded binary32
coefficients for components of at most 16384 blocks (4 MiB each, enough
for a megapixel). Larger components repeat the transform just once to
refine levels. Neither entropy traversal recalculates coefficients.
AVX2 loads eight samples per interior row and transposes in registers.
Keeping the original multiplication and addition order avoids changing
rounding at half steps. The scalar path uses the same basis.

## Timing and byte checks

On the original encoder, a sample Fast run on the first photograph
spent 21.5 ms transforming and gathering sequential counts, 17.2 ms
gathering progressive counts, 35.0 ms comparing complete streams and
13.1 ms writing the selected file. This motivated sharing statistics
and avoiding the second trial write.

For timing, take photographs 1, 15 and 33 by file number. Request a
2000 × 1500 draft, centre crop with Lanczos resampling to 1000 × 750,
convert to full-range YCbCr and box reduce each chroma plane by two.
Time only Encode at quality 80 on one thread in Release on Windows x64,
tiered compilation disabled, using a preallocated byte writer. Each
entry is the median of 11 calls following three warmups. The shared
machine load varied between runs, so these are indicative timings.

| Photo | Effort | Before ms | After ms | Bytes before and after |
|---|---|---:|---:|---:|
| 1 | Fast | 69.60 | 7.01 | 238243 |
| 1 | Thorough | 88.50 | 15.91 | 223435 |
| 15 | Fast | 47.49 | 5.14 | 95218 |
| 15 | Thorough | 63.89 | 9.75 | 87616 |
| 33 | Fast | 52.74 | 4.93 | 76129 |
| 33 | Thorough | 72.61 | 9.31 | 67657 |

All six files matched byte for byte. Across the photograph measurements
below, the 312 files (17087038 bytes total) and decoded planes also
matched the original implementation exactly. Generated regression cases
compare full file hashes, including a 4097 × 2048 Gray image with 131328
blocks and a 17 × 17 image requiring dummy luma blocks on both axes.

## Photograph measurements

Use 39 sorted photographs, constraining the longer side at zero-based
index i to 200 + (397i mod 901) pixels, without enlargement. Supply
box-reduced 4:2:0 and compare with the independent RGB encoder at default
settings except quality. For each of our scores, bisect reference quality
1–100 and interpolate reference bytes between adjacent integer settings
at equal SSIMULACRA2. Local score reversals can affect the bracket.
All 312 scores were bracketed. The metric warned about a non-D50 ICC
illuminant in input PNG data. Both encoders used the same reference image.

| Effort | Quality | Bytes | Equal bytes rounded | Ratio of totals | Mean ratio | Progressive |
|---|---:|---:|---:|---:|---:|---:|
| Fast | 60 | 1143984 | 1345481 | 0.8502 | 0.8383 | 30 |
| Fast | 75 | 1565331 | 1748202 | 0.8954 | 0.8907 | 34 |
| Fast | 85 | 2173173 | 2360773 | 0.9205 | 0.9217 | 34 |
| Fast | 95 | 4015692 | 4053800 | 0.9906 | 1.0376 | 39 |
| Thorough | 60 | 1026973 | 1270189 | 0.8085 | 0.7964 | 29 |
| Thorough | 75 | 1416523 | 1642995 | 0.8622 | 0.8533 | 33 |
| Thorough | 85 | 1986763 | 2202834 | 0.9019 | 0.8992 | 35 |
| Thorough | 95 | 3758599 | 3805023 | 0.9878 | 1.0210 | 38 |

The grids with simple rounding reach 0.9358 overall by total bytes.
Refinement reaches 0.9179 and helps most at coarse steps. At 95,
Thorough exceeds parity by mean per-picture ratio. These measurements
support the combined choices without isolating the effect of the grids.

Independent planar decoding differed from the project decoder by at most
one level on those files and 90 generated cases spanning both samplings,
Gray, 1×1, odd sizes and 65535 on either axis.

Build tests/fixtures/jpeg-encoder/Probe.csproj in Release from the root.
Run the following in short batches with Python 3.11, NumPy, the imaging
module used by the script (12.3), the independent video decoder on PATH
and an absolute metric executable path. The range is half open. Repeat
with successive pairs up to 39. The negative start selects generated cases.

```sh
python tests/fixtures/jpeg-encoder/measure.py "$METRIC" "$PHOTOS" 0 2
python tests/fixtures/jpeg-encoder/measure.py "$METRIC" "$PHOTOS" -1 0
```
