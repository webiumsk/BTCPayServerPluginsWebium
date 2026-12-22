using System;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.SepaInstantQr.Services;
using Xunit;

namespace BTCPayServer.Plugins.SepaInstantQr.Tests;

public class SepaStoreWriteGateTests
{
    [Fact]
    public async Task A_second_writer_of_the_same_store_waits_for_the_first()
    {
        var storeId = "gate-" + Guid.NewGuid().ToString("N");
        var first = await SepaConfigService.EnterStoreWriteAsync(storeId);

        var second = SepaConfigService.EnterStoreWriteAsync(storeId);
        await Task.Delay(100);
        Assert.False(second.IsCompleted);

        first.Dispose();
        first.Dispose(); // a repeated dispose must not let a third writer in early
        using var entered = await second.WaitAsync(TimeSpan.FromSeconds(5));

        var third = SepaConfigService.EnterStoreWriteAsync(storeId);
        await Task.Delay(100);
        Assert.False(third.IsCompleted);
        entered.Dispose();
        (await third.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
    }

    [Fact]
    public async Task Writers_of_different_stores_do_not_wait_for_each_other()
    {
        using var a = await SepaConfigService.EnterStoreWriteAsync("gate-a-" + Guid.NewGuid().ToString("N"));
        using var b = await SepaConfigService
            .EnterStoreWriteAsync("gate-b-" + Guid.NewGuid().ToString("N"))
            .WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_cancelled_wait_does_not_take_the_gate()
    {
        var storeId = "gate-" + Guid.NewGuid().ToString("N");
        var first = await SepaConfigService.EnterStoreWriteAsync(storeId);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => SepaConfigService.EnterStoreWriteAsync(storeId, cts.Token));

        first.Dispose();
        (await SepaConfigService.EnterStoreWriteAsync(storeId).WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
    }
}
