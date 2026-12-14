#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Translations;
using BTCPayServer.Services.Stores;

namespace BTCPayServer.Plugins.StoreLanguage.Services;

/// <summary>An installed translation a store can use on its customer-facing pages.</summary>
public record StoreLanguageOption(string Name, string Code, bool Rtl);

/// <summary>What the controller needs from the host, so its rules can be tested without a server.</summary>
public interface IStoreLanguageHost
{
    /// <summary>Name of the translation used when a store has no language of its own.</summary>
    string ServerLanguage { get; }

    Task<IReadOnlyList<StoreLanguageOption>> GetInstalledLanguages();

    /// <summary>The store's saved language name, or null when it uses the server language.</summary>
    /// <returns>False when the store does not exist.</returns>
    Task<(bool Found, string? Language)> ReadStoreLanguage(string storeId);

    /// <returns>False when the store does not exist.</returns>
    Task<bool> SaveStoreLanguage(string storeId, string? language);
}

public class StoreLanguageHost(StoreRepository storeRepository, LocalizerService localizer, StoreLanguageWriter writer) : IStoreLanguageHost
{
    public string ServerLanguage => localizer.ServerLanguage;

    public async Task<IReadOnlyList<StoreLanguageOption>> GetInstalledLanguages()
    {
        var installed = await localizer.GetTranslations();
        return installed
            .Select(t =>
            {
                // Same resolution the host applies when it renders a page in this language.
                var metadata = LocalizerService.ResolveMetadata(t.TranslationName, installed);
                return new StoreLanguageOption(t.TranslationName, metadata.Code ?? "en", metadata.Rtl ?? false);
            })
            .OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<(bool Found, string? Language)> ReadStoreLanguage(string storeId)
    {
        var store = await storeRepository.FindStore(storeId);
        if (store is null)
            return (false, null);
        var language = store.GetStoreBlob().StorefrontLanguage;
        return (true, string.IsNullOrEmpty(language) ? null : language);
    }

    public Task<bool> SaveStoreLanguage(string storeId, string? language) => writer.Save(storeId, language);
}
