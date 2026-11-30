---
title: Building a Custom Aura Client
description: Connect a third-party client to Aura, authenticate, and exchange encrypted voice, text, and files.
---

# Building a Custom Aura Client

Start by connecting and reading the channel list. Then join a channel and get encrypted text working between two clients. Add voice and file transfers once both clients can handle MLS membership changes.

| Integration | What to use |
|---|---|
| Rust | Use `aura-core` for identity, MLS, text, files, and audio. Use `aura-protocol` for protobuf types. |
| Swift, Kotlin, C#, or Python | Generate bindings for `aura-core` with UniFFI. See the [build commands](aura_core_api.md#build-and-generate-bindings). |
| Independent wire implementation | Use the [control stream](../protocol/control_stream.md), [authentication wire format](#authentication-wire-format), [MLS security](../MLS_SECURITY.md), [audio codec](codec_and_protocol.md#1-fastaudiopacket-wire-format), and [file transfer](../protocol/file_transfer.md) references. Match the server and core versions you target, especially the provisional MLS ciphersuite. |

When you use `aura-core`, your app owns the QUIC connection, certificate verification, control framing, and persistent storage. It also owns capture and playback when built without the `native-audio` feature. The shipping implementations are in `clients/macos` and `clients/desktop`.

## Connect and authenticate

1. Connect to the server over QUIC, using TLS 1.3 and ALPN `aura-dave`. The default port is `8443`. Verify the server certificate using WebPKI or a trusted certificate pin. The server prefers `X25519MLKEM768` and also offers `X25519`, `secp256r1`, and `secp384r1`.
2. Accept the server-opened bidirectional control stream. Read exactly 33 bytes for the unframed `ServerHello` (`0x02`). Pass the 32 challenge bytes after the type byte to `build_auth_request`.
3. Load your existing 64-byte identity secret from secure storage. On first use, call `generate_identity_secret` and persist its output. Call `build_auth_request` with the secret, display name, challenge, and optional server password. Write the returned buffer directly to the stream.
4. Read the framed `AuthResponse` (`0x04`) and pass its payload to `decode_auth_response`. If `success` is false, surface `error_message` and stop login. Use `session_id` for packets and live presence. Use `user_uuid` for the account ID and the `MlsWrapper` constructor.
5. Decode the initial `ServerState` from `0x13` with `decode_server_state`. Apply later `ProfileUpdated` (`0x46`) and `UserStatusUpdate` (`0x45`) messages as they arrive. The snapshot omits avatars. Keep cached avatars when a new snapshot arrives and apply avatar changes from `ProfileUpdated`.

### Read and write control frames

Ordinary control frames use `[type: u8][payload length: u32 LE][payload]`. Read exactly the announced payload length. Enforce size limits before allocating the payload buffer. The control stream also carries bare `0x00` keepalives and the unframed `ServerHello`.

| API | Bytes to read or write |
|---|---|
| `build_auth_request` | A complete `0x03` frame. Write it once. |
| `encode_join_channel_request`, `encode_mls_envelope`, `encode_encrypted_text_packet` | A protobuf payload. Prepend the type and length. |
| `decode_auth_response`, `decode_server_state`, `decode_mls_envelope` | Pass the payload after reading the five-byte header. |

Send a bare stream `0x00` every 10 seconds for application keepalive; the server ends a session that sends nothing for 20 seconds. Close the QUIC connection when your app quits, so the server sees the user leave at once instead of after that timeout. Use the protocol reference for [payload limits and message types](../protocol/control_stream.md#framing), [RTT probes](../protocol/control_stream.md#control-stream-ping-0x05-0x06), and [close codes](../protocol/control_stream.md#connection-close-codes).

### Certificate pins and invite links

For a self-signed server, use the SHA-256 hash of the leaf certificate's DER bytes as the pin. With trust on first use (TOFU), save the fingerprint on first acceptance and check it on later connections. If an invite supplies a pin, require the certificate to match it.

```text
aura://<host>[:<port>][/<channel-id>][?fp=<sha256-hex>][&pw=<password>]
```

- `host` accepts a DNS name, IPv4 address, or bracketed IPv6 address. The optional `port` defaults to `8443`.
- `channel-id` is the server's channel ID encoded as a single percent-encoded path segment.
- `fp` is an optional 64-character hex certificate pin. Accept either case and emit lowercase.
- `pw` is an optional percent-encoded server password. Decode a literal `+` as `+`. Use `?pw=` if it is the first query parameter.

## Join a channel and establish MLS

1. Send `JoinChannelRequest` as frame `0x10` with the desired channel ID.
2. Create a fresh `MlsWrapper.create_key_package()` for each group. Send one `MlsJoin` envelope (frame `0x50`) per group with the same channel ID. Voice has group type `1`, and text has group type `2`.
3. Dispatch incoming MLS frames by channel and group type. A group can send and receive encrypted payloads after `create_group` or `join_group` succeeds for that group.

| Incoming frame | SDK action | Reply |
|---|---|---|
| `0x52` `MlsCreateGroup` | Call `create_group` as founder. | None |
| `0x53` `MlsAddMember` | Call `add_member` with the joiner's KeyPackage. | Send `0x51` with a `commit_welcome` payload containing the commit, Welcome, and `new_member_session_id` from the request’s `target_session_id`. |
| `0x54` `MlsCommit` | Call `process_commit`. Refresh keys after the epoch changes. | None |
| `0x55` `MlsWelcome` | Call `join_group` with the Welcome. | None |
| `0x56` `MlsRatchetRequest` | Call `self_update` as founder. | Send `0x57` with the commit. |
| `0x58` `MlsSyncMembers` | Call `remove_members_except` with the supplied account UUIDs. | Send `0x57` with the commit if a removal changed the group. |

Refresh local keys after a commit you create as founder, too. On a channel move or removal, call `forget_group` for both groups and clear that channel's media state. If the server sends a `ChannelDeleted` notice (`0x47`), use the fallback channel when available. Reconnect with the saved identity secret and fresh MLS state. See the [channel removal rules](../protocol/control_stream.md#leaving-a-channel-involuntarily) and [MLS group lifecycle](../MLS_SECURITY.md#mls-group-lifecycle).

## Exchange encrypted content

### Text

1. Export the local session's text key with `export_text_key(channel_id, session_id, None)`. Get the current **text** epoch with `current_epoch(channel_id, false)`.
2. Create a message with `create_text_message_record`, passing your account UUID. Encrypt it with `TextCryptoWrapper`, encode the result with `encode_encrypted_text_packet`, and send it as frame `0x30`.
3. On receive, decode the encrypted packet. Use its sender session ID and epoch to export the matching key with `export_text_key(channel_id, sender_session_id, Some(epoch))`, then decrypt. Register sender session IDs with `register_text_sender` once you have the text group and know the senders so their keys can be retained across epoch changes.

For an independent implementation, encode the `TextMessage` protobuf and prepend 16 zero bytes. Encrypt the result with XChaCha20-Poly1305, a random 24-byte nonce, and empty associated data. Store the final 16 bytes of the AEAD output in `tag` and the preceding bytes in `ciphertext`. Verify the prefix after decryption before decoding the protobuf.

### Voice

1. Export the local session's voice key with `export_audio_key`. Create an `AudioSenderWrapper` and set its epoch from `current_epoch(channel_id, true)`. On later epoch changes, call `update_key` with the new key and epoch.
2. Feed the sender 960 mono PCM samples at 48 kHz per call to `process`. If it returns a packet, send `[0x02][packet]` as a datagram or frame the packet as `0x21` on the control stream.
3. Register each peer's voice key with `AudioReceiverWrapper.add_sender`. Use the low 16 bits of the voice epoch as the epoch hint. Update registered senders with `update_sender_key` after a commit and remove departed senders.
4. Pass the datagram bytes after `0x02`, or the framed `0x21` payload, to `on_packet`. Drain the jitter buffer with `pop_decoded` or `pop_mixed` for playback.

See [FastAudioPacket](codec_and_protocol.md#1-fastaudiopacket-wire-format) for the packet fields, authenticated header, and version tags.

### Files

1. Hash the file and create a `FileEncryptorWrapper`. Send its manifest using `encrypt_text_with_attachment` in a `0x30` text frame.
2. Open a bidirectional stream, write the file header and framed encrypted chunks, and finish the send side. Read the server's 8-byte upload status from the same stream.
3. On receive, use `decrypt_text_with_attachment` to get the manifest. Match it to the file header on the server-opened unidirectional stream. Call `FileDecryptorWrapper.finish()` to verify completeness and the file hash before accepting the result.

The [file transfer protocol](../protocol/file_transfer.md) defines chunk framing, status codes, and how to handle a delivery stream that arrives before its manifest.

## Rust example

This excerpt starts after your transport has verified the certificate and read the challenge. Supply the saved secret, display name, and optional password. `transport` stands for your own control-stream I/O. Its `read_frame` returns the type and payload, and `write_frame` adds the type and length. Run the join portion after selecting a channel from the initial snapshot.

```rust
use aura_core::identity_ffi::{build_auth_request, decode_auth_response};
use aura_core::uniffi_bindings::{
    encode_join_channel_request, encode_mls_envelope, JoinChannelRequestRecord,
    MlsEnvelopeRecord, MlsGroupType, MlsWrapper,
};

let request = build_auth_request(identity_secret.clone(), display_name, challenge, password)?;
transport.write_bytes(&request).await?;

let (kind, payload) = transport.read_frame().await?;
if kind != 0x04 {
    anyhow::bail!("expected AuthResponse, received {kind:#04x}");
}
let auth = decode_auth_response(payload)?;
if !auth.success {
    anyhow::bail!("login refused: {}", auth.error_message);
}
let mls = MlsWrapper::new(auth.user_uuid, identity_secret)?;

// Supply channel_id from your parsed ServerState.
let join = encode_join_channel_request(JoinChannelRequestRecord {
    channel_id: channel_id.clone(),
});
transport.write_frame(0x10, &join).await?;

for group_type in [MlsGroupType::Voice, MlsGroupType::Text] {
    let payload = encode_mls_envelope(MlsEnvelopeRecord {
        sender_id: auth.session_id,
        channel_id: channel_id.clone(),
        group_type,
        target_session_id: 0,
        target_uuid: String::new(),
        epoch: 0,
        key_package: Some(mls.create_key_package()?),
        commit: None,
        welcome: None,
        commit_welcome: None,
    });
    transport.write_frame(0x50, &payload).await?;
}
```

For Swift, Kotlin, C#, and Python, follow the same call order using the [generated bindings](aura_core_api.md#build-and-generate-bindings). For example, Swift exposes `buildAuthRequest`, `decodeAuthResponse(payload:)`, and `MlsWrapper(userId:identitySecret:)`.

## Check interoperability

- Connect with a saved identity, then reconnect. The account UUID stays the same and the transport gets its own session ID.
- Join an empty channel with one client, then join it with a second client. Verify encrypted text and voice work in both directions, including voice over reliable fallback if supported.
- Switch one client to another channel. Verify the remaining group advances its epoch and that returning to the old channel requires joining its MLS groups again.
- Send a file on one client and verify the downloaded bytes and hash on the other.

## Authentication wire format

The auth helper already implements this format. For an independent client, see `crates/aura-identity/src/lib.rs` and `crates/aura-server/src/auth.rs`.

| Value | Byte layout |
|---|---|
| Identity secret (64 bytes) | 32-byte Ed25519 secret followed by the 32-byte ML-DSA-65 seed |
| Public key (1,984 bytes) | 1,952-byte ML-DSA-65 verification key followed by the 32-byte Ed25519 verification key |
| Signature (3,373 bytes) | 3,309-byte deterministic ML-DSA-65 signature followed by the 64-byte Ed25519 signature |

Both halves sign the domain-separated message below. ML-DSA-65 also uses `aura-identity-v1 MLDSA65+Ed25519` as its signing context. Both signatures must verify.

```text
signed_message = "aura-identity-v1 MLDSA65+Ed25519" || label_len (u8) || label || message
auth_transcript = challenge (32 B) || display_name_len (u16 BE) || display_name (UTF-8) || public_key
```

Use the `auth` label with the auth transcript, the `profile` label with the canonical profile payload in `profile.rs`, and the `mls-credential` label to [certify an MLS signing key](../MLS_SECURITY.md#mls-credentials). Send the auth signature in the `AuthRequest` protobuf with `protocol_version = 1`.

The server accepts display names of 1–64 bytes of printable ASCII with at least one alphanumeric character and no leading or trailing whitespace. It rejects names that become `admin`, `system`, `server`, `aura`, `root`, or `moderator` after lowercasing and keeping only ASCII letters and digits.
