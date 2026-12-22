#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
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

namespace BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Wise;

/// <summary>
/// Wise Business / Platform confirmation backend:
/// - Real-time push via Wise balances#credit webhooks (RSA-SHA256 verified against
///   Wise's official Production or Sandbox public key) triggering an immediate
///   authoritative statement.json lookup for paymentReference + verified IBAN.
/// - 60 s catch-up polling when a store has pending SEPA requests (covers
///   read-only API tokens without webhooks and transient webhook outages).
/// - Automatic EEA/UK SCA challenge-response (x-2fa-approval + RSA-SHA256 X-Signature).
/// </summary>
public class WiseSource : IPollingConfirmationSource, IWebhookConfirmationSource
{
    public const string BackendId = "wise";

    private static readonly TimeSpan InitialLookback = TimeSpan.FromHours(2);
    private static readonly TimeSpan PollOverlap = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan MaxPendingLookback = TimeSpan.FromHours(24);
    private static readonly TimeSpan WebhookLookback = TimeSpan.FromMinutes(15);
    private const int MaxTestProbeBalances = 5;

    private readonly WiseApiClient _client;
    private readonly WiseAccountDirectory _accountDirectory;
    private readonly WiseTransactionProcessor _processor;
    private readonly SepaConfigService _configService;
    private readonly SepaDbContextFactory _dbContextFactory;
    private readonly SepaMatchingService _matchingService;
    private readonly ILogger<WiseSource> _logger;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastSuccessfulPoll = new();

    public WiseSource(
        WiseApiClient client,
        WiseAccountDirectory accountDirectory,
        WiseTransactionProcessor processor,
        SepaConfigService configService,
        SepaDbContextFactory dbContextFactory,
        SepaMatchingService matchingService,
        ILogger<WiseSource> logger)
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
    public TimeSpan PollInterval => TimeSpan.FromSeconds(60);
    public bool AllowsInactiveTestProbe => true;

    /// <summary>Overridable clock for deterministic tests.</summary>
    internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;

