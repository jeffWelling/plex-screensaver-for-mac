#!/usr/bin/env bash
# Tests, publishes and packages Montage for Windows on macOS or Linux. See README.md.
set -euo pipefail

usage() { echo "usage: build.sh [--skip-tests] [--arch x64|arm64]" >&2; exit 2; }

skip_tests=
arches="x64 arm64"
while [ $# -gt 0 ]; do
    case "$1" in
        --skip-tests) skip_tests=1 ;;
        --arch)
            case "${2:-}" in x64|arm64) arches="$2" ;; *) usage ;; esac
            shift ;;
        *) usage ;;
    esac
    shift
done

cd -- "$(dirname -- "$0")" # global.json applies from here
command -v zip >/dev/null || { echo "build.sh needs zip." >&2; exit 1; }
if command -v sha256sum >/dev/null; then sha256="sha256sum"; else sha256="shasum -a 256"; fi
version=$(sed -nE 's/^MARKETING_VERSION *= *([0-9.]+).*/\1/p' ../Version.xcconfig)
[ -n "$version" ] || { echo "MARKETING_VERSION not found in Version.xcconfig." >&2; exit 1; }

# Packages from an earlier run must not pass for the result of this one.
mkdir -p dist
rm -f dist/Montage-*-windows-*.zip dist/SHA256SUMS

if [ -z "$skip_tests" ]; then
    # Montage.Windows.Tests needs Windows; build.ps1 runs it.
    dotnet test tests/Montage.Core.Tests -c Release
fi

staging=$(mktemp -d "$PWD/dist/.staging-XXXXXX")
trap 'rm -rf "$staging"' EXIT

for arch in $arches; do
    name="Montage-$version-windows-$arch"
    dotnet publish src/Montage.Windows -c Release -r "win-$arch" -p:DebugType=none -o "$staging/publish-$arch"
    mkdir "$staging/$name"
    cp "$staging/publish-$arch/Montage.exe" "$staging/$name/Montage.scr"
    cp packaging/Install.cmd packaging/Uninstall.cmd packaging/README.txt "$staging/$name/"
    (cd "$staging/$name" && zip -q -X "../$name.zip" Montage.scr Install.cmd Uninstall.cmd README.txt)
done

# Nothing reaches dist until every architecture has succeeded.
(cd "$staging" && $sha256 Montage-*.zip > SHA256SUMS)
mv "$staging"/Montage-*.zip "$staging/SHA256SUMS" dist/
echo "Packages are in $PWD/dist:"
cat dist/SHA256SUMS
