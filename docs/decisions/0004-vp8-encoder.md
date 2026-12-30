# 0004. Encode lossy key frames in planar order

Status: accepted. See photographic screening below for the measured limits.

## Frame and prediction

Use the simple lossy container of RFC 9649 sections 2.3–2.5. Replicate the final input row and column to complete partial blocks. An odd-sized picture still supplies the last chroma sample even if only half of its extent is visible. Retain a strip per plane, including an unfiltered top edge and the extra four samples required by RFC 6386 section 12.3. All four rightmost subblocks use the extension above the macroblock. Filtering belongs after prediction.

Use one visible version-zero key frame at native dimensions. RFC 6386 sections 9–11 define the choices in the header. Select the defined video colour space and request clamping because inverse transforms can overshoot. Choose the normal filter to smooth both luma and chroma block boundaries. A DC coefficient step changes a level by roughly DC step / 8. Use the measured piecewise strength below, with extra filtering for the smoothest segments. The filter-disabled test path exposes the exact reconstruction used in prediction. Zero sharpness avoids an additional threshold reduction. A single token partition matches the serial encoder and needs no partition size table. Reduce the split-luma DC index by four, clamping the result at zero (RFC 6386 sections 9.6 and 14). This gives each 4×4 block a finer average without buying additional high-frequency levels. Reduce chroma DC by floor(max(0, index − 22) / 10). All three remaining deltas are zero. Entropy refresh has no consumer after a still image.

Rank four whole-block modes jointly on the chroma planes and separately on luma. Compare the whole luma reconstruction to a raster scan using all ten 4×4 modes. Cache candidate predictions. First rank by prediction squared error plus the cost of the mode tree. For a whole block Fast reconstructs the winner and Thorough reconstructs the best two. Both reconstruct the best two split-luma finalists and rank them again using pixel squared error and estimated bits. The statistics pass only reconstructs the first finalist. The caller chooses the effort.

One finalist minimizes the number of transforms. Two are the smallest search that can overturn the prediction ranking. This bounds work even for ten-way decisions. Keep the first candidate in a tie for deterministic output and prefer a whole block on an equal final cost to avoid sixteen additional mode choices. If whole-block prediction already reconstructs exactly with no coefficients, stop there. Distortion cannot improve, and keeping zero residues preserves the opportunity to skip. This shortcut can miss marginal signalling gains. Stop the small trial once it spends the large candidate's budget because subsequent costs are nonnegative.

Prices include context-dependent mode and coefficient branches, end markers, magnitude and sign. Skip savings, arithmetic coder rounding and future contexts remain outside this local estimate. Round each −log₂ probability to the nearest sixteenth of a bit, ties to even. Four fractional bits distinguish probabilities close to one bit with at most 1/32 bit rounding error per decision and keep even a whole trial times the weight in a signed 32-bit integer. Subtract the small root cost from the large budget. Multiply aggregate prices by the weight and discard the fractional pixel error after each decision, once for a whole mode or once per small block so its cost is final immediately. This favors small blocks by less than sixteen squared-error units in total.

## Transform and quality

The forward cosine rotation uses round(4096 √2 cos(π/8)) = 5352 and round(4096 √2 sin(π/8)) = 2217. The first pass retains six fractional bits. The second removes those and the twelve rotation bits, then divides by two. The resulting transform has twice the amplitude of an orthonormal transform. In the Walsh stage the symmetric four-point matrix squares to four times the identity. Applying the two-dimensional transform twice multiplies by sixteen. Since the inverse divides by eight, the forward divides by two. The inverse shifts follow RFC 6386 sections 14.3–14.5 and 20.8 exactly.

Twelve fractional bits keep each rotation constant's error under 1/8192, contributing under 0.125 per first-pass output even for two differences of 510. Retain half those bits between passes. This limits intermediate rounding to 1/128 while keeping the second rotation products within signed integers. Add a half unit before arithmetic shifts, so ties round toward positive infinity. The inverse uses 85627 = 65536 + 20091 to combine the identity and fractional terms.

For step s the high-rate uniform quantization error variance is s²/12. The transform scale divides pixel distortion by four, giving s²/48 per coefficient. With rate approximately constant − log₂(s), the magnitude of the distortion slope per bit is ln(2) s²/24, approximately s²/35. Use the integer part with a one-unit minimum to keep signalling relevant at fine steps.

Keep DC at nearest rounding. For an AC magnitude x, switching from zero to one reduces squared pixel error by (2xs − s²)/4. A first nonzero can require continuation, nonzero, magnitude and sign decisions. Charging four bits gives a threshold of (1/2 + 8/35)s, approximated by 3s/4. Limit the threshold to ceil(s/2) + 11 to retain gradients at coarse steps. Above it use nearest rounding. The second-order transform adds another factor of two in amplitude and uses a different AC step. Reuse the relative dead zone as a sparsity heuristic to avoid fitting an independent distribution to just sixteen coefficients. Mode comparisons always use reconstructed pixel error, which already incorporates both transform scales. Weight all planes equally per sample because the input supplies no perceptual weights. In 4:2:0 this gives luma four times the weight of each chroma plane by sample count.

Map quality to base index 100 − quality to give every quality a distinct consecutive grid and avoid the coarsest 27 steps. Repeated edges can carry the initial grid error across an entire image. For example, vertical strokes can reuse a slightly inaccurate top row without ever generating enough residual to correct it.

## Local activity

