#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.SepaInstantQr.Data;
using BTCPayServer.Plugins.SepaInstantQr.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Revolut;

/// <summary>
/// Revolut Business confirmation backend:
/// - Real-time push via Webhook v2 (TransactionCreated / TransactionStateChanged)
/// - 60 s catch-up polling when a store has pending SEPA requests (covers
///   read-only API keys without webhooks and transient webhook outages)
/// - Live account_id -> bank-details IBAN binding before settlement.
/// </summary>
public class RevolutSource : IPollingConfirmationSource, IWebhookConfirmationSource
{
    public const string BackendId = "revolut";

    private static readonly TimeSpan InitialLookback = TimeSpan.FromHours(2);
    private static readonly TimeSpan PollOverlap = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan MaxPendingLookback = TimeSpan.FromHours(24);
    private static readonly HashSet<string> SupportedWebhookEvents = new(StringComparer.Ordinal)
    {
        "TransactionCreated",
        "TransactionStateChanged",
    };

    private readonly RevolutApiClient _client;
    private readonly RevolutAccountDirectory _accountDirectory;
    private readonly RevolutTransactionProcessor _processor;
    private readonly SepaConfigService _configService;
    private readonly SepaDbContextFactory _dbContextFactory;
    private readonly SepaMatchingService _matchingService;
    private readonly ILogger<RevolutSource> _logger;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastSuccessfulPoll = new();

    public RevolutSource(
        RevolutApiClient client,
        RevolutAccountDirectory accountDirectory,
        RevolutTransactionProcessor processor,
        SepaConfigService configService,
        SepaDbContextFactory dbContextFactory,
        SepaMatchingService matchingService,
        ILogger<RevolutSource> logger)
    {
        _client = client;
        _accountDirectory = accountDirectory;
        _processor = processor;
        _configService = configService;
        _dbContextFactory = dbContextFactory;
        _matchingService = matchingService;
        _logger = logger;
    }

    public string Id => BackendId;
    public bool RequiresPolling => true;
    public bool MatchesByRemittanceText => true;
    public TimeSpan PollInterval => TimeSpan.FromSeconds(60);

    /// <summary>Overridable clock for deterministic webhook timestamp tests.</summary>
    internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;

    public async Task<ConfirmationTestResult> TestAsync(SepaStoreSettings settings, CancellationToken cancellationToken)
    {
        var credentials = _configService.GetCredentials(settings);
        if (!credentials.HasRevolutApiKey)
            return new ConfirmationTestResult(false, "No Revolut API key stored - save one first.");

        try
        {
            var accounts = await _client.GetAccountsAsync(credentials, cancellationToken);
            if (accounts.Count == 0)
                return new ConfirmationTestResult(false, "Revolut API reachable, but no accounts were returned.");

            var normalizedStoreIban = IbanValidator.IsValid(settings.Iban)
                ? IbanValidator.Normalize(settings.Iban)
                : null;
            var matchedIban = false;
            var observedIbans = new List<string>();

            foreach (var account in accounts.Where(a => a.State is "" or "active"))
            {
                var ibans = await _client.GetAccountIbansAsync(credentials, account.Id, cancellationToken);
                observedIbans.AddRange(ibans);
                if (normalizedStoreIban is not null && ibans.Contains(normalizedStoreIban, StringComparer.Ordinal))
                    matchedIban = true;
            }

            var webhookMode = credentials.HasRevolutWebhookSecret ? "webhook set up (delivery is not tested here) + 60s catch-up" : "60s polling (no webhook)";
            if (normalizedStoreIban is not null && !matchedIban)
            {
                return new ConfirmationTestResult(false,
                    $"Revolut {credentials.RevolutEnvironment} connected ({accounts.Count} accounts), but the configured store IBAN {normalizedStoreIban} was not found among Revolut bank details. Automatic settlement would go to manual review.");
            }

            var ibanSummary = normalizedStoreIban ?? observedIbans.FirstOrDefault() ?? "?";
            return new ConfirmationTestResult(true,
                $"Revolut {credentials.RevolutEnvironment} OK - IBAN {ibanSummary} verified ({accounts.Count} accounts, {webhookMode}).");
        }
        catch (HttpRequestException ex)
        {
            var message = ex.StatusCode switch
            {
                HttpStatusCode.Unauthorized =>
                    "Revolut rejected the API key (401 Unauthorized). Check the API key, environment (SANDBOX vs PROD), and whether Ed25519 request signing is required.",
                HttpStatusCode.Forbidden =>
                    "Revolut denied access (403 Forbidden). Verify READ permissions on accounts/transactions and Ed25519 signing key registration.",
                HttpStatusCode.TooManyRequests =>
                    "Revolut rate limit reached (429). Wait a moment and test again.",
                _ => $"Revolut API test failed: {ex.Message}",
            };
            return new ConfirmationTestResult(false, message);
        }
        catch (Exception ex)
        {
            return new ConfirmationTestResult(false, $"Revolut API test failed: {ex.Message}");
        }
    }

