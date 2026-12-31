# Requirements

## Formats

| Format | Read | Write |
|---|---|---|
| JPEG | Baseline and progressive; greyscale, YCbCr, RGB, CMYK | Yes |
| PNG | All colour types and depths, transparency, interlacing | Yes |
| GIF | Yes, including animation | Yes, including animation |
| WebP | Lossy, lossless, transparency | Lossy, lossless, transparency |

AVIF, JPEG XL, BMP, TIFF and SVG are not supported.

An animated GIF stays animated when the output is GIF. For any other output, and for an animated WebP, the first frame is used.

## Requests

| Request | Behaviour |
|---|---|
| `/images/photo.jpg` | The original file, unchanged and streamed |
| `?preset=small` | Resized and converted according to the preset |
| `?preset=small&background=f5f5f5` | A query value replaces the preset's value, for every parameter |
| `?width=400&height=300&format=webp` | Works without a preset |
| Unknown preset or invalid value | 400 with a short message, never a 500 |
| Parameter the host has switched off | 403 |
| Signature that is missing or wrong where one is required | 403 |
| Missing image | A redirect to the configured image, or else the next middleware, which ends in a 404 if the host does nothing |
| Damaged image, or one that exceeds a limit or the working memory | 422 with a short message that says which of these it is, never a 500. The host can choose to send the original unchanged instead |
| Unsupported file | 404 by default; the host can choose the next middleware, or list extensions that are served unchanged; see below |

Parameter names and path prefixes are not case-sensitive. Unknown parameters are ignored.

| Parameter | Values | Default | Meaning |
|---|---|---|---|
| `preset` | name | | A named set of the parameters below |
| `width`, `height` | pixels | | Target box. With one of them, the other follows from the aspect ratio |
| `max-width`, `max-height` | pixels | | Upper bounds |
| `fit` | `contain`, `inside` | `contain` | Both show the whole image. `contain` fills the rest of the box with the background, `inside` leaves it out, so the result can be smaller than the box |
| `enlarge` | `true`, `false` | `false` | With `false`, a source smaller than the box is returned at its own size, without padding |
| `background` | `rgb`, `rrggbb`, `rrggbbaa`, named colour | transparent | Fill for padding, and for transparency. White when the output has no transparency |
| `format` | `webp`, `jpeg`, `jpg`, `png`, `gif` | source format | Output format |
| `quality`, `jpeg-quality`, `webp-quality` | 0 to 100 | set by the encoder | Lossy quality |
| `lossless` | `true`, `false` | `false` | Lossless WebP |
| `signature` | text | | Proof that the host made this address; see below |

An empty value, as in `background=`, counts as not given. An invalid value is an error and is not ignored, because ignoring it would return, and cache, the full-size image.

## Responses

- Configurable `Cache-Control`; correct `Content-Type` and `Content-Length`; `HEAD` support.
- An `ETag` that follows the content of a result, and the time of change and length of an untouched original. `If-None-Match` gives a 304. After an image is replaced and its results are removed or expired, a browser or content delivery network that asks again gets the new image.
- An image does not change once it is published under an address. A cached result is therefore served without asking the source.
- A visitor who receives slowly costs a small, fixed amount of memory, whatever the size of the picture, as long as the result is in the disk cache. A result that is not stored stays in memory until its last visitor has it.
- A request timeout of the host gives the response of the host.

## Host configuration

The library contains no presets, colours, sizes or limits of its own choosing that a host cannot change. Everything below is an option. Each can be set in code and in a settings file. If both set the same option, the code wins.