Use the mean absolute luma difference from a sample to its left and upper neighbors within each visible macroblock. Include only samples with both neighbors. An edge without pairs goes in the smoothest class. Compare the sum against the pair count times 2, 6 and 12, avoiding rounded means. Cap each difference at 16 so one sharp edge does not outweigh the surrounding smooth area. For example a single straight step across a full block contributes at most 15 × 16 / 450, below the first threshold. The initial cutoffs were 2, 6 and 16 without clipping. With clipping, 12 is the midpoint between 8 (half the cap) and saturation.

For the four classes add 0, 1, 2 or 3 times the smaller of four and the base index. Keeping the smoothest grid unchanged prevents the growth seen on synthetic images with negative offsets. Capping the increment at the base index lets all classes reach the finest grid at quality 100. A base index of at most 100 leaves the largest effective index at 112. Use the resulting index for both prediction prices and transforms. Signal the additional normal filter strengths described below. Omit the map for a single occupied class and use the base index throughout in that case.

RFC 6386 sections 9.3, 10 and 19.2 define the map. Use the delta convention verified by independent decoding (zero mode bit). Code the high bit first and the low bit conditional on it. Estimate each branch probability from actual membership with the same rounding and clamping as skip. Reuse the two spare bits of each saved decision for the map.

## Token and skip probabilities

For Thorough count coefficient branches over the whole picture before pricing the final pass. For Fast count every third macroblock row when the frame exceeds 512 macroblocks. Retain the full pass below that threshold and at equality. Start a nonadjacent row from its source top edge, carry token contexts from the previous sampled row and scale estimated savings by the actual ratio of total to sampled blocks. Only the analysis uses this proxy. The coded passes always predict from reconstructed neighbors. Leading rows often have a different texture distribution from the rest of the image. At most 1024² macroblocks contribute 16 blocks of any one type and at most 16 visits per block to any branch. Counts fit in signed 32 bits. Scale to probability bytes in 64 bits.

RFC 6386 sections 9 and 11 separate the skip decision from coefficient coding. Encode the token partition first, counting every macroblock with zero coefficients, including partial edges. Set the skip branch's zero probability to 256 minus the nearest integer to 256 times the empty fraction, rounding half upward before subtraction and clamping the result to 1–255. Replay the mode decisions in raster order with fresh above and left contexts.

Round counts to the nearest probability byte and clamp to 1–255 so either outcome retains positive model probability and finite log cost. Each update must pay eight literal bits plus the log odds of sending the flag instead of leaving it clear.

Probability counters, strips and compressed partitions are pooled. A 4096-byte first partition rental and doubling bound copying to a geometric series.

Each macroblock adds nine bytes of decisions. One byte holds luma and chroma modes, the skip flag and the two-bit segment ID. Eight bytes hold sixteen four-bit modes for split luma. Below 64 blocks use the stack. For N ≥ 64 rent A records, the largest power of two no greater than N, and rent the remainder r separately if nonzero. With power-of-two pool buckets of minimum length 16, the second rental holds at most min(A, 2r) for r ≥ 16. Thus total capacity is at most 4N/3, with the largest ratio at r = A/2. For smaller remainders 16 ≤ A/4. This bounds decision storage including bucket slack at twelve bytes per block, excluding fixed array headers. At the maximum dimensions exactly 9 MiB are used.

## First-partition bound

The frame tag has 19 length bits. Check the actual emitted length before each macroblock during replay and after replay. At 2¹⁹ − 128 bytes reset both partitions and encode once more without segmentation or skip signalling. Empty blocks then need explicit end markers. Reuse the token probabilities but regenerate all reconstruction and entropy contexts. The internal test entry point can request an earlier retry for the first pass.

A block has at most 2 segment decisions, 1 skip decision, 1 luma root, 16 × 7 subblock decisions and 3 chroma decisions. Each can require at most seven normalization shifts. Thus one block adds at most ceil(119 × 7 / 8) = 105 bytes including any partial byte. Four more bytes suffice for termination. The 128-byte margin covers both.

On the final pass reserve 3.75 bits per remaining block plus 2048 bits before allowing unrestricted choices. Otherwise use DC for both trees. For normalized range R ≥ 128, each selected branch retains at least (127/128) times its nominal probability by the split formula of section 7.3. The four DC decisions retain at least (127/128)⁴ × 111 × 156 × 163 × 142 / 256⁴ of the interval. This costs under 3.47 bits per block, plus under one bit over the entire run for the initial and final normalized ranges. Even 1024² blocks fit the initial reserve. The frame header has fewer than 16000 decisions including all possible probability literals, so even seven shifts apiece fit in the remaining space.

Consider the last unrestricted choice on the final pass. Its 105-byte worst case, up to seven pending bits, the normalized-range difference and termination all fit the 2048-bit guard. The remaining DC suffix fits the reserved 3.75 bits per block. If every choice is restricted, the initial bound applies.

For RFC 6386 section 7.3 termination, each extra zero chooses the lower subinterval without moving its lower endpoint. This selects a valid point in the final interval. At probability 128 a normalized range becomes its rounded-up half, so each decision shifts once except for a possible first range of 255. After that the normalized range is even. Thirty-two such decisions therefore emit at least 31 shifts, enough to resolve the eight-bit endpoint, flush up to seven pending bits and leave at least sixteen further shifts for decoder lookahead. Both partitions end independently.

## Original synthetic screening

At quality 75, compare each file against an established encoder at equal SSIMULACRA2. Both inputs come from the same 320-square RGB picture. ImageFormatter receives studio-range planes with box-averaged chroma. Decode to RGB and score against the original. Bisect reference quality from 0 to 100 and interpolate bytes linearly between adjacent integer settings around the target. Scores need not be monotone, so the bracket depends on the search. Equal bytes below are rounded after interpolation.

