# 0021: The major version is that of .NET

Status: accepted.

| Part | Meaning |
|---|---|
| Major | The major version of .NET that the packages are built for: 10.x needs .NET 10 |
| Minor | New features that do not break existing code |
| Patch | Corrections |

All packages share one version number, including `ImageFormatter.Signing`, which also runs on older versions of .NET. A release before the final one is called `10.0.0-preview.1`, as .NET itself does.

## Consequences

- The version tells which .NET is needed.
- Changes that break existing code wait for the next major version, which comes once a year. An exception is a security problem that has no other solution.
- A new major version can appear without important changes of our own.
- `eng/pack.sh` refuses a tag with another major version than the target framework.
