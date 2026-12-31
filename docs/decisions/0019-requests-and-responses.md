# 0019. Share a resize through cache publication

Status: accepted.

## Hosting

Call AddImageFormatter on the service collection. The optional first argument
selects a configuration section. Otherwise the section is ImageFormatter.
The delegates run after strict binding, also when AddImageFormatter is called
more than once. AddFolder takes a content-root-relative
or absolute directory and replaces the folder of a settings file for that prefix. AddSource accepts an IImageSource or a factory receiving
the root service provider. Sources must support concurrent reads. Register
dependencies with the host for disposal. Call UseImageFormatter before static
files. Restart to pick up configuration changes.

The adapter checks the whole configuration tree against generated property
metadata before binding. This supersedes 0010 for empty presets and malformed
values. Each preset must supply at least one parameter. The .NET 10 JSON
provider exposes both null and an empty object as null, and an empty array
as an empty string. Reject these for scalar options. Omit an option to keep
its default. Use a positive number for a numeric limit or the string
`"unlimited"` to disable a nullable limit. For example,

```json
{
  "ImageFormatter": {
    "MaxSourceBytes": "unlimited",
    "MaxParallelReads": 4,
    "Cache": { "MaxAge": "unlimited" }
  }
}
```

Refuse a duration without a colon, because the binder reads 30 as thirty days.
In code assign null to the corresponding property. The adapter translates
the explicit marker in a private snapshot, leaving host configuration intact.
SigningKeys takes a nonempty array when supplied. Omit it to use no keys.

Only GET and HEAD under registered prefixes enter the pipeline. Sign the
incoming target including PathBase. ExceptBarePreset exempts exactly one
nonempty preset pair, including a renamed parameter. MissingImagePath is a
decoded, application-relative rooted path without a query. This keeps redirects
on the application and lets it sign the replacement query. A PathBase taken from
a proxy header can still name another host, so refuse such a redirect with 400.
The replacement can
fall back to the placeholder or the next middleware. Compare the replacement
path exactly because the source can distinguish filename case.

Use the canonical source address of 0013 and effective settings of 0010.
Compare a validator weakly (RFC 9110 sections 8.8.3 and 13.1.2) with the ETag
of the picture that would be sent, never with the address. Ignore the wildcard
validator.

Pass on an original in the right size and format only when it holds nothing
but the picture: no metadata, colour profile, second picture, thumbnail or
trailing data. Compare the length of each record with its fields, because text
can hide in a longer one. Text inside the compressed picture itself stays
unnoticed: no program puts it there, and only decoding would tell. A preset
that limits the size then cannot reveal a location that it removes from larger
pictures. Store all of these.

From a JPEG in the right size and format, remove everything else and keep the
compressed picture. Encoding it again would cost quality and time for nothing.
Keep the segments that decoding needs, including that of Adobe, which tells how
the colours are stored. The result must pass the same check as an original that
is passed on, so a segment that was overlooked leads to encoding and never to a
leak. A picture that has to be turned or that has a profile other than sRGB
needs what would be removed, so encode it. The other formats are encoded as well:
photographs with a location are nearly always JPEG.

Neither kind is decoded: a damaged one is passed on like a bare request.
Decoding it only to look for damage would cost far more than sending it.

Let cancellation leave the middleware. The timeout middleware of the host
cancels the same token as a departing visitor and turns the exception into its
own response. Swallowing it gave an empty 200.

A bare request reads up to twelve bytes, enough to distinguish all supported
signatures including RIFF with a WEBP form type. Replay that prefix and copy
the stream without decoding or imposing generation limits. Omit Content-Length
when the source does not know it. When it does, hold back the last byte of the
response until the source has ended exactly there. A client and every cache on
the way then see an incomplete transfer when the source was longer or shorter,
and never a complete picture with missing data.

