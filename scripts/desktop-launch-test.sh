#!/usr/bin/env bash
# CI check: start a published desktop client, wait for its QUIC availability
# check, stop it, and fail unless QUIC loaded.
#
#   scripts/desktop-launch-test.sh <path/to/Aura.Desktop[.exe]>
#
# Windows runners run it under Git Bash. Linux needs a display: run it as
# `xvfb-run -a scripts/desktop-launch-test.sh ...`.
#
# This proves the published app starts, loads its native libraries and finds
# msquic on a real machine of that OS, which checking that files exist can't:
# the single-file builds passed file checks while shipping without working
# QUIC. The app logs "[QuicSupport] QuicConnection.IsSupported: <bool>" as its
# main window comes up.
set -euo pipefail

exe="${1:?usage: desktop-launch-test.sh <path/to/Aura.Desktop[.exe]>}"
log="${RUNNER_TEMP:-$(mktemp -d)}/aura-launch.log"
: > "$log"

"$exe" > "$log" 2>&1 &
pid=$!

for _ in $(seq 1 90); do
  grep -q "QuicConnection.IsSupported:" "$log" && break
  kill -0 "$pid" 2> /dev/null || break # exited early
  sleep 1
done

case "$(uname -s)" in
  MINGW* | MSYS* | CYGWIN*) taskkill //F //IM "$(basename "$exe")" > /dev/null 2>&1 || true ;;
  *) kill "$pid" 2> /dev/null || true ;;
esac
wait "$pid" 2> /dev/null || true

echo "--- app output ---"
cat "$log"
echo "------------------"

if grep -q "QuicConnection.IsSupported: True" "$log"; then
  echo "ok: the app started and QUIC is available"
else
  echo "FAIL: QUIC is not available in the published app (or it didn't start)"
  exit 1
fi
