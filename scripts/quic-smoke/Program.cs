// Proves a bundled libmsquic.so.2 works: .NET loads it (QUIC is supported),
// and a full TLS 1.3 handshake runs through it on loopback, client and server
// both. Optionally also connects to an Aura server: `QuicSmoke <host> [port]`.
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

if (!QuicConnection.IsSupported)
{
    Console.Error.WriteLine("FAIL: QUIC is not supported (libmsquic.so.2 not loaded)");
    return 1;
}
Console.WriteLine("ok: libmsquic loaded");

var alpn = new SslApplicationProtocol("aura-smoke");
using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
using var selfSigned = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
using var serverCert = X509CertificateLoader.LoadPkcs12(selfSigned.Export(X509ContentType.Pfx), null);

var serverOptions = new QuicServerConnectionOptions
{
    DefaultStreamErrorCode = 0,
    DefaultCloseErrorCode = 0,
    ServerAuthenticationOptions = new SslServerAuthenticationOptions
    {
        ApplicationProtocols = [alpn],
        ServerCertificate = serverCert,
    },
};
await using var listener = await QuicListener.ListenAsync(new QuicListenerOptions
{
    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
    ApplicationProtocols = [alpn],
    ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(serverOptions),
});

var accept = listener.AcceptConnectionAsync().AsTask();
await using var client = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
{
    RemoteEndPoint = listener.LocalEndPoint,
    DefaultStreamErrorCode = 0,
    DefaultCloseErrorCode = 0,
    ClientAuthenticationOptions = new SslClientAuthenticationOptions
    {
        TargetHost = "localhost",
        ApplicationProtocols = [alpn],
        // Throwaway self-signed certificate made above.
        RemoteCertificateValidationCallback = (_, _, _, _) => true,
    },
});
await using var server = await accept;
Console.WriteLine($"ok: loopback handshake, {client.SslProtocol} {client.NegotiatedCipherSuite}");
await client.CloseAsync(0);

if (args.Length > 0)
{
    var host = args[0];
    var port = args.Length > 1 ? int.Parse(args[1]) : 8443;
    var address = (await Dns.GetHostAddressesAsync(host)).First(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
    await using var remote = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
    {
        RemoteEndPoint = new IPEndPoint(address, port),
        DefaultStreamErrorCode = 0,
        DefaultCloseErrorCode = 0,
        ClientAuthenticationOptions = new SslClientAuthenticationOptions
        {
            TargetHost = host,
            ApplicationProtocols = [new SslApplicationProtocol("aura-dave")],
        },
    });
    Console.WriteLine($"ok: {host}:{port}, {remote.SslProtocol} {remote.NegotiatedCipherSuite}");
    await remote.CloseAsync(0);
}
return 0;