    public async Task PollStoreAsync(SepaStoreSettings settings, CancellationToken cancellationToken)
    {
        var credentials = _configService.GetCredentials(settings);
        if (!credentials.HasRevolutApiKey)
            return;

        var startedAt = UtcNow();
        var fromUtc = _lastSuccessfulPoll.TryGetValue(settings.StoreId, out var last)
            ? last - PollOverlap
            : startedAt - InitialLookback;

        // Revolut filters GET /transactions?from= by created_at; ensure pending
        // transfers delayed past PollOverlap remain in range (capped at 24 h).
        DateTimeOffset? oldestPending = null;
        try
        {
            await using var ctx = _dbContextFactory.CreateContext();
            oldestPending = await ctx.SepaPaymentRequests
                .AsNoTracking()
                .Where(r => r.StoreId == settings.StoreId && r.State == SepaPaymentRequestState.Pending)
                .OrderBy(r => r.CreatedAt)
                .Select(r => (DateTimeOffset?)r.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == "42P01")
        {
            // Table not ready - fall back to overlap window.
        }

        if (oldestPending is not null)
        {
            var pendingFrom = oldestPending.Value - TimeSpan.FromMinutes(5);
            var earliestAllowed = startedAt - MaxPendingLookback;
            if (pendingFrom < earliestAllowed)
                pendingFrom = earliestAllowed;
            if (pendingFrom < fromUtc)
                fromUtc = pendingFrom;
        }

        // Omit type filter so both "topup" (incoming SEPA/SWIFT bank transfers)
        // and "transfer" (Revolut-to-Revolut incoming credits) are retrieved;
        // RevolutTransactionProcessor enforces the strict type allowlist.
        using var document = await _client.GetTransactionsAsync(
            credentials, fromUtc, type: null, count: 100, cancellationToken);

        var processingFailed = false;
        foreach (var credit in _processor.ParseTransactions(document))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await ProcessCreditAsync(settings, credentials, credit, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                processingFailed = true;
                _logger.LogWarning(ex,
                    "Revolut transaction processing failed for store {StoreId}; continuing with the batch",
                    settings.StoreId);
            }
        }

        if (processingFailed)
            throw new InvalidOperationException("Revolut transaction processing did not complete; retry pending confirmations.");

        _lastSuccessfulPoll[settings.StoreId] = startedAt;
    }

