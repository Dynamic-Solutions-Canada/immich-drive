using ImmichDrive.Services;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace ImmichDrive.ClientCertificates.Tests;

/// <summary>
/// Runs the real <see cref="ImmichClient"/> against a local HTTPS endpoint that, like an nginx or
/// Caddy proxy in front of Immich, refuses any TLS connection without a client certificate issued by
/// its own certificate authority. Everything is generated in memory: a test CA, the proxy's server
/// certificate, a client certificate from that CA and a self-signed impostor. The CA and the client
/// certificates go into the current user's .NET certificate stores for the run, because that is
/// where ImmichClient looks them up, and are removed afterwards.
/// </summary>
internal static class MtlsProxyChecks
{
    private const string ApiKey = "test-key";

    /// <summary>Runs every proxy check and returns the number that failed.</summary>
    public static async Task<int> RunAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            // Adding a root certificate on Windows raises a confirmation dialog, and this harness
            // must never touch a developer's real Windows stores. npm test runs it on Linux.
            Console.WriteLine("SKIP mTLS proxy checks: they run on Linux only (npm test, CI).");
            return 0;
        }

        using var ca = CreateAuthority();
        using var serverCertificate = CreateLeaf(ca, "CN=localhost", serverAuth: true);
        using var clientCertificate = CreateLeaf(ca, "CN=ImmichDrive mTLS test client", serverAuth: false);
        using var impostor = CreateSelfSignedClient();
        using var caPublic = X509CertificateLoader.LoadCertificate(ca.RawData);

        var checks = new Checks();
        using var root = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        using var personal = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        root.Open(OpenFlags.ReadWrite);
        personal.Open(OpenFlags.ReadWrite);
        root.Add(caPublic);
        personal.Add(clientCertificate);
        personal.Add(impostor);
        try
        {
            await using var proxy = MtlsProxy.Start(serverCertificate, caPublic);
            string url = $"https://localhost:{proxy.Port}";

            // The selected certificate is presented, and the API key travels with it.
            proxy.Reset();
            var (reachability, user) = await ProbeAsync(url, clientCertificate.Thumbprint);
            checks.Check(reachability == ImmichReachability.Ok && user == "mTLS Test",
                "with the selected certificate the proxy lets the request through");
            checks.Check(proxy.Requests.Count == 1 &&
                         proxy.Requests[0].ClientThumbprint == clientCertificate.Thumbprint &&
                         proxy.Requests[0].ApiKey == ApiKey,
                "the proxy saw the selected certificate and the API key");

            // Without a certificate the proxy refuses the handshake, as before this feature.
            proxy.Reset();
            (reachability, _) = await ProbeAsync(url, null);
            checks.Check(reachability == ImmichReachability.Unreachable && proxy.Requests.Count == 0,
                "without a certificate the proxy refuses the connection");

            // A certificate the proxy does not trust is refused too.
            proxy.Reset();
            (reachability, _) = await ProbeAsync(url, impostor.Thumbprint);
            checks.Check(reachability == ImmichReachability.Unreachable && proxy.Requests.Count == 0,
                "a certificate from another issuer is refused");

            // A saved certificate that has gone never falls back to connecting without one.
            proxy.Reset();
            var missing = Catch(() => new ImmichClient(url, ApiKey, TimeSpan.FromSeconds(10), new string('A', 40)));
            checks.Check(missing?.Problem == ClientCertificateProblem.NotAvailable && proxy.Connections == 0,
                "a missing certificate fails before any connection");

            // A client certificate needs https://.
            var plain = Catch(() => new ImmichClient($"http://localhost:{proxy.Port}", ApiKey, null, clientCertificate.Thumbprint));
            checks.Check(plain?.Problem == ClientCertificateProblem.RequiresHttps,
                "an http:// address with a certificate is refused");

            // Redirects are not followed, so the certificate and key stay on the configured address.
            proxy.Reset();
            proxy.RedirectUsersMe = true;
            (reachability, _) = await ProbeAsync(url, clientCertificate.Thumbprint);
            checks.Check(reachability == ImmichReachability.Unreachable && proxy.Requests.Count == 1,
                "a redirect is not followed with a certificate selected");
        }
        finally
        {
            personal.Remove(clientCertificate);
            personal.Remove(impostor);
            root.Remove(caPublic);
        }

        return checks.Failures;
    }

    private static async Task<(ImmichReachability, string?)> ProbeAsync(string url, string? thumbprint)
    {
        using var client = new ImmichClient(url, ApiKey, TimeSpan.FromSeconds(10), thumbprint);
        return await client.ProbeAsync();
    }

    private static ClientCertificateException? Catch(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (ClientCertificateException ex)
        {
            return ex;
        }
    }

    // ── Generated certificates ──────────────────────────────────────────────

    private static X509Certificate2 CreateAuthority()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=ImmichDrive mTLS test CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddDays(-1), now.AddDays(2));
    }

    /// <summary>A certificate issued by the test CA: the proxy's (localhost) or a client's.</summary>
    private static X509Certificate2 CreateLeaf(X509Certificate2 ca, string subject, bool serverAuth)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid(serverAuth ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2")], false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));
        if (serverAuth)
        {
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
        }

        var now = DateTimeOffset.UtcNow;
        using var issued = request.Create(ca, now.AddHours(-1), now.AddDays(1), RandomNumberGenerator.GetBytes(16));
        return issued.CopyWithPrivateKey(key);
    }

    private static X509Certificate2 CreateSelfSignedClient()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=ImmichDrive mTLS impostor", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false));
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddHours(-1), now.AddDays(1));
    }

    private sealed class Checks
    {
        public int Failures { get; private set; }

        public void Check(bool passed, string name)
        {
            if (!passed)
            {
                Failures++;
            }

            Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {name}");
        }
    }
}

