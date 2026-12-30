#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && (pwd -W 2>/dev/null || pwd))"
engine="${CONTAINER_ENGINE:-$(command -v docker || command -v podman || true)}"
[[ -n "$engine" ]] || { echo "Install Docker or Podman, or name another program in CONTAINER_ENGINE." >&2; exit 2; }

# Git Bash would otherwise rewrite the container-side paths to Windows paths.
export MSYS_NO_PATHCONV=1

"$engine" run --rm --cpus "${CPUS:-2}" --memory "${MEMORY:-2g}" \
  -v "$root:/repo:ro" -w /repo \
  -e ArtifactsPath=/tmp/artifacts \
  -v imageformatter-nuget:/root/.nuget/packages \
  mcr.microsoft.com/dotnet/sdk:10.0 \
  dotnet test --solution ImageFormatter.slnx -c Release --results-directory /tmp/results "$@"
