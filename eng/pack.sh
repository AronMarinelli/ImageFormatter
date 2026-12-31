#!/usr/bin/env bash
set -euo pipefail

output="${1:?usage: pack.sh <folder>}"

if [[ -z "${TAG:-}" ]]; then
  dotnet pack ImageFormatter.slnx -c Release -o "$output"
  exit
fi

if [[ ! "$TAG" =~ ^(([0-9A-Za-z]+)-)?v(([0-9]+)\.[0-9]+\.[0-9]+(-[0-9A-Za-z]+(\.[0-9A-Za-z]+)*)?)$ ]]; then
  echo "Tag '$TAG' is not a version such as v10.0.1 or v10.0.0-preview.1, or one of an extension such as AzureBlob-v10.0.1." >&2
  exit 1
fi
extension="${BASH_REMATCH[2]}"
version="${BASH_REMATCH[3]}"
major="${BASH_REMATCH[4]}"

framework="$(sed -nE 's#.*<TargetFramework>net([0-9]+)\..*#\1#p' Directory.Build.props)"
if [[ "$major" != "$framework" ]]; then
  echo "Tag '$TAG' does not have the major version of .NET $framework." >&2
  exit 1
fi
if ! git merge-base --is-ancestor HEAD origin/main; then
  echo "Tag '$TAG' is not on main." >&2
  exit 1
fi

projects=()
options=("-p:Version=$version")
for project in src/*/*.csproj; do
  name="$(basename "$project" .csproj)"
  if grep -q '<CoreVersion>' "$project"; then
    [[ "$name" != "ImageFormatter.$extension" ]] || projects+=("$project")
  elif [[ -z "$extension" ]]; then
    projects+=("$project")
  fi
done
if [[ ${#projects[@]} == 0 ]]; then
  echo "Tag '$TAG' names no extension." >&2
  exit 1
fi

if [[ -n "$extension" ]]; then
  # Apart from the other builds, which use the source of the core.
  options+=(-p:UsePublishedCore=true "-p:ArtifactsPath=$PWD/artifacts/extension")
  dotnet test --project "tests/ImageFormatter.$extension.Tests" -c Release "${options[@]}" --filter "TestCategory!=Azurite"
fi
for project in "${projects[@]}"; do
  dotnet pack "$project" -c Release -o "$output" "${options[@]}"
done

shopt -s nullglob
packages=("$output"/*.nupkg)
if [[ ${#packages[@]} != "${#projects[@]}" ]]; then
  echo "Expected ${#projects[@]} packages in $output, found ${#packages[@]}." >&2
  exit 1
fi
for package in "${packages[@]}"; do
  if [[ "$package" != *".$version.nupkg" ]]; then
    echo "$package does not have version $version." >&2
    exit 1
  fi
  echo "$package"
done
