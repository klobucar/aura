# Aura documentation

Aura is self-hosted voice and text chat for small groups. The native macOS app and the Windows and Linux desktop app support encrypted voice, text, and file sharing. Aura is pre-alpha. See the [security review](08_security_review.md) before using it.

| I want to… | Start here |
|---|---|
| Run a server and join a channel | [Quickstart](QUICKSTART.md) |
| Build my own client | [Custom client guide](development/custom_client_guide.md) and [Aura Core API reference](development/aura_core_api.md) |
| Implement the wire protocol | [Control stream](protocol/control_stream.md), [audio packets](development/codec_and_protocol.md), and [file transfers](protocol/file_transfer.md) |
| Understand the security model | [Threat model](THREAT_MODEL.md) and [MLS security](MLS_SECURITY.md) |
| Understand the codebase | [Server architecture](diagrams/02_server_architecture.md), [macOS client](diagrams/03_client_architecture.md), and [.NET client](diagrams/03_desktop_client_architecture.md) |
| See what's planned | [Roadmap](ROADMAP.md) |

The Rust crates live in `crates/`, the apps in `clients/`, and the build and deployment helpers in `scripts/`.
