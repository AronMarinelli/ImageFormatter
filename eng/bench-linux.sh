#!/usr/bin/env bash
set -euo pipefail

if (( $# < 2 )); then
  echo "Usage: $0 <image folder> <job file> [--memory 2g] [--server-gc off|on] [run options]" >&2
  exit 2
fi

absolute_dir() { (cd "$1" && (pwd -W 2>/dev/null || pwd)); }
root="$(absolute_dir "$(dirname "$0")/..")"
images="$(absolute_dir "$1")"
jobs="$(absolute_dir "$(dirname "$2")")/$(basename "$2")"
[[ -f "$jobs" ]] || { echo "Missing job file" >&2; exit 2; }
shift 2
memory="${MEMORY:-2g}"
gc=0
mounts=()
args=()
while (( $# )); do
  case "$1" in
    --memory) memory="$2"; shift ;;
    --server-gc)
      case "$2" in
        on) gc=1 ;;
        off) gc=0 ;;
        *) echo "Choose on or off" >&2; exit 2 ;;
      esac
      shift ;;
    --output)
      mkdir -p "$2"
      mounts+=(-v "$(absolute_dir "$2"):/results")
      args+=(--output /results)
      shift ;;
    *) args+=("$1") ;;
  esac
  shift
done

engine="${CONTAINER_ENGINE:-$(command -v docker || command -v podman || true)}"
[[ -n "$engine" ]] || { echo "Install Docker or Podman, or name another program in CONTAINER_ENGINE." >&2; exit 2; }

# Git Bash would otherwise rewrite container paths.
export MSYS_NO_PATHCONV=1
"$engine" run --rm --cpus 2 --memory "$memory" \
  -v "$root:/repo:ro" -w /repo -v "$images:/images:ro" -v "$jobs:/jobs.tsv:ro" \
  "${mounts[@]}" -e ArtifactsPath=/tmp/artifacts -e DOTNET_gcServer="$gc" \
  -e DOTNET_NOLOGO=1 -v imageformatter-nuget:/root/.nuget/packages \
  mcr.microsoft.com/dotnet/sdk:10.0 bash -ec '
    dotnet build bench/ImageFormatter.Benchmarks -c Release >&2
    exec dotnet /tmp/artifacts/bin/ImageFormatter.Benchmarks/release/ImageFormatter.Benchmarks.dll run /images /jobs.tsv "$@"
  ' bench "${args[@]}"
