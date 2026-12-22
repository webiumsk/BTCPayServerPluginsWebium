using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.SepaInstantQr.Controllers;
using BTCPayServer.Plugins.SepaInstantQr.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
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

    [Theory]
    [InlineData(true, 409)]
    [InlineData(false, null)]
    public async Task A_save_refused_because_another_writer_changed_the_settings_is_reported_as_a_conflict(
        bool concurrencyConflict, int? expectedStatus)
    {
        var actionContext = new ActionContext(
            new DefaultHttpContext(),
            new RouteData(new RouteValueDictionary { ["storeId"] = "gate-" + Guid.NewGuid().ToString("N") }),
            new ActionDescriptor());
        var apiController = new object();
        var executed = new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), apiController)
        {
            Exception = concurrencyConflict
                ? new DbUpdateConcurrencyException("synthetic: the row was changed by another writer")
                : new TimeoutException("synthetic: any other failure"),
        };

        await new SerializeStoreWritesAttribute().OnActionExecutionAsync(
            new ActionExecutingContext(actionContext, new List<IFilterMetadata>(), new Dictionary<string, object?>(), apiController),
            () => Task.FromResult(executed));

        Assert.Equal(concurrencyConflict, executed.ExceptionHandled);
        Assert.Equal(expectedStatus, (executed.Result as ObjectResult)?.StatusCode);
        if (concurrencyConflict)
            Assert.Equal(
                SerializeStoreWritesAttribute.ConflictDetail,
                Assert.IsType<ProblemDetails>(Assert.IsType<ObjectResult>(executed.Result).Value).Detail);
    }

    [Fact]
    public void The_version_of_a_saved_settings_row_always_moves_on()
    {
        var now = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero).AddTicks(1234567);

        // The time of the save, in the microseconds PostgreSQL keeps
        Assert.Equal(now.AddTicks(-7), SepaConfigService.NextVersion(null, now));
        Assert.Equal(now.AddTicks(-7), SepaConfigService.NextVersion(now.AddSeconds(-5), now));

        // A clock that has not moved, or runs behind the writer of the version
        // that was read, still gives a later version
        var read = now.AddTicks(-7);
        Assert.Equal(read.AddTicks(10), SepaConfigService.NextVersion(read, now));
        var ahead = now.AddMinutes(3);
        Assert.Equal(ahead.AddTicks(10), SepaConfigService.NextVersion(ahead, now));
    }
}
