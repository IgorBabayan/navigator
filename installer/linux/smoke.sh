#!/usr/bin/env bash
# Starts a published Linux build on a virtual display and waits for its first frame.
# Usage: installer/linux/smoke.sh <path-to-Navigator> [timeout-seconds]
#   e.g. installer/linux/smoke.sh publish/linux-x64/Navigator
# Used by CI for the native (Native AOT) build: code removed by trimming is only missed when the program runs, so a
# successful publish proves little. The run gets its own data folder (NAVIGATOR_DATA_DIR) and its own home folder, so
# it never reads or writes the settings, login items or plugins of a Navigator installed on the same machine.
set -euo pipefail

APP="$(readlink -f "$1")"
TIMEOUT="${2:-60}"
test -x "$APP" || { echo "::error::$APP missing or not executable"; exit 1; }
command -v xvfb-run > /dev/null || { echo "::error::xvfb-run is required (apt-get install xvfb)"; exit 1; }

DATA="$(mktemp -d)"
OUTPUT="$DATA/output.txt"
mkdir -p "$DATA/home"
PID=""
cleanup() {
  # The program runs in its own process group (setsid): the display server, Navigator and the shortcut agent it
  # starts all end here, and only they.
  if [ -n "$PID" ]; then kill -TERM -- "-$PID" 2> /dev/null || true; wait "$PID" 2> /dev/null || true; fi
  rm -rf "$DATA"
}
trap cleanup EXIT

env -u XDG_CONFIG_HOME -u XDG_CACHE_HOME -u XDG_STATE_HOME -u XDG_DATA_HOME HOME="$DATA/home" NAVIGATOR_DATA_DIR="$DATA" \
  setsid xvfb-run -a -s "-screen 0 1280x800x24" "$APP" > "$OUTPUT" 2>&1 &
PID=$!

for _ in $(seq "$((TIMEOUT * 2))"); do
  if grep -qs "First frame after" "$DATA"/logs/*.log; then
    grep -h "First frame after" "$DATA"/logs/*.log
    exit 0
  fi
  if ! kill -0 "$PID" 2> /dev/null; then
    echo "::error::Navigator exited before its first frame"
    cat "$OUTPUT"
    exit 1
  fi
  sleep 0.5
done

echo "::error::Navigator showed no first frame within $TIMEOUT seconds"
cat "$OUTPUT"
exit 1
