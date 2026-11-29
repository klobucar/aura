---
title: MLS Security Architecture
description: Security model for Aura's Messaging Layer Security implementation.
---
# Aura MLS E2EE Security Model

## Overview

Aura implements **MLS (Messaging Layer Security)** per RFC 9420 for end-to-end encrypted voice and text communication. The server operates as a **zero-trust relay** that never has access to plaintext content.

---

## Architecture

### Key Components

1. **MLS client** (`crates/aura-core/src/mls.rs`)
   - Uses OpenMLS 0.9 with the RustCrypto provider.
   - Maintains separate groups for voice (`voice-v1-{channel_id}`) and text (`text-v1-{channel_id}`).
   - Uses `MLS_128_MLKEM768X25519_CHACHA20POLY1305_SHA384_MLDSA44`, with provisional code point `0x0052`. The suite uses X-Wing for hybrid key exchange and ML-DSA-44 for signatures. Other-suite KeyPackages and Welcomes fail with `MlsError::CiphersuiteMismatch`. See [PQ Migration](PQ_MIGRATION.md).

2. **Server Delivery Service** (`aura-server/src/state.rs`)
   - Routes MLS signaling messages (key packages, commits, welcomes)
   - Tracks group membership and epochs
   - **Never decrypts** - operates on opaque ciphertext

3. **DAVE Encryption** (`aura-core/src/crypto.rs`)
   - XChaCha20-Poly1305 AEAD
   - Per-sender keys derived from MLS group secrets
   - Used for both audio frames and text messages

---

## MLS credentials

Each member has an ML-DSA-44 signing key derived from its 64-byte hybrid Ed25519 and ML-DSA-65 identity secret. `IdentitySecret::mls_signing_key` derives the 32-byte ML-DSA-44 seed from the following inputs.

```text
seed = SHA-256(1 (u32 BE) || identity_secret (64 B)
               || "aura-identity-v1 mls-signing-seed MLDSA44"
               || generation (u32 BE))
```

The MLS `BasicCredential` carries an Aura `MemberCredential`. Its signature binds the account ID to the MLS leaf's signing key. `MemberCredential::issue` signs the body below with the hybrid identity using `Purpose::MlsCredential`. The scheme ID `0x0904` denotes ML-DSA-44, whose public key is 1,312 bytes.

```text
credential = 0x01 || user_id_len (u8) || user_id (UTF-8)
             || identity_public_key (1,984 B) || signature (3,373 B)

signature_body = 0x0904 (u16 BE) || user_id_len (u8) || user_id (UTF-8)
                 || mls_public_key_len (u16 BE) || mls_public_key
```

Clients verify the credential against the leaf's signing key when adding a member, processing a Commit, or accepting a Welcome. Invalid credentials fail with `MlsError::InvalidCredential`. The encoding is defined in `crates/aura-identity/src/credential.rs`.

## MLS Group Lifecycle

### 1. First-Joiner Protocol

The client sends a separate `MlsJoin` (`0x50`) with a fresh KeyPackage for each group. The first joiner receives `MlsCreateGroup` (`0x52`) and creates the group locally. For later joins, the server forwards the KeyPackage to the founder as `MlsAddMember` (`0x53`). The founder sends `MlsCommitWelcome` (`0x51`). The server delivers the Welcome (`0x55`) to the joiner and the Commit (`0x54`) to the other existing members.

**Key properties:**
- First client to join becomes the **founder**
- Founder manages group additions via `addMember()`
- All subsequent joins go through founder
- Server queues key packages in `pending_joins`
- The founder is the **only committer**: adds, ratchets and removals all come
  from it, so a group never has two commits racing for the same epoch. The
  server drops a commit (and its Welcome) from anyone else.
- The server keeps an ordered roster of who is actually in each MLS tree,
  separate from who is in the channel (which includes sessions still waiting
  for a Welcome). The founder is the roster's first entry.

### 1a. Leaving a channel

Leaving a channel — switching away, disconnecting, or having the session
removed — takes the member out of the MLS group, not just out of the server's
routing:

```
Leaver            Server                         Founder            Others
  |-- JOIN other -->|                               |                  |
  |   (or drops)    |-- MLS_SYNC_MEMBERS (0x58) --->|                  |
  |                 |   [ids that should remain]    |                  |
  |                 |<-- MLS_RATCHET_COMMIT (0x57) -|                  |
  |                 |    (Remove commit)            |                  |
  |                 |-- MLS_COMMIT ------------------------------------>|
```

- The founder commits a Remove for every leaf whose **verified** credential
  identity is not in the list, then everyone remaining moves to an epoch the
  leaver cannot derive. Clients also delete their own copy of a channel's
  groups when they leave it.
- `MLS_SYNC_MEMBERS` can only shrink a group. A server that lies in it can drop
  members — which it could already do by not relaying — but cannot add one.
- **Founder hand-off:** if the founder is the one leaving, the next-longest
  member becomes founder (and receives any key packages still waiting) before
  the removal is requested. If nobody is left in the tree, the first session
  still waiting for a Welcome starts a fresh group and adds the rest; a group
  is never split between an old tree and a new one.
