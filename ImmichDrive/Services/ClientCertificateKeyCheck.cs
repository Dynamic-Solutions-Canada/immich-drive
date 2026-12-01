using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using WinUIAppKit.Localization;

namespace ImmichDrive.Services;

/// <summary>
/// Whether a client certificate's private key can be used without Windows asking the user for
/// anything. ImmichDrive does not support keys that prompt (a password or confirmation from strong
/// private key protection, a smart card or other PIN): Explorer's thumbnails run in a background
/// process, and each one would raise its own prompt, most of which time out.
/// </summary>
/// <remarks>
/// The check is behavioural, because no single property covers every kind of key: it opens the key
/// with Windows' "silent" flag and makes one throwaway signature with the same flag, the operation a
/// TLS handshake performs. A provider that would need to show anything fails with
/// <c>NTE_SILENT_CONTEXT</c> instead. Two properties are also read, because a password or PIN entered
/// earlier in this process can be cached and let the silent signature through: the CNG key's UI policy
/// (set by strong private key protection) and whether the key lives on removable hardware (a smart
/// card). Main app only, never linked into the thumbnail provider: it is called when the user picks a
/// certificate and before a connection, never in the background.
/// </remarks>
internal static partial class ClientCertificateKeyCheck
{
    /// <summary>The outcome of <see cref="Check"/>.</summary>
    public enum KeyAccess
    {
        /// <summary>The key signs without any prompt.</summary>
        Silent,

        /// <summary>Using the key asks for a password, PIN or confirmation; not supported.</summary>
        Prompts,

        /// <summary>The key could not be opened or used for a signature at all.</summary>
        Unusable,
    }

    /// <summary>
    /// Why the configured certificate cannot be used, as a message for the drive status or the
    /// Connection page, or null when it can (or none is configured). Loads the certificate and runs
    /// <see cref="Check"/>, so call it off the UI thread.
    /// </summary>
    /// <param name="thumbprint">The saved thumbprint; empty means no client certificate.</param>
    public static LocalizedMessage? Verify(string thumbprint)
    {
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            return null;
        }

