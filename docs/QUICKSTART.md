# Run Aura locally

Build Aura from source, start a server on your machine, and try voice and text in the Lounge.

> **Pre-alpha.** Keep sensitive conversations off Aura while it’s experimental. [Security review](08_security_review.md)

## Prerequisites

Install stable Rust and the Protocol Buffers compiler (`protoc`).

- On macOS, run `brew install protobuf`. If Cargo cannot find it, set `PROTOC` to the path returned by `command -v protoc`.
- On Debian or Ubuntu, install `protobuf-compiler`, `libasound2-dev`, and `pkg-config`.
- For the native macOS app, use Xcode 26 or later on a supported macOS version. The built app targets macOS 15 and later.
- For the desktop app, install the .NET 11 SDK. Windows requires Windows 11 or Windows Server 2022 or later. Linux builds from CI include their own `libmsquic.so.2`; to run a development build on Linux, install `libmsquic` 2.2 or later, or build the bundled one into `clients/desktop/Generated/` with `scripts/build-msquic.sh clients/desktop/Generated` ([bundled MsQuic build notes](https://github.com/klobucar/aura/blob/main/third_party/msquic/README.md)).

On a clean checkout, fetch the pinned Opus model data before building. Run this from the repository root in a POSIX shell, such as Git Bash on Windows.

```bash
(
  cd crates/opus16-sys/vendor/opus &&
  sh dnn/download_model.sh a5177ec6fb7d15058e99e57029746100121f68e4890b1467d4094aa336b6013e
)
```

The server and both clients use these files. See [Vendoring Opus](development/vendoring-opus.md) for details.

## 1. Start the server

Run this from the repository root to listen on the local machine only.

```bash
AURA_BIND_ADDRESS=127.0.0.1:8443 cargo run -p aura-server
```

In PowerShell, use these two commands.

```powershell
$env:AURA_BIND_ADDRESS = "127.0.0.1:8443"
cargo run -p aura-server
```

The server stores its state in `aura.db` and creates a **Lounge** channel on a fresh database. Keep the terminal open while you try the clients. [Server configuration](https://github.com/klobucar/aura/blob/main/server.toml)

## 2. Open a client

### Native macOS app

Open `clients/macos/Aura.xcodeproj` and run the **Aura** scheme. Xcode builds the Rust library and generates the Swift bindings as part of the build. [Xcode build notes](https://github.com/klobucar/aura/blob/main/clients/macos/Aura/RUNNING.md)

### .NET desktop app

From the repository root, build the Rust library and install the same C# binding generator version that desktop CI uses.

```bash
cargo build --release -p aura-core
cargo install --force --git https://github.com/NordSecurity/uniffi-bindgen-cs --tag v0.12.0+v0.32.0 uniffi-bindgen-cs
```

Use the library for your platform to generate `aura_core.cs`. Place both the generated source and the native library in `clients/desktop/Generated/`.

| Platform | File |
| --- | --- |
| Windows | `target/release/aura_core.dll` |
| Linux | `target/release/libaura_core.so` |
| macOS development | `target/release/libaura_core.dylib` |

On Linux or macOS, set `library` to the appropriate path above. This example uses Linux.

```bash
library=target/release/libaura_core.so
mkdir -p clients/desktop/Generated
uniffi-bindgen-cs --library "$library" --out-dir clients/desktop/Generated
cp "$library" clients/desktop/Generated/
```

On Windows, run these commands in PowerShell.

```powershell
$library = "target/release/aura_core.dll"
New-Item -ItemType Directory -Force clients/desktop/Generated | Out-Null
uniffi-bindgen-cs --library $library --out-dir clients/desktop/Generated
Copy-Item $library clients/desktop/Generated/
```

For .NET development on macOS, install `libmsquic` with Homebrew and use `./run.sh` from `clients/desktop/`. On Windows or Linux, launch from the repository root.

```bash
dotnet run --project clients/desktop/Aura.Desktop.csproj
```

## 3. Join the Lounge

Add a server profile for `127.0.0.1:8443` and choose a display name using printable ASCII characters. The local server uses a self-signed certificate by default. Accept the certificate for the local server you just started, then join **Lounge**.

Connect a second client with a different display name and join the same channel. Send a message or use push-to-talk to try the connection in both directions.

## Optional admin setup

To create the first admin, set `AURA_BOOTSTRAP_ADMIN_KEY` to your client’s 64-character hex Ed25519 public key and `AURA_BOOTSTRAP_ADMIN_NAME` to its display name before starting the server with an empty database. Admins can verify users. The `verification.mode` setting controls whether verification is disabled, optional, or required at login. [Server configuration](https://github.com/klobucar/aura/blob/main/server.toml)

## Developer checks

Run Rust workspace tests with `cargo test --workspace`. After setting up the desktop library, run desktop unit tests with `dotnet test clients/desktop/Tests/Aura.Desktop.Tests.csproj`. [Contributing guide](https://github.com/klobucar/aura/blob/main/CONTRIBUTING.md) · [Fuzzing guide](FUZZING.md)
