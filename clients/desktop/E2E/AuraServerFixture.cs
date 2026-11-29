using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Aura.Desktop.Services;
using Xunit;

namespace Aura.Desktop.E2E;

/// <summary>
/// Spawns a real <c>aura-server</c> binary in an isolated temp directory on an
/// ephemeral UDP port and pins its self-signed TLS certificate for clients.
/// </summary>
public sealed class AuraServerFixture : IAsyncLifetime
{
    private static readonly Regex BoundPortRegex = new(
        @"QUIC server bound to UDP socket:\s+\S+:(\d+)",
        RegexOptions.Compiled);

    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        $"aura-desktop-e2e-{Guid.NewGuid():N}");

    private readonly List<string> _logs = new();
    private readonly object _logLock = new();
    private readonly string? _serverPassword;
    private Process? _process;
    private string? _repoRoot;

    public int Port { get; private set; }
    public string CertFingerprint { get; private set; } = "";
    public UserIdentity AdminIdentity { get; private set; } = null!;

    /// <summary>Set by tests on failure if extra diagnostics are desired; artifacts also dump when AURA_E2E_ARTIFACTS_DIR is set.</summary>
    public bool DumpLogsOnDispose { get; set; }

    public AuraServerFixture() : this(serverPassword: null) { }

    public AuraServerFixture(string? serverPassword)
    {
        _serverPassword = serverPassword;
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        _repoRoot = FindRepoRoot();

        var binaryPath = ResolveServerBinary(_repoRoot);
        AdminIdentity = UserIdentity.LoadOrCreate(
            "E2EAdmin",
            Path.Combine(_tempDir, "admin-identity.json"));

        var dbPath = Path.Combine(_tempDir, "aura.db");
        var configPath = Path.Combine(_tempDir, "server.toml");
        var escapedDb = dbPath.Replace("\\", "\\\\").Replace("\"", "\\\"");

        await File.WriteAllTextAsync(configPath, $"""
            [server]
            bind_address = "127.0.0.1:0"
            max_connections = 64
            log_level = "info"
            mtu_discovery = false

            [database]
            path = "{escapedDb}"

            [verification]
            mode = "optional"
            """);

        var portTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var psi = new ProcessStartInfo
        {
            FileName = binaryPath,
            Arguments = $"--config \"{configPath}\"",
            WorkingDirectory = _tempDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.Environment["AURA_BIND_ADDRESS"] = "127.0.0.1:0";
        psi.Environment["AURA_DATABASE_PATH"] = dbPath;
        psi.Environment["AURA_ACME_BIND_PORT"] = "0";
        psi.Environment["AURA_BOOTSTRAP_ADMIN_KEY"] = AdminIdentity.PublicKeyHex;
        psi.Environment["AURA_BOOTSTRAP_ADMIN_NAME"] = "E2EAdmin";
        psi.Environment["RUST_LOG"] = Environment.GetEnvironmentVariable("RUST_LOG") is { Length: > 0 } rl ? rl : "info";
        if (!string.IsNullOrEmpty(_serverPassword))
        {
            psi.Environment["AURA_PASSWORD"] = _serverPassword;
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process = process;
        process.OutputDataReceived += (_, e) => HandleOutputLine(e.Data, portTcs);
        process.ErrorDataReceived += (_, e) => HandleOutputLine(e.Data, portTcs);
        process.Exited += (_, _) =>
        {
            // Also fires when DisposeAsync kills the server; by then the port is
            // known and the Process may already be disposed, so touch nothing.
            if (portTcs.Task.IsCompleted) return;
            string code;
            try { code = process.ExitCode.ToString(); }
            catch (InvalidOperationException) { code = "unknown"; }
            portTcs.TrySetException(new InvalidOperationException(
                $"aura-server exited early with code {code}.\n{GetLogs()}"));
        };

        if (!_process.Start())
        {
            throw new InvalidOperationException($"Failed to start aura-server at {binaryPath}");
        }
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var reg = timeoutCts.Token.Register(() =>
            portTcs.TrySetException(new TimeoutException(
                $"Timed out waiting for aura-server to bind QUIC UDP socket.\n{GetLogs()}")));

        try
        {
            Port = await portTcs.Task;
        }
        catch
        {
            DumpLogsOnDispose = true;
            await DisposeAsync();
            throw;
        }

        var certPath = Path.Combine(_tempDir, "aura-cert.pem");
        if (!File.Exists(certPath))
        {
            DumpLogsOnDispose = true;
            await DisposeAsync();
            throw new FileNotFoundException($"Expected server self-signed cert at {certPath}.\n{GetLogs()}", certPath);
        }

        // aura-cert.pem holds only the certificate (the key is in aura-key.pem),
        // so load it as a bare cert rather than a cert+key pair.
        using var cert = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(certPath));
        CertFingerprint = Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();
    }

    public async Task<(AuraNetworkClient Client, UserIdentity Identity, AudioManager? Audio)> ConnectClientAsync(
        UserIdentity identity,
        bool attachAudio = false,
        string? password = null,
        Action<AuraNetworkClient>? configure = null,
        CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        var client = new AuraNetworkClient
        {
            ExpectedCertificateFingerprint = CertFingerprint,
        };
        configure?.Invoke(client);

        AudioManager? audio = null;
        if (attachAudio)
        {
            audio = new AudioManager();
            client.SetAudioManager(audio);
        }

        try
        {
            await client.ConnectAsync("127.0.0.1", Port, timeoutCts.Token);
            // AuthenticateAsync starts the receive loop. Calling StartListening
            // again would cancel that loop's pending read, and cancelling a
            // QuicStream read aborts the stream, so the server would drop the
            // connection.
            await client.AuthenticateAsync(identity, password, timeoutCts.Token);
        }
        catch
        {
            await client.DisposeAsync();
            audio?.Dispose();
            throw;
        }

        return (client, identity, audio);
    }

    public Task<(AuraNetworkClient Client, UserIdentity Identity, AudioManager? Audio)> CreateAndConnectUserAsync(
        string displayName,
        bool attachAudio = false,
        string? password = null,
        Action<AuraNetworkClient>? configure = null,
        CancellationToken ct = default)
    {
        var identity = UserIdentity.LoadOrCreate(
            displayName,
            Path.Combine(_tempDir, $"user-{Guid.NewGuid():N}.json"));
        return ConnectClientAsync(identity, attachAudio, password, configure, ct);
    }

    public string GetLogs()
    {
        lock (_logLock)
        {
            return string.Join(Environment.NewLine, _logs);
        }
    }

    public async Task DisposeAsync()
    {
        if (_process != null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await _process.WaitForExitAsync(waitCts.Token);
                }
            }
            catch
            {
                // Best-effort process cleanup.
            }
            finally
            {
                _process.Dispose();
                _process = null;
            }
        }

        var artifactsDir = Environment.GetEnvironmentVariable("AURA_E2E_ARTIFACTS_DIR");
        if (!string.IsNullOrWhiteSpace(artifactsDir) || DumpLogsOnDispose)
        {
            try
            {
                var targetDir = !string.IsNullOrWhiteSpace(artifactsDir)
                    ? artifactsDir
                    : Path.Combine(_repoRoot ?? _tempDir, "target", "e2e-artifacts", "desktop");
                Directory.CreateDirectory(targetDir);
                var logFile = Path.Combine(targetDir, $"aura-server-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log");
                await File.WriteAllTextAsync(logFile, GetLogs(), Encoding.UTF8);
            }
            catch
            {
                // Best-effort artifact dump.
            }
        }

        AdminIdentity?.Dispose();

        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private void HandleOutputLine(string? line, TaskCompletionSource<int> portTcs)
    {
        if (line == null) return;
        lock (_logLock)
        {
            _logs.Add(line);
        }

        if (!portTcs.Task.IsCompleted)
        {
            var match = BoundPortRegex.Match(line);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var port))
            {
                portTcs.TrySetResult(port);
            }
        }
    }

    private static string ResolveServerBinary(string? repoRoot)
    {
        var envPath = Environment.GetEnvironmentVariable("AURA_SERVER_BIN");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            if (File.Exists(envPath))
                return Path.GetFullPath(envPath);
            throw new FileNotFoundException($"AURA_SERVER_BIN points to a missing file: {envPath}", envPath);
        }

        var exeName = OperatingSystem.IsWindows() ? "aura-server.exe" : "aura-server";
        if (repoRoot != null)
        {
            // Whichever build is newest, so a fresh debug build isn't shadowed
            // by a stale release one.
            var newest = new[] { "release", "debug" }
                .Select(profile => new FileInfo(Path.Combine(repoRoot, "target", profile, exeName)))
                .Where(f => f.Exists)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();
            if (newest != null)
                return newest.FullName;
        }

        throw new FileNotFoundException(
            $"Could not locate {exeName}. Set AURA_SERVER_BIN or build aura-server (`cargo build --release -p aura-server`).");
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Cargo.toml")) &&
                    Directory.Exists(Path.Combine(dir.FullName, "clients", "desktop")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
        }
        return null;
    }
}
