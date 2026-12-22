#nullable enable
using System;
using System.ComponentModel.DataAnnotations;

namespace BTCPayServer.Plugins.SepaInstantQr.Models;

/// <summary>Settings snapshot returned by the Greenfield API. Secrets never leave the server - only *Set flags and the parsed identity.</summary>
public class SepaSettingsData
{
    /// <summary>Automatic reports require verified bank origin and observed receiving account.</summary>
    public int ConfirmationContractVersion { get; set; } = 2;

    public bool Configured { get; set; }
    public bool Enabled { get; set; }
    public string CountryProfile { get; set; } = "SK";
    public string Iban { get; set; } = string.Empty;
    public string Beneficiary { get; set; } = string.Empty;
    public string? Bic { get; set; }
    public string? Message { get; set; }
    public string ConfirmationBackend { get; set; } = "manual";
    public string[] SupportedBackends { get; set; } = ["manual", "fio", "revolut", "wise", "nop-mqtt", "nop-rest"];
    public string SkQrVariant { get; set; } = "payme";
    public decimal AmountTolerance { get; set; }
    public string NopEnvironment { get; set; } = "INT";
    public bool NopCertSet { get; set; }
    public bool FioTokenSet { get; set; }
    public string RevolutEnvironment { get; set; } = "PROD";
    public bool RevolutApiKeySet { get; set; }
    public bool RevolutSigningKeySet { get; set; }
    public string? RevolutPublicKeyPem { get; set; }
    public bool RevolutWebhookRegistered { get; set; }
    public string? RevolutWebhookPath { get; set; }
    public string? RevolutWebhookUrl { get; set; }
    public string WiseEnvironment { get; set; } = "PROD";
    public bool WiseApiTokenSet { get; set; }
    public long? WiseProfileId { get; set; }
    public bool WiseScaKeySet { get; set; }
    public string? WiseScaPublicKeyPem { get; set; }
    public bool WiseWebhookRegistered { get; set; }
    public string? WiseWebhookPath { get; set; }
    public string? WiseWebhookUrl { get; set; }
    public bool CheckoutConfirmEnabled { get; set; }
    public string? NopVatsk { get; set; }
    public string? NopPokladnica { get; set; }
}

public class SepaUpdateSettingsRequest
{
    public bool Enabled { get; set; }

    [Required]
    [RegularExpression("SK|CZ|EU", ErrorMessage = "Country profile must be SK, CZ or EU.")]
    public string CountryProfile { get; set; } = "SK";

    [Required]
    [MaxLength(42)]
    public string Iban { get; set; } = string.Empty;

    [Required]
    [MaxLength(70)]
    public string Beneficiary { get; set; } = string.Empty;

    [MaxLength(11)]
    public string? Bic { get; set; }

    [MaxLength(60)]
    public string? Message { get; set; }

    [Required]
    [RegularExpression("manual|fio|revolut|wise|nop-mqtt|nop-rest", ErrorMessage = "Unknown confirmation backend.")]
    public string ConfirmationBackend { get; set; } = "manual";

    [Required]
    [RegularExpression("payme|bysquare", ErrorMessage = "Unknown SK QR variant.")]
    public string SkQrVariant { get; set; } = "payme";

    [Range(typeof(decimal), "0", "10")]
    public decimal AmountTolerance { get; set; }

    /// <summary>Merchant "Mark as paid" button in the checkout - POS only, default off.</summary>
    public bool CheckoutConfirmEnabled { get; set; }

    /// <summary>Optional - omitting it keeps the currently stored NOP environment.</summary>
    [RegularExpression("INT|PROD")]
    public string? NopEnvironment { get; set; }

    /// <summary>Optional - omitting it keeps the currently stored Revolut environment.</summary>
    [RegularExpression("SANDBOX|PROD")]
    public string? RevolutEnvironment { get; set; }

    /// <summary>Optional - omitting it keeps the currently stored Wise environment.</summary>
    [RegularExpression("SANDBOX|PROD")]
    public string? WiseEnvironment { get; set; }
}

/// <summary>Certificate upload: either PfxBase64 (+PfxPassword) or the CertPem/KeyPem pair.</summary>
public class SepaUploadCertificateRequest
{
    public string? PfxBase64 { get; set; }
    public string? PfxPassword { get; set; }
    public string? CertPem { get; set; }
    public string? KeyPem { get; set; }

    /// <summary>Optional - omitting it keeps the currently stored NOP environment.</summary>
    [RegularExpression("INT|PROD")]
    public string? NopEnvironment { get; set; }
}

/// <summary>Write-only Fio token upload. Fio tokens are exactly 64
/// characters (API Bankovnictví v1.9) - the service trims before the
/// length check, so surrounding whitespace is tolerated.</summary>
public class SepaFioTokenRequest
{
    [Required]
    [MaxLength(128)]
    public string Token { get; set; } = string.Empty;
}

/// <summary>Write-only Revolut Business credentials (API key + optional Ed25519 private key).</summary>
public class SepaRevolutCredentialsRequest
{
    [MaxLength(512)]
    public string? ApiKey { get; set; }

    [RegularExpression("SANDBOX|PROD")]
    public string? Environment { get; set; }

    [MaxLength(8192)]
    public string? SigningPrivateKeyPem { get; set; }
}

