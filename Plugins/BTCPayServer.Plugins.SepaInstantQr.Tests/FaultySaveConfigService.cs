#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.SepaInstantQr.Data;
using BTCPayServer.Plugins.SepaInstantQr.Data.Entities;
using BTCPayServer.Plugins.SepaInstantQr.Services;
using Microsoft.AspNetCore.DataProtection;

namespace BTCPayServer.Plugins.SepaInstantQr.Tests;

/// <summary>What a planned webhook save does.</summary>
internal enum SaveOutcome
{
    Saved,
    /// <summary>The save never reached the database.</summary>
    FailsBeforeCommit,
    /// <summary>The save committed, but the answer was lost.</summary>
    FailsAfterCommit,
}

/// <summary>
/// A config service whose webhook save reports a failure before or after it
/// has committed, and whose reads can be made to fail as well.
/// </summary>
internal sealed class FaultySaveConfigService(SepaDbContextFactory factory)
    : SepaConfigService(factory, new EphemeralDataProtectionProvider())
{
    private readonly Queue<SaveOutcome> _plan = new();
    private int _failedSaves;

    /// <summary>Every webhook save fails before it commits (when no plan is set).</summary>
    public bool FailBeforeCommit { get; set; }

    /// <summary>Every webhook save commits and then reports a failure (when no plan is set).</summary>
    public bool FailAfterCommit { get; set; }

    /// <summary>After this many failed saves the settings cannot be read either (0 = reads keep working).</summary>
    public int FailReadsAfterFailedSaves { get; set; }

    /// <summary>The outcome of the next webhook saves, in order; later ones are saved.</summary>
    public void Plan(params SaveOutcome[] outcomes)
    {
        Reset();
        foreach (var outcome in outcomes)
            _plan.Enqueue(outcome);
    }

    public void Reset()
    {
        _plan.Clear();
        _failedSaves = 0;
        FailBeforeCommit = FailAfterCommit = false;
        FailReadsAfterFailedSaves = 0;
    }

    public override Task<SepaStoreSettings?> GetSettingsAsync(string storeId, CancellationToken cancellationToken = default)
        => FailReadsAfterFailedSaves > 0 && _failedSaves >= FailReadsAfterFailedSaves
            ? throw new TimeoutException("synthetic: the database cannot be read")
            : base.GetSettingsAsync(storeId, cancellationToken);

    public override async Task SaveSettingsWithWebhooksAsync(
        SepaStoreSettings settings, IReadOnlyCollection<SepaWebhookRouteChange> routes, CancellationToken cancellationToken = default)
    {
        var outcome = _plan.Count > 0 ? _plan.Dequeue()
            : FailBeforeCommit ? SaveOutcome.FailsBeforeCommit
            : FailAfterCommit ? SaveOutcome.FailsAfterCommit
            : SaveOutcome.Saved;

        if (outcome == SaveOutcome.FailsBeforeCommit)
        {
            _failedSaves++;
            throw new TimeoutException("synthetic: the save never reached the database");
        }
        await base.SaveSettingsWithWebhooksAsync(settings, routes, cancellationToken);
        if (outcome == SaveOutcome.FailsAfterCommit)
        {
            _failedSaves++;
            throw new TimeoutException("synthetic: the answer to a committed save was lost");
        }
    }
}