    public async Task<ConfirmationTestResult> TestAsync(SepaStoreSettings settings, CancellationToken cancellationToken)
    {
        var credentials = _configService.GetCredentials(settings);
        if (!credentials.HasWiseApiToken)
            return new ConfirmationTestResult(false, "No Wise API token stored - save one first.");

        try
        {
            var context = await _accountDirectory.ResolveProfileContextAsync(
                settings.StoreId, credentials, settings.Iban, forceRefresh: true, cancellationToken);
            if (context is null)
            {
                return credentials.WiseProfileId is > 0
                    ? new ConfirmationTestResult(false, $"Wise profile ID {credentials.WiseProfileId} was not found for this API token.")
                    : new ConfirmationTestResult(false, "Wise API reachable, but no profiles were returned.");
            }

            var supportedCurrencies = SupportedCurrenciesFor(settings.CountryProfile);
            var matchingBalances = context.Balances
                .Where(b => supportedCurrencies.Contains(b.Currency))
                .ToList();

            if (matchingBalances.Count == 0)
            {
                return new ConfirmationTestResult(false,
                    $"Wise {credentials.WiseEnvironment} connected (profile {context.ProfileId} - {context.ProfileName}), but no {string.Join("/", supportedCurrencies)} standard balance was found.");
            }

            var normalizedStoreIban = IbanValidator.IsValid(settings.Iban)
                ? IbanValidator.Normalize(settings.Iban)
                : null;

            // Probe a tiny 1-minute balance statement to verify statement access
            // and EEA/UK SCA RSA key signing before the merchant enables live payments.
            // The receiving IBAN is resolved exactly as a live credit resolves it
            // (ResolveVerifiedIban: the statement's own IBAN wins over account
            // details), so the test cannot pass on an IBAN that settlement would
            // not accept. With several balances of the currency, one of them has
            // to resolve to the store IBAN.
            var now = UtcNow();
            string? resolvedIban = null;
            var ibanConfirmed = false;
            foreach (var probeBalance in matchingBalances.Take(MaxTestProbeBalances))
            {
                string? statementIban = null;
                using (var statement = await _client.GetBalanceStatementAsync(
                           credentials, context.ProfileId, probeBalance.Id, probeBalance.Currency,
                           now - TimeSpan.FromMinutes(1), now, cancellationToken))
                {
                    if (statement.RootElement.TryGetProperty("bankDetails", out var bd)
                        && bd.ValueKind == JsonValueKind.Object
                        && bd.TryGetProperty("iban", out var ibanEl)
                        && ibanEl.ValueKind == JsonValueKind.String)
                    {
                        statementIban = ibanEl.GetString();
                    }
                }

                var balanceIban = WiseAccountDirectory.ResolveVerifiedIban(
                    context, probeBalance.Id, probeBalance.Currency, statementIban, normalizedStoreIban);
                resolvedIban ??= balanceIban;
                if (normalizedStoreIban is null)
                    break; // statement access is all that can be checked without a valid store IBAN

                if (string.Equals(balanceIban, normalizedStoreIban, StringComparison.Ordinal))
                {
                    resolvedIban = balanceIban;
                    ibanConfirmed = true;
                    break;
                }
            }

            if (normalizedStoreIban is not null && !ibanConfirmed)
            {
                return new ConfirmationTestResult(false,
                    $"Wise {credentials.WiseEnvironment} connected (profile {context.ProfileId}, statements OK), but the configured store IBAN {normalizedStoreIban} is not the receiving IBAN Wise reports for its {string.Join("/", supportedCurrencies)} balance{(resolvedIban is null ? "" : $" ({resolvedIban})")}. Automatic settlement would go to manual review.");
            }

            var webhookMode = !string.IsNullOrWhiteSpace(credentials.WiseWebhookId)
                ? "webhook active + 60s catch-up"
                : "60s polling (no webhook)";
            var ibanSummary = normalizedStoreIban ?? resolvedIban ?? context.AccountDetails.FirstOrDefault()?.Iban ?? "?";
            return new ConfirmationTestResult(true,
                $"Wise {credentials.WiseEnvironment} OK - profile {context.ProfileId} ({context.ProfileName}), IBAN {ibanSummary} & statements verified ({webhookMode}).");
        }
        catch (WiseScaRequiredException ex)
        {
            return new ConfirmationTestResult(false, ex.Message);
        }
        catch (HttpRequestException ex)
        {
            var message = ex.StatusCode switch
            {
                HttpStatusCode.Unauthorized =>
                    "Wise rejected the API token (401 Unauthorized). Check the token and environment (SANDBOX vs PROD).",
                HttpStatusCode.Forbidden =>
                    "Wise denied access (403 Forbidden). Check token permissions and EEA/UK SCA RSA public key registration.",
                HttpStatusCode.TooManyRequests =>
                    "Wise rate limit reached (429). Wait a moment and test again.",
                _ => $"Wise API test failed: {ex.Message}",
            };
            return new ConfirmationTestResult(false, message);
        }
        catch (Exception ex)
        {
            return new ConfirmationTestResult(false, $"Wise API test failed: {ex.Message}");
        }
    }

    public async Task PollStoreAsync(SepaStoreSettings settings, CancellationToken cancellationToken)
    {
        var credentials = _configService.GetCredentials(settings);
        if (!credentials.HasWiseApiToken)
            return;

        var context = await _accountDirectory.ResolveProfileContextAsync(
            settings.StoreId, credentials, settings.Iban, forceRefresh: false, cancellationToken);
        if (context is null)
            return;

        var startedAt = UtcNow();
        var fromUtc = _lastSuccessfulPoll.TryGetValue(settings.StoreId, out var last)
            ? last - PollOverlap
            : startedAt - InitialLookback;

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

        var supportedCurrencies = SupportedCurrenciesFor(settings.CountryProfile);
        var balances = context.Balances
            .Where(b => supportedCurrencies.Contains(b.Currency))
            .ToList();

        var processingFailed = false;
        foreach (var balance in balances)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await SyncBalanceWindowAsync(
                    settings, credentials, context, balance.Id, balance.Currency,
                    fromUtc, startedAt, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                processingFailed = true;
                _logger.LogWarning(ex,
                    "Wise statement sync failed for store {StoreId} balance {BalanceId} ({Currency})",
                    settings.StoreId, balance.Id, balance.Currency);
            }
        }

        if (processingFailed)
            throw new InvalidOperationException("Wise statement sync did not complete; retry pending confirmations.");

