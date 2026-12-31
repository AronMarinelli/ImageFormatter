# 0021: The major version is that of .NET

Status: accepted.

| Part | Meaning |
|---|---|
| Major | The major version of .NET that the packages are built for: 10.x needs .NET 10 |
| Minor | New features that do not break existing code |
| Patch | Corrections |

The packages of the core share one version number, including `ImageFormatter.Signing`, which also runs on older versions of .NET. They are always released together, because they use internal parts of each other and accept only their own version.

An extension follows the same rules for its number and can be released by itself. For now `ImageFormatter.AzureBlob` is released together with the core. A release before the final one is called `10.0.0-preview.1`, as .NET itself does.

## Consequences

- The version tells which .NET is needed.
- Changes that break existing code wait for the next major version, which comes once a year. An exception is a security problem that has no other solution.
- A new major version can appear without important changes of our own.
- The minor version and patch of an extension can differ from those of the core. Its package names the lowest version of the core that it works with.
- `eng/pack.sh` packs everything with the version of the tag. The first release of an extension by itself needs a tag of its own, and has to keep the version of the core out of it: a version given on the command line would also apply to the core packages that the extension refers to.
- `eng/pack.sh` refuses a tag with another major version than the target framework.
