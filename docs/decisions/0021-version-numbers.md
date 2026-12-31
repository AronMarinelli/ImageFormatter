# 0021: The major version is that of .NET

Status: accepted.

| Part | Meaning |
|---|---|
| Major | The major version of .NET that the packages are built for: 10.x needs .NET 10 |
| Minor | New features that do not break existing code |
| Patch | Corrections |

The packages of the core share one version number, including `ImageFormatter.Signing`, which also runs on older versions of .NET. They are always released together, because they use internal parts of each other and accept only their own version.

An extension follows the same rules for a number of its own. A release before the final one is called `10.0.0-preview.1`, as .NET itself does.

## Releasing

A tag on `main` starts a release, which waits for approval before it publishes.

| Tag | Releases |
|---|---|
| `v10.0.1` | The packages of the core |
| `AzureBlob-v10.0.1` | Only `ImageFormatter.AzureBlob`. Another extension has its own name before the version |

- The project of an extension names the lowest version of the core that it works with, as `CoreVersion`. Its release is built and tested with exactly that version from nuget.org. If it uses something that this core does not have, the build fails. Built with the current source of the core, that would only show at its users.
- When an extension needs something new from the core, release the core first and then raise `CoreVersion`.
- NuGet refuses a final version of an extension that asks for a preview of the core. Before the final version of an extension, set `CoreVersion` to a final version too.
- All other builds use the current source of the core, so a change to the core that breaks an extension fails at once.
- The release workflow can be started by hand with a tag to rehearse. That does everything except publish.

## Consequences

- The version tells which .NET is needed.
- Changes that break existing code wait for the next major version, which comes once a year. An exception is a security problem that has no other solution.
- A new major version can appear without important changes of our own.
- The minor version and patch of an extension can differ from those of the core.
- Whoever installs only an extension gets the core that it was made with. A correction in the core reaches them when they reference the core themselves or when the extension is released again with a higher `CoreVersion`.
- `eng/pack.sh` refuses a tag with another major version than the target framework.
- Packing compares each package with its version 10.0.0 on nuget.org and fails when existing code would no longer compile or run. A new extension has no such version yet, so its project leaves `PackageValidationBaselineVersion` empty until its first final release.
