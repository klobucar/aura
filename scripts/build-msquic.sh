#!/usr/bin/env bash
# Build the libmsquic.so.2 bundled with the Linux desktop client: msquic at
# a pinned commit with Aura's patch, statically linked against a pinned
# OpenSSL. See third_party/msquic/README.md for why.
#
#   scripts/build-msquic.sh <output-dir>
#
# Writes <output-dir>/libmsquic.so.2 and the licence notices for msquic and
# OpenSSL. Needs: bash, curl, git, perl, make, cmake, a C/C++ toolchain.
set -euo pipefail

out="${1:?usage: build-msquic.sh <output-dir>}"
repo="$(cd "$(dirname "$0")/.." && pwd)"
pins="$repo/third_party/msquic"
# shellcheck source=../third_party/msquic/versions.env
source "$pins/versions.env"

mkdir -p "$out"
out="$(cd "$out" && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
jobs="$(getconf _NPROCESSORS_ONLN 2>/dev/null || echo 2)"

echo "== OpenSSL $OPENSSL_VERSION"
tarball="$work/openssl.tar.gz"
curl -fsSL -o "$tarball" \
  "https://github.com/openssl/openssl/releases/download/openssl-$OPENSSL_VERSION/openssl-$OPENSSL_VERSION.tar.gz"
echo "$OPENSSL_SHA256  $tarball" | sha256sum -c -
tar -C "$work" -xzf "$tarball"
ossl="$work/openssl-prefix"
(
  cd "$work/openssl-$OPENSSL_VERSION"
  # Static and position-independent, to link into libmsquic.so. It never
  # reads the system openssl.cnf (written for the distribution's own
  # OpenSSL), and the private OPENSSLDIR keeps it from finding one.
  ./Configure no-shared no-module no-tests no-docs no-autoload-config -fPIC \
    --prefix="$ossl" --libdir=lib --openssldir=/usr/lib/aura/openssl >/dev/null
  make -j"$jobs" >/dev/null
  make install_sw >/dev/null
)

echo "== msquic $MSQUIC_TAG"
src="$work/msquic"
git clone --quiet --depth 1 --branch "$MSQUIC_TAG" https://github.com/microsoft/msquic.git "$src"
actual="$(git -C "$src" rev-parse HEAD)"
if [[ "$actual" != "$MSQUIC_COMMIT" ]]; then
  echo "msquic $MSQUIC_TAG is $actual, expected $MSQUIC_COMMIT" >&2
  exit 1
fi
for patch in "$pins"/*.patch; do
  echo "applying $(basename "$patch")"
  git -C "$src" apply "$patch"
done
# OpenSSL 4 made X509_get_subject_name() return a const pointer; msquic's
# self-signed-certificate helper (server/test tooling the client never
# calls) still assigns it to a non-const one, which GCC rejects under
# msquic's -Werror. Exempt only that warning.
cmake -S "$src" -B "$work/build" -DCMAKE_BUILD_TYPE=Release \
  -DCMAKE_C_FLAGS="-Wno-error=discarded-qualifiers" \
  -DQUIC_TLS_LIB=openssl \
  -DQUIC_OPENSSL_INCLUDE_DIR="$ossl/include" -DQUIC_OPENSSL_LIB_DIR="$ossl/lib" \
  -DQUIC_BUILD_SHARED=ON -DQUIC_ENABLE_LOGGING=OFF \
  -DQUIC_BUILD_TOOLS=OFF -DQUIC_BUILD_TEST=OFF -DQUIC_BUILD_PERF=OFF >/dev/null
cmake --build "$work/build" -j"$jobs" >/dev/null

lib="$(find "$work/build" -name 'libmsquic.so.2*' -type f | head -n 1)"
[[ -n "$lib" ]] || { echo "libmsquic.so.2 not built" >&2; exit 1; }
cp "$lib" "$out/libmsquic.so.2"
strip --strip-unneeded "$out/libmsquic.so.2"
cp "$src/LICENSE" "$out/LICENSE.msquic"
cp "$work/openssl-$OPENSSL_VERSION/LICENSE.txt" "$out/LICENSE.openssl"

echo "== checks"
so="$out/libmsquic.so.2"
# OpenSSL is inside, not a runtime dependency on the system's.
if readelf -d "$so" | grep -E 'NEEDED.*lib(ssl|crypto)'; then
  echo "libmsquic.so.2 depends on a shared OpenSSL" >&2
  exit 1
fi
# Only msquic's API is exported, so the OpenSSL inside can't be mixed up
# with the system OpenSSL that .NET loads into the same process.
# (Type-A entries are version-script nodes, not symbols.)
exported="$(nm -D --defined-only "$so" | awk '$2 != "A" {print $3}' | grep -v -E '^(MsQuic|_init$|_fini$)' || true)"
if [[ -n "$exported" ]]; then
  echo "libmsquic.so.2 exports more than msquic's API:" >&2
  echo "$exported" | head -n 20 >&2
  exit 1
fi
grep -a -q 'X25519MLKEM768:x25519:secp256r1' "$so" || { echo "group patch missing" >&2; exit 1; }
glibc="$(objdump -T "$so" | grep -o 'GLIBC_[0-9.]*' | sort -uV | tail -n 1)"
echo "ok: $(basename "$so") $(stat -c %s "$so") bytes, needs up to $glibc"
