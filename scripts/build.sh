#!/usr/bin/env bash
# Tests and builds the plugin, then writes the release files to dist/:
# - PlayitPlugin-<version>.zip, the PlayitPlugin folder that goes in the ADS instance's Plugins folder
# - install.sh, scripts/install.sh with that zip's version and SHA-256 filled in
# - agent-schema-release.json, the agent version playitd reports, to publish before the release.
# Outside a .NET SDK container it reruns itself in one, so the host only needs docker. CI runs it in that container.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"

if [ -z "${DOTNET_RUNNING_IN_CONTAINER:-}" ]; then
  exec docker run --rm \
    -v "$ROOT":/src -w /src \
    -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 \
    -e HOST_OWNER="$(id -u):$(id -g)" \
    "${DOTNET_SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}" bash -euo pipefail -c '
      trap "chown -R \$HOST_OWNER /src/lib /src/src /src/tests /src/dist" EXIT
      scripts/build.sh
    '
fi

VERSION="$(grep -oP '(?<=<Version>)[^<]+' src/PlayitPlugin/PlayitPlugin.csproj)"
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "<Version> must be major.minor.patch: $VERSION" >&2; exit 1; }
IFS=. read -r MAJOR MINOR PATCH <<<"$VERSION"

if ! command -v unzip >/dev/null || ! command -v zip >/dev/null; then
  apt-get update -qq && apt-get install -y -qq unzip zip >/dev/null
fi

# The AMP assemblies the plugin compiles against. AMP provides them at runtime, so they are never committed or shipped.
if [ ! -f lib/ModuleShared.dll ] || [ ! -f lib/InstanceManagerPlugin.dll ]; then
  WORK="$(mktemp -d)"
  URL="${AMP_DOWNLOAD_URL:-https://cubecoders.com/Downloads/AMP_Latest.zip}"
  echo "Downloading $URL"
  curl -fsSL --connect-timeout 30 --max-time 600 --retry 3 "$URL" -o "$WORK/amp.zip"
  unzip -q -o "$WORK/amp.zip" AMPVersion AMP_Linux_x86_64 'Plugins/InstanceManagerPlugin/InstanceManagerPlugin.dll' -d "$WORK"

  # ModuleShared.dll lives inside AMP's single-file executable. sfextract targets .NET 8, and the SDK image only has
  # the newest runtime.
  dotnet tool install --tool-path "$WORK/tools" sfextract --version 2.3.0 >/dev/null
  DOTNET_ROLL_FORWARD=Major "$WORK/tools/sfextract" "$WORK/AMP_Linux_x86_64" -o "$WORK/bundle" >/dev/null

  mkdir -p lib
  cp "$WORK/bundle/ModuleShared.dll" "$WORK/Plugins/InstanceManagerPlugin/InstanceManagerPlugin.dll" lib/
  cp "$WORK/AMPVersion" lib/AMPVersion.txt
  rm -rf "$WORK"
  echo "AMP $(cat lib/AMPVersion.txt) reference assemblies are in lib/"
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

sed "/\"agent_variant_id\"/a\\
    \"version_major\": $MAJOR,\\
    \"version_minor\": $MINOR,\\
    \"version_patch\": $PATCH,\\
    \"release_url\": \"https://github.com/playit-cloud/playit-amp-plugin/releases/tag/v$VERSION\"," \
  agent-schema-release.json >dist/agent-schema-release.json

echo "dist/PlayitPlugin-$VERSION.zip"
echo "dist/install.sh"
echo "dist/agent-schema-release.json"
