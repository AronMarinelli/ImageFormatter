# 0009: Names of the query parameters

Status: accepted.

## Context

The parameters are part of every address that a host publishes, so they are hard to change after the first release. They share the query with whatever else the host puts there, and addresses made for another image server may have to keep working.

## Decision

- Where a generic word is clear enough, it is the name: `preset`, `width`, `height`, `format`, `quality`, `signature`.
- Otherwise the word from CSS is used where one exists: `background`, `max-width`, `max-height`, and `fit` with the value `contain`. Where there is none, the name says what happens: `enlarge`, `lossless`, `inside`.
- Several words are joined by a hyphen, as in CSS. The form without hyphens is accepted as well, because people type it that way: `max-width` and `maxwidth`. Documentation uses the hyphen. A name that applies to one format starts with that format: `jpeg-quality`.
- There are no built-in abbreviations, such as `w`.
- A host can add aliases and replace names. The library itself comes without other aliases.

## Consequences

- A host that moves from another server adds the aliases it needs. An address with an old value, and not only an old name, needs middleware of the host.
- New parameters follow the same rules.
