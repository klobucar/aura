//! TLS 1.3 crypto configuration for the QUIC transport.
//!
//! Everything uses aws-lc-rs. The QUIC server accepts **only post-quantum key
//! exchange** ([`SERVER_KX_GROUPS`]): a client that offers nothing but
//! classical groups fails the handshake, so no session can be recorded now
//! and decrypted later by a quantum computer. The hybrid groups keep the
//! handshake secret confidential unless *both* the classical and the ML-KEM
//! half are broken; `MLKEM1024` (pure ML-KEM, CNSA 2.0's level) is there for
//! clients that offer only that.
//!
//! **Who picks the group:** rustls servers take the first group in the
//! *client's* preference list that they support. Clients whose TLS stack
//! lacks ML-KEM (macOS 15 / iOS 18 Network.framework, older Schannel) can't
//! connect; their failures are counted as `no_pq_kx_group` (see
//! [`is_missing_pq_group`]).
//!
//! Outgoing TLS from the server process (the ACME client talking to Let's
//! Encrypt) uses [`install_default_provider`], which still allows classical
//! groups: the server doesn't choose what those peers support.

use rustls::crypto::aws_lc_rs::{self, kx_group};
use rustls::crypto::{CryptoProvider, SupportedKxGroup};
use rustls::server::WantsServerCert;
use rustls::{ConfigBuilder, ServerConfig};
use std::sync::Arc;

/// ALPN protocol identifier for Aura's QUIC transport.
pub const ALPN: &[u8] = b"aura-dave";

/// Key exchange groups the QUIC server accepts: post-quantum only.
pub static SERVER_KX_GROUPS: &[&dyn SupportedKxGroup] = &[
    kx_group::X25519MLKEM768,
    kx_group::SECP256R1MLKEM768,
    kx_group::MLKEM1024,
];

/// Key exchange groups for TLS the server process starts itself (the ACME
/// client), most preferred first. Post-quantum first, with classical
/// fallbacks because the server can't pick what Let's Encrypt supports.
///
/// The order is spelled out here rather than taken from rustls's defaults,
/// which only put the hybrid group first when the `prefer-post-quantum` cargo
/// feature happens to be unified into the build.
pub static OUTBOUND_KX_GROUPS: &[&dyn SupportedKxGroup] = &[
    kx_group::X25519MLKEM768,
    kx_group::X25519,
    kx_group::SECP256R1,
    kx_group::SECP384R1,
];

/// aws-lc-rs provider for the QUIC server: [`SERVER_KX_GROUPS`].
pub fn server_crypto_provider() -> CryptoProvider {
    CryptoProvider {
        kx_groups: SERVER_KX_GROUPS.to_vec(),
        ..aws_lc_rs::default_provider()
    }
}

/// aws-lc-rs provider for outgoing TLS: [`OUTBOUND_KX_GROUPS`].
pub fn outbound_crypto_provider() -> CryptoProvider {
    CryptoProvider {
        kx_groups: OUTBOUND_KX_GROUPS.to_vec(),
        ..aws_lc_rs::default_provider()
    }
}

/// Install [`outbound_crypto_provider`] as the process-wide default, so
/// anything building rustls configs implicitly (e.g. rustls-acme's ACME
/// client) uses it. A no-op if a default is already installed.
pub fn install_default_provider() {
    let _ = outbound_crypto_provider().install_default();
}

/// A `ServerConfig` builder using [`server_crypto_provider`], restricted to
/// TLS 1.3 (the only version QUIC permits), with no client authentication.
/// The caller supplies the certificate.
pub fn server_config_builder() -> Result<ConfigBuilder<ServerConfig, WantsServerCert>, rustls::Error>
{
    Ok(
        ServerConfig::builder_with_provider(Arc::new(server_crypto_provider()))
            .with_protocol_versions(&[&rustls::version::TLS13])?
            .with_no_client_auth(),
    )
}

/// Whether a failed handshake failed because the client offered no
/// post-quantum group. quinn reports rustls's error as text, so this matches
/// on rustls's `PeerIncompatible::NoKxGroupsInCommon` (pinned by
/// `tests::classical_only_client_is_refused`).
pub fn is_missing_pq_group(error: &impl std::fmt::Display) -> bool {
    error.to_string().contains("NoKxGroupsInCommon")
}

#[cfg(test)]
mod tests {
    use super::*;
    use rustls::pki_types::{CertificateDer, PrivateKeyDer, PrivatePkcs8KeyDer, ServerName};
    use rustls::{ClientConfig, ClientConnection, NamedGroup, RootCertStore, ServerConnection};

