# Protocol flow

The client verifies the server certificate before signing the login challenge. After login it joins the channel, establishes the MLS groups, and starts sending encrypted media.

```mermaid
sequenceDiagram
    participant C as Client
    participant S as Aura server
    participant F as Channel founder

    C->>S: QUIC with TLS 1.3 and ALPN aura-dave
    Note over C: Verify WebPKI or certificate pin
    S->>C: Open bidirectional control stream
    S->>C: ServerHello 0x02 with 32-byte challenge
    C->>S: AuthRequest 0x03 with hybrid identity signature
    S->>C: AuthResponse 0x04 with session ID and account UUID
    S->>C: ServerState 0x13

    C->>S: JoinChannelRequest 0x10 with channel ID
    loop For voice and text independently
        C->>S: MlsJoin 0x50 with fresh KeyPackage
        alt First MLS member
            S->>C: MlsCreateGroup 0x52
            Note over C: Create group locally
        else Group has a founder
            S->>F: MlsAddMember 0x53 with joiner's KeyPackage
            F->>S: MlsCommitWelcome 0x51
            S->>C: MlsWelcome 0x55
            Note over S,F: Server relays MlsCommit 0x54 to other existing members
        end
    end

    Note over C,F: Each member derives sender keys from its MLS group
    C->>S: Encrypted audio via datagram 0x02 or stream frame 0x21
    S->>F: Relay encrypted audio
```

See the [custom client guide](../development/custom_client_guide.md) for the login and MLS handlers and the [control stream reference](../protocol/control_stream.md) for frame layouts.