|Picture|Fast score|Bytes|Equal bytes|Ratio|Thorough score|Bytes|Equal bytes|Ratio|
|---|---:|---:|---:|---:|---:|---:|---:|---:|
|p0|71.519|9104|9828|0.9263|72.212|8964|10418|0.8604|
|p1|78.034|16376|16431|0.9966|78.302|15888|16715|0.9505|
|p2|78.736|6006|6060|0.9911|78.768|6442|6078|1.0599|
|p3|80.181|9010|9408|0.9577|80.479|8632|9500|0.9086|
|p4|66.372|20152|20062|1.0045|66.532|19970|20108|0.9932|
|p5|76.843|11510|10799|1.0658|77.192|11198|11106|1.0083|
|p6|68.494|13594|12115|1.122|68.731|13430|12182|1.1025|
|p7|63.721|10606|9793|1.083|63.453|10486|9566|1.0962|
|p8|78.499|10346|9540|1.0845|78.965|9890|9671|1.0226|
|p9|81.488|9974|9582|1.0409|81.612|9434|9696|0.973|
|p10|81.145|23076|21410|1.0778|81.534|22900|21581|1.0611|
|p11|77.535|1628|1920|0.8477|77.17|1564|2011|0.7777|
|p12|81.285|15308|16181|0.946|81.338|14928|16230|0.9198|
|p13|78.636|28464|23757|1.1981|79.379|27554|24856|1.1085|
|p14|78.874|37792|36777|1.0276|79.062|37558|36859|1.019|
|p15|73.324|7250|7777|0.9322|73.618|7082|7829|0.9045|
|p16|66.695|19496|19031|1.0245|67.199|19342|19051|1.0153|
|p17|63.864|15290|14821|1.0317|63.66|15126|14716|1.0278|
|p18|68.816|17272|14818|1.1656|69.244|17124|14977|1.1433|
|p19|14.3|5292|7863|0.6731|14.025|5158|7708|0.6692|
|p20|72.241|9402|9412|0.9989|73.188|9170|9705|0.9449|
|p21|73.455|13434|12431|1.0807|73.522|13224|12474|1.0602|
|p22|74.304|5848|6025|0.9706|74.527|5720|6101|0.9375|
|p23|77.794|16008|15794|1.0135|78.216|15550|16129|0.9641|
|p24|82.471|17766|15960|1.1132|83.002|17114|16014|1.0687|
|p25|81.736|23504|20546|1.144|82.265|22846|20639|1.1069|
|p26|78.956|27848|28076|0.9919|78.196|26992|27452|0.9832|
|p27|68.336|19266|15810|1.2186|68.484|19072|15881|1.2009|
|p28|67.853|14424|12552|1.1491|68.551|14284|12777|1.118|
|p29|68.915|13532|12081|1.1201|69.28|13396|12215|1.0966|
|p30|81.623|43818|42180|1.0388|81.751|43482|43375|1.0025|
|p31|81.659|14438|11845|1.2189|81.427|14148|11863|1.1926|

Thorough exceeds 1.15 for p27 and p31. Fast also exceeds it for p13 and p18. Converging strokes and high-contrast checks create many changing edge phases inside 4×4 blocks. A likely cost is isolated AC levels on those edges and expenditure on fine grain that contributes little to the score. The photographic measurements below test the contribution of high bands and alternative level choices.

On p11, two bright columns per 19 over a textured dark field, the reference and both efforts give the following scores. Across all 101 settings the worst one-step drops were 2.422, 0.536 and 1.014 respectively. The worst five-step drops were 0.808, 0.280 and 0.744. A finer grid changes the representable levels and can still increase the error of a repeated edge.

|Quality|Reference|Fast|Thorough|
|---|---:|---:|---:|
|5|60.267|61.380|61.049|
|6|61.330|62.063|61.184|
|7|62.787|62.051|61.158|
|10|65.527|62.133|61.484|

## Reproduction

Run from the repository root with the .NET 10 SDK, Python 3.11, NumPy, the imaging module imported by the scripts (12.3, default encoding method), the independent command-line decoder (7.1) and the SSIMULACRA2 executable. Set `METRIC` to its absolute path. Run one small batch at a time.

```sh
cd tests/fixtures/webp
python goldens.py
for i in 0 4 8 12 16 20 24 28; do
  python -B measure.py "$METRIC" "$i" "$((i+1))" "$((i+2))" "$((i+3))"
done
for i in 0 20 40 60 80; do
  python -B measure.py "$METRIC" 11 --sweep "$i" "$((i+20))"
done
```

The sweep prints picture, quality, reference, Fast and Thorough scores. Join by quality, ignoring repeated endpoints, and subtract each score from the score one or five places later. The size command prints picture, effort, score, bytes, two bracket settings, equal bytes and ratio. `pictures.py` reproduces the inputs. The separate `screen.py` generates additional patterns.

The first golden hash covers the complete filtered file. The second covers concatenated Y, Cb and Cr samples from independent decoding with filtering disabled. Both programs load both files. The 384-square case forces a 512-byte retry threshold to exercise partition reset. The tests compare the encoder's reconstruction with the independent sample hash.

## Photographic screening

Use even picture numbers for tuning (20 pictures) and odd numbers for checking (19). Each picture fits a square of side 200 + (397 × picture number mod 901) pixels. Both WebP encoders receive the same video-range 4:2:0 samples. Score RGB reconstructions against the resized RGB source with SSIMULACRA2. For each target score interpolate log bytes between bracketing scores at our qualities 35, 50, 62, 74, 84, 92 and 97. Divide the sum of interpolated bytes by the sum of reference bytes.

