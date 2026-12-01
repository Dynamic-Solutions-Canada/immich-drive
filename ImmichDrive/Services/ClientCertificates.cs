using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ImmichDrive.Services;

/// <summary>
/// Explicit, per-connection selection of a client certificate (mTLS) from Current User > Personal.
/// Only the public thumbprint is ever saved; private keys stay in the Windows certificate store and
/// are never exported. Linked into the thumbnail provider and the test harnesses, so it stays
/// WinUI-free, NLog-free and free of user-facing text: failures carry a
/// <see cref="ClientCertificateProblem"/> that the app turns into a translated message.
/// </summary>
public static class ClientCertificates
{
    /// <summary>A certificate the user can pick.</summary>
    /// <param name="Thumbprint">The SHA-1 thumbprint, upper-case hex, as saved in settings.</param>
    /// <param name="Name">The subject's simple name, shown in the picker.</param>
    /// <param name="NotAfter">When the certificate expires, local time.</param>
    public sealed record Choice(string Thumbprint, string Name, DateTime NotAfter);

    /// <summary>
    /// Every certificate in Current User > Personal that could authenticate a TLS client: in date,
    /// with a private key, and allowed for client authentication (see <see cref="IsUsable"/>).
    /// Sorted by name. Throws <see cref="CryptographicException"/> when the store cannot be opened.
    /// </summary>
    public static List<Choice> ListAvailable()
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var choices = new List<Choice>();
        foreach (var certificate in store.Certificates)
        {
            using (certificate)
            {
                if (!IsUsable(certificate))
                {
                    continue;
                }

                string name = certificate.GetNameInfo(X509NameType.SimpleName, false);
                choices.Add(new(certificate.Thumbprint, name, certificate.NotAfter));
            }
        }

        return choices.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// Loads the selected certificate from Current User > Personal. The caller owns and disposes it.
    /// Never falls back to another certificate: an unusable selection throws
    /// <see cref="ClientCertificateException"/> rather than connecting without the identity the
    /// server expects.
    /// </summary>
    public static X509Certificate2 Load(string thumbprint)
    {
        string normalized = NormalizeThumbprint(thumbprint);
        if (normalized.Length != 40 || normalized.Any(c => !Uri.IsHexDigit(c)))
        {
            throw new ClientCertificateException(ClientCertificateProblem.NotAvailable);
        }

        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        try
        {
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        }
        catch (CryptographicException)
        {
            // No store (OpenExistingOnly) or no access: the selection cannot be honoured.
            throw new ClientCertificateException(ClientCertificateProblem.NotAvailable);
        }

        X509Certificate2? selected = null;
        foreach (var certificate in store.Certificates)
        {
            using (certificate)
            {
                if (selected is null &&
                    certificate.Thumbprint.Equals(normalized, StringComparison.OrdinalIgnoreCase) &&
                    IsUsable(certificate))
                {
                    selected = new X509Certificate2(certificate);
                }
            }
        }

        return selected ?? throw new ClientCertificateException(ClientCertificateProblem.NotAvailable);
    }

    private static string NormalizeThumbprint(string value) =>
        string.Concat(value.Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();

    /// <summary>
    /// True when the certificate could authenticate a TLS client, matching HttpClient's own selection:
    /// in date, with a private key, not a CA, with digital-signature key usage when key usage is
    /// present, and with Client Authentication when an enhanced key usage extension is present
    /// ("any purpose" alone is not enough). Says nothing about whether using the key prompts the
    /// user; the app checks that separately when a certificate is picked.
    /// </summary>
    internal static bool IsUsable(X509Certificate2 certificate)
    {
        DateTime now = DateTime.Now;
        if (!certificate.HasPrivateKey || now < certificate.NotBefore || now >= certificate.NotAfter)
        {
            return false;
        }

        foreach (var extension in certificate.Extensions)
        {
            if (extension is X509BasicConstraintsExtension basic && basic.CertificateAuthority)
            {
                return false;
            }

            if (extension is X509KeyUsageExtension usage &&
                (usage.KeyUsages & X509KeyUsageFlags.DigitalSignature) == 0)
            {
                return false;
            }

            // Match HttpClient: an EKU extension must explicitly include Client Authentication.
            if (extension is X509EnhancedKeyUsageExtension eku &&
                !eku.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == "1.3.6.1.5.5.7.3.2"))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Why a configured client certificate could not be used.</summary>
public enum ClientCertificateProblem
{
    /// <summary>Not in Current User > Personal, expired, without a private key, or not for client authentication.</summary>
    NotAvailable,

    /// <summary>The server address is not https://, so a client certificate cannot be presented.</summary>
    RequiresHttps,
}

/// <summary>
/// A configured client certificate that cannot be used. Carries a reason, not display text, because
/// this file is linked into processes without the app's translations.
/// </summary>
public sealed class ClientCertificateException(ClientCertificateProblem problem)
    : InvalidOperationException($"Client certificate problem: {problem}")
{
    /// <summary>What is wrong, for the app to describe in the interface language.</summary>
    public ClientCertificateProblem Problem { get; } = problem;
}