    public async Task<WebhookHandlingResult> HandleWebhookAsync(
        SepaStoreSettings settings,
        WebhookDelivery delivery,
        CancellationToken cancellationToken)
    {
        if (!settings.Enabled || !string.Equals(settings.ConfirmationBackend, BackendId, StringComparison.OrdinalIgnoreCase))
            return new WebhookHandlingResult(WebhookHandlingStatus.Unauthorized, "Revolut backend is not active for this store.");

        var credentials = _configService.GetCredentials(settings);
        if (!credentials.HasRevolutWebhookSecret)
            return new WebhookHandlingResult(WebhookHandlingStatus.Unauthorized, "Webhook signing secret is not configured.");

        delivery.Headers.TryGetValue("Revolut-Request-Timestamp", out var timestamp);
        delivery.Headers.TryGetValue("Revolut-Signature", out var signature);

        if (!RevolutCrypto.VerifyWebhookSignature(
                delivery.RawBody, timestamp, signature, credentials.RevolutWebhookSigningSecret!, UtcNow()))
        {
            _logger.LogWarning("Rejected Revolut webhook with invalid signature or timestamp for store {StoreId}", settings.StoreId);
            return new WebhookHandlingResult(WebhookHandlingStatus.Unauthorized, "Invalid webhook signature.");
        }

        JsonDocument payload;
        try
        {
            payload = JsonDocument.Parse(delivery.RawBody);
        }
        catch (JsonException)
        {
            return new WebhookHandlingResult(WebhookHandlingStatus.BadRequest, "Malformed JSON payload.");
        }

        using (payload)
        {
            if (payload.RootElement.ValueKind != JsonValueKind.Object)
                return new WebhookHandlingResult(WebhookHandlingStatus.BadRequest, "Expected JSON object.");

            var eventType = payload.RootElement.TryGetProperty("event", out var ev) && ev.ValueKind == JsonValueKind.String
                ? ev.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(eventType) || !SupportedWebhookEvents.Contains(eventType!))
                return new WebhookHandlingResult(WebhookHandlingStatus.Ok);

            if (!payload.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return new WebhookHandlingResult(WebhookHandlingStatus.BadRequest, "Missing event data.");

            // TransactionCreated carries data.state; TransactionStateChanged carries data.new_state.
            var state = data.TryGetProperty("new_state", out var newSt) && newSt.ValueKind == JsonValueKind.String
                ? newSt.GetString()
                : data.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String
                    ? st.GetString()
                    : null;
            if (!string.Equals(state, "completed", StringComparison.OrdinalIgnoreCase))
                return new WebhookHandlingResult(WebhookHandlingStatus.Ok);

            var transactionId = data.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                ? idProp.GetString()
                : null;

            RevolutCredit? credit;
            if (!string.IsNullOrWhiteSpace(transactionId) && credentials.HasRevolutApiKey)
            {
                // Fetch the authoritative transaction from Revolut API so lightweight
                // webhook payloads still carry full legs/reference and live state.
                try
                {
                    using var fetched = await _client.GetTransactionAsync(credentials, transactionId!, cancellationToken);
                    credit = fetched is null ? null : _processor.ParseTransaction(fetched.RootElement);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Revolut authoritative transaction fetch failed during webhook for store {StoreId}",
                        settings.StoreId);
                    return new WebhookHandlingResult(WebhookHandlingStatus.RetryableError, "Transient Revolut API failure.");
                }
            }
            else
            {
                credit = _processor.ParseTransaction(data);
            }

            if (credit is null)
                return new WebhookHandlingResult(WebhookHandlingStatus.Ok);

            try
            {
                await ProcessCreditAsync(settings, credentials, credit, cancellationToken);
                return new WebhookHandlingResult(WebhookHandlingStatus.Ok);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Revolut webhook confirmation failed for store {StoreId}",
                    settings.StoreId);
                return new WebhookHandlingResult(WebhookHandlingStatus.RetryableError, "Confirmation processing failed.");
            }
        }
    }

    private async Task ProcessCreditAsync(
        SepaStoreSettings settings,
        SepaBackendCredentials credentials,
        RevolutCredit credit,
        CancellationToken cancellationToken)
    {
        string? expectedRequestIban;
        await using (var ctx = _dbContextFactory.CreateContext())
        {
            expectedRequestIban = await ctx.SepaPaymentRequests
                .AsNoTracking()
                .Where(r => r.Reference == credit.Reference && r.StoreId == settings.StoreId)
                .Select(r => r.Iban)
                .FirstOrDefaultAsync(cancellationToken);
        }

        // Unknown reference for this store: do not hit bank-details or mutate anything.
        if (expectedRequestIban is null)
            return;

        // Receiving IBAN is strictly verified via Revolut's live bank-details API
        // for the exact account_id credited in this transaction - never inferred.
        var verifiedCreditorIban = credentials.HasRevolutApiKey
            ? await _accountDirectory.ResolveCreditorIbanAsync(
                settings.StoreId, credentials, credit.AccountId, expectedRequestIban, cancellationToken)
            : null;

        await _matchingService.ProcessAsync(
            settings.StoreId,
            BackendId,
            credit.ToConfirmedPayment(verifiedCreditorIban),
            settings.AmountTolerance,
            cancellationToken);
    }
}
