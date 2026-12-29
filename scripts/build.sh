#!/usr/bin/env bash
# Makes dist/Misc.Conciar.zip, the file merchants upload. Needs only Docker: it compiles against the
# files in nopCommerce's own image. Usage: scripts/build.sh v1.2.3
# The version is written into the copy only: in the repository it stays as it is, the tag decides.
set -euo pipefail

version="${1:?Usage: scripts/build.sh v1.2.3}"
version="${version#v}"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "Not a version: $version" >&2; exit 1; }
image="nopcommerceteam/nopcommerce:${NOP_VERSION:-5.00.2}"

cd "$(dirname "$0")/.."
rm -rf dist
mkdir -p dist/nop dist/Misc.Conciar

from="$(docker create "$image")"
trap 'docker rm -f "$from" >/dev/null; rm -rf dist/nop' EXIT
docker cp -q "$from":/app/. dist/nop/

docker run --rm -v "$PWD/src":/src:ro -v "$PWD/dist":/dist mcr.microsoft.com/dotnet/sdk:10.0 sh -c "
    cp -R /src /build && dotnet build /build/Nop.Plugin.Misc.Conciar -c Release -nologo -v q \
        -p:NopPath=/dist/nop -p:Version=$version -o /out \
    && cp -R /out/Nop.Plugin.Misc.Conciar.dll /out/plugin.json /out/logo.png /out/Views /dist/Misc.Conciar/ \
    && chown -R $(id -u):$(id -g) /dist/Misc.Conciar"

file=dist/Misc.Conciar/plugin.json
sed -E "s/^( *\"Version\": \")[^\"]*/\1$version/" "$file" > "$file.new" && mv "$file.new" "$file"
grep -qF "\"Version\": \"$version\"" "$file" || { echo "Version not found in $file" >&2; exit 1; }
cp LICENSE dist/Misc.Conciar/

# nopCommerce wants one folder in the zip, with plugin.json in it.
(cd dist && zip -qrX Misc.Conciar.zip Misc.Conciar)
echo "dist/Misc.Conciar.zip ($version)"