| Option | Default |
|---|---|
| URL prefixes, each mapped to its own source; see below. Local folders get the same processing as remote sources | none |
| Presets: any name, any number, any combination of parameters | none |
| Values for parameters that neither the query nor the preset sets: `fit`, `enlarge`, `background`, `format`, quality per format | as in the parameter table |
| Query parameters that visitors may use. Restricting this to `preset` gives a presets-only site; adding `background` permits that one override. Others get a 403. In code this is `ImageParameters.Preset \| ImageParameters.Background`, in a settings file the text `Preset, Background`, which a second file replaces as a whole | all |
| Parameter names: aliases, and other names in place of the standard ones; see below | none |
| Maximum source bytes, source pixels, pixels and frames of an animation, output width and output height, working memory, JPEG scans, bytes of a colour profile. Each can be changed or switched off | safe values |
| Effort of the encoders, dithering and the transparency threshold of GIF | fast, on, 128 |
| JPEG that is cut off in its picture data: refuse it as damaged, or show what is present with grey in the missing part. A file cut off in its header, or damaged in another way, is refused in both cases | refuse |
| Resizes in parallel | number of cores |
| Working memory of all resizes together, including the originals they hold | none |
| Reads in parallel, for each source, so that one that hangs does not delay the others | 4 |
| Disk cache: on or off, folder, maximum size, free space to leave, minimum age before deletion and maximum age; see below | on, in the temporary folder of the system, 1 GB, 512 MB, 1 minute, none |
| `Cache-Control` | none |
| Addresses without parameters: send the original, or refuse them with a 403; see below | send |
| Unsupported files: 404, or leave them to the next middleware | 404 |
| Images that cannot be processed because of damage, a limit or working memory: 422, or the original unchanged | 422 |
| Extensions of unsupported files to serve unchanged, each with its content type, and the `Content-Security-Policy` for them; see below | none, a policy that blocks scripts |
| Image for a missing file: none, the built-in placeholder, or an address of the host | none |
| Placeholder: text, text colour and background colour | "Image Not Found", in neutral greys |
| Signed addresses: off, required for everything except a bare preset, or required always | off |
| Signing keys: one or more, so that a key can be replaced without breaking addresses in use | none |

- The only fixed bounds are those of a file format, such as 16,383 pixels per side for WebP. Asking for more is a 400 that says so, like asking for more than the maximum output size.
- When the request does not ask for too much, but the result would be too large because the original is, that counts as an image that exceeds a limit. An example is a preset with only a format, used for a very large photograph.
- The redirect for a missing image keeps the query, so the replacement gets the same size and format. The built-in placeholder is drawn at the requested size, so its text stays sharp. The text wraps and shrinks to fit, and is left out when the image is too small to read it. A `background` in the query takes precedence over the configured background. If the replacement is missing too, the answer is a 404 and not another redirect. A placeholder that would need more working memory than allowed is skipped, and that is logged once.
- When addresses without parameters are refused, an address with only unknown or empty parameters is refused too, and the source is not asked, so the answer does not tell whether the file exists. Files that are served unchanged are still sent. The option withholds the metadata of an original, not the picture itself: a request for its own format gives it at full size. Presets as the only parameter, or signatures, limit that. A missing file is not redirected to an image that would be refused for the same reason. Sending the original of an image that cannot be processed would publish it after all, so that combination is an error at start.
- Anything specific to a host, such as rewriting addresses, is ordinary middleware in the host.

## Sources

```csharp
builder.Services.AddImageFormatter(options => { })
    .AddFolder("/generic", "media/generic")
    .AddAzureBlobContainer("/images", connectionString, "images")
    .AddSource("/other", source);

app.UseImageFormatter();
```

- The rest of the address after the prefix is the path within the source, including subfolders: `/generic/logos/a.png` reads `media/generic/logos/a.png`.
- A prefix matches whole segments, so `/images` does not match `/images2`. If several match, the longest one is used.
- Folders can also come from a settings file: `"Folders": { "/generic": "media/generic" }`. A relative folder starts at the content root of the application.
- In a folder on Windows and macOS, the case of a file name does not matter. On Windows, all spellings share one result; on macOS only those that differ in the letters A to Z do. Elsewhere the case matters.
- On Windows, a folder that is set to be case-sensitive must not hold names that differ only in case.
- A short name that Windows generates, such as `PHOTOG~1.JPG`, is refused, because removing the results of the picture would miss it.
- Names that Windows cannot store or treats as a device are refused for every source, also on other systems. A source written by the host can then combine the path with a folder without opening something else.
- A path that leads outside the folder is refused, also through a symbolic link.
- A prefix that is registered twice in code, or a folder that does not exist, is an error at start. So is a setting in the settings file that is unknown or has the wrong form.
- Local disk is a source of the core and works without any extension. `AddSource` takes a source that the host has written.
- Azure Blob Storage comes from its own package and accepts a connection string, a SAS, or a `TokenCredential` such as a managed identity.
- `UseImageFormatter` comes before `UseStaticFiles`. Otherwise a folder that both serve gives the original and ignores the parameters.

