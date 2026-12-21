#nullable enable
using System;
using System.Security.Cryptography;
using System.Text;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Wise;
using Xunit;

namespace BTCPayServer.Plugins.SepaInstantQr.Tests;

public class WiseCryptoTests
{
    [Fact]
    public void OfficialWebhookPublicKeys_AreValid2048BitRsaKeys()
    {
        foreach (var env in new[] { "PROD", "SANDBOX" })
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(WiseCrypto.OfficialWebhookPublicKeyFor(env));
            Assert.True(rsa.KeySize >= 2048);
        }
        Assert.NotEqual(WiseCrypto.ProductionWebhookPublicKeyPem, WiseCrypto.SandboxWebhookPublicKeyPem);
    }

    [Fact]
    public void GenerateRsaKeyPair_AndDerivePublicKey_RoundTrip()
    {
        var (privatePem, publicPem) = WiseCrypto.GenerateRsaKeyPair();
        Assert.Contains("BEGIN PRIVATE KEY", privatePem);
        Assert.Contains("BEGIN PUBLIC KEY", publicPem);
        Assert.Equal(publicPem, WiseCrypto.DerivePublicKeyPem(privatePem));
    }

    [Fact]
    public void DerivePublicKey_RejectsInvalidOrWeakKeys()
    {
        Assert.Throws<FormatException>(() => WiseCrypto.DerivePublicKeyPem(""));
        Assert.Throws<FormatException>(() => WiseCrypto.DerivePublicKeyPem("not-a-pem"));
        Assert.Throws<FormatException>(() => WiseCrypto.DerivePublicKeyPem(WiseCrypto.ProductionWebhookPublicKeyPem));

        using var weak = RSA.Create(1024);
        var weakPem = weak.ExportPkcs8PrivateKeyPem();
        Assert.Throws<FormatException>(() => WiseCrypto.DerivePublicKeyPem(weakPem));
    }

    [Fact]
    public void SignScaChallenge_VerifiesWithDerivedPublicKey()
    {
        var (privatePem, publicPem) = WiseCrypto.GenerateRsaKeyPair();
        const string ott = "f47ac10b-58cc-4372-a567-0e02b2c3d479";

        var signatureB64 = WiseCrypto.SignScaChallenge(privatePem, ott);
        using var verifier = RSA.Create();
        verifier.ImportFromPem(publicPem);

        var ok = verifier.VerifyData(
            Encoding.UTF8.GetBytes(ott),
            Convert.FromBase64String(signatureB64),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        Assert.True(ok);
    }

    [Fact]
    public void VerifyWebhookSignature_AcceptsValidAndRejectsTamperedOrMalformed()
    {
        var (privatePem, publicPem) = WiseCrypto.GenerateRsaKeyPair();
        const string rawBody = """{"event_type":"balances#credit","data":{"amount":19.90,"currency":"EUR"}}""";

        using var signer = RSA.Create();
        signer.ImportFromPem(privatePem);
        var sigB64 = Convert.ToBase64String(
            signer.SignData(Encoding.UTF8.GetBytes(rawBody), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        Assert.True(WiseCrypto.VerifyWebhookSignature(rawBody, sigB64, "PROD", publicPem));
        Assert.False(WiseCrypto.VerifyWebhookSignature(rawBody + " ", sigB64, "PROD", publicPem));
        Assert.False(WiseCrypto.VerifyWebhookSignature(rawBody, null, "PROD", publicPem));
        Assert.False(WiseCrypto.VerifyWebhookSignature(rawBody, "not-base64!!!", "PROD", publicPem));
        // Wrong key (official Wise PROD key instead of test key) must fail closed.
        Assert.False(WiseCrypto.VerifyWebhookSignature(rawBody, sigB64, "PROD", overridePublicKeyPem: null));
    }
}
