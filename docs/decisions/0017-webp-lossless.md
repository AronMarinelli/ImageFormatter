# 0017. Encode lossless images and separate transparency

Use RFC 9649 sections 2.3–2.7, especially 2.7.1.2, and 3.4–3.8.
Keep all entry points internal to the imaging assembly. WebPLossless.Encode
writes the complete still image. Its preservation flag retains RGB even
where alpha is zero. Otherwise zero those channels to merge hidden colours.
EncodeAlpha returns the ALPH payload including the method byte. WriteExtended
accepts the finished VP8 payload without its tag, size or padding and checks
the key-frame signature and dimensions. The caller supplies a trusted,
complete frame. For opaque images the caller must use a simple VP8
container instead. The caller owns the source and sink.

## Choosing the representation

Measure up to 257 distinct colours. Below 16384 pixels or with at most
128 colours, use the graphics search. Otherwise sample 64 evenly spaced
strips of 128 pixels. Divide each into 16 disjoint sequences of eight.
The first, fourth and last pixels select one of 2048 slots holding
the previous start. Count only exact repetitions of all eight pixels.
This tests whether letter strokes and backgrounds recur even when most
adjacent pixels differ. The sample never produces references.

Use the graphics search if at least half the sequences repeat.
Below one quarter favour prediction. Between those thresholds, allow
graphics when three bins account for at least half the first pixels,
using 1024 multiplicative hash bins. This allows for a small number
of recurring ink and paper colours. A collision can change the choice
of search but cannot affect reconstruction.

Fast predicts then subtracts green. Thorough compares cross-colour after
prediction with subtracting green before prediction. This avoids running
the full graphics search on every photograph.

Elsewhere compare complete streams, preferring the first on a tie.
Include direct coding and, up to 256 colours, sorted palettes. Compare
packed indices with and without tile prediction at higher effort.
Start a second ordering at the most frequent colour and greedily choose
small modular channel steps. Discount each candidate by eight times the
integer log of one plus its horizontal and vertical adjacency count,
so repeated boundaries can outweigh small colour differences. For
small pictures also try reverse and unsigned orders. For three or four
colours try repeated final entries to allow fewer pixels per byte.
These entries cost bits but can preserve repeated shapes across rows.
Stop after direct and indexed coding on solids and small images with
17–256 colours.

Minimize absolute green error in 16-square tiles among prediction
modes 12, 7, 1 and 2. Green is available even for alpha-only data.
Fit red and blue independently to signed green residuals over 32-square
tiles by least squares through the origin. Quantize slopes in eighths
to reduce variation in the side image. Vector scoring, prediction and
colour subtraction operate on four pixels at a time and use scalar tails.

## References and codes

Use the bounded chain and one-step lazy match of RFC 1951 section 4
with the units and limits of RFC 9649 section 3.6. For each transformed
input build a chain keyed by three consecutive
pixels. With at least eight chain probes include the remaining length
of a flat run in the hash, capped at 4096, to find aligned ends quickly.
Probe above and left first. For graphics probe the next ten offsets in
RFC 9649 figure 20 as well. Textured pictures use one or four chain
probes. Small graphics use one. Use eight for auxiliary images and
large images with up to 128 colours, whether stored directly, indexed or
predicted. Allow 512 on other graphics to find repeated strokes across long
rows of text. Noise in a few colours fills every chain, so each pixel earns
16 steps and a comparison costs one step more per 32 equal pixels. While more
has been spent than earned, search eight deep. Text, tables, charts and icons
keep their exact size under this rule, and the worst constructed picture of
2.8 million pixels went from 12 to about 2 seconds.
Stop at 4096 pixels per match or the distance limit. Prefer the first
longest match of three or more. Defer one pixel only for a longer
match starting there. The match array is final before any histogram,
cache or prefix trials. No price enters the parse.

The local hash uses the upper and lower words of the fractional
golden ratio scaled by 2⁶⁴, 0x9e3779b9 and 0x7f4a7c15, as two
different odd multipliers. The final multiplier 2654435761 is the
upper word minus eight, another odd value. Odd multiplication modulo
2³² preserves distinct single-word inputs before truncation. Mixing
different positions with different factors prevents swapping nearby
colours from always giving the same key. These choices also serve
the sample table. The on-wire colour cache uses the separate multiplier
specified in RFC 9649 section 3.6.2.3.

