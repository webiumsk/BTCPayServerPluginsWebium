#nullable enable
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Asn1.Pkcs;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;

namespace BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Revolut;

/// <summary>
/// Cryptographic helpers for the Revolut Business API:
/// - Ed25519 key generation and outbound request signing (Revolut-Api-Signature)
/// - Inbound Webhook v2 HMAC-SHA256 verification (Revolut-Signature)
/// Uses pure managed BouncyCastle.Cryptography for Ed25519 so the plugin has no
/// native libsodium dependency across Linux/ARM/Alpine BTCPay containers.
/// </summary>
public static class RevolutCrypto
{
    public static readonly TimeSpan DefaultWebhookTolerance = TimeSpan.FromMinutes(5);

    public static (string PrivateKeyPem, string PublicKeyPem) GenerateEd25519KeyPair()
    {
        var generator = new Ed25519KeyPairGenerator();
        generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var pair = generator.GenerateKeyPair();

        var privateInfo = PrivateKeyInfoFactory.CreatePrivateKeyInfo(pair.Private);
        var publicInfo = SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(pair.Public);

        return (WritePem(privateInfo), WritePem(publicInfo));
    }

    /// <summary>
    /// Validates a PKCS#8 PEM Ed25519 private key and derives its SubjectPublicKeyInfo PEM.
    /// Throws <see cref="FormatException"/> for invalid or non-Ed25519 key material.
    /// </summary>
    public static string DerivePublicKeyPem(string privateKeyPem)
    {
        var privateKey = ParseEd25519PrivateKey(privateKeyPem);
        var publicKey = privateKey.GeneratePublicKey();
        return WritePem(SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(publicKey));
    }

    /// <summary>
    /// Signs an outbound Revolut Business API request using Ed25519 per
    /// developer.revolut.com: Message = timestamp + METHOD + path + query + rawBody.
    /// </summary>
    public static string SignRequest(
        string privateKeyPem,
        string timestampMs,
        string httpMethod,
        string requestPath,
        string queryWithoutQuestionMark,
        string rawBody)
    {
        var privateKey = ParseEd25519PrivateKey(privateKeyPem);
        var message = string.Concat(
            timestampMs,
            httpMethod.ToUpperInvariant(),
            requestPath,
            queryWithoutQuestionMark ?? string.Empty,
            rawBody ?? string.Empty);

        var messageBytes = Encoding.UTF8.GetBytes(message);
        var signer = new Ed25519Signer();
        signer.Init(forSigning: true, privateKey);
        signer.BlockUpdate(messageBytes, 0, messageBytes.Length);
        return Convert.ToBase64String(signer.GenerateSignature());
    }

    /// <summary>
    /// Verifies an Ed25519 request signature against a SubjectPublicKeyInfo PEM public key.
    /// Primarily used in unit tests and self-checks.
    /// </summary>
    public static bool VerifyRequestSignature(
        string publicKeyPem,
        string timestampMs,
        string httpMethod,
        string requestPath,
        string queryWithoutQuestionMark,
        string rawBody,
        string signatureBase64)
    {
        try
        {
            using var reader = new StringReader(publicKeyPem);
            var obj = new PemReader(reader).ReadObject();
            if (obj is not Ed25519PublicKeyParameters publicKey)
                return false;

            var signature = Convert.FromBase64String(signatureBase64);
            var message = Encoding.UTF8.GetBytes(string.Concat(
                timestampMs,
                httpMethod.ToUpperInvariant(),
                requestPath,
                queryWithoutQuestionMark ?? string.Empty,
                rawBody ?? string.Empty));

            var verifier = new Ed25519Signer();
            verifier.Init(forSigning: false, publicKey);
            verifier.BlockUpdate(message, 0, message.Length);
            return verifier.VerifySignature(signature);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Verifies Revolut Business Webhook v2 signature headers:
    /// payload_to_sign = "v1." + Revolut-Request-Timestamp + "." + raw_body,
    /// Revolut-Signature = "v1=&lt;hex&gt;" (supports comma-separated signatures during rotation).
    /// Fails closed on empty secret, invalid/expired timestamp, or signature mismatch.
    /// </summary>
    public static bool VerifyWebhookSignature(
        string rawBody,
        string? timestampHeader,
        string? signatureHeader,
        string signingSecret,
        DateTimeOffset now,
        TimeSpan? tolerance = null)
    {
        if (string.IsNullOrEmpty(signingSecret)
            || string.IsNullOrWhiteSpace(timestampHeader)
            || string.IsNullOrWhiteSpace(signatureHeader))
            return false;

        var trimmedTimestamp = timestampHeader.Trim();
        if (!long.TryParse(trimmedTimestamp, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var timestampMs))
            return false;

        DateTimeOffset eventTime;
        try
        {
            eventTime = DateTimeOffset.FromUnixTimeMilliseconds(timestampMs);
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        var maxSkew = tolerance ?? DefaultWebhookTolerance;
        if (Math.Abs((now - eventTime).TotalSeconds) > maxSkew.TotalSeconds)
            return false;

        var payloadToSign = Encoding.UTF8.GetBytes($"v1.{trimmedTimestamp}.{rawBody}");
        var secretBytes = Encoding.UTF8.GetBytes(signingSecret);
        var computed = HMACSHA256.HashData(secretBytes, payloadToSign);
        var expectedBytes = Encoding.ASCII.GetBytes("v1=" + Convert.ToHexStringLower(computed));

        var parts = signatureHeader.Split(',', 18, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 16)
            return false;

        foreach (var part in parts)
        {
            var candidate = part.Trim();
            if (!candidate.StartsWith("v1=", StringComparison.OrdinalIgnoreCase))
                continue;

            var candidateBytes = Encoding.ASCII.GetBytes(candidate.ToLowerInvariant());
            if (candidateBytes.Length == expectedBytes.Length
                && CryptographicOperations.FixedTimeEquals(expectedBytes, candidateBytes))
                return true;
        }

        return false;
    }

    private static Ed25519PrivateKeyParameters ParseEd25519PrivateKey(string privateKeyPem)
    {
        if (string.IsNullOrWhiteSpace(privateKeyPem))
            throw new FormatException("Ed25519 private key PEM is empty.");

        try
        {
            using var reader = new StringReader(privateKeyPem.Trim());
            var pemObject = new PemReader(reader).ReadObject();
            var key = pemObject switch
            {
                Ed25519PrivateKeyParameters direct => direct,
                PrivateKeyInfo info => PrivateKeyFactory.CreateKey(info) as Ed25519PrivateKeyParameters,
                Org.BouncyCastle.Crypto.AsymmetricCipherKeyPair pair => pair.Private as Ed25519PrivateKeyParameters,
                _ => null,
            };

            return key ?? throw new FormatException("Key must be an unencrypted PKCS#8 Ed25519 private key in PEM format.");
        }
        catch (FormatException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new FormatException("Invalid Ed25519 private key PEM.", ex);
        }
    }

    private static string WritePem(object asn1Object)
    {
        using var writer = new StringWriter();
        var pemWriter = new PemWriter(writer);
        pemWriter.WriteObject(asn1Object);
        pemWriter.Writer.Flush();
        return writer.ToString().Trim();
    }
}