### Where the bytes went

The initial Thorough encoder at quality 84 gave these percentages of file size. Price each emitted coefficient including sign, magnitude, continuation and end marker with the actual branch probabilities rounded to sixteenths of a bit. Combine all luma block types by RFC 6386 section 13 band. Band 6 includes scan position 4 as well as positions 7–14. The first partition includes updates, modes and skips. All figures are rounded independently.

|Picture|First partition|Chroma|Y0|Y1|Y2|Y3|Y4|Y5|Y6|Y7|
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
|1|16.4|6.6|16.9|13.5|10.7|9.5|4.5|2.6|19.8|0.2|
|4|9.0|2.7|9.5|8.2|10.0|9.9|4.7|9.5|37.5|0.2|
|13|16.4|20.8|17.9|13.7|8.0|4.1|4.4|2.3|12.7|0.3|
|27|19.8|16.4|18.7|9.4|6.8|5.5|3.5|2.1|18.1|0.4|
|34|10.5|6.1|13.9|12.0|7.8|9.0|5.2|3.7|31.9|0.8|
|36|9.6|9.6|10.0|11.5|7.8|6.2|5.5|4.0|34.8|1.5|

Mode and skip coding took 6559, 6497, 10034, 3629, 16017 and 9235 bytes respectively, measured before arithmetic coder termination. Split luma was used on 96%, 56%, 85%, 42%, 75% and 50% of macroblocks. At the same byte counts, interpolating the reference scores against log bytes between 75 and 90 gave score deficits of 2.64, 2.58, 2.57, 3.99, 5.74 and 2.99 points. On 4, 34 and 36 the standard deviation of horizontal luma differences after RGB decoding retained 98.5%, 96.8% and 95.9% of the original. This suggests lost texture, though it does not isolate a component of the score.

### Training ratios

Each trial starts from the whole-picture row unless indicated. The second row isolates the effect of replacing prefix sampling and its extrapolation with one Fast pass. The level trials used a forward search in split luma blocks. At each position retain the higher gain for each reachable coefficient context, considering the nearest magnitude and one less. Charge actual token prices and compare every legal end marker. The search minimized squared error plus estimated rate within these choices but lost at equal perceptual score.

|Thorough trial|WebP 60|75|90|JPEG 80|
|---|---:|---:|---:|---:|
|Leading 128 blocks|1.068|1.105|1.199|1.096|
|Whole picture|1.009|1.034|1.056|0.978|
|Level search|1.035|1.062|1.075|0.994|
|Half level rate weight|1.058|1.072|1.063|0.998|
|Double level rate weight|1.051|1.081|1.102|1.016|
|Chroma DC and AC +4|1.020|1.055|1.084|0.998|
|Chroma DC and AC −4|1.010|1.031|1.062|0.977|
|Luma DC +4|1.017|1.052|1.104|1.003|
|Luma DC −4|1.007|1.030|1.036|0.967|
|Rate divisor 60|1.014|1.035|1.048|0.975|
|Rate divisor 20|1.010|1.040|1.062|0.981|
|Filter divisor 8|0.983|1.010|1.051|0.973|
|Filter divisor 2|1.050|1.075|1.073|1.004|
|Filter disabled|0.990|1.021|1.049|0.971|
|Sharpness 7|0.994|1.020|1.052|0.974|
|Luma DC −4 and filter divisor 8|0.979|1.005|1.033|0.962|

Activity trials used the original filter and quantizers for the first two rows, then the finer luma DC and weaker filter. The first pair used thresholds 4, 12 and 32. For subsequent rows the quality sweep also includes 100 so a missing upper bracket never silently drops a photograph. The first four positive-only trials below cap the step at half the base index, rounded down.

|Thorough trial|WebP 60|75|90|JPEG 80|
|---|---:|---:|---:|---:|
|Offsets −3, −1, 1, 3|0.997|1.012|1.025|0.954|
|Offsets 3, 1, −1, −3|1.040|1.076|1.143|1.031|
|Step 4, thresholds 8, 24, 64|0.950|0.980|1.027|0.929|
|Step 4, thresholds 4, 12, 32|0.943|0.976|1.039|0.918|
|Step 4, thresholds 2, 6, 16|0.938|0.963|1.041|0.910|
|Same with step 5|0.935|0.954|1.041|0.910|
|Step 4, thresholds 2, 6, 16, cap at base index|0.938|0.963|1.015|0.906|
|Same with rate divisor 60 below index 20|0.937|0.960|1.016|0.905|

The negative smooth offset grew one synthetic file by 9.2%. Step 5 did not improve the JPEG comparison over step 4. The quality-dependent rate divisor gave only a small change and increased the ratio at 90. Keep the single analytic weight.

### Preserving thin edges and choosing Fast work

With no cap on a single luma difference the Thorough synthetic equal-score ratio reached 1.152 on p7 and 0.936 on p11. Capping at 64 gave 1.161 and 0.980, and 32 gave 1.128 and 0.795. Both 8 and 16 gave 1.082 and 0.795. Retain 16 to allow more texture levels. Move the top threshold below the cap so all four classes are reachable. On the training pictures the clipped variant gave Thorough ratios of 0.946, 0.974, 1.011 and 0.910. Disabling segmentation whenever no smooth block exists also helped on synthetic images but left a larger training maximum against WebP (1.133 versus 1.102).