        _lastSuccessfulPoll[settings.StoreId] = startedAt;
    }

    public async Task<WebhookHandlingResult> HandleWebhookAsync(
        SepaStoreSettings settings,
        WebhookDelivery delivery,
        CancellationToken cancellationToken)
    {
        var credentials = _configService.GetCredentials(settings);
        if (!credentials.HasWiseApiToken)
            return new WebhookHandlingResult(WebhookHandlingStatus.Unauthorized, "Wise API token is not configured.");

        delivery.Headers.TryGetValue("X-Signature-SHA256", out var signatureHeader);
        if (!WiseCrypto.VerifyWebhookSignature(
                delivery.RawBody, signatureHeader, credentials.WiseEnvironment, credentials.WiseWebhookPublicKeyPem))
        {
            _logger.LogWarning("Rejected Wise webhook with invalid RSA-SHA256 signature for store {StoreId}", settings.StoreId);
            return new WebhookHandlingResult(WebhookHandlingStatus.Unauthorized, "Invalid webhook signature.");
        }

        // Wise sends X-Test-Notification: true during subscription creation; only
        // accept it AFTER cryptographic signature verification passes (even if
        // the merchant has not flipped Enabled=true / Backend="wise" yet).
        if (delivery.Headers.TryGetValue("X-Test-Notification", out var isTest)
            && string.Equals(isTest?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return new WebhookHandlingResult(WebhookHandlingStatus.Ok);
        }

        if (!settings.Enabled || !string.Equals(settings.ConfirmationBackend, BackendId, StringComparison.OrdinalIgnoreCase))
            return new WebhookHandlingResult(WebhookHandlingStatus.Unauthorized, "Wise backend is not active for this store.");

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

            var eventType = GetString(payload.RootElement, "event_type");
            if (!string.Equals(eventType, "balances#credit", StringComparison.OrdinalIgnoreCase))
                return new WebhookHandlingResult(WebhookHandlingStatus.Ok);

            if (!payload.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return new WebhookHandlingResult(WebhookHandlingStatus.BadRequest, "Missing event data.");

            var txType = GetString(data, "transaction_type");
            if (!string.IsNullOrWhiteSpace(txType)
                && !string.Equals(txType, "credit", StringComparison.OrdinalIgnoreCase))
            {
                return new WebhookHandlingResult(WebhookHandlingStatus.Ok);
            }

            if (!data.TryGetProperty("resource", out var resource) || resource.ValueKind != JsonValueKind.Object)
                return new WebhookHandlingResult(WebhookHandlingStatus.BadRequest, "Missing resource object.");

            if (!TryGetLong(resource, "profile_id", out var eventProfileId) || eventProfileId <= 0)
                return new WebhookHandlingResult(WebhookHandlingStatus.BadRequest, "Missing resource.profile_id.");

            var currency = (GetString(data, "currency") ?? "").Trim().ToUpperInvariant();
            if (currency.Length != 3)
                return new WebhookHandlingResult(WebhookHandlingStatus.Ok);

            if (!SupportedCurrenciesFor(settings.CountryProfile).Contains(currency))
                return new WebhookHandlingResult(WebhookHandlingStatus.Ok);

            WiseProfileContext? context;
            try
            {
                context = await _accountDirectory.ResolveProfileContextAsync(
                    settings.StoreId, credentials, settings.Iban, forceRefresh: false, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Wise profile resolution failed during webhook for store {StoreId}", settings.StoreId);
                return new WebhookHandlingResult(WebhookHandlingStatus.RetryableError, "Transient Wise API failure.");
            }

            if (context is null)
                return new WebhookHandlingResult(WebhookHandlingStatus.Unauthorized, "Wise profile could not be resolved.");

            // Strict tenant binding: Wise signs all webhooks with one global RSA key
            // per environment, so we bind the webhook's profile_id to the store's own
            // authenticated Wise profile in addition to the 256-bit per-store URL token.
            if (context.ProfileId != eventProfileId)
            {
                _logger.LogWarning(
                    "Rejected Wise webhook profile_id mismatch for store {StoreId}: expected {Expected}, got {Actual}",
                    settings.StoreId, context.ProfileId, eventProfileId);
                return new WebhookHandlingResult(WebhookHandlingStatus.Unauthorized, "Webhook profile does not match store.");
            }

            // Resolve balance_id from data.balance_id, data.resource.id, or matching currency balance.
            long balanceId = 0;
            if (!TryGetLong(data, "balance_id", out balanceId) || balanceId <= 0)
                TryGetLong(resource, "id", out balanceId);

            if (balanceId <= 0 || !context.Balances.Any(b => b.Id == balanceId))
            {
                balanceId = context.Balances
                    .FirstOrDefault(b => string.Equals(b.Currency, currency, StringComparison.OrdinalIgnoreCase))
                    ?.Id ?? 0;
            }

            if (balanceId <= 0)
                return new WebhookHandlingResult(WebhookHandlingStatus.Ok);

            var now = UtcNow();
            var occurredAt = TryGetDateTimeOffset(data, "occurred_at", out var parsedOccurred)
                ? parsedOccurred
                : now;
            var earliestAllowed = now - MaxPendingLookback;
            if (occurredAt < earliestAllowed)
                occurredAt = earliestAllowed;
            if (occurredAt > now)
                occurredAt = now;

            var fromUtc = occurredAt - WebhookLookback;
            if (fromUtc < earliestAllowed)
                fromUtc = earliestAllowed;
            var toUtc = now.AddMinutes(2);

            try
            {
                await SyncBalanceWindowAsync(
                    settings, credentials, context, balanceId, currency,
                    fromUtc, toUtc, cancellationToken);
                return new WebhookHandlingResult(WebhookHandlingStatus.Ok);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Wise webhook statement sync failed for store {StoreId} balance {BalanceId}",
                    settings.StoreId, balanceId);
                return new WebhookHandlingResult(WebhookHandlingStatus.RetryableError, "Transient Wise API failure.");
            }
        }
    }

    private async Task SyncBalanceWindowAsync(
        SepaStoreSettings settings,
        SepaBackendCredentials credentials,
        WiseProfileContext context,
        long balanceId,
        string currency,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken)
    {
        using var statement = await _client.GetBalanceStatementAsync(
            credentials, context.ProfileId, balanceId, currency, fromUtc, toUtc, cancellationToken);

        var processingFailed = false;
        foreach (var credit in _processor.ParseStatement(statement, balanceId, currency))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await ProcessCreditAsync(settings, context, balanceId, credit, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                processingFailed = true;
                _logger.LogWarning(ex,
                    "Wise credit processing failed for store {StoreId}; continuing with the batch",
                    settings.StoreId);
            }
        }

        if (processingFailed)
            throw new InvalidOperationException("Wise credit processing did not complete; retry pending confirmations.");
    }

    private async Task ProcessCreditAsync(
        SepaStoreSettings settings,
        WiseProfileContext context,
        long balanceId,
        WiseCredit credit,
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

        // Unknown reference for this store: ignore without mutating anything.
        if (expectedRequestIban is null)
            return;

        // Receiving IBAN is strictly verified from statement.json bankDetails.iban
        // or Wise's live /account-details API - never inferred from store settings.
        var verifiedCreditorIban = WiseAccountDirectory.ResolveVerifiedIban(
            context, balanceId, credit.Currency, credit.StatementCreditorIban, expectedRequestIban);

        var confirmation = new ConfirmedPayment(
            Reference: credit.Reference,
            Amount: credit.Amount,
            Currency: credit.Currency,
            RawJson: null,
            DedupKey: credit.BankEventId,
            CreditorIban: verifiedCreditorIban,
            BankOriginVerified: true);

        await _matchingService.ProcessAsync(
            settings.StoreId,
            BackendId,
            confirmation,
            settings.AmountTolerance,
            cancellationToken);
    }

    private static HashSet<string> SupportedCurrenciesFor(string? countryProfile)
        => string.Equals(countryProfile, "CZ", StringComparison.OrdinalIgnoreCase)
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "EUR", "CZK" }
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "EUR" };

    private static string? GetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool TryGetLong(JsonElement element, string property, out long value)
    {
        value = 0;
        if (!element.TryGetProperty(property, out var prop))
            return false;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out value))
            return true;
        if (prop.ValueKind == JsonValueKind.String
            && long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return true;
        return false;
    }

    private static bool TryGetDateTimeOffset(JsonElement element, string property, out DateTimeOffset value)
    {
        value = default;
        var raw = GetString(element, property);
        return !string.IsNullOrWhiteSpace(raw)
            && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value);
    }
}
