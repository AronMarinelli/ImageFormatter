#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/.."
bench=(dotnet artifacts/bin/ImageFormatter.Benchmarks/release/ImageFormatter.Benchmarks.dll)
tmp=$(mktemp -d)
trap 'rm -rf -- "$tmp"' EXIT

reject() {
  local name=$1 status=0 message reason='Nonportable job path'
  if [[ $name == missing.jpg ]]; then
    reason='Missing job source'
  fi
  shift
  message=$("${bench[@]}" "$@" 2>&1) || status=$?
  if [[ $status != 2 || $message != *"$reason"* || $message != *"$name"* ]]; then
    printf 'Expected exit 2 naming %s, got %d: %s\n' "$name" "$status" "$message" >&2
    exit 1
  fi
}

mkdir "$tmp/valid"
touch "$tmp/valid/COM10.jpg"
"${bench[@]}" jobs "$tmp/valid" 2 4 "$tmp/list"
printf 'missing.jpg\t200\t200\n' >> "$tmp/list"
reject missing.jpg run "$tmp/valid" "$tmp/list" --seconds 1 --output "$tmp/results"
[[ ! -e "$tmp/results" ]]

i=0
for name in 'a?b.jpg' 'a:b.jpg' 'a*b.jpg' 'a|b.jpg' 'a<b.jpg' 'a>b.jpg' 'a"b.jpg' \
    'CON.jpg' 'dir/aux.tar.jpg' 'prn/photo.jpg' 'NuL.jpg' 'com1.jpg' 'LPT9.jpg' \
    'part./a.jpg' 'part /a.jpg' 'a\b.jpg' $'a\001b.jpg'; do
  printf '%s\t200\t200\n' "$name" > "$tmp/list"
  reject "$name" run "$tmp/valid" "$tmp/list" --seconds 1
  if [[ $OSTYPE == linux* ]]; then
    mkdir -p "$(dirname "$tmp/$i/$name")"
    touch "$tmp/$i/$name"
    reject "$name" jobs "$tmp/$i" 1 4 "$tmp/list"
  fi
  ((i+=1))
done
echo "Checked $i nonportable paths and preflight of a missing source."