        try
        {
            using var certificate = ClientCertificates.Load(thumbprint);
            return Check(certificate) switch
            {
                KeyAccess.Silent => null,
                KeyAccess.Prompts => new LocalizedMessage("drive.certificate-prompts"),
                _ => new LocalizedMessage("drive.certificate-unusable"),
            };
        }
        catch (ClientCertificateException ex)
        {
            return Describe(ex.Problem);
        }
    }

    /// <summary>The message for a certificate problem reported by the linked, text-free code.</summary>
    public static LocalizedMessage Describe(ClientCertificateProblem problem) => problem switch
    {
        ClientCertificateProblem.RequiresHttps => new LocalizedMessage("drive.certificate-needs-https"),
        _ => new LocalizedMessage("drive.certificate-unavailable"),
    };

    /// <summary>
    /// Tests the certificate's private key without showing any interface. Never throws for a key
    /// problem; returns <see cref="KeyAccess.Unusable"/> instead. May take a moment for a hardware
    /// key, so call it off the UI thread.
    /// </summary>
    public static KeyAccess Check(X509Certificate2 certificate)
    {
        if (!CryptAcquireCertificatePrivateKey(certificate.Handle,
                CRYPT_ACQUIRE_SILENT_FLAG | CRYPT_ACQUIRE_PREFER_NCRYPT_KEY_FLAG, IntPtr.Zero,
                out IntPtr key, out uint keySpec, out bool callerFrees))
        {
            int error = Marshal.GetLastPInvokeError();
            GC.KeepAlive(certificate);
            return IsSilentContext(error) ? KeyAccess.Prompts : KeyAccess.Unusable;
        }

        try
        {
            return keySpec == CERT_NCRYPT_KEY_SPEC ? CheckCngKey(key) : CheckCapiKey(key, keySpec);
        }
        finally
        {
            if (callerFrees)
            {
                if (keySpec == CERT_NCRYPT_KEY_SPEC)
                {
                    NCryptFreeObject(key);
                }
                else
                {
                    CryptReleaseContext(key, 0);
                }
            }

            GC.KeepAlive(certificate);
        }
    }

    // ── CNG keys (key storage providers) ────────────────────────────────────

    /// <summary>Checks a CNG key: its UI policy, its hardware type, then a silent signature.</summary>
    private static KeyAccess CheckCngKey(IntPtr key)
    {
        // Strong private key protection, medium (confirm) or high (password), sets this policy.
        if (TryGetCngBytes(key, NCRYPT_UI_POLICY_PROPERTY, out byte[] policy) && policy.Length >= 8)
        {
            uint flags = BitConverter.ToUInt32(policy, 4);   // NCRYPT_UI_POLICY.dwFlags, after dwVersion
            if ((flags & (NCRYPT_UI_PROTECT_KEY_FLAG | NCRYPT_UI_FORCE_HIGH_PROTECTION_FLAG)) != 0)
            {
                return KeyAccess.Prompts;
            }
        }

        if (TryGetCngBytes(key, NCRYPT_IMPL_TYPE_PROPERTY, out byte[] impl) && impl.Length >= 4 &&
            (BitConverter.ToUInt32(impl, 0) & NCRYPT_IMPL_REMOVABLE_FLAG) != 0)
        {
            return KeyAccess.Prompts;   // a smart card or token, which asks for its PIN
        }

        string group = TryGetCngBytes(key, NCRYPT_ALGORITHM_GROUP_PROPERTY, out byte[] groupBytes)
            ? System.Text.Encoding.Unicode.GetString(groupBytes).TrimEnd('\0')
            : "";
        return SignSilentlyWithCng(key, group);
    }

    /// <summary>One throwaway signature over a zero SHA-256 digest, with the silent flag.</summary>
    private static unsafe KeyAccess SignSilentlyWithCng(IntPtr key, string algorithmGroup)
    {
        byte[] digest = new byte[32];
        byte[] signature = new byte[1024];
        IntPtr sha256 = Marshal.StringToHGlobalUni("SHA256");
        try
        {
            int status;
            uint written;
            fixed (byte* digestPtr = digest)
            fixed (byte* signaturePtr = signature)
            {
                if (algorithmGroup == "RSA")
                {
                    var padding = new BCRYPT_PKCS1_PADDING_INFO { pszAlgId = sha256 };
                    status = NCryptSignHash(key, &padding, digestPtr, (uint)digest.Length,
                        signaturePtr, (uint)signature.Length, out written, NCRYPT_PAD_PKCS1_FLAG | NCRYPT_SILENT_FLAG);
                }
                else
                {
                    // ECDSA and DSA sign the digest as is. DSA keys only accept SHA-1 sized input.
                    uint length = algorithmGroup == "DSA" ? 20u : (uint)digest.Length;
                    status = NCryptSignHash(key, null, digestPtr, length,
                        signaturePtr, (uint)signature.Length, out written, NCRYPT_SILENT_FLAG);
                }
            }

            if (status == 0)
            {
                return KeyAccess.Silent;
            }

            return IsSilentContext(status) ? KeyAccess.Prompts : KeyAccess.Unusable;
        }
        finally
        {
            Marshal.FreeHGlobal(sha256);
        }
    }

    /// <summary>Reads a CNG property without prompting; false when the key does not have it.</summary>
    private static unsafe bool TryGetCngBytes(IntPtr key, string property, out byte[] value)
    {
        value = [];
        if (NCryptGetProperty(key, property, null, 0, out uint size, NCRYPT_SILENT_FLAG) != 0 || size == 0)
        {
            return false;
        }

        var buffer = new byte[size];
        fixed (byte* bufferPtr = buffer)
        {
            if (NCryptGetProperty(key, property, bufferPtr, size, out size, NCRYPT_SILENT_FLAG) != 0)
            {
                return false;
            }
        }

        value = buffer[..(int)size];
        return true;
    }

    // ── CryptoAPI keys (legacy CSPs) ────────────────────────────────────────

    /// <summary>
    /// Checks a key in a legacy CSP, acquired silently: its hardware type, then a silent signature.
    /// A key imported with "enable strong private key protection" into a CSP asks at use, which the
    /// silent context turns into <c>NTE_SILENT_CONTEXT</c>.
    /// </summary>
    private static unsafe KeyAccess CheckCapiKey(IntPtr provider, uint keySpec)
    {
        uint implType = 0;
        uint size = sizeof(uint);
        if (CryptGetProvParam(provider, PP_IMPTYPE, (byte*)&implType, ref size, 0) &&
            (implType & CRYPT_IMPL_REMOVABLE) != 0)
        {
            return KeyAccess.Prompts;
        }

        if (!CryptCreateHash(provider, CALG_SHA1, IntPtr.Zero, 0, out IntPtr hash))
        {
            return KeyAccess.Unusable;
        }

        try
        {
            byte[] digest = new byte[20];
            byte[] signature = new byte[1024];
            uint length = (uint)signature.Length;
            fixed (byte* digestPtr = digest)
            fixed (byte* signaturePtr = signature)
            {
                if (!CryptSetHashParam(hash, HP_HASHVAL, digestPtr, 0))
                {
                    return KeyAccess.Unusable;
                }

                if (CryptSignHashW(hash, keySpec, IntPtr.Zero, 0, signaturePtr, ref length))
                {
                    return KeyAccess.Silent;
                }
            }

            return IsSilentContext(Marshal.GetLastPInvokeError()) ? KeyAccess.Prompts : KeyAccess.Unusable;
        }
        finally
        {
            CryptDestroyHash(hash);
        }
    }

    private static bool IsSilentContext(int error) => error == NTE_SILENT_CONTEXT;

    // ── Native declarations ─────────────────────────────────────────────────

    private const uint CRYPT_ACQUIRE_SILENT_FLAG = 0x00000040;
    private const uint CRYPT_ACQUIRE_PREFER_NCRYPT_KEY_FLAG = 0x00020000;
    private const uint CERT_NCRYPT_KEY_SPEC = 0xFFFFFFFF;
    private const int NTE_SILENT_CONTEXT = unchecked((int)0x80090022);

    private const uint NCRYPT_SILENT_FLAG = 0x00000040;
    private const uint NCRYPT_PAD_PKCS1_FLAG = 0x00000002;
    private const string NCRYPT_UI_POLICY_PROPERTY = "UI Policy";
    private const string NCRYPT_IMPL_TYPE_PROPERTY = "Impl Type";
    private const string NCRYPT_ALGORITHM_GROUP_PROPERTY = "Algorithm Group";
    private const uint NCRYPT_UI_PROTECT_KEY_FLAG = 0x00000001;
    private const uint NCRYPT_UI_FORCE_HIGH_PROTECTION_FLAG = 0x00000002;
    private const uint NCRYPT_IMPL_REMOVABLE_FLAG = 0x00000008;

    private const uint PP_IMPTYPE = 3;
    private const uint CRYPT_IMPL_REMOVABLE = 8;
    private const uint CALG_SHA1 = 0x00008004;
    private const uint HP_HASHVAL = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct BCRYPT_PKCS1_PADDING_INFO
    {
        public IntPtr pszAlgId;
    }

    // crypt32.dll
    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptAcquireCertificatePrivateKey(IntPtr pCert, uint dwFlags, IntPtr pvParameters,
        out IntPtr phCryptProvOrNCryptKey, out uint pdwKeySpec, [MarshalAs(UnmanagedType.Bool)] out bool pfCallerFreeProvOrNCryptKey);

    // ncrypt.dll
    [LibraryImport("ncrypt.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int NCryptGetProperty(IntPtr hObject, string pszProperty, byte* pbOutput,
        uint cbOutput, out uint pcbResult, uint dwFlags);

    [LibraryImport("ncrypt.dll")]
    private static unsafe partial int NCryptSignHash(IntPtr hKey, void* pPaddingInfo, byte* pbHashValue,
        uint cbHashValue, byte* pbSignature, uint cbSignature, out uint pcbResult, uint dwFlags);

    [LibraryImport("ncrypt.dll")]
    private static partial int NCryptFreeObject(IntPtr hObject);

    // advapi32.dll
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CryptGetProvParam(IntPtr hProv, uint dwParam, byte* pbData, ref uint pdwDataLen, uint dwFlags);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptCreateHash(IntPtr hProv, uint algid, IntPtr hKey, uint dwFlags, out IntPtr phHash);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CryptSetHashParam(IntPtr hHash, uint dwParam, byte* pbData, uint dwFlags);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CryptSignHashW(IntPtr hHash, uint dwKeySpec, IntPtr szDescription, uint dwFlags,
        byte* pbSignature, ref uint pdwSigLen);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptDestroyHash(IntPtr hHash);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptReleaseContext(IntPtr hProv, uint dwFlags);
}
