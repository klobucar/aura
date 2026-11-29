//! Real-binary end-to-end tests: spawns the compiled `aura-server` binary
//! as an isolated subprocess and drives it over QUIC, HTTP (`/metrics`), and
//! CLI subcommands.

mod common;

use std::io::{BufRead, BufReader};
use std::net::{SocketAddr, TcpListener};
use std::path::{Path, PathBuf};
use std::process::{Child, Command, ExitStatus, Stdio};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use aura_identity::IdentitySecret;
use aura_protocol::ChannelRemovalReason;
use common::{pem, Event, LoginRefused, TestClient, WAIT};
use rustls::pki_types::pem::PemObject;
use rustls::pki_types::CertificateDer;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpStream;
use tokio::time::{sleep, timeout};

const BINARY_PATH: &str = env!("CARGO_BIN_EXE_aura-server");

struct TempDirGuard {
    path: PathBuf,
    cleanup: bool,
}

impl TempDirGuard {
    fn new(prefix: &str) -> Self {
        let path = std::env::temp_dir().join(format!("{prefix}-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir_all(&path).expect("create temp dir");
        Self {
            path,
            cleanup: true,
        }
    }

    fn path(&self) -> &Path {
        &self.path
    }
}

impl Drop for TempDirGuard {
    fn drop(&mut self) {
        if self.cleanup {
            let _ = std::fs::remove_dir_all(&self.path);
        }
    }
}

#[derive(Default)]
struct BinaryServerOptions {
    test_name: String,
    dir: Option<PathBuf>,
    server_toml: Option<String>,
    bind_arg: Option<String>,
    env: Vec<(String, String)>,
    generate_cert: bool,
}

struct BinaryServer {
    test_name: String,
    addr: SocketAddr,
    cert: CertificateDer<'static>,
    config_path: Option<PathBuf>,
    child: Option<Child>,
    logs: Arc<Mutex<Vec<String>>>,
    stdout_thread: Option<std::thread::JoinHandle<()>>,
    stderr_thread: Option<std::thread::JoinHandle<()>>,
    _owned_dir: Option<TempDirGuard>,
}

impl BinaryServer {
    async fn start(opts: BinaryServerOptions) -> Self {
        let owned_dir = if opts.dir.is_none() {
            Some(TempDirGuard::new("aura-bin-e2e"))
        } else {
            None
        };
        let dir = opts
            .dir
            .clone()
            .unwrap_or_else(|| owned_dir.as_ref().unwrap().path().to_path_buf());
        std::fs::create_dir_all(&dir).expect("create server dir");

        let db_path = dir.join("aura.db");
        let mut cmd = Command::new(BINARY_PATH);
        cmd.current_dir(&dir)
            .stdout(Stdio::piped())
            .stderr(Stdio::piped());

        let config_path = if let Some(ref toml_content) = opts.server_toml {
            let path = dir.join("server.toml");
            std::fs::write(&path, toml_content).expect("write server.toml");
            cmd.arg("--config").arg(&path);
            Some(path)
        } else {
            None
        };

        if let Some(ref bind) = opts.bind_arg {
            cmd.arg("--bind").arg(bind);
        }

        // Default isolated environment unless overridden by `opts.env`.
        // With an explicit --bind, leave AURA_BIND_ADDRESS unset so the test
        // proves the flag (not the env var) overrides the config file.
        if opts.bind_arg.is_some() {
            cmd.env_remove("AURA_BIND_ADDRESS");
        } else {
            cmd.env("AURA_BIND_ADDRESS", "127.0.0.1:0");
        }
        cmd.env("AURA_ACME_BIND_PORT", "0")
            .env("AURA_DATABASE_PATH", &db_path)
            .env("RUST_LOG", "info");

        let mut explicit_cert = None;
        if opts.generate_cert {
            let generated = rcgen::generate_simple_self_signed(vec!["localhost".into()])
                .expect("generate self-signed cert");
            let cert_der = generated.cert.der().to_vec();
            let cert_path = dir.join("cert.pem");
            let key_path = dir.join("key.pem");
            std::fs::write(&cert_path, pem("CERTIFICATE", &cert_der)).expect("write cert.pem");
            std::fs::write(
                &key_path,
                pem("PRIVATE KEY", &generated.signing_key.serialize_der()),
            )
            .expect("write key.pem");
            cmd.env("AURA_CERT_PATH", &cert_path)
                .env("AURA_KEY_PATH", &key_path);
            explicit_cert = Some(CertificateDer::from(cert_der));
        }

        for (k, v) in &opts.env {
            cmd.env(k, v);
        }

        let mut child = cmd.spawn().expect("spawn aura-server binary");
        let stdout = child.stdout.take().expect("capture stdout");
        let stderr = child.stderr.take().expect("capture stderr");

        let logs = Arc::new(Mutex::new(Vec::new()));
        let stdout_thread = spawn_log_reader("stdout", stdout, Arc::clone(&logs));
        let stderr_thread = spawn_log_reader("stderr", stderr, Arc::clone(&logs));

        let deadline = Instant::now() + WAIT;
        let mut bound_addr = None;
        let mut ready = false;

        while Instant::now() < deadline {
            if let Some(status) = child.try_wait().expect("poll child status") {
                let dump = dump_logs(&logs);
                panic!("aura-server exited early with {status} during startup:\n{dump}");
            }

            {
                let guard = logs.lock().unwrap();
                for line in guard.iter() {
                    if bound_addr.is_none() {
                        if let Some(addr) = parse_bound_addr(line) {
                            bound_addr = Some(addr);
                        }
                    }
                    if line.contains("Server Ready.") {
                        ready = true;
                    }
                }
            }

            if bound_addr.is_some() && ready {
                break;
            }
            sleep(Duration::from_millis(20)).await;
        }

        let addr = bound_addr.unwrap_or_else(|| {
            let dump = dump_logs(&logs);
            panic!("timed out waiting for aura-server UDP bind:\n{dump}");
        });
        assert!(
            ready,
            "timed out waiting for 'Server Ready.':\n{}",
            dump_logs(&logs)
        );

        let cert = if let Some(cert) = explicit_cert {
            cert
        } else {
            let auto_cert_path = dir.join("aura-cert.pem");
            let cert_deadline = Instant::now() + WAIT;
            while !auto_cert_path.exists() && Instant::now() < cert_deadline {
                sleep(Duration::from_millis(20)).await;
            }
            assert!(
                auto_cert_path.exists(),
                "auto-generated aura-cert.pem not found at {}",
                auto_cert_path.display()
            );
            CertificateDer::pem_file_iter(&auto_cert_path)
                .expect("open aura-cert.pem")
                .next()
                .expect("at least one cert in aura-cert.pem")
                .expect("parse aura-cert.pem")
        };

        Self {
            test_name: opts.test_name,
            addr,
            cert,
            config_path,
            child: Some(child),
            logs,
            stdout_thread: Some(stdout_thread),
            stderr_thread: Some(stderr_thread),
            _owned_dir: owned_dir,
        }
    }

    fn log_text(&self) -> String {
        dump_logs(&self.logs)
    }

    async fn graceful_shutdown(mut self) -> (ExitStatus, String) {
        let mut child = self.child.take().expect("child already taken");
        let pid = child.id();

        #[cfg(unix)]
        {
            let status = Command::new("kill")
                .args(["-INT", &pid.to_string()])
                .status()
                .expect("send SIGINT");
            assert!(status.success(), "kill -INT failed with {status}");
        }
        #[cfg(not(unix))]
        {
            child.kill().expect("kill child");
        }

        let deadline = Instant::now() + Duration::from_secs(10);
        let exit_status = loop {
            if let Some(status) = child.try_wait().expect("poll child exit") {
                break status;
            }
            assert!(
                Instant::now() < deadline,
                "aura-server did not exit within 10s after SIGINT:\n{}",
                self.log_text()
            );
            sleep(Duration::from_millis(20)).await;
        };

        if let Some(t) = self.stdout_thread.take() {
            let _ = t.join();
        }
        if let Some(t) = self.stderr_thread.take() {
            let _ = t.join();
        }

        let logs = self.log_text();
        write_artifact_if_needed(&self.test_name, &logs, false);
        (exit_status, logs)
    }
}

impl Drop for BinaryServer {
    fn drop(&mut self) {
        if let Some(mut child) = self.child.take() {
            let _ = child.kill();
            let _ = child.wait();
        }
        if let Some(t) = self.stdout_thread.take() {
            let _ = t.join();
        }
        if let Some(t) = self.stderr_thread.take() {
            let _ = t.join();
        }
        let logs = dump_logs(&self.logs);
        write_artifact_if_needed(&self.test_name, &logs, std::thread::panicking());
    }
}

fn spawn_log_reader<R: std::io::Read + Send + 'static>(
    label: &'static str,
    reader: R,
    logs: Arc<Mutex<Vec<String>>>,
) -> std::thread::JoinHandle<()> {
    std::thread::spawn(move || {
        let buf = BufReader::new(reader);
        for line in buf.lines().map_while(Result::ok) {
            logs.lock().unwrap().push(format!("[{label}] {line}"));
        }
    })
}

fn dump_logs(logs: &Arc<Mutex<Vec<String>>>) -> String {
    logs.lock().unwrap().join("\n")
}

fn parse_bound_addr(line: &str) -> Option<SocketAddr> {
    let marker = "QUIC server bound to UDP socket: ";
    let idx = line.find(marker)?;
    line[idx + marker.len()..].trim().parse().ok()
}

fn write_artifact_if_needed(test_name: &str, logs: &str, failed: bool) {
    let env_dir = std::env::var("AURA_E2E_ARTIFACTS_DIR")
        .ok()
        .filter(|s| !s.trim().is_empty())
        .map(PathBuf::from);

    let target_dir = if let Some(dir) = env_dir {
        Some(dir)
    } else if failed {
        Some(PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../target/e2e-artifacts/server"))
    } else {
        None
    };

    if let Some(dir) = target_dir {
        if std::fs::create_dir_all(&dir).is_ok() {
            let safe_name: String = test_name
                .chars()
                .map(|c| {
                    if c.is_ascii_alphanumeric() || c == '-' || c == '_' {
                        c
                    } else {
                        '_'
                    }
                })
                .collect();
            let _ = std::fs::write(dir.join(format!("{safe_name}.log")), logs);
        }
    }
}

fn clone_id(id: &IdentitySecret) -> IdentitySecret {
    IdentitySecret::from_bytes(id.to_bytes().as_slice()).expect("valid identity bytes")
}

fn free_tcp_addr() -> SocketAddr {
    let listener = TcpListener::bind("127.0.0.1:0").expect("bind ephemeral tcp");
    listener.local_addr().expect("tcp local_addr")
}

fn tone(frame: usize) -> Vec<i16> {
    (0..960)
        .map(|i| {
            let t = (frame * 960 + i) as f32 / 48_000.0;
            ((t * 440.0 * std::f32::consts::TAU).sin() * 12_000.0) as i16
        })
        .collect()
}

fn rms(pcm: &[i16]) -> f64 {
    (pcm.iter().map(|s| (*s as f64).powi(2)).sum::<f64>() / pcm.len().max(1) as f64).sqrt()
}

async fn http_get_metrics(addr: SocketAddr) -> String {
    // Retry TCP connect briefly in case metrics task is still binding.
    let deadline = tokio::time::Instant::now() + WAIT;
    let mut conn = loop {
        match TcpStream::connect(addr).await {
            Ok(s) => break s,
            Err(e) => {
                assert!(
                    tokio::time::Instant::now() < deadline,
                    "timed out connecting to metrics endpoint {addr}: {e}"
                );
                sleep(Duration::from_millis(20)).await;
            }
        }
    };
    let req = format!("GET /metrics HTTP/1.1\r\nHost: {addr}\r\nConnection: close\r\n\r\n");
    conn.write_all(req.as_bytes())
        .await
        .expect("write GET /metrics");
    let mut buf = Vec::new();
    timeout(WAIT, conn.read_to_end(&mut buf))
        .await
        .expect("metrics response timeout")
        .expect("read metrics response");
    String::from_utf8_lossy(&buf).into_owned()
}

// ---------------------------------------------------------------------------
// 1. Config, env overrides, auto self-signed cert, /metrics & graceful shutdown
// ---------------------------------------------------------------------------

#[tokio::test]
async fn binary_config_env_overrides_metrics_and_graceful_shutdown() {
    let metrics_addr = free_tcp_addr();
    let server_toml = r#"
[server]
bind_address = "127.0.0.1:1"
max_connections = 100
log_level = "debug"

[database]
path = "ignored-by-env.db"

[verification]
mode = "optional"
"#;

    let server = BinaryServer::start(BinaryServerOptions {
        test_name: "binary_config_env_overrides_metrics_and_graceful_shutdown".into(),
        server_toml: Some(server_toml.into()),
        bind_arg: Some("127.0.0.1:0".into()),
        env: vec![("AURA_METRICS_ADDR".into(), metrics_addr.to_string())],
        generate_cert: false,
        ..Default::default()
    })
    .await;

    let mut client = TestClient::connect_addr(
        server.addr,
        &server.cert,
        "alice",
        IdentitySecret::generate(),
        None,
    )
    .await;

    // Default "Lounge" channel is created by main.rs on empty DB.
    let ev = client
        .wait_event("initial snapshot", |e| matches!(e, Event::Snapshot(_)))
        .await;
    let Event::Snapshot(snap) = ev else {
        unreachable!();
    };
    assert!(
        snap.channels.iter().any(|c| c.name == "Lounge"),
        "expected default Lounge channel in snapshot: {:?}",
        snap.channels
    );

    let metrics_resp = http_get_metrics(metrics_addr).await;
    assert!(
        metrics_resp.starts_with("HTTP/1.1 200 OK"),
        "unexpected metrics HTTP response:\n{metrics_resp}"
    );
    assert!(
        metrics_resp.contains("aura_connections_active"),
        "expected aura_connections_active in /metrics:\n{metrics_resp}"
    );

    client.disconnect();

    let (status, logs) = server.graceful_shutdown().await;
    assert!(
        status.success(),
        "expected exit 0 on SIGINT, got {status}\n{logs}"
    );
    assert!(
        logs.contains("Shutting down..."),
        "expected graceful shutdown log:\n{logs}"
    );
}

// ---------------------------------------------------------------------------
// 2. Bootstrap admin, QUIC channel creation, E2E text/voice & kick/ban
// ---------------------------------------------------------------------------

#[tokio::test]
async fn binary_bootstrap_admin_channel_crud_multi_client_text_voice_and_moderation() {
    let admin_id = IdentitySecret::generate();
    let admin_key_hex = hex::encode(admin_id.public_key().ed25519_bytes());

    let server = BinaryServer::start(BinaryServerOptions {
        test_name: "binary_bootstrap_admin_channel_crud_multi_client_text_voice_and_moderation"
            .into(),
        env: vec![
            ("AURA_BOOTSTRAP_ADMIN_KEY".into(), admin_key_hex),
            ("AURA_BOOTSTRAP_ADMIN_NAME".into(), "RootAdmin".into()),
        ],
        generate_cert: true,
        ..Default::default()
    })
    .await;

    let mut admin =
        TestClient::connect_addr(server.addr, &server.cert, "RootAdmin", admin_id, None).await;
    assert!(admin.is_admin, "bootstrap admin should have is_admin=true");

    let created = admin.create_channel("Ops").await;
    assert!(
        created.success,
        "admin channel creation failed: {}",
        created.error_message
    );
    let channel_id = created.channel_id;

    let mut alice = TestClient::connect_addr(
        server.addr,
        &server.cert,
        "alice",
        IdentitySecret::generate(),
        None,
    )
    .await;
    alice.join_channel(&channel_id).await;
    alice.wait_ready(&channel_id).await;

    let bob_id = IdentitySecret::generate();
    let mut bob =
        TestClient::connect_addr(server.addr, &server.cert, "bob", clone_id(&bob_id), None).await;
    bob.join_channel(&channel_id).await;
    bob.wait_ready(&channel_id).await;

    for client in [&alice, &bob] {
        for is_voice in [true, false] {
            client.wait_epoch(&channel_id, is_voice, 1).await;
        }
    }

    // E2E encrypted text round-trip.
    let secret = "binary-e2e-encrypted-hello";
    let sent = alice.send_text(&channel_id, secret).await;
    let got = bob.next_text().await;
    assert_eq!(got.packet.message_id, sent.message_id);
    assert_eq!(got.message.expect("bob decrypts").content, secret);

    // E2E encrypted voice round-trip.
    for frame in 0..8 {
        alice.send_audio_frame(&tone(frame)).expect("send audio");
        sleep(Duration::from_millis(20)).await;
    }
    let log = bob.wait_audio_packets(8).await;
    assert_eq!(log.len(), 8);
    assert!(log
        .iter()
        .all(|r| r.accepted.is_ok() && r.session_id == alice.session_id));
    let decoded = bob.pop_decoded();
    assert!(
        decoded.iter().any(|(_, pcm)| rms(pcm) > 500.0),
        "expected decoded audio above noise floor"
    );

    // Moderation over QUIC: kick then ban bob.
    let kick_resp = admin.kick_user(&bob.user_uuid, "behave").await;
    assert!(
        kick_resp.success,
        "kick failed: {}",
        kick_resp.error_message
    );
    let ev = bob
        .wait_event("ChannelDeleted on kick", |e| {
            matches!(e, Event::ChannelDeleted(_))
        })
        .await;
    if let Event::ChannelDeleted(cd) = ev {
        assert_eq!(cd.reason(), ChannelRemovalReason::Kicked);
    }

    let ban_resp = admin.ban_user(&bob.user_uuid, true, "banned").await;
    assert!(ban_resp.success, "ban failed: {}", ban_resp.error_message);
    let _ = bob.wait_closed().await;

    let err = TestClient::try_connect_addr(server.addr, &server.cert, "bob", bob_id, None)
        .await
        .err()
        .expect("banned user should be rejected");
    assert!(
        err.downcast_ref::<LoginRefused>().is_some(),
        "expected LoginRefused, got {err:#}"
    );
}

// ---------------------------------------------------------------------------
// 3. Server password enforcement & SQLite persistence across restart
// ---------------------------------------------------------------------------

#[tokio::test]
async fn binary_password_enforcement_and_db_persistence_across_restart() {
    let dir = TempDirGuard::new("aura-bin-persist");
    let alice_id = IdentitySecret::generate();

    // First run: enforce password and register alice.
    let server1 = BinaryServer::start(BinaryServerOptions {
        test_name: "binary_password_and_persist_1".into(),
        dir: Some(dir.path().to_path_buf()),
        env: vec![("AURA_PASSWORD".into(), "top-secret".into())],
        generate_cert: true,
        ..Default::default()
    })
    .await;

    let wrong = TestClient::try_connect_addr(
        server1.addr,
        &server1.cert,
        "alice",
        clone_id(&alice_id),
        Some("wrong"),
    )
    .await
    .err()
    .expect("wrong password must fail");
    assert!(wrong.downcast_ref::<LoginRefused>().is_some());

    let missing = TestClient::try_connect_addr(
        server1.addr,
        &server1.cert,
        "alice",
        clone_id(&alice_id),
        None,
    )
    .await
    .err()
    .expect("missing password must fail");
    assert!(missing.downcast_ref::<LoginRefused>().is_some());

    let alice1 = TestClient::connect_addr(
        server1.addr,
        &server1.cert,
        "alice",
        clone_id(&alice_id),
        Some("top-secret"),
    )
    .await;
    let uuid1 = alice1.user_uuid.clone();
    alice1.disconnect();
    let (status, _) = server1.graceful_shutdown().await;
    assert!(status.success());

    // Second run against the same DB: same identity keeps same UUID; impostor is rejected by TOFU.
    let server2 = BinaryServer::start(BinaryServerOptions {
        test_name: "binary_password_and_persist_2".into(),
        dir: Some(dir.path().to_path_buf()),
        env: vec![("AURA_PASSWORD".into(), "top-secret".into())],
        generate_cert: true,
        ..Default::default()
    })
    .await;

    let alice2 = TestClient::connect_addr(
        server2.addr,
        &server2.cert,
        "alice",
        alice_id,
        Some("top-secret"),
    )
    .await;
    assert_eq!(
        alice2.user_uuid, uuid1,
        "user UUID must persist across restart"
    );
    alice2.disconnect();

    let impostor = TestClient::try_connect_addr(
        server2.addr,
        &server2.cert,
        "alice",
        IdentitySecret::generate(),
        Some("top-secret"),
    )
    .await
    .err()
    .expect("TOFU must reject different key for existing username");
    assert!(impostor.downcast_ref::<LoginRefused>().is_some());
}

// ---------------------------------------------------------------------------
// 4. CLI offline subcommands: list-users, promote-admin, unban
// ---------------------------------------------------------------------------

#[tokio::test]
async fn binary_cli_offline_subcommands_promote_admin_list_users_and_unban() {
    let dir = TempDirGuard::new("aura-bin-cli");
    let db_path = dir.path().join("aura.db");
    let server_toml = format!(
        "[server]\nbind_address = \"127.0.0.1:0\"\nmax_connections = 100\nlog_level = \"info\"\n\n[database]\npath = \"{}\"\n\n[verification]\nmode = \"optional\"\n",
        db_path.display()
    );

    let admin_id = IdentitySecret::generate();
    let admin_key_hex = hex::encode(admin_id.public_key().ed25519_bytes());
    let alice_id = IdentitySecret::generate();
    let bob_id = IdentitySecret::generate();

    let server1 = BinaryServer::start(BinaryServerOptions {
        test_name: "binary_cli_offline_1".into(),
        dir: Some(dir.path().to_path_buf()),
        server_toml: Some(server_toml.clone()),
        env: vec![
            ("AURA_BOOTSTRAP_ADMIN_KEY".into(), admin_key_hex),
            ("AURA_BOOTSTRAP_ADMIN_NAME".into(), "RootAdmin".into()),
        ],
        generate_cert: true,
        ..Default::default()
    })
    .await;
    let config_path = server1.config_path.clone().expect("config_path");

    let mut admin =
        TestClient::connect_addr(server1.addr, &server1.cert, "RootAdmin", admin_id, None).await;
    let alice = TestClient::connect_addr(
        server1.addr,
        &server1.cert,
        "alice",
        clone_id(&alice_id),
        None,
    )
    .await;
    let bob =
        TestClient::connect_addr(server1.addr, &server1.cert, "bob", clone_id(&bob_id), None).await;
    assert!(!alice.is_admin);

    let ban_resp = admin.ban_user(&bob.user_uuid, true, "offline-test").await;
    assert!(ban_resp.success);
    let _ = bob.wait_closed().await;
    alice.disconnect();
    admin.disconnect();
    let (status, _) = server1.graceful_shutdown().await;
    assert!(status.success());

    // list-users
    let list_out = Command::new(BINARY_PATH)
        .arg("--config")
        .arg(&config_path)
        .arg("list-users")
        .output()
        .expect("run list-users");
    assert!(list_out.status.success(), "list-users failed: {list_out:?}");
    let list_stdout = String::from_utf8_lossy(&list_out.stdout);
    assert!(list_stdout.contains("alice\tadmin=false"), "{list_stdout}");
    assert!(
        list_stdout.contains("bob\tadmin=false\tverified=false\tbanned=true"),
        "{list_stdout}"
    );

    // promote-admin alice
    let promote_out = Command::new(BINARY_PATH)
        .arg("--config")
        .arg(&config_path)
        .args(["promote-admin", "alice"])
        .output()
        .expect("run promote-admin");
    assert!(
        promote_out.status.success(),
        "promote-admin failed: {promote_out:?}"
    );
    let promote_stdout = String::from_utf8_lossy(&promote_out.stdout);
    assert!(
        promote_stdout.contains("Promoted 'alice'"),
        "{promote_stdout}"
    );

    // unban bob
    let unban_out = Command::new(BINARY_PATH)
        .arg("--config")
        .arg(&config_path)
        .args(["unban", "bob"])
        .output()
        .expect("run unban");
    assert!(unban_out.status.success(), "unban failed: {unban_out:?}");
    let unban_stdout = String::from_utf8_lossy(&unban_out.stdout);
    assert!(unban_stdout.contains("Unbanned 'bob'"), "{unban_stdout}");

    // Restart server and verify changes took effect.
    let server2 = BinaryServer::start(BinaryServerOptions {
        test_name: "binary_cli_offline_2".into(),
        dir: Some(dir.path().to_path_buf()),
        server_toml: Some(server_toml),
        generate_cert: true,
        ..Default::default()
    })
    .await;

    let alice2 =
        TestClient::connect_addr(server2.addr, &server2.cert, "alice", alice_id, None).await;
    assert!(alice2.is_admin, "alice should now be admin");

    let bob2 = TestClient::connect_addr(server2.addr, &server2.cert, "bob", bob_id, None).await;
    assert_eq!(bob2.name, "bob");
}