    fn self_signed() -> (CertificateDer<'static>, PrivateKeyDer<'static>) {
        let cert = rcgen::generate_simple_self_signed(vec!["localhost".into()]).unwrap();
        (
            CertificateDer::from(cert.cert.der().to_vec()),
            PrivateKeyDer::Pkcs8(PrivatePkcs8KeyDer::from(cert.signing_key.serialize_der())),
        )
    }

    fn client_offering(
        groups: &[&'static dyn SupportedKxGroup],
        root: CertificateDer<'static>,
    ) -> ClientConfig {
        let mut roots = RootCertStore::empty();
        roots.add(root).unwrap();
        let provider = CryptoProvider {
            kx_groups: groups.to_vec(),
            ..aws_lc_rs::default_provider()
        };
        ClientConfig::builder_with_provider(Arc::new(provider))
            .with_protocol_versions(&[&rustls::version::TLS13])
            .unwrap()
            .with_root_certificates(roots)
            .with_no_client_auth()
    }

    /// Run a full in-memory TLS 1.3 handshake against the production server
    /// config. Returns the negotiated group, or the server's error.
    fn negotiate(
        client_groups: &[&'static dyn SupportedKxGroup],
    ) -> Result<NamedGroup, rustls::Error> {
        let (cert, key) = self_signed();
        let server_config = server_config_builder()
            .unwrap()
            .with_single_cert(vec![cert.clone()], key)
            .unwrap();
        let mut server = ServerConnection::new(Arc::new(server_config)).unwrap();
        let mut client = ClientConnection::new(
            Arc::new(client_offering(client_groups, cert)),
            ServerName::try_from("localhost").unwrap(),
        )
        .unwrap();

        while client.is_handshaking() || server.is_handshaking() {
            let mut buf = Vec::new();
            while client.wants_write() {
                client.write_tls(&mut buf).unwrap();
            }
            let mut rd = &buf[..];
            while !rd.is_empty() {
                server.read_tls(&mut rd).unwrap();
                server.process_new_packets()?;
            }

            let mut buf = Vec::new();
            while server.wants_write() {
                server.write_tls(&mut buf).unwrap();
            }
            let mut rd = &buf[..];
            while !rd.is_empty() {
                client.read_tls(&mut rd).unwrap();
                client.process_new_packets().unwrap();
            }
        }

        let server_group = server.negotiated_key_exchange_group().unwrap().name();
        assert_eq!(
            client.negotiated_key_exchange_group().unwrap().name(),
            server_group
        );
        Ok(server_group)
    }

    #[test]
    fn server_accepts_only_post_quantum_groups() {
        let pq = [
            NamedGroup::X25519MLKEM768,
            NamedGroup::secp256r1MLKEM768,
            NamedGroup::MLKEM1024,
        ];
        for group in &server_crypto_provider().kx_groups {
            assert!(
                pq.contains(&group.name()),
                "{:?} is not post-quantum",
                group.name()
            );
        }
    }

    #[test]
    fn outbound_prefers_hybrid_but_keeps_classical() {
        assert_eq!(OUTBOUND_KX_GROUPS[0].name(), NamedGroup::X25519MLKEM768);
        assert!(outbound_crypto_provider()
            .kx_groups
            .iter()
            .any(|g| g.name() == NamedGroup::X25519));
    }

    /// A modern client (PQ preferred, classical available) gets the hybrid.
    #[test]
    fn pq_capable_client_negotiates_x25519mlkem768() {
        let group = negotiate(&[kx_group::X25519MLKEM768, kx_group::X25519]).unwrap();
        assert_eq!(group, NamedGroup::X25519MLKEM768);
    }

    /// A client that only offers the hybrid group is accepted.
    #[test]
    fn pq_only_client_is_accepted() {
        let group = negotiate(&[kx_group::X25519MLKEM768]).unwrap();
        assert_eq!(group, NamedGroup::X25519MLKEM768);
    }

    /// The other hybrid and pure ML-KEM-1024 (CNSA 2.0) are accepted too.
    #[test]
    fn other_pq_groups_are_accepted() {
        assert_eq!(
            negotiate(&[kx_group::SECP256R1MLKEM768]).unwrap(),
            NamedGroup::secp256r1MLKEM768
        );
        assert_eq!(
            negotiate(&[kx_group::MLKEM1024]).unwrap(),
            NamedGroup::MLKEM1024
        );
    }

    /// A client without ML-KEM can't connect, and the failure is recognised
    /// as a missing post-quantum group.
    #[test]
    fn classical_only_client_is_refused() {
        for classical in [kx_group::X25519, kx_group::SECP256R1, kx_group::SECP384R1] {
            let err = negotiate(&[classical]).unwrap_err();
            assert!(is_missing_pq_group(&err), "unexpected error: {err}");
        }
    }
}
