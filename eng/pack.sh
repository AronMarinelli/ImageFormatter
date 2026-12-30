#!/usr/bin/env bash
set -euo pipefail

output="${1:?usage: pack.sh <folder>}"
version=()

if [[ -n "${TAG:-}" ]]; then
  if [[ ! "$TAG" =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z]+(\.[0-9A-Za-z]+)*)?$ ]]; then
    echo "Tag '$TAG' is not a version such as v10.0.1 or v10.0.0-preview.1." >&2
    exit 1
  fi
  framework="$(sed -nE 's#.*<TargetFramework>net([0-9]+)\..*#\1#p' Directory.Build.props)"
  if [[ "${TAG%%.*}" != "v$framework" ]]; then
    echo "Tag '$TAG' does not have the major version of .NET $framework." >&2
    exit 1
  fi
  if ! git merge-base --is-ancestor HEAD origin/main; then
    echo "Tag '$TAG' is not on main." >&2
    exit 1
  fi
  version=("-p:Version=${TAG#v}")
fi

dotnet pack ImageFormatter.slnx -c Release -o "$output" "${version[@]}"

shopt -s nullglob
for package in "$output"/*.nupkg; do
  if [[ -n "${TAG:-}" && "$package" != *".${TAG#v}.nupkg" ]]; then
    echo "$package does not have version ${TAG#v}." >&2
    exit 1
  fi
  echo "$package"
done
