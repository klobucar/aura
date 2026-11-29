# Aura Core API Reference

`aura-core` provides the shared client logic for authentication, MLS, encrypted media, and audio processing. Rust callers can use it directly. Swift, Kotlin, and Python use generated UniFFI bindings, and C# uses the separate `uniffi-bindgen-cs` generator. `aura-identity` implements the hybrid Ed25519 and ML-DSA-65 identity and certifies MLS signing keys.

Follow the [custom client guide](custom_client_guide.md) for connection order, framing, and MLS message handling. Function names and signatures below use Rust spelling. The actual exports are defined in `crates/aura-core/src`.

## Build and generate bindings

Run the commands from the repository root. Generate bindings from the same checkout as the native library you ship. The crate produces an `rlib`, a static library, and a dynamic library.

| Build option | When to use it |
|---|---|
| Default features | Includes `native-audio`, which enables microphone and speaker I/O through CPAL. |
| `--no-default-features` | Use your own capture and playback. `AudioHardware` and the C audio entry points are omitted, and device enumeration returns empty lists. |
| `--features webrtc-audio` | Enables the bundled WebRTC processor for echo cancellation, noise suppression, and automatic gain control. The WebRTC availability check and setters return `false` without this feature. |

### Rust

Add `aura-core` and/or `aura-identity` as workspace/path dependencies:

```toml
[dependencies]
aura-core = { path = "crates/aura-core" }
# Or without cpal:
# aura-core = { path = "crates/aura-core", default-features = false }
aura-identity = { path = "crates/aura-identity" }
```

### Swift for macOS and iOS

Build the native library and generate Swift bindings (`aura_core.swift`, `aura_coreFFI.h`, `aura_coreFFI.modulemap`) using the bundled `uniffi-bindgen` binary (`crates/aura-core/src/bin/uniffi-bindgen.rs`):

```bash
# macOS (with native-audio)
cargo build --release -p aura-core

# iOS (recommended: --no-default-features and use AVAudioEngine)
cargo build --release -p aura-core --target aarch64-apple-ios --no-default-features
cargo build --release -p aura-core --target aarch64-apple-ios-sim --no-default-features

# Generate Swift bindings from the built library
cargo run -p aura-core --bin uniffi-bindgen generate \
  --library target/release/libaura_core.dylib \
  --language swift \
  --out-dir generated/swift
```

To import the C declarations through Xcode, place a `module.modulemap` next to `aura_coreFFI.h`.

```text
module aura_coreFFI {
    header "aura_coreFFI.h"
    export *
}
```

Bundle the static libraries and headers with `xcodebuild -create-xcframework` for Apple distribution. The macOS client build script is `scripts/build_macos.sh`.

### Kotlin for Android or JVM

This example generates bindings from a Linux host library. For Android, build the library for each Android ABI you support and package the corresponding `libaura_core.so` with the app.

```bash
cargo build --release -p aura-core --no-default-features
cargo run -p aura-core --bin uniffi-bindgen generate \
  --library target/release/libaura_core.so \
  --language kotlin \
  --out-dir generated/kotlin
```

### C# for .NET

