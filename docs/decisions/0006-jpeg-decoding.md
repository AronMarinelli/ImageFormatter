# 0006. Decode JPEG blocks at the requested scale

Status: proposed

## Context

The next stage uses separate planes. Decoding the full picture before reducing it costs memory and work, and rounding a component boundary before resizing can shift its samples relative to the other components.

## Decision

Use the frame width times the component's horizontal sampling factor divided by the product of the largest horizontal factor and the reduction divisor. Keep that quotient as the extent and round up only for storage. Apply the same rule vertically. Interpret three components according to T.872 section 6.5.3 and use full-range YCbCr in the absence of an RGB indication. A file with neither a JFIF nor an Adobe segment also counts as RGB when its components are called R, G and B, because no standard assigns those letters to YCbCr. Reading only the header skips the Huffman tables: a file can hold thousands of them, and none is needed for the size.

### Entropy decoding

T.81 Annex C assigns consecutive codes at each length. For a code of length L, subtracting the first code of that length and adding the number of shorter codes gives its symbol index. Store the difference as a single offset. An eight-bit prefix table handles short codes with the length in the high byte and symbol in the low byte. Reserve zero for a miss because every code consumes at least one bit.

In sequential scans, reading an amplitude immediately follows most codes. A second table indexed by ten bits combines both reads when they fit. Ten bits cover combinations such as a six-bit code and a four-bit amplitude that an eight-bit lookup would miss. At four bytes per entry this costs 4 KiB per table. Each additional prefix bit doubles the storage and the work of filling repeated entries, competing for cache space when several components use different tables.

Bits 0 to 7 contain the symbol, 8 to 15 the total bit count and 16 to 31 the signed amplitude. For n positive amplitude bits, values below 2^(n−1) represent the value plus 1−2^n (T.81 F.2). Replicate each entry over all unused suffixes. A zero entry consumes no bits. Longer codes and incomplete prefixes go through the ordinary symbol reader.

Progressive first scans use the same signed amplitudes. In AC refinement the sign of a newly nonzero coefficient is the one-bit case of that rule, so the same entry gives −1 or +1 before the bit-position shift. Correction bits for existing coefficients and extra bits for end-of-band run lengths have different meanings and are read separately (T.81 G.1.2).

In a progressive AC scan, the end-of-band count cannot cross the restart boundary. Advance the block index by the remaining run in a first scan. For refinement, intersect a 64-bit map of previously nonzero coefficients with the scan band. The set bits in increasing zigzag order locate the correction bits required by T.81 G.1.2.3. The map costs eight additional bytes per block and avoids inspecting all 64 coefficients of a sparse block.

### Incomplete scans

Reject a scan that runs out of bits before decoding every required block
(T.81 Annexes E, F and G). This includes interleaved padding blocks,
restart markers between intervals, amplitude bits and refinement bits
for frequencies discarded at reduced sizes. A short lookahead alone is
harmless when the remaining bits still form the required codes. An
end-of-band run can complete multiple blocks without further symbols.

An upload can be read while it is still growing. Returning a partially
grey image or an unfinished progressive scan would let downstream caches
keep that damaged result even after the upload finishes. Report
InvalidImageException and release the working buffers instead.

Accept zero bytes between the last code of a scan and the next marker.
T.81 B.1.1.2 permits only FF there, but some writers add them and every
sample is already known. Any other byte is damage.

After complete scans, accept a missing EOI marker or its leading FF
alone. Ignore bytes after an explicit EOI. In either case every frame
component must have its first DC scan. A sequential component then has
all its coefficients. A progressive frame declares no count of future
scans. Once all components have DC data, a file cut between complete
scans can be indistinguishable from a deliberately shorter progression
without EOI. Accept that approximation, just as with an explicit EOI
at the same boundary.

### Cut-off files on request

Some sites have originals that were cut off long ago and will never be
complete. AllowTruncatedJpeg shows them. It is off by default because of
the growing upload described above.

