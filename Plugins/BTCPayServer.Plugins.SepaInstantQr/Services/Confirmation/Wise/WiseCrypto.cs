#nullable enable
using System;
using System.Security.Cryptography;
using System.Text;

namespace BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Wise;

/// <summary>
/// Cryptographic primitives for Wise Business / Platform API:
/// - RSA-2048 keypair generation + RSA-SHA256 PKCS#1 v1.5 signing for EEA/UK
///   SCA (x-2fa-approval / X-Signature challenge-response on balance statements).
/// - RSA-SHA256 PKCS#1 v1.5 verification of inbound Wise webhook signatures
///   (X-Signature-SHA256) against Wise's official Production or Sandbox public key.
/// Uses built-in .NET System.Security.Cryptography.RSA (zero extra dependencies).
/// </summary>
public static class WiseCrypto
{
    internal const int MinimumRsaKeyBits = 2048;
    internal const int MaximumRsaKeyBits = 4096;

    /// <summary>Official Wise Production webhook RSA-2048 public key (PEM).</summary>
    public const string ProductionWebhookPublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEAvO8vXV+JksBzZAY6GhSO
        XdoTCfhXaaiZ+qAbtaDBiu2AGkGVpmEygFmWP4Li9m5+Ni85BhVvZOodM9epgW3F
        bA5Q1SexvAF1PPjX4JpMstak/QhAgl1qMSqEevL8cmUeTgcMuVWCJmlge9h7B1CS
        D4rtlimGZozG39rUBDg6Qt2K+P4wBfLblL0k4C4YUdLnpGYEDIth+i8XsRpFlogx
        CAFyH9+knYsDbR43UJ9shtc42Ybd40Afihj8KnYKXzchyQ42aC8aZ/h5hyZ28yVy
        Oj3Vos0VdBIs/gAyJ/4yyQFCXYte64I7ssrlbGRaco4nKF3HmaNhxwyKyJafz19e
        HwIDAQAB
        -----END PUBLIC KEY-----
        """;

    /// <summary>Official Wise Sandbox webhook RSA-2048 public key (PEM).</summary>
    public const string SandboxWebhookPublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEAwpb91cEYuyJNQepZAVfP
        ZIlPZfNUefH+n6w9SW3fykqKu938cR7WadQv87oF2VuT+fDt7kqeRziTmPSUhqPU
        ys/V2Q1rlfJuXbE+Gga37t7zwd0egQ+KyOEHQOpcTwKmtZ81ieGHynAQzsn1We3j
        wt760MsCPJ7GMT141ByQM+yW1Bx+4SG3IGjXWyqOWrcXsxAvIXkpUD/jK/L958Cg
        nZEgz0BSEh0QxYLITnW1lLokSx/dTianWPFEhMC9BgijempgNXHNfcVirg1lPSyg
        z7KqoKUN0oHqWLr2U1A+7kqrl6O2nx3CKs1bj1hToT1+p4kcMoHXA7kA+VBLUpEs
        VwIDAQAB
        -----END PUBLIC KEY-----
        """;

    public static string OfficialWebhookPublicKeyFor(string? environment)
        => string.Equals(environment, "SANDBOX", StringComparison.OrdinalIgnoreCase)
            ? SandboxWebhookPublicKeyPem
            : ProductionWebhookPublicKeyPem;

    /// <summary>Generates a fresh RSA-2048 key pair for Wise SCA public-key registration.</summary>
    public static (string PrivateKeyPem, string PublicKeyPem) GenerateRsaKeyPair()
    {
        using var rsa = RSA.Create(MinimumRsaKeyBits);
        return (rsa.ExportPkcs8PrivateKeyPem(), rsa.ExportSubjectPublicKeyInfoPem());
    }

    /// <summary>Validates an RSA private key PEM (>= 2048 bits) and returns its public key PEM.</summary>
    public static string DerivePublicKeyPem(string privateKeyPem)
    {
        using var rsa = LoadPrivateKey(privateKeyPem);
        return rsa.ExportSubjectPublicKeyInfoPem();
    }

    /// <summary>
    /// Signs Wise's one-time SCA approval token (x-2fa-approval header value)
    /// using RSA-SHA256 PKCS#1 v1.5 and returns the Base64 signature for X-Signature.
    /// </summary>
    public static string SignScaChallenge(string privateKeyPem, string oneTimeToken)
    {
        if (string.IsNullOrWhiteSpace(oneTimeToken))
            throw new ArgumentException("One-time token is required.", nameof(oneTimeToken));

        using var rsa = LoadPrivateKey(privateKeyPem);
        var bytes = Encoding.UTF8.GetBytes(oneTimeToken);
        var signature = rsa.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return Convert.ToBase64String(signature);
    }

    /// <summary>
    /// Verifies Wise's X-Signature-SHA256 header over the exact raw UTF-8
    /// webhook request body using RSA-SHA256 PKCS#1 v1.5. Fail-closed on any
    /// missing, malformed or mismatched input.
    /// </summary>
    public static bool VerifyWebhookSignature(
        string rawBody,
        string? signatureHeader,
        string? environment,
        string? overridePublicKeyPem = null)
    {
        if (rawBody is null || string.IsNullOrWhiteSpace(signatureHeader))
            return false;

        byte[] signatureBytes;
        try
        {
            signatureBytes = Convert.FromBase64String(signatureHeader.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        if (signatureBytes.Length == 0)
            return false;

        var publicKeyPem = !string.IsNullOrWhiteSpace(overridePublicKeyPem)
            ? overridePublicKeyPem.Trim()
            : OfficialWebhookPublicKeyFor(environment);

        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(publicKeyPem);
            if (rsa.KeySize < MinimumRsaKeyBits || rsa.KeySize > MaximumRsaKeyBits)
                return false;

            var bodyBytes = Encoding.UTF8.GetBytes(rawBody);
            return rsa.VerifyData(bodyBytes, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static RSA LoadPrivateKey(string privateKeyPem)
    {
        if (string.IsNullOrWhiteSpace(privateKeyPem))
            throw new FormatException("RSA private key PEM is empty.");

        var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(privateKeyPem.Trim());
            if (rsa.KeySize < MinimumRsaKeyBits || rsa.KeySize > MaximumRsaKeyBits)
                throw new FormatException($"Wise SCA RSA key must be between {MinimumRsaKeyBits} and {MaximumRsaKeyBits} bits.");
            // Verify the PEM actually contains a private key (not just a public key).
            _ = rsa.ExportParameters(includePrivateParameters: true);
            return rsa;
        }
        catch (FormatException)
        {
            rsa.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            rsa.Dispose();
            throw new FormatException("Invalid RSA private key PEM (expected PKCS#8 or PKCS#1 RSA private key).", ex);
        }
    }
}
