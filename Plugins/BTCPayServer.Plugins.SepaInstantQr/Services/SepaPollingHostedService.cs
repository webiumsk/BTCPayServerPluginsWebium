#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.SepaInstantQr.Data;
using BTCPayServer.Plugins.SepaInstantQr.Data.Entities;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Fio;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.SepaInstantQr.Services;

/// <summary>
/// Generic polling loop driving every registered <see cref="IPollingConfirmationSource"/>
/// (NOP REST, Fio banka, Revolut catch-up, and future polled bank backends).
/// Polls only stores that have at least one PENDING payment request - idle stores
/// cost nothing, and each backend's own PollInterval is respected independently.
/// Every backend runs in its own loop, stores of one backend one after another.
/// </summary>
public class SepaPollingHostedService : BackgroundService
{
    /// <summary>How often each backend loop looks for due stores (shortened in tests).</summary>
    internal TimeSpan MasterTickInterval { get; init; } = TimeSpan.FromSeconds(10);

    private readonly SepaDbContextFactory _dbContextFactory;
    private readonly Dictionary<string, IPollingConfirmationSource> _pollingSources;
    private readonly ILogger<SepaPollingHostedService> _logger;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastAttempt = new();

    public SepaPollingHostedService(
        SepaDbContextFactory dbContextFactory,
        IEnumerable<IPollingConfirmationSource> pollingSources,
        ILogger<SepaPollingHostedService> logger)
    {
        _dbContextFactory = dbContextFactory;
        _pollingSources = pollingSources.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        _logger = logger;
    }

    /// <summary>
    /// One loop per backend. A provider that answers slowly (or not at all)
    /// holds up only the stores of its own backend: Fio and NOP stores keep
    /// their cadence while Wise or Revolut is having an outage.
    /// </summary>
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => Task.WhenAll(_pollingSources.Values.Select(source => RunSourceLoopAsync(source, stoppingToken)));

    private async Task RunSourceLoopAsync(IPollingConfirmationSource source, CancellationToken stoppingToken)
    {
        // Leave the host's startup path before the first database call.
        await Task.Yield();

        using var timer = new PeriodicTimer(MasterTickInterval);
        do
        {
            try
            {
                await PollSourceAsync(source, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SEPA polling tick failed ({Backend})", source.Id);
            }
        } while (await timer.WaitNextTickSafeAsync(stoppingToken));
    }

    /// <summary>One pass over every backend, backends side by side.</summary>
    internal Task PollAllAsync(CancellationToken ct)
        => Task.WhenAll(_pollingSources.Values.Select(source => PollSourceAsync(source, ct)));

    internal async Task PollSourceAsync(IPollingConfirmationSource source, CancellationToken ct)
    {
        var backendId = source.Id;
        List<SepaStoreSettings> stores;
        try
        {
            await using var ctx = _dbContextFactory.CreateContext();
            stores = await ctx.SepaStoreSettings
                .AsNoTracking()
                .Where(s => s.Enabled
                            && s.ConfirmationBackend == backendId
                            && ctx.SepaPaymentRequests.Any(r =>
                                r.StoreId == s.StoreId && r.State == SepaPaymentRequestState.Pending))
                .ToListAsync(ct);
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == "42P01")
        {
            return; // tables not migrated yet
        }

        foreach (var settings in stores)
        {
            ct.ThrowIfCancellationRequested();

            // Read per store: an earlier slow store must not backdate this
            // attempt and let the next tick poll again inside PollInterval.
            var now = DateTimeOffset.UtcNow;
            var attemptKey = $"{settings.StoreId}\0{source.Id}";
            if (_lastAttempt.TryGetValue(attemptKey, out var last) && now - last < source.PollInterval)
                continue;

            _lastAttempt[attemptKey] = now;
            try
            {
                await source.PollStoreAsync(settings, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (System.Net.Http.HttpRequestException ex)
                when (ex.StatusCode == System.Net.HttpStatusCode.InternalServerError
                      && string.Equals(source.Id, FioSource.BackendId, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "Fio rejected the token for store {StoreId} (nonexistent, expired or not yet active - fresh tokens activate ~5 min after authorization)",
                    settings.StoreId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Confirmation poll failed for store {StoreId} ({Backend})",
                    settings.StoreId, settings.ConfirmationBackend);
            }
        }
    }
}