## Files that are served unchanged

A host can list extensions with a content type, such as `.svg` with `image/svg+xml`, for files that the library does not process.

- It applies to a file with a listed extension whose content is not JPEG, PNG, GIF or WebP. A supported image with a listed extension is processed as usual, and any other file follows the choice for unsupported files.
- The original is streamed from its source, with and without parameters. A preset has no effect on it.
- The content type comes from the list and never from the source.
- It has the same `ETag`, 304, `HEAD`, `Content-Length` and `Cache-Control` as an untouched original. The limit on source bytes does not apply, and it is not stored in the disk cache.
- An invalid parameter, a parameter that is not allowed and a missing signature are refused before the source is asked.
- It gets a `Content-Security-Policy` that blocks scripts, because a browser runs the scripts in an SVG that someone opens. The host can change or omit it. Processed images do not get one.
- An extension or content type in the wrong form is an error at start, and so is a policy with a directive that browsers do not know. The period of an extension is optional, and an extension with and without it is the same entry. If one settings file has it with the period and another without, the one without is used.
- A signature is required where it is for an image. An address with only a preset is exempt if the host exempts bare presets, although it gives the original.
- The content is recognised from the first bytes. An unsupported file is never read into memory as a whole, whether it is listed or not.

## Parameter names

Decision 0009 explains the choice of names.

- A name with a hyphen is also accepted without it: `max-width` and `maxwidth`, `jpeg-quality` and `jpegquality`. This applies to aliases too.
- The setup has a method that adds an alias, such as `bgcolor` for `background`, so that addresses made for another server keep working. It has another that replaces a name, for a host that already uses that name for something else.
- In code: `options.AddAlias(ImageParameters.Background, "bgcolor")` and `options.ReplaceName(ImageParameters.Width, "size")`. In a settings file: `"ParameterAliases": { "bgcolor": "Background" }` and `"ParameterNames": { "Width": "size" }`.
- An alias stands for the name and not for the value.
- If code and the settings file use the same name for different parameters, the code wins. Case and hyphens make no difference to that.
- All names of a parameter are the same in every respect: the same permission, the same cached result. An address that contains two of them is a 400.
- A name that is used twice, or an alias for a parameter that does not exist, is an error at start.
- The signature is checked over the address as it was requested, before aliases are resolved. `signature` itself cannot be renamed, because the signing package writes it.

## Signed addresses

A signature stops visitors from composing addresses of their own, for example thousands of sizes of one image to exhaust the server.

- HMAC-SHA256 with a secret key over the requested path and all other parameters. Parameter names are put in lower case and sorted first, so their order does not matter, and changing, adding or removing one does.
- The host name is not part of it, so the same address works behind a content delivery network or on another domain. Neither is the visitor or the time: a signature proves who made the address, not who may see the image.
- The path base of the application is part of it.
- The signature is checked before the source or the cache is touched, and compared in constant time.
- `ImageFormatter.Signing` offers the function that signs an address, so an application that only creates links needs nothing else. See decision 0008.
- A redirect to the image for a missing file is signed by the server itself.
- Keys come from the host's configuration. They never appear in logs or error messages. A key shorter than 32 bytes is refused at start.

## Robustness

- Simultaneous requests for the same new result cause one job.
- Resizes run in parallel up to the configured number. The rest wait.
- With a maximum for the working memory of all resizes together, a job starts only when its share is free. The share is an upper estimate from the header of the original and the size of the result. Smaller jobs that fit go ahead of one that waits, but only for a time, so that every job gets its turn. A job that is larger than the whole maximum runs alone. Stored results and files that are sent unchanged do not count.
- A job that waits for memory holds no original and keeps no other job from reading or resizing. A job whose source hangs does keep its share, until its visitors leave, so a source written by the host needs a time limit.
- An image that cannot be processed is remembered, and tried again only when its time or length changes, or after the host removes results. Repeated requests for it then cost no more than for any other image. This needs a source that gives the time of the last change.
- Limits are checked before memory is allocated. They are on by default, because without them a single address or a small crafted file can use up all memory.
- Work stops when the visitor disconnects, unless another request waits for the same result.
- Every source refuses path traversal.
- A problem with the disk cache never fails a request; see below.

