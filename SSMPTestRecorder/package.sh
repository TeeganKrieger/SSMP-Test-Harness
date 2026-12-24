#!/usr/bin/env bash
# Builds the zip for the friends: SSMPTestRecorder/{SSMPTestRecorder.dll, README.md}. Usage: package.sh OUTDIR
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
out="$(mkdir -p "${1:?output folder}" && cd "$1" && pwd)"
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT
"${DOTNET:-dotnet}" build "$here" -c Release -o "$stage/build" >/dev/null
mkdir "$stage/SSMPTestRecorder"
cp "$stage/build/SSMPTestRecorder.dll" "$here/README.md" "$stage/SSMPTestRecorder/"
zip="$out/ssmp-playtest-recorder-$(git -C "$here" rev-parse --short HEAD).zip"
rm -f "$zip"
(cd "$stage" && python3 -m zipfile -c "$zip" SSMPTestRecorder)
echo "$zip"