The option only applies when the bytes are used up, apart from FF bytes
that would have introduced a marker, and at least one complete unit of
the first scan has arrived. A cut in the header, in the header of the
first scan or in its first unit leaves nothing to show and stays an
error. A marker in the middle of a scan is damage, also when it is EOI,
because such a file claims to be complete.

| Cut in | Result |
|---|---|
| A sequential scan | Units up to the cut, 128 in every sample after it. A unit that arrived in part counts as missing, because it can have brightness without colour |
| The first DC scan of a progressive file | Blocks up to the cut, zero coefficients after it, which also give 128 |
| A later progressive scan | The whole picture, with the refinement up to the cut |
| Tables or a scan header after the first scan, or between scans | Everything from the scans before it |
| Before a component had its first scan | 128 for that component, so a picture with only brightness has no colour |

128 is the middle of the range: grey in YCbCr, RGB and gray, dark grey in
CMYK. A segment between scans whose length reaches past the end of the
file is treated as a cut, unless the file still ends with its end marker. Without
that marker a wrong length cannot be told from a cut. Everything decoded
before the end passed the same checks as in a complete file.

A small file can now take as much time and memory as its header asks,
where it failed early before. The limits for pixels and working memory
hold, and a complete file with empty blocks asks for the same work at a few
bits per block.

The option is part of the cache key when it is on, so that results made
without it stay valid. An original without parameters is
passed on as it is, with or without the option. With parameters that ask
for the original size and format, a cut-off file is encoded again,
because it is not a plain original.

### Progressive storage

Keep each block's nonzero map followed by signed 16-bit values for the Cartesian product of the frequencies that survive averaging on each axis (see Reduced sizes). The map still covers the entire zigzag sequence. Read the amplitude and later correction bits even for a discarded coefficient. Expand one block at a time into a zero-initialized scratch block for the unchanged inverse transform.

| Divisor | Frequencies on each axis | Values | Bytes including map |
|---|---|---:|---:|
| 1 | 0 through 7 | 64 | 136 |
| 2 | 0, 1, 2, 3, 5, 6, 7 | 49 | 106 |
| 4 | 0, 1, 3, 5, 7 | 25 | 58 |
| 8 | 0 | 1 | 10 |

For an amplitude shifted by n bits, later corrections can add at most 2^n - 1 to its magnitude. Every representable multiple of 2^n except -32768 has room for this. If a discarded amplitude reaches -32768, allocate a second map for that component and flag the position. A subsequent correction bit of one must still fail validation. This extra map costs eight bytes per block only on such an input.

### Buffer lifetime and limits

One pool of 63 KiB byte arrays serves all threads and both kinds of storage. The size stays below the large object heap threshold and contains 1008 units of the 64-byte stride alignment. Store only whole rows or whole blocks in each chunk. Rows and blocks that leave up to an eighth of a chunk unused take whole chunks too, which covers nearly every width. Buffers of different widths then use the same chunks one after the other. With exact arrays for them, the pool held the chunks of the decoder while the later stages allocated their own. Use exact arrays for partial tails, for rows longer than a chunk and for those that would leave more than an eighth unused.

Rent the most recently returned chunks first and clear the whole array before use. Allocate only when both stacks are empty, so the pool grows only to concurrent demand. Every 30 seconds, drop the older stack and age the recent one. An unused chunk becomes collectible after 30 to 60 seconds, even during continued work on smaller images. The runtime decides when to release resident pages.

Before allocating the image buffers, charge their actual byte capacities to MaximumWorkingBytes. Rows count like blocks, with their stride as B. For N blocks of B bytes, C = floor(64512 / B) fit per chunk. Charge floor(N / C) * 64512 + (N mod C) * B. Charge the exceptional map before allocating it if needed. The limit covers live buffer capacity, excluding object headers, indexing structures and idle chunks.

