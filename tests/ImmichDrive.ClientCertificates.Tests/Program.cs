// Portable harness for client certificates (mTLS): which certificates the picker offers, and how
// ImmichClient behaves behind a proxy that requires one. Every certificate is generated here; see
// README.md. Exits nonzero when any check fails.
using ImmichDrive.Services;
using ImmichDrive.ClientCertificates.Tests;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

const string clientAuth = "1.3.6.1.5.5.7.3.2";
const string serverAuth = "1.3.6.1.5.5.7.3.1";
const string anyUsage = "2.5.29.37.0";
int failures = 0;

// ── Which certificates count as usable for client authentication ─────────────

CheckFilter("Client Authentication", [clientAuth], expected: true);
CheckFilter("Any Extended Key Usage alone", [anyUsage], expected: false);
CheckFilter("Any usage plus Client Authentication", [anyUsage, clientAuth], expected: true);
CheckFilter("Server Authentication alone", [serverAuth], expected: false);
CheckFilter("No EKU extension", null, expected: true);
CheckFilter("Empty EKU extension", [], expected: false);
CheckFilter("No digital signature usage", [clientAuth], expected: false,
    usage: X509KeyUsageFlags.KeyEncipherment);
CheckFilter("Expired certificate", [clientAuth], expected: false, expired: true);
CheckFilter("Public certificate without private key", [clientAuth], expected: false, privateKey: false);

// ── ImmichClient against an mTLS proxy ───────────────────────────────────────

failures += await MtlsProxyChecks.RunAsync();

Console.WriteLine(failures == 0 ? "All client certificate checks passed." : $"{failures} check(s) failed.");
return failures == 0 ? 0 : 1;

void CheckFilter(string name, string[]? eku, bool expected,
    X509KeyUsageFlags usage = X509KeyUsageFlags.DigitalSignature,
    bool expired = false, bool privateKey = true)
{
    using var key = RSA.Create(2048);
    var request = new CertificateRequest("CN=ImmichDrive certificate filter test", key,
        HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
    if (eku != null)
    {
        var oids = new OidCollection();
        foreach (string oid in eku)
        {
            oids.Add(new Oid(oid));
        }

        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(oids, critical: false));
    }

    DateTimeOffset now = DateTimeOffset.UtcNow;
    using var certificate = request.CreateSelfSigned(now.AddDays(-2), now.AddDays(expired ? -1 : 1));
    using var publicOnly = X509CertificateLoader.LoadCertificate(certificate.RawData);
    bool actual = ClientCertificates.IsUsable(privateKey ? certificate : publicOnly);
    if (actual != expected)
    {
        failures++;
    }

    Console.WriteLine($"{(actual == expected ? "PASS" : "FAIL")} {name}: expected {expected}, got {actual}");
}
