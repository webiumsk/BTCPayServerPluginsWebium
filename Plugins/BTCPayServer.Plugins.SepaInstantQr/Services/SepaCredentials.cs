#nullable enable
using System.Text.Json;
using BTCPayServer.Plugins.SepaInstantQr.Data.Entities;

namespace BTCPayServer.Plugins.SepaInstantQr.Services;

/// <summary>
/// Backend credentials stored as a data-protected JSON blob in
/// <see cref="SepaStoreSettings.EncryptedCredentialsJson"/>. Never logged;
/// views only ever see *_set booleans.
/// </summary>
public record SepaBackendCredentials
{
    // ── NOP (Slovak instant-payment notifications, eKasa certificate) ──
    /// <summary>PEM certificate (with the private key in NopPrivateKeyPem).</summary>
    public string? NopCertificatePem { get; init; }

    public string? NopPrivateKeyPem { get; init; }

    /// <summary>PKCS#12 bundle (base64) - alternative to the PEM pair.</summary>
    public string? NopPfxBase64 { get; init; }

    public string? NopPfxPassword { get; init; }

    /// <summary>"INT" | "PROD".</summary>
    public string NopEnvironment { get; init; } = "INT";

    // ── Fio banka (token API, read-only scope recommended) ──
    /// <summary>64-char API token generated in Fio internetbanking. The
    /// polling cursor ("zarážka") is per token, so it must be dedicated to
    /// this plugin.</summary>
    public string? FioToken { get; init; }

    // ── Revolut Business API (API key + optional Ed25519 signing + webhook v2) ──
    /// <summary>"SANDBOX" | "PROD".</summary>
    public string RevolutEnvironment { get; init; } = "PROD";

    /// <summary>API key issued in Revolut Developer API Console.</summary>
    public string? RevolutApiKey { get; init; }

    /// <summary>Optional PKCS#8 PEM Ed25519 private key for Revolut-Api-Signature.</summary>
    public string? RevolutSigningPrivateKeyPem { get; init; }

    /// <summary>Webhook v2 HMAC-SHA256 signing secret (never returned to callers).</summary>
    public string? RevolutWebhookSigningSecret { get; init; }

    /// <summary>Revolut-assigned webhook subscription id when auto-registered.</summary>
    public string? RevolutWebhookId { get; init; }

    /// <summary>Per-store random URL token (hashed in SepaStoreWebhooks for inbound lookup).</summary>
    public string? RevolutWebhookToken { get; init; }

    /// <summary>
    /// The URL sent to Revolut at registration, or the one on display when a
    /// manual signing secret was pasted. Read back only while a webhook is set
    /// up and the URL still carries the current token.
    /// </summary>
    public string? RevolutWebhookUrl { get; init; }

    // ── Wise Business / Platform API (Bearer token + optional RSA-2048 SCA + balances#credit webhook) ──
    /// <summary>"SANDBOX" | "PROD".</summary>
    public string WiseEnvironment { get; init; } = "PROD";

    /// <summary>Wise personal/business API token (read-only for polling, full-access for auto-webhook).</summary>
    public string? WiseApiToken { get; init; }

    /// <summary>Optional explicit Wise profile ID (auto-discovered when omitted).</summary>
    public long? WiseProfileId { get; init; }

    /// <summary>Optional PKCS#8 PEM RSA-2048 private key for EEA/UK PSD2 SCA x-2fa-approval signing.</summary>
    public string? WiseScaPrivateKeyPem { get; init; }

    /// <summary>Wise-assigned webhook subscription id when auto-registered.</summary>
    public string? WiseWebhookId { get; init; }

    /// <summary>Per-store random URL token (hashed in SepaStoreWebhooks for inbound lookup).</summary>
    public string? WiseWebhookToken { get; init; }

    /// <summary>
    /// The URL sent to Wise when the subscription in <see cref="WiseWebhookId"/>
    /// was registered. Read back only while that subscription and its token are current.
    /// </summary>
    public string? WiseWebhookUrl { get; init; }

    /// <summary>
    /// Wise subscriptions a webhook replacement still has to withdraw, each as
    /// "profileId:subscriptionId". Written before the new subscription is
    /// created and cleared once the withdrawal was attempted, so a replacement
    /// that stops half-way does not take the only record of the replaced
    /// subscription with it - the next registration works the list off.
    /// </summary>
    public string[]? WiseRetiringWebhooks { get; init; }

    /// <summary>Optional custom webhook verification public key PEM (defaults to Wise official PROD/SANDBOX key).</summary>
    public string? WiseWebhookPublicKeyPem { get; init; }

    public bool HasFioToken => !string.IsNullOrWhiteSpace(FioToken);

    public bool HasNopCertificate =>
        (!string.IsNullOrEmpty(NopCertificatePem) && !string.IsNullOrEmpty(NopPrivateKeyPem))
        || !string.IsNullOrEmpty(NopPfxBase64);

    public bool HasRevolutApiKey => !string.IsNullOrWhiteSpace(RevolutApiKey);

    public bool HasRevolutSigningKey => !string.IsNullOrWhiteSpace(RevolutSigningPrivateKeyPem);

    public bool HasRevolutWebhookSecret => !string.IsNullOrWhiteSpace(RevolutWebhookSigningSecret);

    public bool HasWiseApiToken => !string.IsNullOrWhiteSpace(WiseApiToken);

    public bool HasWiseScaKey => !string.IsNullOrWhiteSpace(WiseScaPrivateKeyPem);

    public static SepaBackendCredentials FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return new SepaBackendCredentials();

        try
        {
            return JsonSerializer.Deserialize<SepaBackendCredentials>(json) ?? new SepaBackendCredentials();
        }
        catch (JsonException)
        {
            return new SepaBackendCredentials();
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this);
}
