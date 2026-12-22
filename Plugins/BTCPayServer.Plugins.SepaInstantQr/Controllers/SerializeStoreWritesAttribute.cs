#nullable enable
using System;
using System.Threading.Tasks;
using BTCPayServer.Plugins.SepaInstantQr.Services;
using Microsoft.AspNetCore.Mvc.Filters;

namespace BTCPayServer.Plugins.SepaInstantQr.Controllers;

/// <summary>
/// Runs the action while holding the store's write gate
/// (<see cref="SepaConfigService.EnterStoreWriteAsync"/>). Put it on every
/// action that reads the store settings, changes them and saves them back -
/// credentials, keys and webhook registrations included - so the read happens
/// inside the gate and a slow provider call cannot be overtaken by another
/// writer of the same store.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SerializeStoreWritesAttribute : Attribute, IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.RouteData.Values.TryGetValue("storeId", out var value)
            && value?.ToString() is { Length: > 0 } storeId)
        {
            using (await SepaConfigService.EnterStoreWriteAsync(storeId, context.HttpContext.RequestAborted))
                await next();
            return;
        }

        await next();
    }
}
