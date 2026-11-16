#!/usr/bin/env bash
# Runs scripts/compile.sh in a .NET SDK container, so the host only needs docker. Prints the plugin zip's path.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
IMAGE="${DOTNET_SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}"

docker run --rm \
  -v "$ROOT":/src -w /src \
  -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 \
  -e HOST_OWNER="$(id -u):$(id -g)" \
  "$IMAGE" bash -euo pipefail -c '
    trap "chown -R \$HOST_OWNER /src/lib /src/src /src/tests /src/dist" EXIT
    scripts/compile.sh
  '
