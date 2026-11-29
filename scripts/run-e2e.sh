#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT_DIR"

UNIFFI_BINDGEN_CS_TAG="${UNIFFI_BINDGEN_CS_TAG:-v0.12.0+v0.32.0}"

# Match Makefile convention on macOS when protoc is installed via Homebrew.
if [ -z "${PROTOC:-}" ] && [ -x /opt/homebrew/bin/protoc ]; then
  export PROTOC=/opt/homebrew/bin/protoc
fi

usage() {
  cat <<'EOF'
Usage: scripts/run-e2e.sh [server|desktop|all]

Targets:
  server   Run real-binary aura-server E2E tests
  desktop  Build aura-core/aura-server, generate C# bindings, and run desktop E2E tests
  all      Run both server and desktop E2E suites (default)
EOF
}

run_server_e2e() {
  local artifacts_dir="${AURA_E2E_ARTIFACTS_DIR:-$ROOT_DIR/target/e2e-artifacts/server}"
  mkdir -p "$artifacts_dir"
  echo "==> Running server E2E tests (artifacts: $artifacts_dir)"
  AURA_E2E_ARTIFACTS_DIR="$artifacts_dir" \
    cargo test -p aura-server --test binary_e2e_tests -- --nocapture
}

ensure_uniffi_bindgen_cs() {
  if ! uniffi-bindgen-cs --version 2>/dev/null | grep -qF "${UNIFFI_BINDGEN_CS_TAG#v}"; then
    echo "==> Installing uniffi-bindgen-cs ($UNIFFI_BINDGEN_CS_TAG)"
    cargo install --force \
      --git https://github.com/NordSecurity/uniffi-bindgen-cs \
      --tag "$UNIFFI_BINDGEN_CS_TAG" \
      uniffi-bindgen-cs
  fi
}

run_desktop_e2e() {
  local os lib_ext lib_path artifacts_dir
  os="$(uname -s)"
  case "$os" in
    Darwin) lib_ext="dylib" ;;
    Linux)  lib_ext="so" ;;
    *)
      echo "Unsupported OS for scripts/run-e2e.sh: $os" >&2
      exit 1
      ;;
  esac

  echo "==> Building aura-core and aura-server (release)"
  cargo build --release -p aura-core -p aura-server

  lib_path="$ROOT_DIR/target/release/libaura_core.${lib_ext}"
  if [ ! -f "$lib_path" ]; then
    echo "Expected native library not found at $lib_path" >&2
    exit 1
  fi

  ensure_uniffi_bindgen_cs

  echo "==> Generating C# UniFFI bindings"
  mkdir -p "$ROOT_DIR/clients/desktop/Generated"
  uniffi-bindgen-cs \
    --library "$lib_path" \
    --out-dir "$ROOT_DIR/clients/desktop/Generated"
  cp "$lib_path" "$ROOT_DIR/clients/desktop/Generated/"

  artifacts_dir="${AURA_E2E_ARTIFACTS_DIR:-$ROOT_DIR/target/e2e-artifacts/desktop}"
  mkdir -p "$artifacts_dir"

  echo "==> Running desktop E2E tests (artifacts: $artifacts_dir)"
  AURA_SERVER_BIN="$ROOT_DIR/target/release/aura-server" \
  AURA_E2E_ARTIFACTS_DIR="$artifacts_dir" \
    dotnet test "$ROOT_DIR/clients/desktop/E2E/Aura.Desktop.E2E.csproj" \
      --verbosity normal \
      --logger "trx;LogFileName=desktop-e2e.trx" \
      --results-directory "$artifacts_dir"
}

target="${1:-all}"
case "$target" in
  server)
    run_server_e2e
    ;;
  desktop)
    run_desktop_e2e
    ;;
  all)
    run_server_e2e
    run_desktop_e2e
    ;;
  -h|--help)
    usage
    ;;
  *)
    echo "Unknown target: $target" >&2
    usage >&2
    exit 2
    ;;
esac