## Disk cache

The cache lives on the disk of one instance. It may be emptied at any moment, for example when a hosting platform restarts or moves the application. The default folder belongs to the account that runs the application, and other accounts cannot read it. On Linux, where all accounts share the temporary folder, the start fails if another account made that folder, and a folder that changes hands later is not used.

A result belongs to the place that its original came from. After a prefix is pointed at another folder or container, the old results are not used. Deploying a new version to another folder keeps one cache with one maximum size, because the application is recognised by its name.

Size:

- The maximum size counts the space that files take on disk, not only their length. Room is made before a file is written, so the cache does not grow past its maximum. The least recently used files go first, down to 90% of the maximum, so that not every request has to clean up.
- The disk is often shared with other applications. When less than the configured space is free, files are removed, and if that is not enough, results are served without being stored. A host may report more free space than the application can use, so the maximum size and the handling of a full disk do not depend on that number.
- A result that is larger than a tenth of the maximum is not stored.
- The list of files in memory is bounded by the same maximum.

Lifecycle:

- A file younger than the minimum age is not removed to make room.
- With a maximum age, a result is made again when it is older. This also limits how long a deleted original can still be served. Without it, only the size decides.
- The time of last use is kept by the cache itself, because many systems do not record it. It is saved now and then, so that the order survives a restart.
- At start the folder may be empty or in use before. Existing files are counted in the background, and unfinished files of an earlier process are removed. A folder that cannot be created or written is an error at start.
- After a start with an empty cache, the limit on parallel resizes and the single job per result keep the load bounded.
- A new version of the encoder uses new keys. Old results are not used again and are removed as the least recently used.

Removing on purpose:

- The host can remove all results of one original, or everything, through a service. It takes the decoded path of the original and refuses one with parameters. It returns the number removed and fails when a file remains. A result that is being made at that moment is not stored, also when another process that shares the folder makes it. An endpoint for it is up to the host, because it needs authorisation.
- This works on the instance that runs it. Other instances, content delivery networks and browsers keep their copies, so a changed image should get a new address.

Safety:

- A file appears under its final name only when it is complete.
- A new large result is sent from the disk. When storing it takes longer than a second, it is sent from memory instead.
- A full disk, a missing folder or a damaged file is logged, and the result is made and served without the cache. Writing is tried again after a pause.
- Two processes may use the same folder for a while, as during a deployment. Results stay correct; the maximum size is then approximate.
- A network folder is supported but not advised: it is slower, and instances that share it do not know of each other's files.

On Azure App Service, the temporary folder is local to the instance and is emptied at a restart, and `/home` is a network folder. On Linux, all applications of a plan share the local disk of an instance, so the maximum size has to leave room for the others.

## Images

- Apply EXIF orientation, then drop metadata. This includes a request whose size and format the original already has: only an original without metadata, colour profile or second picture is passed on unchanged. From a JPEG these are removed without encoding it again, so it loses no quality, unless it has to be turned or its colours converted, as with CMYK. In both cases the picture is not decoded, so damage in its data goes unnoticed. A request that sets a quality or a background always encodes.
- Convert to sRGB. A faulty profile is ignored, not an error.
- The limit on source pixels applies to each frame. An animation that stays animated has a second limit for all frames together.
- SVG counts as an unsupported file and is never processed. It can contain scripts, which is why serving it, always unchanged, is a choice of the host.

## Performance

Workload: Linux, two cores, JPEG and PNG originals, four requests at a time, every request a new size between 200 and 1,100 pixels square, `fit=contain`, `format=webp`, five minutes.

- Throughput is comparable to servers built on native codecs, measured on the same machine and image set.
- Resident memory is no higher than theirs, and level over several hours.

Also measure originals of 15 MB and more.
