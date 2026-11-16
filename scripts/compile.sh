#!/usr/bin/env bash
# Tests and builds the plugin, then writes the release files:
# - dist/PlayitPlugin-<version>.zip, the PlayitPlugin folder that goes in the ADS instance's Plugins folder
# - dist/install.sh, scripts/install.sh with that zip's version and SHA-256 filled in
# Runs inside a .NET SDK container: scripts/build.sh starts one locally, and .github/workflows/build.yml runs this
# in one directly.
set -euo pipefail

cd "$(dirname "$0")/.."
VERSION="$(grep -oP '(?<=<Version>)[^<]+' src/PlayitPlugin/PlayitPlugin.csproj)"

if ! command -v unzip >/dev/null || ! command -v zip >/dev/null; then
  apt-get update -qq && apt-get install -y -qq unzip zip >/dev/null
fi

if [ ! -f lib/ModuleShared.dll ] || [ ! -f lib/InstanceManagerPlugin.dll ]; then
  scripts/fetch-amp-refs.sh
fi

dotnet test tests/PlayitPlugin.Tests --nologo -v q
dotnet build src/PlayitPlugin -c Release --nologo -v q -warnaserror

STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT
OUT=src/PlayitPlugin/bin/Release/net10.0
mkdir -p "$STAGE/PlayitPlugin" dist
cp "$OUT/PlayitPlugin.dll" "$STAGE/PlayitPlugin/"
cp -r "$OUT/WebRoot" "$STAGE/PlayitPlugin/"

ZIP="$PWD/dist/PlayitPlugin-$VERSION.zip"
rm -f "$ZIP"
(cd "$STAGE" && zip -qr "$ZIP" PlayitPlugin)
sed -e "s/@VERSION@/$VERSION/" -e "s/@ZIP_SHA256@/$(sha256sum "$ZIP" | cut -d ' ' -f 1)/" scripts/install.sh >dist/install.sh
echo "dist/PlayitPlugin-$VERSION.zip"
echo "dist/install.sh"
