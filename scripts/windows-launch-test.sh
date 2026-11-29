#!/usr/bin/env bash
# CI check on a Windows runner (Git Bash): start a published Aura.Desktop.exe,
# wait for its QUIC availability check, stop it, and fail unless QUIC loaded.
#
#   scripts/windows-launch-test.sh <path/to/Aura.Desktop.exe>
#
# This proves the single-file exe starts, extracts its native libraries and
# loads msquic.dll on a real Windows machine; checking that files exist
# can't. The app logs "[QuicSupport] QuicConnection.IsSupported: <bool>" as
# its main window comes up.
set -euo pipefail

exe="${1:?usage: windows-launch-test.sh <path/to/Aura.Desktop.exe>}"
log="${RUNNER_TEMP:-$(mktemp -d)}/aura-launch.log"
: > "$log"

"$exe" > "$log" 2>&1 &

for _ in $(seq 1 90); do
  grep -q "QuicConnection.IsSupported:" "$log" && break
  sleep 1
done

taskkill //F //IM "$(basename "$exe")" > /dev/null 2>&1 || true
wait 2>/dev/null || true

echo "--- app output ---"
cat "$log"
echo "------------------"

if grep -q "QuicConnection.IsSupported: True" "$log"; then
  echo "ok: the app started and QUIC is available"
else
  echo "FAIL: QUIC is not available in the published app (or it didn't start)"
  exit 1
fi