AllowOriginals set to false refuses such a request with 403, for a host that
does not want to publish its originals. Look at the effective parameters, so
that an unknown or empty one does not get around it. Refuse before asking the
source, because the answer would otherwise tell which files exist. Files of
PassThroughTypes are still sent: a preset gives the same file, so refusing it
would hide nothing. When such a file turns out to be a supported image, refuse
it after its first bytes. FailedImages set to Original would publish originals
after all, so refuse that combination at start.

For processing, read the same first bytes and stop there when the format is
unknown. An unsupported file above the source limit is then a 404 and not a
422, with and without parameters. Allocate a known-length input once after checking its size.
An unknown-length input at the exact byte ceiling cannot be distinguished from
an overrun without reading one byte too far. Refuse it. A known length can
equal the limit. Bad headers during processing and source limits produce 422,
illegal output sizes 400. The text of a 422 tells damage, a limit and a lack of
working memory apart, because the host can repair only the last two. Damage and
a lack of memory are also logged, once for each original.
For a declared length, verify EOF with a one-byte probe even at the ceiling.
A mismatch is a source failure. Log the exception and return a generic 500
with no-store and no validator. If a streamed response has already started,
abort the transfer because headers and status can no longer be changed.

Names of presets and aliases may consist of digits. Configuration providers
store an array as an object with the names 0, 1, 2 and so on, so exactly that
sequence is refused where named entries belong.

FailedImages can replace such a 422 by the original. It is off by default,
because an original can be far larger than the result, holds its metadata, and
can be refused by the browser as well. Send no-cache with it, so that a repaired
file or a higher limit takes effect at once, and the ETag of the original, so
that a browser does not fetch it again meanwhile. Log it, also for a limit,
because the page itself no longer shows that something is wrong. Values that are
invalid or too large in the address stay a 400, and a failing source a 500.
Keep no-store and private of the host next to no-cache: the original is no less
private than the image that was asked for.

A size that is too large has two possible causes. When the width or height that
is asked for exceeds the limit, the address is wrong, whatever the original: 400.
Otherwise the original is the cause, as with a preset that only sets a format.
That is a limit like the others: 422, or the original with FailedImages.

Remember why an original could not be processed. A browser asks again on every
view because of no-cache or no-store, and finding the damage near the end of a
large photograph takes as long as decoding all of it: 300 to 650 ms for 48
million pixels, against 1 ms for a stored result. Recognise the original by its
time and length, like its ETag, so that a repaired file shows at once. This costs
one open of the source for each request, or two when the original is sent.
Without a time there is nothing to compare, and the image is tried again. Forget
everything when the host removes results, so that a file replaced within
the same tick of the clock can be helped too. Keep at most 4096 of these, then
start over.

## Files that are passed on

PassThroughTypes maps an extension to a content type. UnsupportedFiles with
NextMiddleware only delegates to the next middleware, which cannot reach a remote
source. The content decides first: a supported image under a listed extension
is processed, because an extension can be wrong. The name decides only for
unknown content. Compare the last extension without case. An extension with
two dots can never match, so refuse it at start. Accept an extension without
its dot, because some hosts do not allow a dot in the name of a setting. Both
spellings are one entry, so code and settings can replace each other.

- Take the content type from the list. A source can carry any type that somebody
  gave the file when uploading it.
- Such a request opens the source before joining a job. A stream has one reader
  and cannot be shared, and the common case then costs one open. Like a bare
  original it uses no read or resize slot, because it holds one small buffer
  however slowly the visitor receives.
- When the content is a supported image after all, close it and share a job as
  usual, at the price of one more open for each visitor who arrives before the
  result is stored. Look in the disk cache first, so that later visitors do not
  depend on the source.
- A bare preset needs no signature with ExceptBarePreset, also for these files.
  Signatures limit how many results visitors can have made, and here nothing is
  made. A host that wants a signature for every original uses Always.
