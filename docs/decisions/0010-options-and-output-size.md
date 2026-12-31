# 0010. Resolve requests before reading the image

Status: accepted.

Bind ImageFormatterOptions through the host's options system and construct one
ImageRequestParser at startup from the resulting value. Construction validates
and copies the settings. Share one parser across threads and rebuild on
configuration changes. The parser, request, layout, RGBA channels and errors
are internal to the core, its ASP.NET Core adapter and tests. This keeps options
framework dependencies out of the core. For example, a configuration section
can contain

```json
{
  "Defaults": { "Format": "WebP" },
  "Presets": { "small": { "Width": 320, "Quality": 80 } },
  "AllowedParameters": "Preset, Background",
  "ParameterAliases": { "bgcolor": "Background" },
  "ParameterNames": { "Width": "size" }
}
```

Defaults and named presets use ImagePreset with nullable properties. Use
ImageFileFormat and ImageFit names in configuration and query syntax for
Background. A JSON preset name cannot contain a colon because configuration
uses it to separate sections. Code can supply such names directly.
An empty object supplied for a preset property counts as an unset value.

Each ParameterAliases value and ParameterNames key identifies one ImageParameters flag.
Configuration providers merge each dictionary by key. ParameterNames removes the old
query spelling before aliases are added. Aliases and replacement names must
be ASCII. Parameter lookup folds ASCII case and removes hyphens. Signature
handling belongs before TryParse (decision 0008) and has no permission flag.
Preset names compare by ordinal case-insensitive equality.

AllowedParameters combines flags such as ImageParameters.Preset |
ImageParameters.Background. Bind one comma-separated text value using enum
names such as MaxWidth. A later file or environment variable replaces the
whole value. The default is All. The binder alone maps explicit null to None.
The raw text check below rejects explicit null before binding. Empty text,
empty arrays and unknown names fail binding. Startup rejects undefined bits.

The ASP.NET Core package checks the raw configuration section before binding.
Hosts that bind the options themselves must perform the same checks.

- When supplied, `AllowedParameters` must be a single text value without
  children. Reject numeric values and numeric entries in a combination.
  The .NET binder accepts both `42` and `"Preset, 2"` as parameters.
- `ParameterAliases` and `ParameterNames` must be objects. Reject lists. Each entry must
  contain a single text value without children.
- Each key in `ParameterNames` must be a parameter name. Reject numeric keys.

Then bind with `ErrorOnUnknownConfiguration` enabled. Default binding can
drop misspelled alias targets. Even strict binding can silently retain an
earlier text value when a later provider adds children. The core receives
only the bound value and cannot detect these cases.

TryParse ignores empty values and unknown names. It returns a RequestError
without echoing visitor text on invalid or forbidden input. No supplied
settings means stream the original. This includes selecting an empty preset
without overrides even when defaults are configured. Otherwise resolve each
setting from query, preset, then defaults. Within each level use a specific
quality before general quality. Absent quality delegates to the encoder.
Unspecified background resolves to white for JPEG and transparent for the rest.

ImageRequest.CacheKey starts with v1. Change the version for changes affecting
encoded bytes. The original has a dedicated marker. Other keys contain width,
height, maximum width and height, fit, enlargement, RGBA, format, JPEG and
WebP qualities and lossless in fixed order with invariant formatting and
empty fields for unspecified values. Keep both qualities because the source
format may still be unknown. Combine with source identity for cache and ETag.
Aliases, preset names, permissions and signature do not describe the picture.

TryGetOutput takes oriented dimensions. Cap each target by its corresponding
maximum. A maximum alone can shrink but cannot initiate enlargement. Only two
explicit targets create a padding box. If both bounds admit the source and
enlargement is disabled, leave the canvas at source size. Otherwise choose the
smaller scale by integer cross multiplication. Round the dependent dimension
once to nearest, ties up, with a minimum of one pixel. Products and rounding
use signed 64-bit arithmetic. Contain centres the picture with odd spare pixels
on the right or bottom. Inside discards padding.

Reject excessive generated canvases before allocating pixels. Each host limit
defaults to 4096 pixels (at most 16 Mi samples per full plane) and can be
disabled independently with null. WebP permits 16383 per side, JPEG and GIF
65535, PNG up to the positive signed 32-bit maximum. Streaming a bare original
bypasses generation limits. An unchanged layout and format can also reuse the
source unless background, applicable quality or lossless encoding requires work.