/// <summary>
/// A tiny HTTPS endpoint on loopback that requires a client certificate chaining to one CA, then
/// answers <c>GET /api/users/me</c> like Immich (or with a redirect). One request per connection.
/// </summary>
internal sealed class MtlsProxy : IAsyncDisposable
{
    /// <summary>A request that got through the TLS handshake.</summary>
    public sealed record Request(string Path, string? ApiKey, string? ClientThumbprint);

    private readonly TcpListener _listener;
    private readonly X509Certificate2 _serverCertificate;
    private readonly X509Certificate2 _trustedCa;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Request> _requests = [];
    private readonly Task _acceptLoop;
    private int _connections;

    private MtlsProxy(X509Certificate2 serverCertificate, X509Certificate2 trustedCa)
    {
        _serverCertificate = serverCertificate;
        _trustedCa = trustedCa;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public static MtlsProxy Start(X509Certificate2 serverCertificate, X509Certificate2 trustedCa) =>
        new(serverCertificate, trustedCa);

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>When true, <c>/api/users/me</c> answers 302 to another path that would succeed.</summary>
    public bool RedirectUsersMe { get; set; }

    /// <summary>TCP connections accepted since the last <see cref="Reset"/>.</summary>
    public int Connections => Volatile.Read(ref _connections);

    public List<Request> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    public void Reset()
    {
        lock (_requests)
        {
            _requests.Clear();
        }

        Volatile.Write(ref _connections, 0);
        RedirectUsersMe = false;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }

            Interlocked.Increment(ref _connections);
            _ = Task.Run(() => ServeAsync(tcp));
        }
    }

    private async Task ServeAsync(TcpClient tcp)
    {
        using (tcp)
        {
            try
            {
                await using var tls = new SslStream(tcp.GetStream(), false);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _serverCertificate,
                    ClientCertificateRequired = true,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = (_, certificate, _, _) => IsIssuedByCa(certificate),
                }, _stop.Token);

                string head = await ReadHeadAsync(tls);
                string[] lines = head.Split("\r\n");
                string path = lines[0].Split(' ') is [_, var target, ..] ? target : "";
                string? apiKey = lines.Skip(1)
                    .Select(l => l.Split(':', 2))
                    .Where(p => p.Length == 2 && p[0].Trim().Equals("x-api-key", StringComparison.OrdinalIgnoreCase))
                    .Select(p => p[1].Trim())
                    .FirstOrDefault();
                string? thumbprint = tls.RemoteCertificate is { } remote
                    ? X509CertificateLoader.LoadCertificate(remote.GetRawCertData()).Thumbprint
                    : null;
                lock (_requests)
                {
                    _requests.Add(new Request(path, apiKey, thumbprint));
                }

                string response = path == "/api/users/me" && RedirectUsersMe
                    ? $"HTTP/1.1 302 Found\r\nLocation: https://localhost:{Port}/api/redirected\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                    : Json("""{"name":"mTLS Test","email":"test@example.invalid"}""");
                await tls.WriteAsync(Encoding.ASCII.GetBytes(response), _stop.Token);
                await tls.FlushAsync(_stop.Token);
            }
            catch (Exception)
            {
                // A refused handshake is the expected outcome for several checks.
            }
        }
    }

    private static string Json(string body) =>
        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";

    /// <summary>True when the client's certificate chains to the proxy's CA, and only to it.</summary>
    private bool IsIssuedByCa(X509Certificate? certificate)
    {
        if (certificate is null)
        {
            return false;
        }

        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(_trustedCa);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(leaf);
    }

    private static async Task<string> ReadHeadAsync(Stream stream)
    {
        var buffer = new List<byte>();
        var one = new byte[1];
        while (buffer.Count < 16384 && await stream.ReadAsync(one) == 1)
        {
            buffer.Add(one[0]);
            if (buffer.Count >= 4 && buffer[^4] == '\r' && buffer[^3] == '\n' && buffer[^2] == '\r' && buffer[^1] == '\n')
            {
                break;
            }
        }

        return Encoding.ASCII.GetString(buffer.ToArray());
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try
        {
            await _acceptLoop;
        }
        catch (Exception)
        {
            // Stopping the listener ends the loop.
        }

        _stop.Dispose();
    }
}
