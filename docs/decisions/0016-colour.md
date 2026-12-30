# 0016. Interpret colour and orientation before resampling

## Entry points

Read ImageMetadata.Jpeg or Png over the encoded file and ImageMetadata.WebP
from the decoder's header. JPEG takes the component count from
JpegDecoder.ReadHeader and its orientation from the first EXIF segment. Orientation.Size maps the header
width and height to display dimensions. Exchange the decode minima too when
the axes interchange. WebP can put EXIF after the image data, so its header
reader walks the chunks to the end without expanding pixels.

JpegDecoder.Decode returns the four stored components in a Cmyk image for
both CMYK and YCCK. Keep the matching ImageMetadata until ImageColor.ToSrgb
has interpreted them. For the RGB path, call ToSrgb then Orientation.Apply.
Both consume their input and return an owned PlanarImage. Dispose only the
last result. Both operations check cancellation before allocating planes
and once per row. Charge the working byte limit for live plane strides
including alpha, adding the new plane before releasing the old one.
ToSrgb reuses the first three full-resolution planes where possible,
preserves alpha and samples at pixel centres using nearest neighbours.
Skip RGB conversion for unprofiled full-range YCbCr when the next stage
accepts those planes directly. For fractional edges, expand to RGB first
when reflecting a partial sample would move it to the leading edge.

CIPA DC-008 Orientation (IFD0 tag 0x0112) uses a single SHORT. Ignore an
incomplete directory, duplicate orientation or invalid value. Handle both
byte orders. As in browsers, retain the first directory's orientation
even if the next-directory pointer is damaged. Nothing here needs the
thumbnail directory. Transpose before reflection for values 5 to 8. Square planes
transpose in place. For unequal sides, release each source plane as soon as
its replacement is filled, limiting extra storage to one transposed plane.
Swap fractional extents with the axes.

## Colour decisions

T.872 section 6.5.3 identifies the Adobe transform by six bytes, including
the zero following Adobe. Without the marker use
ordinary ink amounts. For transform zero complement all four stored values.
For transform two use the T.871 full-range inverse on the first three to
obtain ink amounts and complement K. Without a usable profile assume each
ink removes its fraction of the remaining light independently. Thus red is
(255 − C)(255 − K)/255 rounded to nearest, and similarly for M and Y.
This approximation cannot model paper or interaction between inks.

PNG third edition Table 1 orders the supported chunks iCCP, sRGB, then
cHRM together with gAMA. Ignore damaged ancillary checksums. For missing
primaries assume sRGB. For missing gamma assume the sRGB transfer curve.
Scale the three primary XYZ vectors to reproduce white and use Bradford
adaptation to D65. A valid sRGB chunk needs no transform. The metadata
reader shares the PNG decoder's chunk and compressed profile readers.
Pass the decoder's PngMetadata to ImageMetadata.FromPng to reuse a parse.
Discard an incomplete zlib checksum even when all profile bytes arrived.

Use ICC.1:2022 clauses 7 to 10 for headers, tags and curve representations.
Accept input and display profiles for the matching channel layout.
Monochrome input, display and output profiles need only their curve
(8.3 to 8.5 and F.2). With a Lab connection space that curve gives L*.
Other output (prtr) and all colour space (spac) profiles require a supported
forward table. A reverse table alone cannot interpret the input. Prefer
A2B0 to A2B1. For lut16Type, lut8Type and lutAToBType (10.10 to 10.12)
interpolate the three fastest axes in tetrahedra to preserve the neutral
diagonal, then interpolate across adjacent slices for four inputs. This
needs at most eight grid points. Convert Lab to D50 XYZ when needed.
Map v4 perceptual reference black (Table 16) to zero while preserving white.
Matrix profiles work directly in relative XYZ. Bypass a matrix profile
only when every channel stays within one byte level of identity. For
each of the 256 red levels, find the smallest and largest possible red
output by adding the minimum and maximum contributions of green and blue.
These extrema are attainable because the inputs vary independently and
the output transfer is monotonic. Repeat for green and blue. This covers
every byte triple, including curves with plateaus between sampled levels.

