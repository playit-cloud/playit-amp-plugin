#!/usr/bin/env bash
# Installs or updates the playit.gg plugin in this machine's AMP ADS instance, then restarts ADS. Game servers keep
# running. Run it as the user AMP runs as:
#
#   curl -fsSL https://github.com/playit-cloud/playit-amp-plugin/releases/latest/download/install.sh | sudo -u amp -H bash
#
# Set ADS_INSTANCE to pick one when the machine has several ADS instances.
set -euo pipefail

# scripts/compile.sh fills these in, so each release's script installs that release's zip.
VERSION="@VERSION@"
ZIP_SHA256="@ZIP_SHA256@"
ZIP_URL="https://github.com/playit-cloud/playit-amp-plugin/releases/download/v$VERSION/PlayitPlugin-$VERSION.zip"
README="https://github.com/playit-cloud/playit-amp-plugin#readme"

fail() {
  echo "Error: $*" >&2
  exit 1
}

# ampinstmgr prints each instance as "Key │ Value" lines, Module before Instance Name before Data Path.
ads_instances() {
  ampinstmgr --ShowInstancesList </dev/null | awk -F' *│ *' '
    $1 == "Module" { module = $2 }
    $1 == "Instance Name" { name = $2 }
    $1 == "Data Path" && module == "ADS" { print name "\t" $2 }'
}

# AMP loads the plugins named in AMP.LoadPlugins, a JSON array. Other plugins in it stay.
enable_plugin() {
  local config="$1"
  if grep -q '^AMP\.LoadPlugins=.*"PlayitPlugin"' "$config"; then
    return
  fi
  cp "$config" "$config.before-playit"
  if grep -q '^AMP\.LoadPlugins=\[' "$config"; then
    sed -i -e 's/^AMP\.LoadPlugins=\[\]/AMP.LoadPlugins=["PlayitPlugin"]/' -e 't' \
      -e 's/^AMP\.LoadPlugins=\[/AMP.LoadPlugins=["PlayitPlugin",/' "$config"
  else
    echo 'AMP.LoadPlugins=["PlayitPlugin"]' >>"$config"
  fi
  grep -q '^AMP\.LoadPlugins=.*"PlayitPlugin"' "$config" || fail "Couldn't add PlayitPlugin to AMP.LoadPlugins in $config."
}

main() {
  # Files written as root would be unreadable to AMP.
  if [ "$(id -u)" = 0 ]; then
    fail "Run this as the user AMP runs as, not root, with: ... | sudo -u amp -H bash"
  fi
  for tool in ampinstmgr curl unzip sha256sum timeout; do
    command -v "$tool" >/dev/null || fail "$tool is not installed."
  done

  mapfile -t FOUND < <(ads_instances)
  if [ -n "${ADS_INSTANCE:-}" ]; then
    mapfile -t FOUND < <(printf '%s\n' "${FOUND[@]}" | awk -F'\t' -v name="$ADS_INSTANCE" '$1 == name')
  fi
  case "${#FOUND[@]}" in
    0) fail "No ADS instance found for user $(id -un). Run this as the user AMP runs as." ;;
    1) ;;
    *) fail "Found several ADS instances. Pick one with ADS_INSTANCE=<name>: $(printf '%s ' "${FOUND[@]%%$'\t'*}")" ;;
  esac
  IFS=$'\t' read -r NAME DATA <<<"${FOUND[0]}"
  CONFIG="$DATA/AMPConfig.conf"
  [ -f "$CONFIG" ] || fail "$CONFIG not found."

  WORK="$(mktemp -d)"
  STOPPED=""
  trap cleanup EXIT

  echo "Downloading the playit.gg plugin $VERSION"
  curl -fsSL "$ZIP_URL" -o "$WORK/plugin.zip"
  echo "$ZIP_SHA256  $WORK/plugin.zip" | sha256sum --check --quiet - >/dev/null 2>&1 || fail "The download doesn't match its checksum."
  unzip -q "$WORK/plugin.zip" -d "$WORK"
  [ -f "$WORK/PlayitPlugin/PlayitPlugin.dll" ] || fail "The download has no PlayitPlugin.dll."

  echo "Stopping $NAME. Game servers keep running."
  STOPPED=1
  # ampinstmgr waits forever for an ADS that is still starting, which ignores the stop.
  timeout 120 ampinstmgr --StopInstance "$NAME" </dev/null >/dev/null ||
    fail "$NAME didn't stop. If it just started, run this again in a minute."
  rm -rf "$DATA/Plugins/PlayitPlugin"
  mkdir -p "$DATA/Plugins"
  cp -r "$WORK/PlayitPlugin" "$DATA/Plugins/"
  enable_plugin "$CONFIG"

  echo "Starting $NAME"
  touch "$WORK/started"
  timeout 120 ampinstmgr --StartInstance "$NAME" </dev/null >/dev/null || fail "$NAME didn't start."
  STOPPED=""

  # AMP logs whether each plugin loaded, and why not.
  for _ in $(seq 60); do
    LOG="$(find "$DATA/AMP_Logs" -name '*.log' -newer "$WORK/started" 2>/dev/null | head -n 1)"
    if [ -n "$LOG" ]; then
      if grep -q "Loaded PlayitPlugin" "$LOG"; then
        echo "Installed. In AMP, choose playit.gg in the left menu."
        return
      fi
      if REFUSED="$(grep -m 1 "load plugin PlayitPlugin" "$LOG")"; then
        case "$REFUSED" in
          *"developer licence"*) fail "AMP needs a developer licence to load the plugin. See $README" ;;
          *) fail "AMP didn't load the plugin: ${REFUSED#*: }" ;;
        esac
      fi
    fi
    sleep 1
  done
  fail "AMP didn't report loading the plugin within 60 seconds. Check $DATA/AMP_Logs."
}

# Never leave ADS stopped, even when a step fails.
cleanup() {
  if [ -n "$STOPPED" ]; then
    timeout 120 ampinstmgr --StartInstance "$NAME" </dev/null >/dev/null || true
  fi
  rm -rf "$WORK"
}

# Piped from curl, bash runs a script as it reads it. Calling main last means a cut-off download runs nothing.
main