A 40-second Linux trial used two processors and four workers on 39 photographs, 33 progressive. Peak resident memory with an 1800m limit was 1087 MB with per-size array rentals, 1262 MB with exact unpooled arrays and 547 MB with shared chunks. Exact lengths alone left reclamation to the runtime. With a 1000m limit the chunked version peaked at 530 MB. Both chunked runs completed without failed jobs. These short trials do not establish a long-term bound.

### Factorising the inverse transform

Derive the following sums directly from T.81 A.3.3. Write θ = π/16 and c(k) = cos(kθ). The one-dimensional basis at position j is cos((2j+1)kθ)/2 for k > 0 and 1/√8 for DC. Multiply each quantizer by the two axis factors at j = 0 once, giving scaled coefficients x(k) for each pass. This moves the frequency-dependent scaling outside the per-block arithmetic. Store both coefficients and quantizers with the horizontal index first so the two vector passes need only one transpose.

Reflection about the centre preserves the even frequencies and negates the odd ones. Compute four even and four odd parts and combine them by addition and subtraction at mirrored positions. For k > 0 let z(j,k) = cos((2j+1)kθ)/c(k). The cosine addition rule gives

    z(0,k) = 1
    z(j,k) + z(j−1,k) = 2 c(2jk).

Frequency 4 has signs + − − + in the first half. Frequencies 2 and 6 start at 1, have second values ±√2−1 and then repeat in reverse with opposite sign. Thus with E = x(2)+x(6) and D = √2(x(2)−x(6)), their contributions are E, D−E, E−D, −E. Add DC and the signed frequency 4 term.

For odd frequencies define U = x(1)−x(7), V = x(3)−x(5), A = x(1)+x(7), B = x(3)+x(5). Substitution into the adjacent sums gives

    O0      = A + B
    O0 + O1 = 2 c(2) U + 2 c(6) V
    O1 + O2 = √2 (A − B)
    O2 + O3 = 2 c(6) U − 2 c(2) V.

Recover each next value by subtraction. The half-angle formula gives 2 c(2) = √(2+√2) and 2 c(6) = √(2−√2). These and √2 are the three floating-point constants in the butterfly. Keep the same grouping for scalar and vector arithmetic, with level shift, rounding and clipping only at output.

The three constants round to IEEE 754 binary32, with 24 significant binary digits. Compute the quantizer factors in binary64 and round their products with the quantizers once to binary32. Each constant lies below two, so its absolute rounding error is at most 2⁻²⁴. At a sample value of 128, the spacing between successive binary32 values is 2⁻¹⁶, much smaller than the unit spacing of the eight-bit result. The two short passes keep this precision until the final conversion. Values close to a rounding boundary can still land on either side. Independent fixture comparisons at all four scales differed by at most one sample level.

Round half up, so an exact tie goes to the larger integer. For DC alone, adding four before the arithmetic shift by three gives floor((DC + 4) / 8) for either sign of the dequantized DC. For the other paths, adding 128.5 combines the level shift and half-unit bias. Truncation then gives the floor for nonnegative values, and any negative result clips to zero. This single rounding step avoids accumulating integer rounding errors between passes.

### Reduced sizes

Average basis functions over adjacent groups before evaluation to preserve the same sample centres. For pairs, frequency 4 cancels. The even part becomes DC ± D/2 and the odd part uses the first and last adjacent sums above divided by two. For groups of four, all even AC terms cancel. The odd part changes sign between groups and its first-group weight before scaling is c(k)(c(2k)+c(6k))/4. Fold that weight into the quantizer and evaluate just the DC, horizontal, vertical and diagonal sums. For eight samples only DC survives, giving the dequantized block DC divided by eight after both passes.

## Consequences

Sequential images require only one scratch block in addition to the output planes. Progressive images retain coefficients until the last scan. Check source pixels and working bytes before allocating image buffers. The frame header does not declare the number of scans. Counting them in advance would require walking the entropy data twice. Reject the first excess scan at its header, before decoding its blocks. Earlier scans may already have used buffers covered by the independent working byte limit.

Reduced outputs can differ from averages of already rounded and clipped pixels.