- The ETag of an original depends on the original, its time and its length, and
  not on the request. It includes the listed type, because a browser with a copy
  would otherwise keep the former type after a change.
- Send the Content-Security-Policy with a 304 too. A browser then replaces the
  policy of its copy. It overrides one that earlier middleware has set. A null
  policy leaves that one in place.
- The default policy permits inline styles, which drawings commonly use. It
  blocks scripts, forms and anything loaded from elsewhere, including pictures
  that a drawing embeds as data. The sandbox can also stop a viewer inside the
  browser, such as for PDF. A host with such files sets its own policy.
- Refuse a policy with a directive that is not in the specifications. A browser
  ignores it without a warning, so with default_src instead of default-src the
  scripts run. A host that needs a newer directive sets the policy to null and
  sends the header itself. In a settings file, where null is not possible, none
  omits the policy.
- Omit the policy for processed images. Their fixed type and nosniff leave
  nothing that could run.

## Work and ownership

One job owns a cancellation token per result. Each visitor waits with a
separate token. The last departure before completion removes
the job under a lock before cancelling it, so a new arrival can retry.
Cache misses independently queue for a read slot of their source, so a source
that hangs does not delay another. MaxParallelReads defaults
to four so network reads can overlap on a single processor. At 32 MiB per
original this bounds the read stage to 128 MiB of compressed input per source,
including completed reads awaiting CPU time. Dispose the source and acquire the resize
slot before releasing the read slot. Active conversions have their own
input and working memory budgets. Drawings only need the resize queue.
A slow cache lookup delays only its own key. Bare streams bypass both queues.

Release the processing slot and publish immutable bytes before reporting
the result or writing to disk, except for the large results of 0013. Keep the job available by key through publication
to disk, even if all visitors disconnect. On shutdown wait for outstanding
jobs before disposing the cache, for at most the shutdown timeout of the host. Limit pending writes to four by default,
enough to absorb a burst from four parallel visitors while bounding the
number of encoded buffers held for a slow disk. When full, skip storage and
warn at most once per Cache.RetryDelay.

Placeholder jobs use the same queue and storage, in a namespace outside
rooted source paths. Key by the canvas size, format, effective RGBA colours,
encoder options and text. Results of originals carry the same encoder options
in their key, so changing one does not serve files made with the former value.
A cached drawing remains a 404 with no-store to visitors. A drawing that needs
more than MaxWorkingBytes is skipped, and the next middleware answers as it does
without a placeholder.

## Memory of all jobs together

MaxParallelResizes counts a thumbnail and a photograph of 50 million pixels
as the same. A limit that suits the photographs makes the thumbnails wait.
MaxTotalWorkingBytes limits the memory instead. It is off by default, because
a safe amount depends on the machine.

A job reserves one amount before it allocates: the bytes of its original, 8 MiB
for what does not grow with the picture, the most expensive stage in planes, and
the most expensive other arrays, such as those of an encoder. The last two are
added although they belong to different stages, because the pool still holds the
planes of an earlier stage while a later one allocates arrays. WorkingSet
calculates this from the header, the size of the result and its format. Where
the header leaves a choice it takes the most expensive one. In about 200 trials with
all formats the real use stayed below the estimate. For a photograph from a
camera the estimate is about a fifth higher, for lossless WebP up to four times,
because its use depends on the content. A crafted file can use more than its
estimate: up to MaxWorkingBytes for each stage, and the encoded result on top
of that. A crafted animation took 11% more.

The header is in the file, so a job has to open its original before it knows its
amount. It reads the first 64 KiB, and up to 1 MiB when the header is not
complete yet, because metadata can come before it. Then it asks for its
share without waiting. If there is no room, it closes the file, gives back its
read slot and only then waits. It opens the file a second time when it has its
share. The price is one more open for a job that waits. In return the number of
waiting jobs costs no memory.

- Whoever holds memory waits only for a slot, and whoever holds a slot never
  waits for memory. That excludes a deadlock.