For Fast, sample throughout the frame to leave time for a second prediction finalist. The trials below start with every fourth row above 128 blocks and the unclipped activity measure. The largest gain came from testing a second split-luma prediction. On p15 that search with every fourth row increased bytes by 4.1%. Every third row brought the size back within the limit. On p11 this still increased the equal-score ratio from 0.848 to 0.881 with clipping. Raise the full-sampling threshold to 512, the next power of two covering the 400-block synthetic screen. This restores 0.839 on p11. The bounded sample scale is at most three.

|Fast trial|WebP 60|75|90|JPEG 80|
|---|---:|---:|---:|---:|
|Original prefix|1.113|1.168|1.242|1.152|
|Full statistics alone|1.032|1.067|1.083|1.007|
|Every fourth row with DC, filter and activity changes|0.967|0.996|1.059|0.936|
|Second whole luma finalist|0.966|0.992|1.057|0.935|
|Second chroma finalist|0.965|0.992|1.048|0.931|
|Both whole finalists|0.963|0.989|1.048|0.930|
|Second split finalist alone|0.943|0.971|1.026|0.912|
|Second split finalist, clipped activity, every third row|0.951|0.982|1.023|0.917|

### Synthetic rescreen at quality 75

Use the original bisection and interpolation above. Neither file size nor ratio to the equal-score reference increased by more than 3% on any row.

|Picture|Fast score|Bytes|Equal bytes|Ratio|Thorough score|Bytes|Equal bytes|Ratio|
|---|---:|---:|---:|---:|---:|---:|---:|---:|
|p0|73.653|9054|11201|0.8083|73.573|9058|11159|0.8118|
|p1|75.376|12990|13724|0.9465|75.394|12982|13738|0.945|
|p2|79.189|5910|6374|0.9271|79.153|5894|6358|0.927|
|p3|77.727|7384|7913|0.9331|78.298|7372|8477|0.8697|
|p4|64.744|17884|18823|0.9501|64.525|17858|18664|0.9568|
|p5|77.63|11234|11411|0.9845|77.809|11204|11467|0.9771|
|p6|70.499|13480|12940|1.0417|70.545|13460|12957|1.0388|
|p7|63.526|10492|9611|1.0917|63.558|10420|9631|1.082|
|p8|76.399|8220|8759|0.9385|75.755|8206|8565|0.9581|
|p9|79.953|8060|8828|0.913|79.993|8036|8846|0.9085|
|p10|81.726|22860|21661|1.0553|81.744|22828|21669|1.0535|
|p11|77.697|1574|1877|0.8387|77.481|1540|1938|0.7946|
|p12|82.007|15044|16687|0.9015|81.997|15030|16682|0.901|
|p13|80.263|26164|25248|1.0363|80.151|26134|25202|1.037|
|p14|74.822|32008|32563|0.983|74.987|31996|32655|0.9798|
|p15|73.879|7208|7849|0.9183|73.829|7160|7845|0.9126|
|p16|63.133|17344|17043|1.0176|63.454|17312|17202|1.0064|
|p17|61.605|14206|14365|0.9889|61.289|14144|14137|1.0005|
|p18|66.64|15880|14166|1.121|66.391|15842|14131|1.121|
|p19|14.431|5200|7884|0.6595|14.026|5122|7709|0.6644|
|p20|71.643|8340|9268|0.8999|71.364|8318|9011|0.9231|
|p21|71.875|11578|11489|1.0077|71.527|11590|11224|1.0326|
|p22|74.962|5790|6262|0.9246|75.028|5728|6287|0.9111|
|p23|78.948|15692|16874|0.93|79.005|15668|16894|0.9274|
|p24|83.327|17238|16047|1.0742|83.315|17208|16046|1.0724|
|p25|82.675|22878|21178|1.0803|82.73|22836|21277|1.0733|
|p26|79.726|26736|28396|0.9415|79.77|26718|28413|0.9403|
|p27|66.487|17834|15092|1.1817|66.069|17802|14925|1.1928|
|p28|68.37|14314|12591|1.1369|68.438|14274|12754|1.1192|
|p29|69.63|13360|12326|1.0839|69.555|13374|12287|1.0885|
|p30|82.379|43626|44063|0.9901|82.145|43610|43807|0.9955|
|p31|81.914|14336|11848|1.21|81.595|14308|11835|1.209|

### Earlier photographic results before reviewing seams

Keep the tuning and check partitions separate until the choices are fixed. Include quality 100 for all final comparisons. The original upper point of 97 failed to bracket the quality 90 reference for five Fast and six Thorough images. With 100 the comparison covers every target for all 39 photographs. Ratios below use total bytes. The two right columns give the largest individual ratios.

|Set|Effort|WebP 60|75|90|JPEG 80|Max WebP|Max JPEG|
|---|---|---:|---:|---:|---:|---:|---:|
|20 tuning|Fast|0.9503|0.9824|1.0229|0.9171|1.1390|1.1903|
|20 tuning|Thorough|0.9456|0.9740|1.0112|0.9100|1.1017|1.1777|
|19 check|Fast|0.9901|1.0068|0.9941|0.8523|1.3594|1.1807|
|19 check|Thorough|0.9766|0.9934|0.9865|0.8465|1.3815|1.1828|
|39 combined|Fast|0.9627|0.9899|1.0135|0.8935|1.3594|1.1903|
|39 combined|Thorough|0.9552|0.9800|1.0031|0.8868|1.3815|1.1828|