Aura uses [`uniffi-bindgen-cs`](https://github.com/NordSecurity/uniffi-bindgen-cs) (`v0.12.0+v0.32.0`):

```bash
cargo install --locked --git https://github.com/NordSecurity/uniffi-bindgen-cs \
  --tag v0.12.0+v0.32.0 uniffi-bindgen-cs

cargo build --release -p aura-core
uniffi-bindgen-cs \
  --library target/release/libaura_core.dylib \
  --out-dir generated/csharp
```

The example uses the macOS library. Use `aura_core.dll` on Windows or `libaura_core.so` on Linux. Ship the native library alongside the generated `aura_core.cs`.

### Python

This example uses the Linux library name. On macOS use `libaura_core.dylib`, and on Windows use `aura_core.dll`.

```bash
cargo build --release -p aura-core
cargo run -p aura-core --bin uniffi-bindgen generate \
  --library target/release/libaura_core.so \
  --language python \
  --out-dir generated/python
```

## UniFFI API reference

| Task | API |
|---|---|
| Log in or restore an identity | [Identity and authentication](#identity-and-authentication), [identity backups](#identity-backups) |
| Verify a peer's identity | [Identity verification](#identity-verification), [MLS groups and keys](#mls-groups-and-keys) |
| Send or receive media | [Audio pipeline](#audio-pipeline-and-hardware), [text encryption](#text-encryption), [file transfer](#encrypted-file-transfer) |
| Encode or decode control messages | [Control-stream protobuf codecs](#control-stream-protobuf-codecs) |

### Identity and authentication

Source in `crates/aura-core/src/identity_ffi.rs`.

Aura identities are 64-byte secrets (`Ed25519 secret key (32 B) || ML-DSA-65 seed (32 B)`).

#### Functions

| Function | Signature | Description |
| :--- | :--- | :--- |
| `generate_identity_secret` | `() -> Vec<u8>` | Generate a new 64-byte identity secret. Store securely (Keychain/Keystore). |
| `upgrade_ed25519_identity` | `(ed25519_secret: Vec<u8>) -> Result<Vec<u8>, IdentityError>` | Upgrade a legacy 32-byte Ed25519 secret by appending a fresh 32-byte ML-DSA-65 seed; preserves the Ed25519 public key. |
| `identity_public_key` | `(identity_secret: Vec<u8>) -> Result<Vec<u8>, IdentityError>` | Derive the 1,984-byte hybrid public key (`ML-DSA-65 (1952 B) || Ed25519 (32 B)`). |
| `identity_ed25519_public_key` | `(identity_secret: Vec<u8>) -> Result<Vec<u8>, IdentityError>` | Extract the 32-byte Ed25519 public key (64 hex chars = `AURA_BOOTSTRAP_ADMIN_KEY`). |
| `build_auth_request` | `(identity_secret: Vec<u8>, display_name: String, challenge: Vec<u8>, server_password: Option<String>) -> Result<Vec<u8>, IdentityError>` | Sign the 32-byte server hello challenge and return a **complete framed control packet** `[0x03][u32 LE len][AuthRequest]`. |
| `decode_auth_response` | `(payload: Vec<u8>) -> Result<AuthResponseRecord, IdentityError>` | Decode the protobuf payload of a `[0x04][u32 LE len][AuthResponse]` frame (bytes after the 5-byte header). |

#### Records and Errors

- **`AuthResponseRecord`**: `{ success: bool, session_id: u32, session_token: String, user_uuid: String, verified: bool, is_admin: bool, error_message: String }`
- **`IdentityError`**:
  - `InvalidSecret { message: String }`
  - `BadChallenge { got: u32 }`
  - `MalformedResponse { message: String }`

### Identity backups

Source in `crates/aura-core/src/identity_backup.rs`.

Cross-platform passphrase-encrypted identity backups (`AURAIDB` v1, scrypt `N = 2^17, r = 8, p = 1` + XChaCha20-Poly1305).

#### Functions

| Function | Signature | Description |
| :--- | :--- | :--- |
| `encrypt_identity_backup` | `(identity_secret: Vec<u8>, display_name: String, passphrase: String) -> Result<Vec<u8>, IdentityBackupError>` | Encrypt secret + display name (max 256 bytes). **Expensive (scrypt N=2^17): call off the UI thread.** |
| `decrypt_identity_backup` | `(backup: Vec<u8>, passphrase: String) -> Result<IdentityBackupContents, IdentityBackupError>` | Decrypt and verify an `AURAIDB` backup. **Expensive: call off the UI thread.** |

#### Records and Errors

- **`IdentityBackupContents`**: `{ identity_secret: Vec<u8>, display_name: String }`
- **`IdentityBackupError`**: `NotABackup`, `UnsupportedVersion { version: u8 }`, `WrongPassphraseOrDamaged`, `UnreasonableParameters`, `EmptyPassphrase`, `InvalidContents { message: String }`.

### Identity verification

Source in `crates/aura-core/src/uniffi_bindings.rs`.

Out-of-band key verification (BIP-39 safety words + SHA-256 fingerprints).

#### Functions

| Function | Signature | Description |
| :--- | :--- | :--- |
| `derive_pairwise_verification` | `(local_public_key: Vec<u8>, local_id: String, remote_public_key: Vec<u8>, remote_id: String) -> Result<PairwiseVerificationRecord, VerificationError>` | Derive 6 symmetric BIP-39 safety words and both fingerprints. **Expensive (scrypt N=16384, ~100 ms): call on a background thread.** |
| `identity_fingerprint` | `(public_key: Vec<u8>) -> Result<String, VerificationError>` | Grouped hex SHA-256 fingerprint (`3f8a 91c2 ...`). Cheap; safe per roster row. |
| `identity_fingerprint_short` | `(public_key: Vec<u8>) -> Result<String, VerificationError>` | Truncated display fingerprint (`3f8a…5503`). Never use for trust decisions. |

#### Records and Errors

- **`PairwiseVerificationRecord`**: `{ safety_words: Vec<String>, local_fingerprint: String, remote_fingerprint: String }`
- **`VerificationError`**: `BadPublicKeyLength { got: u32 }`, `EmptyIdentifier`, `Kdf { message: String }`

### MLS groups and keys

Source in `crates/aura-core/src/uniffi_bindings.rs`.

Create a wrapper after successful login. It keeps separate voice and text MLS groups per channel in memory. Persist the identity secret and trusted peer keys in the app. Recreate the wrapper on reconnect and join the groups again. See [MLS security](../MLS_SECURITY.md) for the ciphersuite and credential rules.

#### `MlsWrapper` (`uniffi::Object`)

- **Constructor:** `MlsWrapper::new(user_id: String, identity_secret: Vec<u8>) -> Result<Self, MlsError>` (`user_id` is `user_uuid` from `AuthResponseRecord`).
- **Methods:**
  - `create_key_package(&self) -> Result<Vec<u8>, MlsError>`
  - `create_group(&self, channel_id: String, is_voice: bool) -> Result<(), MlsError>`
  - `join_group(&self, welcome_bytes: Vec<u8>) -> Result<(), MlsError>`
  - `add_member(&self, channel_id: String, is_voice: bool, key_package_bytes: Vec<u8>) -> Result<MlsCommitWelcome, MlsError>`
  - `process_commit(&self, channel_id: String, is_voice: bool, commit_bytes: Vec<u8>) -> Result<u64, MlsError>` (returns new epoch)
  - `self_update(&self, channel_id: String, is_voice: bool) -> Result<Vec<u8>, MlsError>` (PFS ratchet commit)
  - `remove_members_except(&self, channel_id: String, is_voice: bool, keep_user_ids: Vec<String>) -> Result<Option<Vec<u8>>, MlsError>` (answers `MlsSyncMembers` `0x58`)
  - `forget_group(&self, channel_id: String, is_voice: bool) -> Result<(), MlsError>`
  - `export_audio_key(&self, channel_id: String, sender_session_id: u32) -> Result<Vec<u8>, MlsError>` (32-byte DAVE key)
  - `export_text_key(&self, channel_id: String, sender_session_id: u32, epoch: Option<u64>) -> Result<Vec<u8>, MlsError>` (pass `Some(epoch)` when decrypting received packets; `None` for sending)
  - `register_text_sender(&self, channel_id: String, sender_session_id: u32) -> Result<(), MlsError>` (pre-derives and retains key so first message survives epoch races)
  - `current_epoch(&self, channel_id: String, is_voice: bool) -> Result<u64, MlsError>`
  - `is_member(&self, channel_id: String, is_voice: bool) -> bool`
  - `group_members(&self, channel_id: String, is_voice: bool) -> Result<Vec<MlsGroupMemberRecord>, MlsError>` (authenticated ratchet-tree identities; feed `identity_key` into `derive_pairwise_verification`)

#### Records and Errors

- **`MlsCommitWelcome`**: `{ commit: Vec<u8>, welcome: Vec<u8> }`
- **`MlsGroupMemberRecord`**: `{ identity: String, identity_key: Vec<u8>, is_self: bool }`
- **`MlsError`**: `OperationFailed(String)`, `GroupNotFound`, `InvalidKeyPackage`, `EpochUnavailable { epoch: u64, current: u64 }`

### Audio pipeline and hardware

Source in `crates/aura-core/src/uniffi_bindings.rs`.

Supply 48 kHz mono PCM in 20 ms frames of 960 samples. The sender returns packet bytes for your transport to wrap. The receiver takes the packet payload and provides decoded or mixed PCM for playback.

#### `AudioSenderWrapper` (`uniffi::Object`)

- **Constructor:** `AudioSenderWrapper::new(session_id: u32, key: &[u8]) -> Result<Self, AudioError>` (`key` must be 32 bytes)
- **Methods:**
  - `set_epoch(&self, epoch: u64)`
  - `set_bitrate(&self, bps: u32) -> Result<(), AudioError>` (clamped `12_000..=128_000`)
  - `update_key(&self, key: Vec<u8>, epoch: u64) -> Result<(), AudioError>`
  - `process(&self, pcm: &[i16]) -> Result<Option<Vec<u8>>, AudioError>` (returns `None` when VAD detects silence; caller should skip network send)
  - `process_float(&self, pcm: Vec<f32>) -> Result<Option<Vec<u8>>, AudioError>`
  - `set_dred_duration(&self, duration: i32)` (`0..=100` in 10 ms frames)
  - `set_noise_suppression_enabled(&self, enabled: bool)` (RNNoise)
  - `set_vad_enabled(&self, enabled: bool)`
  - `set_vad_threshold_db(&self, threshold_db: f32)`
  - `set_webrtc_aec_enabled(&self, enabled: bool) -> bool`
  - `set_webrtc_ns_enabled(&self, enabled: bool) -> bool`
  - `set_webrtc_agc_enabled(&self, enabled: bool) -> bool`
  - `sequence(&self) -> u16`

#### `AudioReceiverWrapper` (`uniffi::Object`)

- **Constructor:** `AudioReceiverWrapper::new() -> Self`
- **Methods:**
  - `add_sender(&self, session_id: u32, key: &[u8], epoch_hint: u16) -> Result<(), AudioError>`
  - `update_sender_key(&self, session_id: u32, key: &[u8], epoch_hint: u16) -> Result<bool, AudioError>`
  - `remove_sender(&self, session_id: u32)`
  - `set_sender_gain(&self, session_id: u32, gain: f32)` (clamped `0.0..=4.0`)
  - `set_sender_muted(&self, session_id: u32, muted: bool)`
  - `on_packet(&self, data: &[u8]) -> Result<(), AudioError>` (pass `FastAudioPacket` bytes without the leading `0x02`/`0x21` transport tag)
  - `note_legacy_packet(&self, data: &[u8])` (for `0x01`/`0x20` v1 frames; drops and logs)
  - `pop_decoded(&self) -> Vec<DecodedFrame>`
  - `pop_mixed(&self) -> Option<MixedAudioResult>`
  - `set_jitter_buffer_ms(&self, latency_ms: u32)`
  - `get_stats(&self) -> AudioReceiverStatsRecord`

#### `AudioHardware` (`#[cfg(feature = "native-audio")]`, `uniffi::Object`)

- **Constructors:** `AudioHardware::new() -> Result<Self, AudioError>`, `AudioHardware::new_with_devices(input_device: Option<String>, output_device: Option<String>) -> Result<Self, AudioError>`
- **Methods:** `start`, `stop`, `start_playback`, `stop_playback`, `start_capture`, `stop_capture`, `read_capture(&self) -> Option<Vec<i16>>`, `write_playback(&self, pcm: Vec<i16>) -> Result<(), AudioError>`

#### Top-Level Audio Functions and Records

- `is_webrtc_audio_available() -> bool`
- `list_input_audio_devices() -> Vec<AudioDeviceInfoRecord>` (returns empty when `native-audio` is disabled)
- `list_output_audio_devices() -> Vec<AudioDeviceInfoRecord>` (returns empty when `native-audio` is disabled)
- **`DecodedFrame`**: `{ session_id: u32, pcm: Vec<i16> }`
- **`MixedAudioResult`**: `{ pcm: Vec<i16>, active_speakers: Vec<u32> }`
- **`AudioDeviceInfoRecord`**: `{ name: String, is_default: bool }`
- **`AudioReceiverStatsRecord`**: `{ packets_received: u64, packets_played: u64, packets_lost: u64, plc_count: u64, packets_dropped_late: u64, packets_dropped_duplicate: u64, current_buffer_size: u64, estimated_jitter_ms: f32, estimated_loss_rate: f32 }`
- **`AudioError`**: `InvalidKeySize`, `OpusError`, `CryptoError`, `PacketParseError`, `UnknownSender(u32)`, `DeviceNotFound(String)`, `DeviceError(String)`

### Text encryption

Source in `crates/aura-core/src/uniffi_bindings.rs`.

#### `TextCryptoWrapper` (`uniffi::Object`)

- **Constructor:** `TextCryptoWrapper::new(key: Vec<u8>) -> Result<Self, TextCryptoError>` (32-byte DAVE key)
- **Methods:**
  - `encrypt(&self, epoch: u64, channel_id: String, sender_session_id: u32, message: TextMessageRecord) -> Result<EncryptedTextPacketRecord, TextCryptoError>`
  - `decrypt(&self, packet: EncryptedTextPacketRecord) -> Result<TextMessageRecord, TextCryptoError>`

#### Functions, Records and Errors

- `create_text_message_record(sender_uuid: String, content: String, reply_to_id: Option<String>) -> TextMessageRecord`
- **`TextMessageRecord`**: `{ sender_uuid: String, timestamp: u64, content: String, reply_to_id: String, message_id: String, media_type: i32, file_size: u64, sha256_hash: String }`
- **`EncryptedTextPacketRecord`**: `{ sender_session_id: u32, channel_id: String, epoch: u64, message_id: String, ciphertext: Vec<u8>, nonce: Vec<u8>, tag: Vec<u8>, reply_to_id: String }`
- **`TextCryptoError`**: `InvalidKeySize`, `EncryptionFailed`, `DecryptionFailed`

### Encrypted file transfer

Source in `crates/aura-core/src/file_transfer.rs`.

Chunked (`65536` bytes plaintext/chunk, max 25 MiB ciphertext) XChaCha20-Poly1305 file transfer.

#### Objects

- **`FileHasherWrapper`**: `new()`, `update(data: Vec<u8>)`, `finish() -> Vec<u8>` (32-byte SHA-256; named `finish` to avoid C# `Finalize()` clash).
- **`FileEncryptorWrapper`**: `new(file_name: String, mime_type: String, size: u64, sha256: Vec<u8>) -> Result<Self, FileError>`, `manifest() -> FileManifestRecord`, `stream_header(channel_id: String) -> Result<Vec<u8>, FileError>`, `next_plaintext_len() -> Option<u32>`, `encrypt_next_framed(plaintext: Vec<u8>) -> Result<Vec<u8>, FileError>`, `finish() -> Result<(), FileError>`.
- **`FileDecryptorWrapper`**: `new(manifest: FileManifestRecord) -> Result<Self, FileError>`, `check_header(header: Vec<u8>) -> Result<(), FileError>`, `decrypt_next(ciphertext: Vec<u8>) -> Result<Vec<u8>, FileError>`, `chunks_done() -> u32`, `finish() -> Result<(), FileError>`.

#### Functions, Records and Errors

- `encode_file_stream_header(header: FileStreamHeaderRecord) -> Result<Vec<u8>, FileError>`
- `decode_file_stream_header(data: Vec<u8>) -> Result<FileStreamHeaderRecord, FileError>`
- `file_stream_header_fixed_len() -> u32`
- `file_stream_header_channel_id_len(prefix: Vec<u8>) -> Result<u32, FileError>`
- `file_chunk_size() -> u32` (`65536`)
- `max_file_plaintext_size() -> u64`
- `encrypt_text_with_attachment(dave_key: Vec<u8>, epoch: u64, channel_id: String, sender_session_id: u32, message: TextMessageRecord, manifest: FileManifestRecord) -> Result<EncryptedTextPacketRecord, FileError>`
- `decrypt_text_with_attachment(dave_key: Vec<u8>, packet: EncryptedTextPacketRecord) -> Result<DecryptedFileAnnouncement, FileError>`
- **`FileManifestRecord`**: `{ file_id: Vec<u8>, file_key: Vec<u8>, file_name: String, mime_type: String, size: u64, chunk_size: u32, chunk_count: u32, sha256: Vec<u8> }`
- **`FileStreamHeaderRecord`**: `{ sender_session_id: u32, channel_id: String, file_id: Vec<u8>, total_ciphertext_len: u64, chunk_count: u32 }`
- **`DecryptedFileAnnouncement`**: `{ message: TextMessageRecord, manifest: Option<FileManifestRecord> }`
- **`FileError`**: `InvalidManifest`, `FileTooLarge`, `WrongPlaintextLength`, `BadChunkLength`, `Tampered`, `TooManyChunks`, `Truncated`, `SizeMismatch`, `HashMismatch`, `HeaderMismatch`, `InvalidHeader`, `Failed`, `EncryptionFailed`, `TextDecryptionFailed`, `InvalidKeySize`

### Control-stream protobuf codecs

Source in `crates/aura-core/src/uniffi_bindings.rs`.

These codecs operate on protobuf payloads. Add the five-byte control header after encoding and strip it before decoding. The decoders in this section use `AudioError::PacketParseError` for malformed protobufs. Auth uses its own API and error type.

#### Functions

- **Server and Channel State:** `decode_server_state`, `encode_join_channel_request`, `encode_create_channel`, `decode_create_channel_response`, `encode_update_channel`, `decode_metadata_update_response`, `decode_channel_deleted`
- **Users and Presence:** `encode_update_profile`, `decode_user_profile`, `encode_user_status_update`, `decode_user_status_update`, `decode_user_joined`, `decode_user_left`, `encode_delete_user_request`
- **MLS and Text Wire:** `encode_mls_envelope`, `decode_mls_envelope`, `decode_mls_sync_members`, `encode_encrypted_text_packet`, `decode_encrypted_text_packet`
- **Moderation and Admin:** `encode_list_users_request`, `decode_list_users_response`, `encode_verify_user_request`, `encode_server_mute_request`, `encode_ban_user_request`, `encode_grant_admin_request`, `encode_kick_user_request`, `decode_admin_response`

#### Records and Enums

- **Enums:** `ChannelType` (`Regular`, `Lobby`), `PresenceStatusRecord` (`Online`, `Idle`, `Dnd`), `ChannelRemovalReason` (`Deleted`, `NotFound`, `Kicked`), `MlsGroupType` (`Voice`, `Text`)
- **Records:** `ChannelIconRecord`, `ChannelInfoRecord`, `ChannelUserStatusRecord`, `UserProfileRecord`, `UserStatusUpdate`, `ServerStateRecord`, `UserJoinedRecord`, `UserLeftRecord`, `JoinChannelRequestRecord`, `ChannelDeletedRecord`, `CreateChannelResponseRecord`, `MetadataUpdateResponseRecord`, `AdminResponseRecord`, `AdminPermissionsRecord`, `UserInfoRecord`, `ListUsersResponseRecord`, `MlsCommitWelcomeDetailRecord`, `MlsEnvelopeRecord`, `MlsSyncMembersRecord`

### TTS and Telemetry

Sources in `crates/aura-core/src/tts.rs` and `crates/aura-core/src/telemetry_ffi.rs`.

- **`TtsFormatter`** (`uniffi::Object`): `new()`, `sanitize(&self, text: &str) -> String`, `format_join(&self, name: &str) -> String`, `format_leave(&self, name: &str) -> String`.
- **`TtsSettings`** (`uniffi::Record`): `{ enabled: bool, volume: f32, rate: f32, speak_chat: bool, speak_join_leave: bool }`.
- **Telemetry functions:** `telemetry_start(endpoint: String, headers: HashMap<String, String>, service_name: String) -> Result<(), TelemetryError>`, `telemetry_start_from_env(service_name: String) -> Result<bool, TelemetryError>`, `telemetry_shutdown()`.
- **`TelemetrySpan`** (`uniffi::Object`): `new(operation: ClientOperation) -> Arc<Self>`, `finish(&self, outcome: OperationOutcome)`.
- **Enums and Errors:** `ClientOperation` (`Connect`, `Login`, `JoinChannel`), `OperationOutcome` (`Ok`, `Failed`, `Cancelled`), `TelemetryError` (`InvalidEndpoint { message: String }`, `Exporter { message: String }`, `AlreadyStarted`).

### C-FFI Audio Fallback

Source in `crates/aura-core/src/lib.rs`.

When `native-audio` is enabled, `lib.rs` exports raw C functions for callers not using UniFFI for audio:
`aura_audio_new() -> *mut AudioHardware`, `aura_audio_free(hw)`, `aura_audio_start_capture(hw) -> i32`, `aura_audio_stop_capture(hw) -> i32`, `aura_audio_read_capture(hw, buf: *mut i16, len: usize) -> i32`, `aura_audio_write_playback(hw, buf: *const i16, len: usize) -> i32`.

## Rust-Only APIs (`aura-identity` and `aura-core`)

### `crates/aura-identity` (`src/lib.rs`, `src/credential.rs`)

- **Constants:** `ED25519_PUBLIC_KEY_LEN` (32), `ED25519_SIGNATURE_LEN` (64), `MLDSA65_PUBLIC_KEY_LEN` (1952), `MLDSA65_SIGNATURE_LEN` (3309), `PUBLIC_KEY_LEN` (1984), `SIGNATURE_LEN` (3373), `SECRET_LEN` (64), `AUTH_CHALLENGE_LEN` (32), `MLS_SIGNATURE_SCHEME_MLDSA44` (`0x0904`).
- **Types:**
  - `IdentitySecret`: `generate()`, `from_parts(&[u8; 32], &[u8; 32])`, `from_bytes(&[u8])`, `to_bytes() -> Zeroizing<[u8; 64]>`, `public_key() -> IdentityPublicKey`, `mls_signing_key(generation: u32) -> MlsSigningKey`, `sign(Purpose, &[u8]) -> IdentitySignature`.
  - `IdentityPublicKey`: `from_bytes(&[u8])`, `as_bytes() -> &[u8]`, `ed25519_bytes() -> [u8; 32]`, `verify(Purpose, &[u8], &IdentitySignature)`.
  - `IdentitySignature`: `from_bytes(&[u8])`, `as_bytes() -> &[u8]`.
  - `MlsSigningKey`: `{ seed: Zeroizing<[u8; 32]>, public_key: Vec<u8> }`.
  - `Purpose`: `Auth`, `Profile`, `MlsCredential`.
  - `MemberCredential`: `issue(&IdentitySecret, user_id, signature_scheme, mls_public_key)`, `verify(signature_scheme, mls_public_key)`, `user_id()`, `identity()`, `to_bytes()`, `from_bytes(&[u8])`.
- **Functions and Errors:** `auth_transcript(challenge: &[u8; 32], display_name: &str, identity: &IdentityPublicKey) -> Vec<u8>`, `IdentityError` (`BadLength`, `InvalidEd25519Key`, `BadSignature`, `MalformedCredential`).

### `crates/aura-core` Rust-Only Modules

- `voice_session::VoiceSession` (`VoiceSessionError`): High-level Rust wrapper combining `MlsClient`, `AudioSender`, and `AudioReceiver` for a single voice channel.
- `mls::MlsClient` (`MlsError`, `GroupMember`, `CIPHERSUITE`, `DAVE_KEY_LABEL`, `DAVE_KEY_LEN`, `EPOCH_KEY_RETENTION`).
- `crypto::DaveCrypto` (`CryptoError`, `KEY_SIZE`, `NONCE_SIZE`, `TAG_SIZE`, `ZERO_PAD_SIZE`).
- `audio_pipeline::{AudioSender, AudioReceiver, MixedAudio, AudioReceiverStats, AudioPipelineError}`.
- `opus16::{Opus16Encoder, Opus16Decoder, OpusDred, OpusDredDecoder, Opus16Error, Application}` and `opus::{OpusCodec, OpusConfig, OpusError}`.
- `jitter_buffer::{JitterBuffer, JitterBufferConfig, JitterBufferStats, PopResult}`.
- `noise_suppression::NoiseSuppressor`, `vad::VoiceActivityDetector`, `webrtc_processor::WebRtcProcessor` (`#[cfg(feature = "webrtc-audio")]`).
- `audio_io::{AudioCapture, AudioPlayback, AudioDevice, AudioDeviceInfo, AudioError, list_input_devices, list_output_devices, SAMPLE_RATE, FRAME_SIZE}` (`#[cfg(feature = "native-audio")]`).
- `profile::{ProfileFields, ProfileError, sign_profile, verify_profile, check_version}`: Canonical `"aura-profile-v1"` profile signing/verification and rollback protection.
- `verification::{key_fingerprint, pairwise_fingerprint, safety_words, format_fingerprint, format_fingerprint_short, VerificationError, SAFETY_WORD_COUNT, PAIRWISE_FINGERPRINT_LEN, KEY_FINGERPRINT_LEN, IDENTITY_PUBLIC_KEY_LEN}`.
- `text_crypto::{encrypt_text, decrypt_text, create_text_message}` (re-exports `aura_protocol::{TextMessage, EncryptedTextPacket}`).

## Binding limitations

| Operation | How to integrate it |
|---|---|
| Sign or verify a profile | Use the Rust `profile` module. UniFFI exposes the signature bytes in the profile records, and the signing and version checks require Rust or an equivalent implementation. |
| Delete a channel (`0x43`) | Encode `DeleteChannelRequest` using the protobuf schema, then frame it and decode the reply with `decode_admin_response`. |
| Manage a voice session from UniFFI | Coordinate `MlsWrapper`, `AudioSenderWrapper`, and `AudioReceiverWrapper`. The combined `VoiceSession` API is Rust-only. |

Run backup encryption, backup decryption, and pairwise verification off the UI thread. Feed each file-transfer wrapper its chunks in stream order.
