#nullable enable
using System;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.BTCPayRaffle.Services;

/// <summary>
/// BTCPay 2.5.0 stores a store's storefront language as the name of an installed language
/// pack (for example <c>Slovak</c>), where older hosts stored a language code (<c>sk-SK</c>).
/// This turns the pack name back into the code the raffle strings are keyed by.
/// </summary>
public static class RaffleStorefrontLanguage
{
    /// <returns>
    /// The pack's language code, or <c>null</c> when the store has no storefront language of its
    /// own or the pack is not installed - the raffle then follows the visitor's browser.
    /// </returns>
    public static async Task<string?> ResolveCodeAsync(
        string? languagePack,
        Func<(string Pack, string? Code)> readServerLanguage,
        Func<string, Task<string?>> loadLanguageCode)
    {
        if (string.IsNullOrWhiteSpace(languagePack))
            return null;
        // The host does not load the server's own pack a second time, so its code comes from
        // the translations already in memory.
        if (ServerCode(languagePack, readServerLanguage()) is { } serverCode)
            return serverCode;
        if (await loadLanguageCode(languagePack) is { } code)
            return code;
        // The host answers "nothing to load" both for a pack that is not installed and for the
        // server's own pack. The server language can become this pack while the load is under
        // way, so look once more before treating the pack as missing.
        return ServerCode(languagePack, readServerLanguage());
    }

    private static string? ServerCode(string languagePack, (string Pack, string? Code) server)
        => string.Equals(languagePack, server.Pack, StringComparison.Ordinal) ? server.Code : null;
}
