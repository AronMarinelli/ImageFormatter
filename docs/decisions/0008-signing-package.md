# 0008: A separate package for signing addresses

Status: accepted.

## Context

The application that creates a link is often not the one that serves the image. It needs to sign addresses, but not to decode images.

## Decision

`ImageFormatter.Signing` contains the function that signs an address and the one that checks it. It has no dependencies, not even on the rest of ImageFormatter. The image server uses the same package, so both sides cannot drift apart.

What is signed:

1. The path, percent-decoded and encoded again in one fixed way, so that `%7E` and `~` are equal. Upper and lower case differ.
2. Every parameter except `signature`, as pairs of name and value. Names are put in lower case. Pairs are sorted by name and then by value, and encoded in the same fixed way, so that a value that contains `&` or `=` cannot pass for another parameter.
3. A version marker in front, so that the rules can change later without old signatures becoming valid under new rules.

The signature is HMAC-SHA256 in URL-safe Base64 without padding.

### Version 1

The message starts with ASCII `v1` and one LF byte, followed by the canonical rooted path. If any non-signature pairs remain, append `?` and join the encoded `name=value` pairs with `&`. There is no final newline. Split on literal delimiters before decoding once. Encode each component as UTF-8, leaving only ASCII letters, digits and `-._~` literal. Write every other byte as `%HH` with uppercase hex. Keep the slashes between path segments.

| Input | Rule |
|---|---|
| Absolute URL or rooted path | Accept only HTTP and HTTPS for absolute URLs. Sign only the path and query. An absent absolute path means `/`. Preserve the original spelling, authority and fragment. |
| Authority and fragment | Reject an empty authority, backslashes, controls, spaces or unpaired surrogates in the authority. Reject unpaired surrogates in the fragment. Verify refuses any literal `#`. |
| `width=1&height=2` and `width=1%26height=2` | Distinct. Split at literal `&` and the first literal `=`. The second example has one value, encoded as `1%26height%3D2`. |
| `+`, `%20`, `%2B` | In query names and values, literal plus means space. In paths it means plus. Encoded plus always means plus. |
| Empty and absent values | Keep `width=` distinct from omission even when the image option treats them alike. A bare `?` means no pairs. |
| Missing `=`, empty name or empty pair | Reject, including a trailing `&`. |
| Names and order | Reject non-ASCII names after decoding because servers can disagree on Unicode case equivalence. Lowercase ASCII A to Z and sort decoded names in ordinal order. Preserve case in paths and values. Include unknown names. |
| Repeated names | Reject after decoding and folding, including two signatures. No value tie-break is needed. |
| Signature | Replace an existing value in place or append a pair before the fragment. Sign refuses malformed escapes, invalid UTF-8 and ASCII controls including DEL in the old value, even though it need not authenticate. Verify exactly 43 literal Base64url characters against every key. |
| Escapes | Hex case is immaterial. Reject incomplete or non-hex escapes, ASCII controls and DEL. |
| Path segments | Reject decoded `.` and `..`, double slashes, encoded slash and raw or encoded backslash. Keep a single trailing slash. |
| Unicode | Raw text and escaped UTF-8 agree. No normalization or non-ASCII folding. Reject unpaired surrogates and invalid UTF-8. |
| Long addresses | Check for a possible signature length before buffering. Use space proportional to input and sort only pairs. Reject unrepresentable byte counts. The host sets request size limits. |

### Middleware

Pass the raw request target to `Verify` before rewriting or resolving aliases. For an absolute-form request target, first extract its raw path and query. A decoded path can lose the distinction between `%2F` and `%252F`. If a proxy changes the path, sign the path that arrives at the server.

Reject requests containing two names for the same parameter, including `max-width` and `maxwidth` or a host-defined alias (decision 0009). The signature does not protect their order, so choosing the first or last value could change the result.

## Consequences

- An application that only creates links takes on one small package.
- The first key signs and every key is accepted. To replace a key: add the new one behind the old one on the server, move it to the front where links are made, and remove the old one when its links are no longer in use.
- Whoever has the key can make valid addresses. It belongs in a secret store, and never in code that runs in a browser.
