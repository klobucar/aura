# Bundled msquic for the Linux desktop client

.NET ships msquic, the QUIC library behind `System.Net.Quic`, on Windows but
not on Linux, where it is a separate system package. Rather than ask Linux
users to add Microsoft's package repository and install `libmsquic`, the
Linux desktop client ships its own `libmsquic.so.2` next to the executable,
built by `scripts/build-msquic.sh` from the pins in `versions.env`:

- **msquic**, at the commit behind a release tag, with the patch below.
- **OpenSSL**, from a release tarball checked against its SHA-256, linked
  **statically** into `libmsquic.so.2`. The library has no dependency on the
  system's OpenSSL and exports only msquic's own API, so its OpenSSL can't be
  confused with the system OpenSSL that .NET loads into the same process. It
  never reads the system `openssl.cnf` (`no-autoload-config`). .NET still
  validates the server certificate itself, against the system trust store.

It is built on Ubuntu 24.04 for `x86_64` and `aarch64`, like the rest of
the Linux client, which therefore needs glibc 2.39 or newer: Ubuntu 24.04,
Debian 13, current Fedora and anything newer. musl distributions (Alpine)
are not covered.

## Why the patch

msquic v2.6 restricts every OpenSSL connection to the classical key-exchange
groups `secp256r1:x25519` (`src/platform/tls_openssl.c`). Upstream's comment
says this works around two of its own test suites, which can't yet handle
the larger ML-KEM key shares spanning datagrams, not a protocol problem.
Without the patch, the desktop client never offers post-quantum key exchange
on Linux, whatever OpenSSL it uses.

`0001-offer-x25519mlkem768.patch` offers `X25519MLKEM768` first, keeping
`x25519` and `secp256r1` as fallbacks. The Aura server prefers the hybrid
group and accepts a client hello that spans several Initial packets
(`connection::tests` in `crates/aura-server`).

## Updating

1. Change the pins in `versions.env`: the msquic tag *and* its commit
   (`gh api repos/microsoft/msquic/git/ref/tags/<tag>`), the OpenSSL version
   *and* its tarball SHA-256 (the release asset's `digest`).
2. Check the patch still applies and still matters: upstream may have
   changed or removed the group list.
3. Run `scripts/build-msquic.sh out/` (an `ubuntu:24.04` container is
   enough). It fails if the library depends on a shared OpenSSL, exports
   anything but msquic's API, or lacks the patched group list.

OpenSSL security releases mean a rebuild: bump `OPENSSL_VERSION`.

## When to delete all this

Bundling exists because msquic isn't part of .NET on Linux, and the patch
because upstream pins classical groups. Remove the patch once msquic offers
ML-KEM with OpenSSL by default, or lets callers choose the groups (then set
them from the client instead). Remove the bundle entirely if .NET starts
shipping msquic on Linux, or if relying on the distribution's `libmsquic` is
acceptable again.