- **Limitation:** membership is per account id, the identity in the MLS
  credential. One account in a channel from two devices keeps both leaves
  until both have left.

Before this, leaving only stopped the server routing to the member. They
stayed in the tree, so anyone able to show them later commits (a malicious
server) could let them keep deriving the group's keys; and a founder who moved
to another channel kept receiving every newcomer's key package.

### 2. Key Derivation

Each client derives **per-sender encryption keys** directly from the MLS group exporter, using `sender_id` (little-endian `u32`) as the export context (`aura-core/src/mls.rs`):

```rust
// Export per-sender 32-byte DAVE key directly from the MLS group
let sender_key = mls_group.export_secret(
    crypto,
    "aura-dave-key",               // DAVE_KEY_LABEL
    &sender_session_id.to_le_bytes(),
    32,                            // DAVE_KEY_LEN
);
```

The MLS client snapshots exported keys for the four most recent past epochs (`EPOCH_KEY_RETENTION = 4`). Retained keys let receivers decrypt packets that were in flight when the group advanced.

**Why per-sender keys?**
- Prevents key reuse across senders
- Enables sender authentication
- Allows independent key rotation per participant

### 3. Epoch Advancement

MLS epochs advance when:
- A new member is added (via `addMember()`)
- A member is removed
- A member updates their key package

**On epoch change:**
1. Founder generates `Commit` message
2. Server broadcasts `Commit` to existing members
3. Server sends `Welcome` to new member
4. All clients call `processCommit()` or `joinGroup()`
5. All clients re-derive audio/text keys from new epoch

---

## Audio Encryption

### Packet Format

```
[Type: 0x02][Session ID: 4][Epoch hint: 2][Sequence: 2][Nonce: 24][Ciphertext + AEAD Tag (16)]
```