RGB tables can mix channels nonlinearly. Check all 256 values on the
three primary axes and neutral diagonal. Also check the Cartesian product
of per-axis probes. Include both endpoints to cover all eight corners.
For up to 16 intervals per axis, probe each interior knot and each cell
midpoint. Choose the closest byte after the input curve. For finer grids,
spread 16 cells from first to last and probe their midpoints and interior
lower boundaries. Without a grid use 16 uniform intervals. This covers
every cell of a 17-point grid and limits the work even for a hostile
profile to 4 × 256 + 33³ = 36961 exact conversions. A deviation greater
than one level disables bypass. An isolated change outside the probes
can escape this heuristic.

ICC.1:2022 section 7.3.1 permits identical tag ranges. Sort by start
then end and reject any other overlap. Keep the two weighted products
and sum separate for curve interpolation and the fourth grid dimension.
Fusing one product with the sum can change the final byte at a threshold.

ProfileLimits bounds expanded bytes and the tag directory.
A zero budget disables profiles. Check table products before slicing.
For a matrix, tabulate the three linear contributions for every byte.
For a table, precompute each input byte's grid offset and interpolation
weight. Expand at most 262144 triples to four-lane vectors (4 MiB).
The three pairwise comparisons of fractional weights select the
intermediate tetrahedron corners. The first and last are always the
low and high corners. Break ties in axis order as in the scalar path.
Larger tables use the original bytes with the same interpolation.
Keep this storage local to the transform so it can be released with it.
The output transfer rounds clamped linear values to a 16-bit index.
The maximum slope is 12.92, so the index rounding contributes at most
255 × 12.92 / (2 × 65535) < 0.026 levels before rounding to a byte.
The exact path evaluates the transfer directly.

## Measurements

Run `py tests/fixtures/color/generate.py` and run ProfileTests.Reference
with detailed output. The script constructs all input profiles, disables
reference transform optimisation and stores 4096 device samples followed
by the independent 8-bit RGB output for each profile. The test prints sums
of absolute differences. Divide by 4096 for the means below.

| Profile | Maximum R/G/B | Mean R/G/B | Fast vs exact maximum R/G/B |
|---|---|---|---|
| Other primaries | 1/1/1 | 0.01245/0.00220/0.03442 | 1/1/1 |
| RGB mft2 | 1/1/1 | 0.01416/0.00342/0.03442 | 1/1/1 |
| RGB mft1 | 1/1/1 | 0.25830/0.30664/0.34937 | 1/1/1 |
| CMYK mAB | 1/1/1 | 0.01929/0.00977/0.02563 | 1/1/1 |

Two locally installed v2 output profiles used 8192 CMYK samples each,
generated by Python 3.11 Random(44).randbytes(32768) with the same
reference settings. CoatedFOGRA39 gave mean differences of
0.00476/0.00293/0.01868 and USWebCoatedSWOP gave 0.00623/0.00342/0.01831.
Both maxima were 1/1/1 against the independent output and the exact path.
Neither profile is distributed here.

These are sample measurements. They do not bound arbitrary profiles.

## Conversion times

On one Windows thread, time ToSrgb on independent 1000 × 1000 full-size
planes filled from Random(23), with ordinary ink polarity. Exclude source
creation and profile parsing. The following times in milliseconds are
medians of five calls in Release with tiered compilation disabled.
For the two print profiles, the initial measurement enabled class
recognition so both versions applied the profile.

| Profile | Initial | Revised |
|---|---:|---:|
| Other primaries | 76.6 | 6.1 |
| RGB mft2 | 490.3 | 32.9 |
| CMYK mAB | 744.4 | 36.2 |
| CoatedFOGRA39 | 856.2 | 54.5 |
| USWebCoatedSWOP | 1000.2 | 54.6 |

These are indicative measurements on a shared machine. Load and profile
structure affect the results. JPEG decoding, chroma expansion and ink
inversion are outside this comparison.