Thorough used 11.3% fewer bytes than JPEG. Both efforts met the aggregate WebP targets. The 1.15 individual ceiling remains unmet. At WebP 60 and 75 only pictures 3 and 27 exceeded it. At 90 none did. Against JPEG, pictures 23 and 36 exceeded 1.15.

|Picture|Fast 60|Fast 75|Thorough 60|Thorough 75|
|---|---:|---:|---:|---:|
|3|1.359|1.214|1.382|1.232|
|27|1.248|1.291|1.157|1.219|

As a diagnostic only, repeat the interpolation for these two pictures at every integer quality from 70 through 93. Picture 3 is very sensitive to the sampling grid. Thorough scores 31.51 at 78, 30.84 at 79 and 31.78 at 80. The reference targets are 31.43 and 31.79. Sorting by score as before gives ratios of 1.130 and 0.972 on the denser grid. Picture 27 still costs 1.205 at reference 75. Its score rises from 69.00 to 70.65 between 84 and 85. The diagnostic does not change the reported ratios.

Independent decoding of unfiltered quality 84 output from both efforts agreed on all 38,531,422 reconstructed samples. The largest synthetic byte increase was 1.13% (Thorough p31) and the largest increase in the equal-score ratio was 2.17% (Thorough p11).

## Block boundaries and colour at low quality

Use RFC 6386 sections 9.3, 9.4, 9.6, 14 and 15. With index i = 100 − quality, keep the old floor((i + 2)/8) as a lower bound. Increase the normal level by one per two index steps from level 3 at i = 24 to level 16 at i = 50, giving floor((i − 18)/2). Cap it at 16 so the coarsest settings require no more smoothing than the strongest inspected at quality 50. Add round(3 min(i,50)/50) and round(2 min(i,50)/50) to the smoothest two segments, ties up, when a map is present. Both additions are zero when filtering is disabled. Thus the maximum level is 19. Keep sharpness zero. Raising it to four in an exploratory joint trial left more boundaries eligible for rejection and gave 1.0606 on the training high-quality colour-distance comparison. No mode or reference adjustments are sent.

At quality 50 the chosen offsets buy three and two more filter units in the smooth classes. The measurements below compare their linear taper with a taper running only between qualities 50 and 75, the latter with the frame level one lower at 50. A finer chroma DC grid reduces colour error even after smoothing. Scale the adjustment from zero near the filter transition, using index 22 where the old level first reaches three, and one unit per ten steps to stay within the signed magnitude limit of seven. The first nonzero change is at 32. Test caps of 10, 11 and 12 on the extra zero interval above nearest rounding. Ten increased the equal-score ratio of the repeated-line synthetic p11 from 0.7777 to 0.8153, exceeding the 3% ceiling. Eleven was the smallest tested cap to stay within the ceiling. At an AC step of 80 the first retained magnitude is then 51 instead of 60.

### Diagnosis

Use photographs 2, 12, 16, 26, 28 and 36 at 50, 65 and 75. For each decoded plane subtract the source, measure the mean absolute first difference of that error across every fourth sample boundary and subtract the mean two samples inside. Average horizontal and vertical, then average the images equally. Y and C are in sample units, C MSE in squared sample units. The first four alternatives after the baseline isolate causes at a common filter strength.

|Trial|Mean kB|Y excess|C excess|C MSE|
|---|---:|---:|---:|---:|
|Earlier|21.004|0.222|0.241|6.668|
|Double filter alone|21.004|0.058|0.079|6.451|
|Double filter and chroma DC −6|21.170|0.059|0.070|6.250|
|Double filter and double chroma distortion weight|21.029|0.059|0.078|6.380|
|Double filter and halve segment increment|23.018|0.045|0.074|5.952|
|Short taper and cap 11|21.626|0.104|0.139|6.272|
|Long taper and cap 11|21.626|0.071|0.117|6.249|

The weak filter accounts for most grid-aligned colour error. Reweighting the chroma modes changes little. Smaller segment increments help broad colour error but cost 9.6% here. At quality 50 alone the long taper reduces Y and C excess from 0.288 and 0.210 to 0.051 and 0.030. In threefold nearest-neighbour crops at 50, 65 and 75 against the nearest whole-quality reference by byte size (within 1.6%), the pale wall has fewer hard squares at 50 but loses grain. The sky has smoother transitions. Both encoders lose much of its fine noise. The shadow on the purple petal retains lilac patches, especially at 65 and 75. The reserved photographs were excluded from selection. These crops cannot establish that all skin tones are fixed.

### Three measures

Use the original 39 only. The first screening subset above is part of the 20 even pictures. The remaining 19 odd pictures check the choice. Sample qualities 35, 50, 62, 74, 84, 92, 97 and 100. Sort by each score and interpolate log size, then divide summed sizes by summed reference sizes where bracketed. Lower ratios are better. The three measures are SSIMULACRA2 (S), Butteraugli (B, lower distance is better) and mean SSIM on non-overlapping 8×8 luma blocks (Y). Assess each measure by its mean across the four columns, reporting individual exceptions as well. Each row group compares one alternative to the earlier encoder.

