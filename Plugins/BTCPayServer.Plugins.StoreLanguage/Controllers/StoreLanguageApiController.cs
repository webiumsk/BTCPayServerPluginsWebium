#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Client;
using BTCPayServer.Plugins.StoreLanguage.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.StoreLanguage.Controllers;

/// <summary>
/// Greenfield endpoint for the storefront language of a store.
///
/// Since BTCPay Server 2.5.0 the language of checkout and the other
/// customer-facing pages is a store setting (the name of an installed
/// translation) that only the store settings page can change - the Greenfield
/// store API neither returns nor accepts it. This endpoint lets a control panel
/// offer the same choice.
///
/// The <c>{storeId}</c> route value scopes the API key: the host only lets a
/// key through that holds the permission for that store.
/// </summary>
[ApiController]
[Route("api/v1/stores/{storeId}/plugins/store-language")]
public class StoreLanguageApiController(IStoreLanguageHost host) : ControllerBase
{
    [HttpGet]
    [Authorize(Policy = Policies.CanViewStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Greenfield)]
    public async Task<IActionResult> Get(string storeId)
    {
        var (found, language) = await host.ReadStoreLanguage(storeId);
        if (!found)
            return StoreNotFound();
        return Ok(Result(language, await host.GetInstalledLanguages()));
    }

    [HttpPut]
    [Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Greenfield)]
    public async Task<IActionResult> Put(string storeId, StoreLanguageRequest? request)
    {
        var languages = await host.GetInstalledLanguages();
        var requested = request?.Language?.Trim();
        string? language = null;
        if (!string.IsNullOrEmpty(requested))
        {
            // Stores keep the exact name of the translation, so save the installed spelling.
            language = languages.FirstOrDefault(l => string.Equals(l.Name, requested, StringComparison.OrdinalIgnoreCase))?.Name;
            if (language is null)
                return this.CreateAPIError(422, "language-not-installed", "The selected language is not installed on this server.");
        }

        if (!await host.SaveStoreLanguage(storeId, language))
            return StoreNotFound();
        return Ok(Result(language, languages));
    }

    StoreLanguageResult Result(string? language, IReadOnlyList<StoreLanguageOption> languages) => new()
    {
        Language = language,
        ServerLanguage = host.ServerLanguage,
        Languages = languages
    };

    IActionResult StoreNotFound() => this.CreateAPIError(404, "store-not-found", "The store was not found.");
}

public class StoreLanguageRequest
{
    /// <summary>Name of an installed translation; null or empty to use the server language.</summary>
    public string? Language { get; set; }
}

public class StoreLanguageResult
{
    /// <summary>
    /// The store's saved language, or null when it follows the server language.
    /// May name a translation that is not in <see cref="Languages"/> - the host
    /// then renders the store in the server language until it is installed.
    /// </summary>
    public string? Language { get; set; }
    public string ServerLanguage { get; set; } = "";
    public IReadOnlyList<StoreLanguageOption> Languages { get; set; } = Array.Empty<StoreLanguageOption>();
}