- The rotation in a PNG or WebP can follow the picture, and a source can leave
  out the length. Such a job takes what the start tells, and corrects it when the
  whole file is there. When it then needs more than is free, it gives back
  everything and waits for the larger amount. It keeps at least that amount the
  next time, so this happens once.
- Without a length, count one and a half times MaxSourceBytes, the largest a
  growing buffer can be. When 1 MiB does not contain the header, count
  the whole total. Both last until the file is read.
- Smaller jobs that fit may pass the first in the queue. One second after the
  first of them did, nobody passes any more, so the first gets its memory as soon
  as enough jobs end. The next one then gets a second of its own. A number of
  jobs instead of a time would hold up a large picture for longer the slower the
  small ones are.
- When enough memory comes free for the first in the queue, waiting jobs of at
  most half its size still go before it, within the same second. Large jobs that
  each take nearly the whole total would otherwise follow each other directly,
  and a thumbnail would wait for all of them instead of for one. The limit of
  half keeps jobs of about the same size in their order.
- A job larger than the total counts as the total, and so runs alone.
  MaxWorkingBytes still decides what is refused.
- A source that hangs keeps its share, like its read slot, until the visitors
  leave. Unlike the slot, the share is then missing for other sources too. A
  share for each source would leave memory unused when only one of them is busy.
- A constant stream of small images that are not stored yet slows down large
  ones that each take nearly the whole total. With 24 visitors who asked for
  thumbnails without a pause and a total just above one photograph, one photograph
  a second was made instead of fifteen. Each of them still got its turn, and
  six visitors with short pauses had no such effect. A shorter time to go
  ahead would make the thumbnails wait longer in all other cases.
- Placeholders count too. Stored results, bare originals and files that are
  passed on hold only a small buffer and do not count.

Measured on Linux with four processors: sixteen requests at once for a
progressive photograph of 36 million pixels, each for another size in WebP,
while a visitor asks for one small image after the other. Before is the version
without this budget and without the changes to buffers in 0006 and 0018. The
process takes 90 MB at the start.

| Width of the results | Budget | Peak memory | All sixteen ready | Small image, median | Small image, longest |
|---:|---|---:|---:|---:|---:|
| 2000 | Before | 771 MB | 8 s | 7.5 s | 7.5 s |
| 2000 | None | 562 MB | 7 s | 1.1 s | 5.3 s |
| 2000 | 400 MB | 501 MB | 10 s | 0.06 s | 1.1 s |
| 2000 | 200 MB | 240 MB | 17 s | 0.05 s | 1.1 s |
| 4096 | Before | 1359 MB | 11 s | 11 s | 11 s |
| 4096 | None | 881 MB | 12 s | 0.09 s | 8.8 s |
| 4096 | 400 MB | 318 MB | 26 s | 0.04 s | 1.7 s |
| 4096 | 200 MB | 302 MB | 21 s | 1.2 s | 2.3 s |

Without a budget the small images depend on luck: only a few got through, and
each of them waited until a photograph gave up its processor. The estimate for
the photographs of 4096 pixels is more than half of 400 MB, so they run one by
one there, and each of them is alone with 200 MB.

After three minutes of rest the process still had its peak: 741 MB before, 571 MB
without a budget and 491 MB with 400 MB. .NET collects only while there is work,
so the budget also decides what an idle server keeps.

DOTNET_GCHeapHardLimit is no replacement. With 512 MB and no budget, 14 or 15 of
the sixteen photographs of 4096 pixels failed for lack of memory, and those of
2000 pixels peaked at about 580 MB with and without it. Next to a budget it
did not lower the peak, and it made some runs slower.

## Many visitors at once

A catalogue of 1000 photographs of 1600×1200, shown 40 to a page as WebP of at
most 320×320. The server had two cores and 2 GB, and its source took 60 ms to
open a file. Each visitor used six connections, opened a random page, waited
about five seconds and opened the next. The visitors ran on other cores of the
same machine, so the network is not included. Browser caches were not simulated.

