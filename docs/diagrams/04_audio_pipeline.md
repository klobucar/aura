# Audio pipeline

Both clients use the same Rust audio pipeline. Capture supplies 48 kHz mono PCM in 20 ms frames of 960 samples. The sender produces a variable-length encrypted Opus packet.

```mermaid
flowchart LR
    Capture[Microphone] --> PCM[48 kHz mono PCM]
    PCM --> Encode[Opus encode]
    Encode --> Encrypt[Encrypt and authenticate packet header]
    Encrypt --> Transport[QUIC datagram 0x02 or stream frame 0x21]
    Transport --> Relay[Aura server relays ciphertext]
    Relay --> Verify[Authenticate and decrypt]
    Verify --> Jitter[Jitter buffer]
    Jitter --> Decode[Opus decode and mix]
    Decode --> Playback[Speakers]
```

The native macOS app can send audio in datagrams. The .NET client carries the same packet format in reliable control-stream frames. The receiver strips the transport framing before passing the packet to `AudioReceiverWrapper.on_packet`.

The voice MLS group supplies per-sender keys. XChaCha20-Poly1305 authenticates the session ID, epoch hint, and sequence number with the audio payload. The server reads the header for routing while the payload stays encrypted. See the [audio wire format](../development/codec_and_protocol.md#1-fastaudiopacket-wire-format).