For textured data classify 16-square tiles by mean integer log
magnitude of green and blue residuals sampled on alternate rows.
Use only occupied groups, up to twelve. For graphics compare a single
group with up to five green-based groups, including the map cost.
Screen caches on all unmatched pixels with updates from every pixel.
Try those hitting over two percent. Skip caches on packed indices.

Use symbol order to break equal-weight ties in the canonical trees.
Raise minimum positive weights until depths fit. For compact headers
try several higher floors and filling isolated gaps. Include both
header and data bits when selecting a tree for the fixed symbols.
Compare explicit lengths with repeat coding. Omit trailing zero lengths
when the shortened run count should save bits.

## Resources

Reject a request before allocating if its working byte budget is below
2 MiB plus 96 bytes per pixel. This conservative reservation covers live
requested buffers including up to four four-byte planes per pixel,
12 bytes of chain and match storage, and room for auxiliary images,
retained streams, scratch and bitstream pages. A literal needs at most
60 bits. A copy needs at most 58 bits for three or more pixels. The
fixed allowance covers the 65536 hash heads and bounded prefix tables.
The budget excludes the input, caller's destination, pool bucket slack,
runtime overhead and garbage awaiting collection.

After the initial small buffer reaches 64 KiB, seal each full page.
Header trials share sealed pages and copy only the unfinished tail.
Flattening, plane copies and output use cancellation checks at most
64 KiB apart. Clear packed indices one row at a time. The chain and
match arrays need no full initial clear because every accessed entry
is assigned during parsing, including explicit empty matches at the
last two positions. A cancelled write can leave partial output.
The runtime allocator, scheduling and caller's buffer writer remain
outside the encoder's control.

## Separate transparency

The transparency next to a lossy picture is one byte per pixel. It first went
through the encoder above as a picture of four bytes per pixel, with its
reservation of 96 bytes per pixel. A result of 3200×2400 then did not fit the
default working budget, and took several times as long as an opaque one.

AlphaEncoder therefore writes this plane by itself, with only the parts of the
format that a single channel can use. The ALPH stream omits the lossless image
header.

- Up to 16 levels, store palette indices of one, two or four bits. Thorough
  compares this with the filters below.
- Otherwise use one of the four filters of RFC 9649 section 2.7.1.2. Compress a
  sample with each, eight bands of sixteen rows, and take the smallest. Thorough
  compresses the whole plane with the best two, each with the search of Fast and
  a deeper one, because longer matches do not always give a smaller file. An estimate from the differences
  between neighbours was faster but chose badly on soft shadows, up to 20% larger.
- Store the plane as it is when nothing is smaller.

Search matches as above, over the greatest distance the format allows and with
at most 32 probes, or 128 for Thorough. A copy of a nearby pixel needs four
samples and any other eight. These are fixed numbers. As above, no price
enters the parse. Each pixel earns one probe, or four, so that noise in a few
levels cannot make the search slow. After 128 places without a match, search
every second place, and so on up to every eighth.

The working budget is 6 bytes per pixel plus at most 6 MiB: 1 for the filtered plane, at
most 2 for matches because one takes eight bytes and covers four samples, 1 for
the best result and 2 for the next while its pages are joined. The search table
takes 4 MiB.

Planes of 3200×2400, one run each on a busy machine, against the encoder above:

| Plane | Effort | Bytes | ms | Allocated MB |
|---|---|---:|---:|---:|
| Shadow | Fast | 221446 → 260093 | 6752 → 162 | 836 → 14 |
| Feathered edge | Fast | 384688 → 442192 | 3038 → 455 | 497 → 16 |
| Feathered edge | Thorough | 384688 → 435662 | 32127 → 1472 | 2590 → 17 |
| Radial fade | Fast | 223040 → 215287 | 1491 → 274 | 488 → 14 |
| Radial fade | Thorough | 183121 → 209899 | 27248 → 661 | 2460 → 15 |

Soft fades lose the tile prediction of the encoder above. For the shadow that
adds 4% to the complete file. Ten kinds of plane at 1500×1000 became 18% smaller
together with Fast and 2% with Thorough, mostly because a photograph used as
transparency was stored as it is before. Cut-outs, hair and lettering changed by
less than 5%. The worst were a radial fade, 33% larger with Fast, and a straight
gradient, which went from 133 to 595 bytes.

A server that makes several different results of 3200×2400 at once, in a new
process, with the peak of its memory:

| Picture | At once | Before, slowest | Peak MB | After, slowest | Peak MB | Opaque, slowest | Peak MB |
|---|---:|---:|---:|---:|---:|---:|---:|
| Shadow | 1 | 9.4 s | 411 | 3.2 s | 174 | 2.4 s | 138 |
| Shadow | 4 | 15.8 s | 1627 | 3.9 s | 443 | 2.8 s | 370 |
| Shadow | 8 | 21.6 s | 2975 | 4.5 s | 924 | 3.0 s | 680 |
| Cut-out | 1 | 6.3 s | 377 | 1.8 s | 169 | 1.9 s | 143 |
| Cut-out | 4 | 7.5 s | 1394 | 3.1 s | 439 | 2.5 s | 350 |
| Cut-out | 8 | 9.2 s | 2865 | 3.3 s | 927 | 2.5 s | 680 |

The process takes 64 MB before the first request, and the first request includes
compilation. What transparency still adds in time is resizing a fourth plane
with weighted colours, and this encoder.

An independent decoder returned every sample of 2092 planes with both efforts:
widths from 1 to 17, sides up to 16383, from one level to noise, and copies from
the greatest distance the format allows.

## Earlier measurements before repeat sampling

Build the imaging assembly in Release and run
`python tests/fixtures/webp-lossless/check.py` from the repository root.
For photos supply the directory and zero-based starting index in steps
of five. The script resizes to fit 800 square, compares default lossless
output using a black box, and checks decoded RGBA including hidden colour.
For extended output it compares against the independently decoded VP8
frame with original alpha. No photographs are redistributed.

Ratios divide total file bytes by total reference bytes. Times are rough
total milliseconds on a shared machine. Memory is mean cumulative managed
allocation in decimal MB per call, including the sink, excluding the input.
It is not peak resident memory.

Add a third argument `fixed` after the photo directory and starting
index for 800×600 centre crops. Both runs use the enlarged corpus and
the same one-thread encoder harness. The original implementation was
rebuilt after rebasing. Timings include the first call in each batch,
so compilation and competing jobs can affect them considerably.

Timers around the original stages on one photograph showed 200 ms
for match search, 76 ms for cache trials and 14 ms for the direct
stream on one Thorough candidate. This motivated selecting the
photographic path before searching and writing fewer complete streams.

Each pair below gives the original and revised measurements.
The 800×600 row is a separate trial using the first five photos.

| Group | Count | Reference bytes | Effort | Bytes | Ratio | Total ms | MB per image |
|---|---:|---:|---|---:|---:|---:|---:|
| Photos | 39 | 14985860 | Fast | 15956726 → 16052900 | 1.0648 → 1.0712 | 13889 → 3463 | 52.11 → 12.21 |
| Photos | 39 | 14985860 | Thorough | 15773422 → 15931432 | 1.0526 → 1.0631 | 45649 → 6825 | 133.15 → 21.72 |
| 800×600 | 5 | 2649556 | Fast | 2775922 → 2784120 | 1.0477 → 1.0508 | 2428 → 411 | 67.17 → 14.46 |
| 800×600 | 5 | 2649556 | Thorough | 2746390 → 2760236 | 1.0365 → 1.0418 | 8068 → 1171 | 175.95 → 25.56 |
| Drawings | 12 | 49164 | Fast | 57156 → 51106 | 1.1626 → 1.0395 | 529 → 1009 | 15.04 → 13.84 |
| Drawings | 12 | 49164 | Thorough | 55244 → 51058 | 1.1237 → 1.0385 | 1448 → 3030 | 27.50 → 33.81 |
| Screens | 12 | 27852 | Fast | 31692 → 28570 | 1.1379 → 1.0258 | 349 → 615 | 13.79 → 14.67 |
| Screens | 12 | 27852 | Thorough | 30172 → 28474 | 1.0833 → 1.0223 | 1010 → 2283 | 28.19 → 33.47 |
| Text | 12 | 76256 | Fast | 87126 → 79754 | 1.1425 → 1.0459 | 564 → 883 | 18.64 → 17.35 |
| Text | 12 | 76256 | Thorough | 81750 → 79644 | 1.0720 → 1.0444 | 1485 → 3184 | 34.54 → 41.98 |
| Icons | 12 | 3114 | Fast | 3260 → 3072 | 1.0469 → 0.9865 | 23 → 73 | 1.50 → 4.07 |
| Icons | 12 | 3114 | Thorough | 3260 → 3072 | 1.0469 → 0.9865 | 67 → 168 | 3.93 → 9.75 |
| Solids | 4 | 178 | Fast | 174 → 174 | 0.9775 → 0.9775 | 49 → 22 | 6.55 → 2.88 |
| Solids | 4 | 178 | Thorough | 174 → 174 | 0.9775 → 0.9775 | 120 → 24 | 13.00 → 3.25 |

