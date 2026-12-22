using System;
using System.Security.Cryptography;
using System.Text;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Revolut;
using Xunit;

namespace BTCPayServer.Plugins.SepaInstantQr.Tests;

public class RevolutCryptoTests
{
    private static string SignWebhook(string secret, string timestamp, string rawBody)
    {
        var mac = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes($"v1.{timestamp}.{rawBody}"));
        return "v1=" + Convert.ToHexStringLower(mac);
    }

    [Fact]
    public void Generated_ed25519_keypair_signs_and_verifies_requests()
    {
        var (privatePem, publicPem) = RevolutCrypto.GenerateEd25519KeyPair();

        Assert.Contains("BEGIN PRIVATE KEY", privatePem);
        Assert.Contains("BEGIN PUBLIC KEY", publicPem);
        Assert.Equal(publicPem, RevolutCrypto.DerivePublicKeyPem(privatePem));

        var sig = RevolutCrypto.SignRequest(
            privatePem,
            "1783616701644",
            "post",
            "/api/2.0/webhooks",
            "",
            "{\"url\":\"https://satflux.org/hook\"}");

        Assert.True(RevolutCrypto.VerifyRequestSignature(
            publicPem,
            "1783616701644",
            "POST",
            "/api/2.0/webhooks",
            "",
            "{\"url\":\"https://satflux.org/hook\"}",
            sig));

        Assert.False(RevolutCrypto.VerifyRequestSignature(
            publicPem,
            "1783616701644",
            "POST",
            "/api/2.0/webhooks",
            "",
            "{\"url\":\"https://evil.example/hook\"}",
            sig));

        // Non-empty query string is included without leading '?'
        var getSig = RevolutCrypto.SignRequest(
            privatePem,
            "1783616701644",
            "GET",
            "/api/1.0/transactions",
            "from=2026-12-21T00%3A00%3A00Z&count=100",
            "");
        Assert.True(RevolutCrypto.VerifyRequestSignature(
            publicPem,
            "1783616701644",
            "GET",
            "/api/1.0/transactions",
            "from=2026-12-21T00%3A00%3A00Z&count=100",
            "",
            getSig));
        Assert.False(RevolutCrypto.VerifyRequestSignature(
            publicPem,
            "1783616701644",
            "GET",
            "/api/1.0/transactions",
            "from=2026-12-21T00%3A00%3A00Z&count=10",
            "",
            getSig));
    }

    [Fact]
    public void Rejects_invalid_or_non_ed25519_private_key()
    {
        Assert.Throws<FormatException>(() => RevolutCrypto.DerivePublicKeyPem("not-a-pem"));

        using var rsa = RSA.Create(2048);
        var rsaPem = rsa.ExportPkcs8PrivateKeyPem();
        Assert.Throws<FormatException>(() => RevolutCrypto.DerivePublicKeyPem(rsaPem));
    }

    [Fact]
    public void Verifies_valid_webhook_signature_and_rotated_multi_signature_header()
    {
        const string secret = "whsec_synthetic_test_secret_12345";
        const string body = "{\"event\":\"TransactionCreated\",\"data\":{\"id\":\"tx-1\"}}";
        var now = DateTimeOffset.FromUnixTimeMilliseconds(1_780_000_000_000);
        var ts = "1780000000000";
        var validSig = SignWebhook(secret, ts, body);

        Assert.True(RevolutCrypto.VerifyWebhookSignature(body, ts, validSig, secret, now));
        Assert.True(RevolutCrypto.VerifyWebhookSignature(body, ts, $"v1=deadbeef,{validSig}", secret, now));
        Assert.True(RevolutCrypto.VerifyWebhookSignature(body, ts, validSig.ToUpperInvariant(), secret, now));
    }

    [Fact]
    public void Rejects_tampered_body_wrong_secret_and_expired_or_future_timestamps()
    {
        const string secret = "whsec_synthetic_test_secret_12345";
        const string body = "{\"event\":\"TransactionCreated\"}";
        var now = DateTimeOffset.FromUnixTimeMilliseconds(1_780_000_000_000);
        var ts = "1780000000000";
        var sig = SignWebhook(secret, ts, body);

        Assert.False(RevolutCrypto.VerifyWebhookSignature(body + " ", ts, sig, secret, now));
        Assert.False(RevolutCrypto.VerifyWebhookSignature(body, ts, sig, "wrong-secret", now));
        Assert.False(RevolutCrypto.VerifyWebhookSignature(body, ts, sig, "", now));
        Assert.False(RevolutCrypto.VerifyWebhookSignature(body, "not-a-number", sig, secret, now));

        // 6 minutes old (> 5 min tolerance)
        var oldTs = (now - TimeSpan.FromMinutes(6)).ToUnixTimeMilliseconds().ToString();
        Assert.False(RevolutCrypto.VerifyWebhookSignature(body, oldTs, SignWebhook(secret, oldTs, body), secret, now));

        // 6 minutes in future (> 5 min tolerance)
        var futureTs = (now + TimeSpan.FromMinutes(6)).ToUnixTimeMilliseconds().ToString();
        Assert.False(RevolutCrypto.VerifyWebhookSignature(body, futureTs, SignWebhook(secret, futureTs, body), secret, now));

        // > 16 signature header parts rejected even if one is valid
        var manyParts = string.Join(',', System.Linq.Enumerable.Repeat("v1=deadbeef", 16)) + "," + sig;
        Assert.False(RevolutCrypto.VerifyWebhookSignature(body, ts, manyParts, secret, now));
    }
}
