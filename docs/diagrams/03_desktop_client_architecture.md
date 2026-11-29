---
title: Desktop (C#) Architecture
description: Architecture of the C# desktop app and its connection to the Rust core.
---
# Desktop Client Architecture (C#)

The desktop client uses .NET 11 and Avalonia on Windows and Linux, with a macOS development build. It uses System.Net.Quic over MsQuic.

```mermaid
graph TB
    subgraph UI ["Avalonia UI Layer"]
        MWV["MainWindowView"]
        MWV -->|Binding| VM["MainWindowViewModel"]
        VM -->|Notify| TI["Talking Indicators"]
    end

    subgraph Services [".NET Services Layer"]
        ANC["AuraNetworkClient<br/>(MsQuic)"]
        AM["AudioManager<br/>(Rust native audio)"]
        RAE["RustAudioEngine<br/>(UniFFI Bridge)"]
        UI_ID["UserIdentity<br/>(Secure Crypto)"]
    end

    subgraph RustCore ["Rust Core (UniFFI Bindings)"]
        direction TB
        ASW["AudioSenderWrapper"]
        ARW["AudioReceiverWrapper"]
        TC["TextCryptoWrapper"]
        
        subgraph Pipeline ["Audio Pipeline"]
            OPUS["Opus Codec"]
            DAVE["DAVE Crypto"]
            JB["Jitter Buffer"]
        end
    end

    subgraph Network ["Network Layer (MsQuic)"]
        QUIC["QUIC Connection"]
        STR["Control stream with audio frames 0x21"]
        FS["File transfer streams"]
    end

    %% UI to Services
    MWV --> VM
    VM --> ANC
    VM --> AM

    %% Services to Rust
    AM -->|"PCM Samples"| RAE
    RAE --> ASW
    ASW --> OPUS
    OPUS --> DAVE
    DAVE -->|"Encrypted"| ANC

    ANC -->|"Packets"| ARW
    ARW --> DAVE
    DAVE --> OPUS
    OPUS --> JB
    JB -->|"popMixed()"| RAE
    RAE --> AM

    %% Network
    ANC --> QUIC
    QUIC --> STR
    QUIC --> FS

    %% Server
    QUIC -->|"TLS 1.3"| SERVER["Aura Server"]

    style UI fill:#e1f5ff
    style Services fill:#fff9e1
    style RustCore fill:#e1e5ff
    style Network fill:#ffe1f5
    style SERVER fill:#ffe1e1
```

## Component Responsibilities

### Avalonia UI Layer
- **MainWindowView**: XAML-based interface for channels and chat.
- **MainWindowViewModel**: Manages channel, chat, and audio state for the views.
- **Talking Indicators**: Bindings to `ActiveSpeakers` collection in the network client.

### .NET Services
- **AuraNetworkClient**: Manages the life cycle of the `MsQuic` connection. Reads and writes control frames and opens or accepts streams for file transfers.
- **AudioManager**: Runs capture and playback through Rust native audio and coordinates the encoding and decoding loops.
- **RustAudioEngine**: C# wrapper for the UniFFI-generated `AudioSenderWrapper` and `AudioReceiverWrapper`.
- **UserIdentity**: Loads and saves the hybrid Ed25519 and ML-DSA-65 identity.

### Rust Core (UniFFI Bridge)
- Identical to the macOS implementation, ensuring cryptographic consistency across platforms.
- **AudioSenderWrapper**: Encodes + Encrypts.
- **AudioReceiverWrapper**: Decrypts + Decodes + Buffers.

## Platform Differences

| Feature | macOS (Swift) | Desktop (C#) |
|---------|---------------|--------------|
| **UI Framework** | SwiftUI | Avalonia UI |
| **Networking** | Network.framework | MsQuic (.NET) |
| **Audio API** | AVAudioEngine / AudioUnit | CPAL via Aura Core |
| **FFI Bridge** | UniFFI (Swift) | UniFFI (C#) |
| **Key Storage** | Apple Keychain | Local identity file |

## Data Flows

### Voice Receive Path
1. **AuraNetworkClient** reads a reliable audio frame (`0x21`) from the QUIC control stream.
2. **AuraNetworkClient** routes the payload to the UniFFI `AudioReceiverWrapper`.
3. **Rust Core** authenticates and decrypts the packet, then queues the Opus payload in the jitter buffer.
4. **AudioManager** periodically calls `popMixed()` on a high-priority audio thread.
5. Decoded, mixed PCM goes to the platform output through the Rust audio backend.
