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
/// </summary>
public class SepaPollingHostedService : BackgroundService
{
    private static readonly TimeSpan MasterTickInterval = TimeSpan.FromSeconds(10);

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

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(MasterTickInterval);
        do
        {
            try
            {
                await PollAllAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SEPA polling tick failed");
            }
        } while (await timer.WaitNextTickSafeAsync(stoppingToken));
    }

    internal async Task PollAllAsync(CancellationToken ct)
    {
        if (_pollingSources.Count == 0)
            return;

        var supportedIds = _pollingSources.Keys.ToArray();
        List<SepaStoreSettings> stores;
        try
        {
            await using var ctx = _dbContextFactory.CreateContext();
            var storeIdsWithPending = await ctx.SepaPaymentRequests
                .AsNoTracking()
                .Where(r => r.State == SepaPaymentRequestState.Pending)
                .Select(r => r.StoreId)
                .Distinct()
                .ToListAsync(ct);

            if (storeIdsWithPending.Count == 0)
                return;

            stores = await ctx.SepaStoreSettings
                .AsNoTracking()
                .Where(s => s.Enabled
                            && supportedIds.Contains(s.ConfirmationBackend)
                            && storeIdsWithPending.Contains(s.StoreId))
                .ToListAsync(ct);
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == "42P01")
        {
            return; // tables not migrated yet
        }

        foreach (var settings in stores)
        {
            ct.ThrowIfCancellationRequested();
            if (!_pollingSources.TryGetValue(settings.ConfirmationBackend, out var source))
                continue;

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