The four graphics groups each come within 1.05. Additional search
and header trials increased graphics time and often allocation.
The largest solid excess was two bytes. One 97-square icon took
524 bytes against 514. All other icons were within two bytes or smaller.
The overall Thorough photo size still exceeds 1.05.

Mean time at 800×600 was 82 ms Fast and 234 ms Thorough, including
first calls of 225 and 562 ms. The next four calls averaged 46 and
152 ms. The corresponding original five-call means were 486 and
1614 ms. These are observations on a shared machine.

## Repeat sampling and cancellation checks

For the additional lettering set run `check.py --lettering`. Generate
twelve text pages and twelve screens, each with a different combination
of 12, 19 or 27 pixel letters, dark or light ink and a solid or transparent
background. Use complete RGBA comparisons, including hidden samples.
The search decision was fixed before measuring this set. The seven
review cases per group were available during development. Their text
and screens include eleven through seventeen pixel letters. The two
largest misses in the review, cases 1880 and 1881, changed from
6738/6178 to 3990/3958 bytes and 11768/10976 to 5996/5996 bytes
respectively (Fast/Thorough).

Ratios are total bytes divided by the default lossless reference
total. Times are total milliseconds per group on a shared machine.
Allocation is mean managed MB per encode in decimal units. The graphics
search costs extra time on the cases previously routed to prediction.

| Set | Count | Reference | Fast bytes | Ratio | ms | MB | Thorough bytes | Ratio | ms | MB |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Held-out screens | 12 | 75574 | 77432 | 1.0246 | 634 | 11.48 | 77382 | 1.0239 | 2199 | 29.40 |
| Held-out text | 12 | 55284 | 57760 | 1.0448 | 962 | 13.13 | 57760 | 1.0448 | 2614 | 33.74 |
| Review screens | 7 | 33926 | 35588 | 1.0490 | 316 | 9.33 | 35588 | 1.0490 | 1113 | 23.48 |
| Review text | 7 | 22348 | 23510 | 1.0520 | 375 | 11.21 | 23242 | 1.0400 | 1134 | 27.47 |
| Review drawings | 7 | 38612 | 38320 | 0.9924 | 1411 | 8.46 | 38260 | 0.9909 | 2338 | 20.87 |
| Review icons | 7 | 1004 | 896 | 0.8924 | 172 | 3.31 | 894 | 0.8904 | 218 | 11.70 |
| Review photos | 7 | 3808280 | 3988574 | 1.0473 | 554 | 13.53 | 3961148 | 1.0401 | 1748 | 23.63 |

A separate comparison alternated the previous and current encoders
in the same process, reversing their order each picture. After one
warm-up, run the seven 800×600 review photos three times. The encodings
were identical. Mean Fast time changed from 97.6 to 98.3 ms (+0.7%),
and Thorough from 270.3 to 281.1 ms (+4.0%). The corresponding medians
were 85.4 to 83.0 ms and 238.5 to 254.5 ms. These timings are sensitive
to scheduling.

On the larger set of 39 photos fitted inside 800 square, both efforts
again produced identical bytes before and after the change. Alternate
the encoders for one run in each of three batches of thirteen, warming
up with the last image in each batch. Average times changed from
106.4 to 104.6 ms Fast and from 276.4 to 277.5 ms Thorough. The original
graphics corpus also retained its aggregate byte counts in every group.

Run `check.py --alpha` to regenerate the constant-colour 97×73 key
frame in `slopes.vp8` and independently decode both efforts on four
alpha planes. Thorough selects the unfiltered, horizontal, vertical
and gradient methods in that order. Tests in the imaging project
also check the filter byte and every decoded sample.

Run `check.py --cancel Fast` or `check.py --cancel Thorough` with
several GB available. On a 10000×5000 RGB noise image, time from
request to catching cancellation was 0.06–2.85 ms at delays of 25,
300, 950, 2100 and 4000 ms. Thorough also stopped in 0.16 ms at the
7000 ms delay. Fast had already completed. Sampled delays cannot
establish a worst-case bound.