|Even pictures, Thorough|Measure|WebP 60|75|90|JPEG 80|
|---|---|---:|---:|---:|---:|
|Earlier|S|0.94556|0.97404|1.01120|0.91001|
||B|1.03022|1.03743|1.05479|0.73838|
||Y|1.08834|1.07426|1.07848|0.82823|
|Steeper frame filter alone|S|0.95225|0.97545|1.01120|0.91001|
||B|1.02947|1.03740|1.05480|0.74289|
||Y|1.08543|1.07410|1.07848|0.82823|
|Long taper, uncapped filter, finer DC and AC cap 10|S|0.94594|0.97420|1.01120|0.91014|
||B|0.97155|1.02567|1.05298|0.74135|
||Y|1.07967|1.07036|1.07848|0.82733|
|Same with AC cap 12|S|0.95260|0.97592|1.01120|0.91017|
||B|0.99274|1.03029|1.05385|0.73667|
||Y|1.08067|1.07033|1.07848|0.82739|
|Same with AC cap 11|S|0.94788|0.97466|1.01120|0.91017|
||B|1.00392|1.03320|1.05380|0.73993|
||Y|1.07979|1.07029|1.07848|0.82739|
|Short taper, AC cap 11|S|0.93682|0.97149|1.01120|0.91001|
||B|0.96218|1.03929|1.05034|0.74219|
||Y|1.08691|1.07418|1.07848|0.82823|
|Long taper, filter capped at 16|S|0.94788|0.97466|1.01120|0.91017|
|Long taper, filter capped at 16|B|1.00392|1.03320|1.05380|0.73993|
|Long taper, filter capped at 16|Y|1.07979|1.07029|1.07848|0.82739|

The cap on filter level at 16 leaves qualities 50 and above unchanged from the long taper with AC cap 11. It slightly reduced the Butteraugli ratio at 75 on the full set from 1.02382 to 1.02373. Retain the long taper for the smaller residual seams and improved luma result at 60. The short taper missed the luma target there at 1.10680.

### Equal-score sizes after reviewing seams

|Group|Measure|WebP 60|75|90|JPEG 80|
|---|---|---:|---:|---:|---:|
|Even Thorough|S|0.94788|0.97466|1.01120|0.91017|
|Even Thorough|B|1.00392|1.03320|1.05380|0.73993|
|Even Thorough|Y|1.07979|1.07029|1.07848|0.82739|
|Odd Thorough|S|0.98189|0.99454|0.98647|0.84617|
|Odd Thorough|B|1.02112|1.00373|1.09384|0.68545|
|Odd Thorough|Y|1.10584|1.09395|1.03864|0.92081|
|All Thorough|S|0.95846|0.98082|1.00310|0.88682|
|All Thorough|B|1.00926|1.02373|1.06690|0.72136|
|All Thorough|Y|1.08789|1.07762|1.06544|0.86147|
|Even Fast|S|0.95372|0.98413|1.02292|0.91726|
|Even Fast|B|0.96890|1.03814|1.08329|0.79840|
|Even Fast|Y|1.08484|1.07554|1.08191|0.83099|
|Odd Fast|S|0.99339|1.00698|0.99406|0.85218|
|Odd Fast|B|1.07173|1.16920|1.05305|0.63093|
|Odd Fast|Y|1.11347|1.10204|1.04511|0.92680|
|All Fast|S|0.96605|0.99121|1.01347|0.89352|
|All Fast|B|1.00087|1.07747|1.07339|0.74130|
|All Fast|Y|1.09374|1.08375|1.06986|0.86594|

All 312 encodes per effort were scored. All 39 pictures bracketed the target except for Butteraugli at WebP 75 (38) and JPEG 80 (36) in both efforts. With Thorough the means over four anchors move from 0.9563 to 0.9573 for S, 0.9601 to 0.9553 for B and 1.0305 to 1.0231 for Y. The largest mean regression is about 0.1%. Individual anchors can move by more. In particular B at 90 rises 1.23% and misses 1.05. On the odd subset B at 90 rises from 1.05230 to 1.09384. The size change there cannot be explained by changes in fine quantization alone. For instance on picture 5 the earlier score at quality 35 was closer to the target distance than several finer settings. Sorting a nonmonotone curve by score can change the interpolated quality by dozens of steps. A local distance maximum can dominate even very small pictures.

### Whole-quality diagnosis

Sweep all 101 integer qualities on pictures 3, 16, 23, 27 and 36. For each measure find the smallest file meeting or exceeding the target fidelity, without interpolation. Values are size ratio and selected quality. Extreme Butteraugli matches on picture 3 at very low qualities illustrate why such a match alone cannot establish visual equivalence.

|Picture|Target|S|B|Y|
|---|---|---|---|---|
|3|WebP 60|1.1512 at 80|0.2592 at 1|1.1512 at 80|
|3|WebP 75|0.9680 at 80|0.2179 at 1|1.1067 at 84|
|3|WebP 90|0.8851 at 94|0.1165 at 4|1.1382 at 97|
|27|WebP 60|1.1541 at 77|0.9696 at 68|1.0756 at 74|
|27|WebP 75|1.2327 at 85|1.0647 at 80|1.1109 at 82|
|27|WebP 90|1.2471 at 96|0.6648 at 91|1.0060 at 95|
|23|JPEG 80|1.2048 at 97|0.4796 at 75|0.9892 at 95|
|36|JPEG 80|1.1651 at 95|0.6468 at 86|0.8074 at 90|

Picture 3 at 75 falls from 1.223 interpolated to 0.9680. On 27 the dark sky and water are unusually smooth. Of complete 4×4 luma blocks 93.2% have standard deviation below three, versus a 47.3% median. SSIMULACRA2 requires quality 96 against 90 there, even though luma SSIM matches at nearly equal bytes. On 23 and 36 the fine texture on wood and rock and the soft background require qualities 97 and 95 to match JPEG on S. On 36 the same JPEG needs only quality 90 on Y. These gaps survive integer sampling. A separate texture or colour cause for each gap has not been established.