public class SepaRevolutWebhookRegisterRequest
{
    /// <summary>
    /// Optional cross-check. The webhook is always registered for the server's
    /// own Base URL; a value that names another address is refused.
    /// </summary>
    [MaxLength(256)]
    public string? PublicBaseUrl { get; set; }
}

public class SepaRevolutWebhookSecretRequest
{
    [Required]
    [MaxLength(256)]
    public string SigningSecret { get; set; } = string.Empty;

    /// <summary>
    /// Optional: the webhook URL that was registered at Revolut for this
    /// secret (as read from <c>revolutWebhookUrl</c>). It is recorded as the
    /// store's webhook URL; a URL that is not this store's on an approved
    /// address of the server is refused.
    /// </summary>
    [MaxLength(512)]
    public string? WebhookUrl { get; set; }
}

/// <summary>Write-only Wise credentials (API token, optional explicit profile ID, optional RSA-2048 SCA private key).</summary>
public class SepaWiseCredentialsRequest
{
    [MaxLength(512)]
    public string? ApiToken { get; set; }

    [RegularExpression("SANDBOX|PROD")]
    public string? Environment { get; set; }

    [Range(1, long.MaxValue)]
    public long? ProfileId { get; set; }

    public bool ClearProfileId { get; set; }

    [MaxLength(16384)]
    public string? ScaPrivateKeyPem { get; set; }
}

public class SepaWiseWebhookRegisterRequest
{
    /// <summary>
    /// Optional cross-check. The webhook is always registered for the server's
    /// own Base URL; a value that names another address is refused.
    /// </summary>
    [MaxLength(256)]
    public string? PublicBaseUrl { get; set; }
}

/// <summary>
/// Bank-origin and account-bound external confirmation (satflux b-mail).
/// Legacy reports lacking these proofs remain review-only; explicit merchant
/// confirmation is available through the separate manual endpoint.
/// </summary>
public class SepaReportPaymentRequest
{
    [Required]
    [MaxLength(35)]
    [RegularExpression("[A-Za-z0-9_-]+")]
    public string Reference { get; set; } = string.Empty;

    [Range(typeof(decimal), "0.01", "79228162514264337593543950335")]
    public decimal Amount { get; set; }

    [Required]
    [MaxLength(8)]
    public string Currency { get; set; } = string.Empty;

    /// <summary>Optional idempotency key of the delivery (e.g. inbound mail id).</summary>
    [MaxLength(120)]
    public string? DedupKey { get; set; }

    /// <summary>Receiving IBAN parsed from authenticated bank evidence; never inferred from configuration.</summary>
    [MaxLength(42)]
    public string? CreditorIban { get; set; }

    /// <summary>The authenticated store-scoped caller verified the bank origin of this report.</summary>
    public bool BankOriginVerified { get; set; }
}

public class SepaPaymentRequestData
{
    public string Reference { get; set; } = string.Empty;
    public string InvoiceId { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public decimal AmountDue { get; set; }
    public string Currency { get; set; } = "EUR";
    public DateTimeOffset CreatedAt { get; set; }
    public string? ReviewReason { get; set; }
}

public class SepaTestResultData
{
    public bool Ok { get; set; }
    public string? Message { get; set; }
}

/// <summary>
/// Public NOP diagnostics ("Kde je moja platba") for one payment request.
/// status: found | not_found | invalid_id | unavailable. Never proof of
/// settlement - NOP exposes no creditor account here.
/// </summary>
public class SepaNopHistoryData
{
    public string Reference { get; set; } = string.Empty;
    public string Status { get; set; } = "unavailable";
    public string Environment { get; set; } = "PROD";
    public string? Message { get; set; }
    public string? TransactionId { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? IndexedAt { get; set; }
    public DateTimeOffset? MatchedAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public DateTimeOffset? ReceivedAt { get; set; }
    public string? OrganizationName { get; set; }
    public string? NopStatus { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public string? Raw { get; set; }

    public static SepaNopHistoryData From(
        string reference, string? environment, Services.Confirmation.Nop.NopPublicLookupResult result)
    {
        var data = new SepaNopHistoryData
        {
            Reference = reference,
            Environment = Services.Confirmation.Nop.NopPublicClient.BaseUrlFor(environment)
                          == Services.Confirmation.Nop.NopPublicClient.ProdBaseUrl ? "PROD" : "INT",
            Status = result.Status switch
            {
                Services.Confirmation.Nop.NopPublicLookupStatus.Found => "found",
                Services.Confirmation.Nop.NopPublicLookupStatus.NotFound => "not_found",
                Services.Confirmation.Nop.NopPublicLookupStatus.InvalidId => "invalid_id",
                _ => "unavailable",
            },
            Message = result.Message,
        };
        if (result.History is { } h)
        {
            data.TransactionId = h.TransactionId;
            data.CreatedAt = h.CreatedAt;
            data.IndexedAt = h.IndexedAt;
            data.MatchedAt = h.MatchedAt;
            data.PublishedAt = h.PublishedAt;
            data.ReceivedAt = h.ReceivedAt;
            data.OrganizationName = h.OrganizationName;
            data.NopStatus = h.Status;
            data.Amount = h.Amount;
            data.Currency = h.Currency;
            data.Raw = h.RawJson;
        }
        return data;
    }
}
