#nullable enable
using System;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Plugins.SepaInstantQr.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.SepaInstantQr.Controllers;

/// <summary>
/// Runs the action while holding the store's write gate
/// (<see cref="SepaConfigService.EnterStoreWriteAsync"/>). Put it on every
/// action that reads the store settings, changes them and saves them back -
/// credentials, keys and webhook registrations included - so the read happens
/// inside the gate and a slow provider call cannot be overtaken by another
/// writer of the same store.
/// <para>
/// The gate covers this process. A writer in another BTCPay process on the
/// same database is caught when it saves: the settings row is only updated as
/// it was read, and the save that lost reports a conflict here (409 on the
/// API, an error message on the page) instead of overwriting the other one.
/// </para>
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
            {
                var executed = await next();
                if (executed.Exception is DbUpdateConcurrencyException && !executed.ExceptionHandled)
                {
                    executed.ExceptionHandled = true;
                    executed.Result = ConflictResult(context.Controller, storeId);
                }
            }
            return;
        }

        await next();
    }

    internal const string ConflictDetail =
        "The SEPA settings of this store were changed by another request while this one was being processed. This request was not saved over that change. Read the settings again and repeat it if it is still needed.";

    private static IActionResult ConflictResult(object controller, string storeId)
    {
        if (controller is Controller page)
        {
            page.TempData.SetStatusMessageModel(new StatusMessageModel
            {
                Severity = StatusMessageModel.StatusSeverity.Error,
                Message = ConflictDetail,
            });
            return page.RedirectToAction(nameof(UISepaController.Settings), new { storeId });
        }

        return new ObjectResult(new ProblemDetails { Status = 409, Title = "Conflict", Detail = ConflictDetail })
        {
            StatusCode = 409,
        };
    }
}