There are 16, 6, 0, 4 and 0 adjacent S drops above half a point respectively. The worst is 3.729 on 27 from 4 to 5. The drop on 3 from 78 to 79 is now 0.387. The drop on 16 from 20 to 21 is still 0.726, despite improving Y from 0.89372 to 0.89487. The filter is constant across the latter pair. Successive quantization grids are not nested and changes in reconstructed neighbours alter subsequent predictions. In a short-taper diagnostic, swapping only the decoded luma between consecutive qualities on 3 reproduced the fall (30.45 to 29.72 after colour conversion). On 16 swapping only chroma reduced S from 27.48 to 25.36 while luma alone increased it to 28.84. The extra colour conversion affects absolute scores. A single filter or mode-weight change cannot guarantee monotonic quality. This remains unresolved.

### Work per picture

Timing ten pictures at quality 75 attributed about 46% of measured macroblock work to split prediction. Of its 138.6 million timer ticks, 69.0 million went to prediction and initial ranking, 59.0 million to reconstruction and 9.5 million to pricing. Accumulate prediction errors in vectors, transpose both forward passes with integer operations and bypass a full inverse for DC-only blocks. Against the preceding implementation the optimization alone matched all 104 files on every third picture at qualities 35, 74, 97 and 100 in both efforts. Randomized scalar comparisons also cover extreme residuals.

Five Linux rounds alternated builds on one logical processor, at quality 75 over all 39 resident pictures after five warmups per run. Disable tiered compilation for all builds. CPU milliseconds below give median and minimum–maximum. The machine was shared. The paired median ratios to the starting Thorough were 0.780 for Fast and 0.997 for Thorough. The scatter makes a precise speed claim unwise.

|Version|Bytes|Median ms|Range ms|
|---|---:|---:|---:|
|Starting Thorough (aa22691)|1147352|5560|3128–6453|
|Earlier photographic Thorough|909970|7106|5372–9024|
|Same with kernel changes only|909970|5355|4141–6617|
|Current Fast|916630|3126|2468–5166|
|Current Thorough|910624|4717|3534–8584|

### Updated synthetic sizes at quality 75

Use the original bisection and interpolation. Relative to the immediately preceding photographic screen, the largest byte increases were 0.19% Fast and 0.26% Thorough. The largest increases in the equal-score ratio were 2.10% and 2.27% respectively. Both comparisons also stayed within 3% of the original synthetic screening. At quality 50 independent decoding of both efforts without filtering matched all 38,531,422 reconstructed samples across the 39 pictures.

|Picture|Fast score|Bytes|Equal bytes|Ratio|Thorough score|Bytes|Equal bytes|Ratio|
|---|---:|---:|---:|---:|---:|---:|---:|---:|
|p0|73.653|9054|11201|0.8083|73.573|9058|11159|0.8118|
|p1|75.395|12992|13739|0.9456|75.396|12984|13740|0.945|
|p2|79.189|5910|6374|0.9271|79.153|5894|6358|0.927|
|p3|77.703|7398|7903|0.9361|78.331|7386|8483|0.8707|
|p4|64.378|17900|18558|0.9646|64.379|17866|18558|0.9627|
|p5|77.63|11234|11411|0.9845|77.809|11204|11467|0.9771|
|p6|70.499|13480|12940|1.0417|70.545|13460|12957|1.0388|
|p7|63.526|10492|9611|1.0917|63.558|10420|9631|1.082|
|p8|75.932|8210|8638|0.9505|75.438|8194|8363|0.9798|
|p9|80.023|8058|8859|0.9096|80.044|8034|8868|0.9059|
|p10|81.726|22860|21661|1.0553|81.744|22828|21669|1.0535|
|p11|77.697|1574|1877|0.8387|77.481|1540|1938|0.7946|
|p12|82.007|15044|16687|0.9015|81.997|15030|16682|0.901|
|p13|80.263|26164|25248|1.0363|80.151|26134|25202|1.037|
|p14|74.822|32010|32563|0.983|74.987|31998|32655|0.9799|
|p15|73.879|7208|7849|0.9183|73.829|7160|7845|0.9126|
|p16|63.482|17348|17215|1.0077|63.975|17324|17498|0.9901|
|p17|61.995|14174|14462|0.9801|61.491|14132|14337|0.9857|
|p18|66.501|15882|14147|1.1226|66.609|15832|14162|1.1179|
|p19|14.431|5200|7884|0.6595|14.026|5122|7709|0.6644|
|p20|71.495|8330|9132|0.9122|71.223|8304|8984|0.9243|
|p21|71.721|11582|11256|1.0289|71.504|11592|11220|1.0331|
|p22|74.962|5790|6262|0.9246|75.028|5728|6287|0.9111|
|p23|78.948|15692|16874|0.93|79.005|15668|16894|0.9274|
|p24|83.327|17238|16047|1.0742|83.315|17208|16046|1.0724|
|p25|82.675|22878|21178|1.0803|82.73|22836|21277|1.0733|
|p26|79.726|26736|28396|0.9415|79.77|26718|28413|0.9403|
|p27|66.892|17868|15235|1.1728|66.529|17848|15106|1.1815|
|p28|68.37|14314|12591|1.1369|68.438|14274|12754|1.1192|
|p29|69.63|13360|12326|1.0839|69.555|13374|12287|1.0885|
|p30|82.379|43626|44063|0.9901|82.145|43610|43807|0.9955|
|p31|81.914|14336|11848|1.21|81.595|14308|11835|1.209|
