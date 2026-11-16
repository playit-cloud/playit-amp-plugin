#!/usr/bin/env bash
# Extracts the AMP assemblies the plugin compiles against into lib/. AMP provides them at runtime, so they
# are never committed or shipped. Needs dotnet, curl and unzip; scripts/build.sh runs this in a container.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
LIB="$ROOT/lib"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

URL="${AMP_DOWNLOAD_URL:-https://cubecoders.com/Downloads/AMP_Latest.zip}"
echo "Downloading $URL"
curl -fsSL "$URL" -o "$WORK/amp.zip"
unzip -q -o "$WORK/amp.zip" AMPVersion AMP_Linux_x86_64 'Plugins/InstanceManagerPlugin/InstanceManagerPlugin.dll' -d "$WORK"

# ModuleShared.dll lives inside AMP's single-file executable. sfextract targets .NET 8, and the SDK image only has
# the newest runtime.
dotnet tool install --tool-path "$WORK/tools" sfextract --version 2.3.0 >/dev/null
DOTNET_ROLL_FORWARD=Major "$WORK/tools/sfextract" "$WORK/AMP_Linux_x86_64" -o "$WORK/bundle" >/dev/null

mkdir -p "$LIB"
cp "$WORK/bundle/ModuleShared.dll" "$WORK/Plugins/InstanceManagerPlugin/InstanceManagerPlugin.dll" "$LIB/"
cp "$WORK/AMPVersion" "$LIB/AMPVersion.txt"
echo "AMP $(cat "$LIB/AMPVersion.txt") reference assemblies are in $LIB"