| Cache | Visitors | Images per second | Page, median | Page, 95% | Peak memory |
|---|---:|---:|---:|---:|---:|
| Empty, right after a start | 1 | 12 | 3.2 s | | 108 MB |
| Empty | 1 | | 0.9 s | | 119 MB |
| Empty | 10 | | 0.4 s | 5.2 s | 125 MB |
| Empty | 100 | | 21 s | 23 s | 149 MB |
| Filled | 100 | 631 | under 0.01 s | 0.01 s | 171 MB |
| Filled | 300 | 1899 | 0.01 s | 0.02 s | 190 MB |
| Filled | 1000 | 5947 | 0.01 s | 1.6 s | 311 MB |
| Filled, 50 visitors without a pause | 50 | 16669 | 0.11 s | 0.17 s | 311 MB |
| Filled, while 60 others ask for new images | 300 | 1597 | 0.11 s | 1.5 s | 215 MB |

No request of these failed or gave the content of another image, and the source
was opened once for each original. The rate with a filled cache follows the pauses of the visitors,
except in the row without a pause. A new thumbnail costs about 40 ms of
one core, so 1000 of them take around 20 seconds, whatever the number of visitors.

## Host defaults

- 32 MiB admits large camera originals including the 15 MB workload and
  bounds compressed data per job. 64 million pixels admits
  48 to 50 MP photographs with headroom. One full plane then costs about
  61 MiB. The independent working budget can still reject complex images.
- 400 MiB of working space allows four full planes at that scale next to four
  planes of the largest default result, or the coefficients of a progressive
  photograph of that size. 128 JPEG scans
  allows repeated progressive refinements while bounding repeated passes.
  Lossless WebP reserves 96 bytes per pixel of the result (0017), so this
  admits 2048 by 2048 there. Every other result fits up to 4096 by 4096.
- MaxSourcePixels applies to each frame. Only GIF to GIF reads more than one.
  For those, MaxAnimationPixels bounds the sum over all frames of the larger
  of original and result, because enlarging a small animation costs as much as
  reading a large one. 256 million admits 533 frames of 800 by 600 and takes
  on the order of ten to twenty seconds of one processor. MaxAnimationFrames
  defaults to 1000 to bound the work per frame even for tiny frames.
- MaxProfileBytes defaults to 4 MiB. Profiles of printing presses with several
  large tables are around half of that. A larger profile is ignored, as is a
  damaged one.
- Effort defaults to Fast. Thorough saves around one percent on lossy WebP and
  can take twice as long. GIF has no such choice. GifDithering defaults to true
  because photographs show bands without it. GifAlphaThreshold 128 is the
  midpoint. These limits and the source and parallelism limits accept null to
  disable.
- One active resize per logical processor avoids oversubscribing CPU-bound
  work. On memory-constrained hosts, set MaxTotalWorkingBytes instead of
  reducing this, so that small images keep all processors.
- WebP and JPEG encoder quality defaults are 75, matching the measured
  operating points in 0004 and 0015. Change the request key version when
  changing either fallback. Hosts override them through Defaults.
  Unchanged files bypass encoding. A translucent background on JPEG is blended
  over white.
- A 640 by 480 placeholder gives a 4:3 canvas when dimensions are absent.
  Grey #666 on #eee gives distinct neutral foreground and background.
  Encode it as lossless WebP, which suits flat colours and letters, unless the
  working budget is too small for that. Do not dither it in a GIF.
- Remember up to 4096 damaged original digests per application before
  resetting the warning set. This bounds retained text to roughly half a
  MiB plus collection overhead. Cache warnings follow the retry policy of 0013.

Run the local sample with `dotnet run --project samples/Local`. The adjacent
pictures.py generated the three included JPEGs.
