using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.SepaInstantQr.Data.Entities;

namespace BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation;

/// <summary>
/// A bank-side confirmation observed by a backend. Backends never settle
/// invoices themselves - they hand these to <see cref="SepaMatchingService"/>.
/// </summary>
/// <param name="Reference">Payment reference (E2E id or variable symbol) as seen by the bank.</param>
/// <param name="Amount">Credited amount.</param>
/// <param name="Currency">ISO 4217 code.</param>
/// <param name="RawJson">Raw notification/transaction payload for audit.</param>
/// <param name="DedupKey">Idempotency key of the delivery; null when the transport has exactly-once semantics.</param>
/// <param name="IntegrityFailure">Non-null when the payload failed integrity verification (e.g. NOP dataIntegrityHash) - routes to manual review, never settles.</param>
/// <param name="CreditorIban">Receiving account observed by the authenticated source, never inferred from store settings.</param>
/// <param name="BankOriginVerified">The adapter authenticated the bank channel; false for legacy/unverified reports.</param>
/// <param name="NopIntegrity">Original NOP hash material, verified against the immutable invoice account by matching.</param>
public record ConfirmedPayment(
    string Reference,
    decimal Amount,
    string Currency,
    string? RawJson,
    string? DedupKey,
    string? IntegrityFailure = null,
    string? CreditorIban = null,
    bool BankOriginVerified = false,
    NopPaymentIntegrity? NopIntegrity = null);

public sealed record NopPaymentIntegrity(string AmountRaw, string DataIntegrityHash);

public record ConfirmationTestResult(bool Ok, string? Message);

/// <summary>
/// Raw inbound HTTP delivery handed to an <see cref="IWebhookConfirmationSource"/>.
/// Headers are case-insensitive; RawBody is the exact UTF-8 byte payload used for
/// cryptographic signature verification before JSON parsing.
/// </summary>
public sealed record WebhookDelivery(string RawBody, IReadOnlyDictionary<string, string> Headers);

public enum WebhookHandlingStatus
{
    Ok,
    Unauthorized,
    BadRequest,
    RetryableError,
}

public sealed record WebhookHandlingResult(WebhookHandlingStatus Status, string? Message = null);

/// <summary>
/// Pluggable payment-confirmation backend: manual | fio | revolut | nop-mqtt |
/// nop-rest. Registered backends are discovered dynamically from DI.
/// </summary>
public interface IPaymentConfirmationSource
{
    /// <summary>Stable id persisted in store settings.</summary>
    string Id { get; }

    /// <summary>True when a polling hosted service must drive this backend.</summary>
    bool RequiresPolling { get; }

    /// <summary>Settings-page "Test" button implementation.</summary>
    Task<ConfirmationTestResult> TestAsync(SepaStoreSettings settings, CancellationToken cancellationToken);

    /// <summary>
    /// Optionally acquires the payment reference from the backend (NOP's
    /// generateNewTransactionId). Null -> the local generator is used.
    /// </summary>
    Task<string?> AcquireReferenceAsync(SepaStoreSettings settings, CancellationToken cancellationToken)
        => Task.FromResult<string?>(null);

    /// <summary>
    /// True when the bank behind this backend reports only the remittance text
    /// of an incoming transfer and not its end-to-end id. A QR format that
    /// carries the reference as the end-to-end id then has to repeat it in the
    /// message, or the credit arrives with nothing to match it by.
    /// </summary>
    bool MatchesByRemittanceText => false;
}

/// <summary>
/// Confirmation source polled periodically by <see cref="SepaPollingHostedService"/>
/// whenever a store has at least one pending payment request.
/// </summary>
public interface IPollingConfirmationSource : IPaymentConfirmationSource
{
    /// <summary>Minimum interval between consecutive poll attempts for the same store.</summary>
    TimeSpan PollInterval { get; }

    /// <summary>Polls the provider once for the given store.</summary>
    Task PollStoreAsync(SepaStoreSettings settings, CancellationToken cancellationToken);
}

/// <summary>
/// Confirmation source that accepts real-time push webhooks through
/// <see cref="Controllers.SepaWebhookController"/>.
/// </summary>
public interface IWebhookConfirmationSource : IPaymentConfirmationSource
{
    /// <summary>
    /// True only for backends whose provider sends a signed registration probe
    /// (e.g. Wise X-Test-Notification: true) before the store flips Enabled=true.
    /// </summary>
    bool AllowsInactiveTestProbe => false;

    /// <summary>
    /// Verifies the provider's cryptographic signature and processes an inbound
    /// webhook delivery for the already-resolved store. Must fail closed on any
    /// missing/invalid signature or stale timestamp.
    /// </summary>
    Task<WebhookHandlingResult> HandleWebhookAsync(
        SepaStoreSettings settings,
        WebhookDelivery delivery,
        CancellationToken cancellationToken);
}