The ciphertext is the Opus frame behind a 16-byte zero commitment. Session ID,
epoch hint and sequence (big-endian) are the AEAD's associated data, behind the
label `"aura-audio-v2"` and the format version `0x02`, so they can't be changed
or re-stamped in transit. Format version 1 (no associated data, type `0x01`)
is not accepted; this is a wire-incompatible change. See
[Codec & Protocol](development/codec_and_protocol.md#header-authentication).

### Encryption Flow

```rust
// Sender
let key = mls.export_audio_key(channel_id, my_session_id);
let crypto = DaveCrypto::new(&key);
let aad = FastAudioPacket::aad_for(my_session_id, epoch_hint, sequence);
let ciphertext = crypto.encrypt_with_aad(&opus_frame, &nonce, &aad);

// Receiver
let key = mls.export_audio_key(channel_id, sender_session_id);
let crypto = DaveCrypto::new(&key);
let aad = FastAudioPacket::aad_for(sender_session_id, epoch_hint, sequence);
let plaintext = crypto.decrypt_with_aad(&ciphertext, &nonce, &aad);
```

**Security properties:**
- **Confidentiality**: Server cannot decrypt audio
- **Integrity**: AEAD tag prevents tampering, including with the packet header
- **Replay**: a frame can't be replayed under a new sequence number; a verbatim replay is dropped by the receiver's replay window and jitter buffer
- **Authenticity**: Per-sender key proves sender identity
- **Forward secrecy**: Keys rotate with MLS epochs

---

## Text Encryption

### Message Format

```
EncryptedTextPacket {
    sender_session_id: u32,
    channel_id: u32,
    epoch: u64,
    message_id: String,        // UUID for replay protection
    ciphertext: Vec<u8>,       // Encrypted TextMessage protobuf
    nonce: Vec<u8>,            // 24 bytes
    tag: Vec<u8>,              // 16 bytes (AEAD tag)
    reply_to_id: String,       // Plaintext (for threading)
}
```

### Replay Protection

The server tracks seen message IDs to prevent replay attacks:

```rust
pub struct SeenMessages {
    ttl: Duration,
    // channel_id -> (message_id -> expires_at)
    messages: DashMap<String, HashMap<String, Instant>>,
}

impl SeenMessages {
    pub fn check_and_mark(&self, channel_id: String, message_id: &str) -> bool {
        // Returns false if message_id was seen within the TTL
    }
}
```

**Attack mitigation:**
- Duplicate `message_id` within the TTL → rejected by server
- TTL: 300 seconds (5 minutes); after that the ID is accepted again
- A background task sweeps expired entries every 60 seconds
  (`SEEN_MESSAGE_SWEEP_INTERVAL`), so memory holds at most one TTL's worth
  of message IDs

---

## Security Guarantees

### What the Server CANNOT Do

❌ **Decrypt audio or text** - No access to MLS group secrets  
❌ **Impersonate users** - hybrid Ed25519 + ML-DSA-65 identity signatures required  
❌ **Inject messages** - AEAD tags prevent forgery  
❌ **Replay messages** - Message ID deduplication  
❌ **Downgrade encryption** - Clients enforce MLS

### What the Server CAN Do

✅ **Route messages** - Opaque relay of ciphertext  
✅ **Track presence** - Who is in which channel  
✅ **Enforce rate limits** - Prevent DoS  
✅ **Manage membership** - Route only to the channel's sessions, and ask the founder to remove members who left (it can request removals, never additions)  
✅ **Detect replays** - Message ID tracking

### Threat Model

**Protected against:**
- Passive network eavesdropping
- Active MITM attacks (TLS 1.3 + TOFU)
- Malicious server operator (zero-trust)
- Replay attacks (message ID deduplication)
- Message tampering (AEAD authentication)

**NOT protected against:**
- Compromised client endpoint
- Malicious group member (insider threat)
- Traffic analysis (metadata leakage)

---

## Implementation Details

### MLS Configuration

```rust
// Ciphersuite (draft-ietf-mls-pq-ciphersuites, provisional code point 0x0052)
MLS_128_MLKEM768X25519_CHACHA20POLY1305_SHA384_MLDSA44

// Key schedule
- HPKE KEM: MLKEM768-X25519 (X-Wing): hybrid X25519 + ML-KEM-768
- AEAD: ChaCha20-Poly1305
- Hash/KDF: SHA-384
- Signatures: ML-DSA-44, with each member's key certified by their hybrid
  Ed25519 + ML-DSA-65 identity in their credential

// Extensions
- Ratchet tree extension in Welcomes
- Leaf capabilities advertise only the ciphersuite above
```

The hybrid KEM protects every group secret MLS distributes (Welcome group
secrets, UpdatePath secrets) against harvest-now-decrypt-later. DAVE sender
keys remain 32-byte MLS exporter outputs, so the data plane is unchanged.

**Payload sizes.** Post-quantum keys, signatures and credentials make MLS
handshake messages large: a KeyPackage is ~13.7 KB, and a Welcome grows by
~10.2 KB per group member. The server accepts MLS Commit/Welcome uploads up to
1 MiB, enough for channels of 86 members. See
[PQ Migration](PQ_MIGRATION.md#payload-sizes-and-frame-caps) for measurements.

### DAVE Encryption

```rust
// Algorithm: XChaCha20-Poly1305
- Key size: 32 bytes (256 bits)
- Nonce size: 24 bytes (192 bits)
- Tag size: 16 bytes (128 bits)

// Nonce generation
- Random via OsRng (cryptographically secure)
- Never reused for same key
```

### Test Coverage

| Component | Tests | Status |
|-----------|-------|--------|
| MLS Core (incl. PQ suite, downgrade guards, credential checks) | 24 | ✅ All pass |
| DAVE Crypto (incl. known-answer vector) | 18 | ✅ All pass |
| Text Crypto | 4 | ✅ All pass |
| Replay Protection | 5 | ✅ All pass |
| Server State | 33 | ✅ All pass |

---

## Deployment Considerations

### Key Storage

**Client-side:**
- One 64-byte identity secret per user: Keychain on macOS (Secure Enclave-wrapped
  for biometric profiles), `identity.json` on desktop
- The MLS signing key is derived from it, so it is the same on every connection
- MLS group state stays in memory

**Server-side:**
- Only stores public identity keys (Ed25519, plus the hybrid key once pinned)
- No MLS group secrets
- SQLite for user/channel metadata

### Performance

**Audio latency:**
- Encryption overhead: ~0.1ms per frame
- MLS key derivation: ~1ms (cached)
- Total E2EE impact: <1% latency increase

**Text throughput:**
- Replay check: O(1) hash lookup
- Encryption: <1ms per message
- Cleanup: Periodic (every 60s)

### Monitoring

**Metrics to track:**
- MLS epoch mismatches (indicates sync issues)
- Replay attack attempts (duplicate message IDs)
- Decryption failures (wrong keys)
- Group membership divergence

---

## Future Enhancements

### Planned (Phase 5+)

- [ ] **Safety numbers UI** - Display MLS epoch authenticators
- [ ] **Member removal** - Graceful eviction from groups
- [ ] **Key rotation** - Periodic re-keying (every 24h)
- [ ] **External senders** - Allow server to inject silence packets
- [ ] **Persistent identity** - Keychain storage for MLS credentials

### Under Consideration

- [x] **Post-quantum MLS key exchange** - Hybrid X25519 + ML-KEM-768 (X-Wing)
- [x] **Post-quantum signatures** - Hybrid Ed25519 + ML-DSA-65 identities; ML-DSA-44 in MLS ([details](PQ_MIGRATION.md#phase-3-hybrid-signatures))
- [ ] **Deniability** - Off-the-record messaging properties
- [ ] **Metadata protection** - Onion routing for signaling
- [ ] **Audit logging** - Cryptographic proofs of server behavior

---

## References

- [RFC 9420: Messaging Layer Security](https://www.rfc-editor.org/rfc/rfc9420.html)
- [OpenMLS Documentation](https://openmls.tech/)
- [DAVE Protocol (Discord)](https://github.com/discord/dave-protocol)
- [XChaCha20-Poly1305](https://datatracker.ietf.org/doc/html/draft-irtf-cfrg-xchacha)

---

**Last Updated:** 2026-11-22  
**Implementation Status:** Phase 4 Complete (MLS + Replay Protection)
