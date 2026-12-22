#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.SepaInstantQr.Data.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Fio;

/// <summary>
/// Fio banka confirmation backend: token-based (no certificates), driven by
/// <see cref="SepaPollingHostedService"/>. Payment references stay locally
/// generated - the payer's bank carries them as the SEPA end-to-end id
/// (PayMe PI / bysquare ORI) or the variable symbol (CZ), and Fio exposes
/// them back via column27/column5.
/// </summary>
public class FioSource : IPollingConfirmationSource
{
    public const string BackendId = "fio";

    private readonly FioApiClient _client;
    private readonly SepaConfigService _configService;
    private readonly FioTransactionProcessor? _processor;
    private readonly SepaMatchingService? _matchingService;
    private readonly ILogger<FioSource> _logger;

    public FioSource(
        FioApiClient client,
        SepaConfigService configService,
        FioTransactionProcessor processor,
        SepaMatchingService matchingService,
        ILogger<FioSource> logger)
    {
        _client = client;
        _configService = configService;
        _processor = processor;
        _matchingService = matchingService;
        _logger = logger;
    }

    internal FioSource(FioApiClient client, SepaConfigService configService)
    {
        _client = client;
        _configService = configService;
        _logger = NullLogger<FioSource>.Instance;
    }

    public string Id => BackendId;

    /// <summary>Test-call cap; internal so tests do not have to wait 20 s.</summary>
    internal TimeSpan TestTimeout { get; set; } = TimeSpan.FromSeconds(20);

    public bool RequiresPolling => true;

    // 35 s: Fio bank minimum is 30 s per token (+ margin).
    public TimeSpan PollInterval => TimeSpan.FromSeconds(35);

    /// <summary>
    /// Fio: the cursor ("zarážka") lives server-side per token and advances
    /// automatically on every non-empty fetch, so there is no local checkpoint
    /// to keep. On processing failure the cursor is rewound via set-last-id.
    /// </summary>
    public async Task PollStoreAsync(SepaStoreSettings settings, CancellationToken cancellationToken)
    {
        if (_processor is null || _matchingService is null)
            throw new InvalidOperationException("FioSource polling dependencies were not configured.");

        var credentials = _configService.GetCredentials(settings);
        if (!credentials.HasFioToken)
            return;

        using var document = await _client.GetLastTransactionsAsync(credentials.FioToken!, cancellationToken);
        if (document is null)
            return; // 30 s rate limit - next tick catches up

        var previousCursor = FioTransactionProcessor.GetPreviousCursor(document);
        long? lastProcessedId = null;
        foreach (var movement in _processor.Parse(document))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await _matchingService.ProcessAsync(
                    settings.StoreId, BackendId, movement.Payment, settings.AmountTolerance, cancellationToken);
                lastProcessedId = movement.MovementId;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var rewindTo = lastProcessedId ?? previousCursor;
                _logger.LogWarning(ex,
                    "Fio movement {MovementId} failed for store {StoreId}; rewinding cursor to {RewindTo}",
                    movement.MovementId, settings.StoreId, rewindTo);
                if (rewindTo is not null)
                {
                    try
                    {
                        await _client.SetLastIdAsync(credentials.FioToken!, rewindTo.Value, cancellationToken);
                    }
                    catch (Exception rewindEx)
                    {
                        _logger.LogError(rewindEx,
                            "Fio cursor rewind failed for store {StoreId} - movements after {RewindTo} may be lost",
                            settings.StoreId, rewindTo);
                    }
                }
                return;
            }
        }
    }

    public async Task<ConfirmationTestResult> TestAsync(SepaStoreSettings settings, CancellationToken cancellationToken)
    {
        var credentials = _configService.GetCredentials(settings);
        if (!credentials.HasFioToken)
            return new ConfirmationTestResult(false, "No Fio API token stored - save one first.");

        // Fio deliberately delays the response ~30 s before rejecting an
        // invalid/inactive token (measured; documented as 500 = "nonexistent
        // or inactive token"). Cap the wait below upstream proxy timeouts and
        // translate the outcome, because the most common cause is completely
        // benign: a fresh token only becomes active ~5 minutes after its
        // authorization in internetbanking.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TestTimeout);
        try
        {
            using var document = await _client.GetTodayTransactionsAsync(credentials.FioToken!, timeout.Token);
            var info = document.RootElement.GetProperty("accountStatement").GetProperty("info");
            var iban = info.TryGetProperty("iban", out var ibanValue) ? ibanValue.GetString() : null;
            var currency = info.TryGetProperty("currency", out var currencyValue) ? currencyValue.GetString() : null;
            return new ConfirmationTestResult(true,
                $"Fio API OK - account {iban ?? "?"} ({currency ?? "?"}).");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return new ConfirmationTestResult(false,
                "Fio did not answer in time - this is how Fio reports an invalid or not-yet-active token. "
                + "A freshly generated token becomes active about 5 minutes after its authorization; "
                + "wait a few minutes and test again. Also check the token validity and scope in internetbanking.");
        }
        catch (System.Net.Http.HttpRequestException ex)
        {
            var message = ex.StatusCode switch
            {
                System.Net.HttpStatusCode.InternalServerError =>
                    "Fio rejected the token (nonexistent or inactive). A fresh token becomes active ~5 minutes "
                    + "after authorization - wait and retry; otherwise re-check the token in internetbanking.",
                System.Net.HttpStatusCode.Conflict =>
                    "Fio rate limit: one request per token per 30 seconds - wait half a minute and test again.",
                System.Net.HttpStatusCode.UnprocessableEntity =>
                    "Fio refused the request (data older than 90 days need an unlock in internetbanking).",
                _ => $"Fio API test failed: {ex.Message}",
            };
            return new ConfirmationTestResult(false, message);
        }
        catch (Exception ex)
        {
            return new ConfirmationTestResult(false, $"Fio API test failed: {ex.Message}");
        }
    }
}
