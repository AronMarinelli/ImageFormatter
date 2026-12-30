# 0007: Draw the placeholder text ourselves

Status: accepted.

## Context

The placeholder for a missing image shows a text that the host configures. The base library cannot draw text into an image. A font file is licensed software, and reading one takes a parser for another complex format.

## Decision

Fill original outlines made from lines and cubic curves. The set covers the letters of Western European languages with their accents, digits and common punctuation.

## Consequences

- No font licence and no font parser.
- Letters are sharp at every size, because they are drawn at the requested size.
- The result is plain and even. A host that wants its own style, or another script, configures its own image.
- A text with a character outside the set is refused at start, with a message that names the character. A visitor never sees an empty box.

## Lettering and limits

The drawing grid has ten units from the capital top to the baseline,
7.2 for lowercase letters and three for descenders. The 21-unit pitch
keeps descenders clear of accents on the following line. Flat ends,
1.4-unit stems, thinner 1.22-unit crossbars and slight overshoot on
curves give the letters even weight. Straight sides need more space
than curves or diagonals. Adjust a few pairs where white space under
an overhang would otherwise suggest a word break. Measure advances
and pair corrections in tenths of a grid unit. With 14-pixel capitals,
two pixels of horizontal clearance guarantee one whole background pixel
at any horizontal alignment. Give narrow sides 0.62 grid units each
and add 0.3 when two face each other. This leaves at least 1.49 units
after rounding the advance, or 2.086 pixels. Where the widest parts
pass above and below each other, as in AV, tighten the pair instead.

Flatten each cubic into 32 chords once, independently of platform and
requested size. This is a bounded approximation of the curve. At the
80-pixel proof size even the long quarter bowls have chords spanning
about two pixels. Split at every vertex and edge intersection. Inside
each horizontal strip, nonzero winding gives a union of trapezoids
without overlapping interiors. For each pixel, clip the height of each
trapezoid to the row. Integrate the width to the left of its right edge
and subtract that for its left edge. Each clipped linear function has
at most a triangle or trapezoid and a full-width rectangle. This yields
the polygon area before rounding to 24 bits. Accumulate in the cleared
RGB planes so no extra pixel storage is needed. Composite once in straight
colour. Short spans with different edge slopes share one scalar path.

Reserve six percent on each side so the longest line stays clear of the
frame. Prefer a capital height of one tenth of the shorter side so a
short message stays unobtrusive. Use at least nine pixels because below
that the smaller counters become hard to distinguish. If the message
cannot fit even at nine pixels, omit it. A host targeting high-density
displays might want a higher threshold or a wider margin. These are
currently internal design choices.

Limit a message to 1024 UTF-16 units to bound layout work and temporary
storage even for a message consisting of line breaks. Accept precomposed
letters. CR, LF and CRLF force breaks. Collapse runs of ordinary spaces,
keep nonbreaking spaces within words and draw a soft hyphen as a short
hyphen. For each integer width budget greedy wrapping uses the fewest
lines. The scale allowed by height therefore never decreases as the
budget grows. The scale allowed by width never increases. Compare the
two budgets around their crossing to maximize the smaller scale. Cap it at the preferred size and wrap
again with the full available width to minimize the number of lines.
