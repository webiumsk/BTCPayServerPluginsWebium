#nullable enable
using System;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Translations;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.BTCPayRaffle.Services;

/// <summary>
/// Sets <see cref="RaffleStringLocalizer.UiCultureItemKey"/> from the store's storefront language
/// before public raffle views render.
/// </summary>
public sealed class RaffleUiCultureFilter : IAsyncActionFilter
{
    private readonly RaffleService _raffle;
    private readonly StoreRepository _storeRepo;
    private readonly LocalizerService _localizer;
    private readonly ILogger<RaffleUiCultureFilter> _logger;

    public RaffleUiCultureFilter(RaffleService raffle, StoreRepository storeRepo, LocalizerService localizer,
        ILogger<RaffleUiCultureFilter> logger)
    {
        _raffle = raffle;
        _storeRepo = storeRepo;
        _localizer = localizer;
        _logger = logger;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (http.Request.Query.TryGetValue("lang", out var langQuery)
            && RaffleStringLocalizer.NormalizeLanguageCode(langQuery.ToString()) is not null)
        {
            await next();
            return;
        }

        string? storeId = await ResolveStoreIdAsync(context);
        if (storeId is not null)
        {
            var store = await _storeRepo.FindStore(storeId);
            var storefrontCode = await ResolveStorefrontCodeAsync(store?.GetStoreBlob()?.StorefrontLanguage);
            var normalized = RaffleStringLocalizer.NormalizeLanguageCode(storefrontCode);
            if (normalized is not null)
                http.Items[RaffleStringLocalizer.UiCultureItemKey] = normalized;
        }

        await next();
    }

    private async Task<string?> ResolveStorefrontCodeAsync(string? languagePack)
    {
        try
        {
            return await RaffleStorefrontLanguage.ResolveCodeAsync(languagePack,
                () =>
                {
                    var server = _localizer.ServerTranslations;
                    return (server.LangName, server.LanguageMetadata.Code);
                },
                async pack => (await _localizer.GetUserTranslations(pack))?.LanguageMetadata.Code);
        }
        catch (Exception ex)
        {
            // Same outcome as the host storefront: the page keeps the language it would have had.
            _logger.LogWarning(ex, "Failed to load the storefront language {Language} of a store", languagePack);
            return null;
        }
    }

    private async Task<string?> ResolveStoreIdAsync(ActionExecutingContext context)
    {
        if (context.ActionArguments.TryGetValue("raffleId", out var raffleArg) && raffleArg is Guid raffleId)
        {
            var raffle = await _raffle.GetRaffleAsync(raffleId);
            return raffle?.StoreId;
        }

        if (context.ActionArguments.TryGetValue("invoiceId", out var invoiceArg)
            && invoiceArg is string invoiceId
            && !string.IsNullOrWhiteSpace(invoiceId))
        {
            var (raffle, _) = await _raffle.GetReceiptAsync(invoiceId);
            return raffle?.StoreId;
        }

        if (context.ActionArguments.TryGetValue("ticketId", out var ticketArg) && ticketArg is Guid ticketId)
        {
            var (_, raffle) = await _raffle.GetTicketWithDetailsAsync(ticketId);
            return raffle?.StoreId;
        }

        return null;
    }
}
