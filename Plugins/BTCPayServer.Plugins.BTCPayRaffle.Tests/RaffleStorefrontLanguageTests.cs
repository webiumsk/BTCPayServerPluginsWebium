using System;
using System.Threading.Tasks;
using BTCPayServer.Plugins.BTCPayRaffle.Services;
using Xunit;

namespace BTCPayServer.Plugins.BTCPayRaffle.Tests;

public class RaffleStorefrontLanguageTests
{
    private static Task<string?> NotLoaded(string pack)
        => throw new InvalidOperationException($"The pack {pack} must not be loaded.");

    private static Func<(string Pack, string? Code)> Server(string pack, string? code) => () => (pack, code);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Store_without_its_own_language_has_no_code(string? languagePack)
    {
        Assert.Null(await RaffleStorefrontLanguage.ResolveCodeAsync(languagePack, Server("English", "en"), NotLoaded));
    }

    [Fact]
    public async Task Installed_pack_resolves_to_a_code_the_raffle_strings_understand()
    {
        var code = await RaffleStorefrontLanguage.ResolveCodeAsync("Slovak", Server("English", "en"),
            pack => Task.FromResult<string?>(pack == "Slovak" ? "sk-SK" : null));

        Assert.Equal("sk-SK", code);
        Assert.Equal("sk", RaffleStringLocalizer.NormalizeLanguageCode(code));
    }

    [Fact]
    public async Task Server_language_uses_the_code_already_in_memory()
    {
        Assert.Equal("es-ES", await RaffleStorefrontLanguage.ResolveCodeAsync("Spanish", Server("Spanish", "es-ES"), NotLoaded));
    }

    [Fact]
    public async Task Pack_that_is_no_longer_installed_has_no_code()
    {
        Assert.Null(await RaffleStorefrontLanguage.ResolveCodeAsync("Slovak", Server("English", "en"),
            _ => Task.FromResult<string?>(null)));
    }

    [Fact]
    public async Task Pack_that_became_the_server_language_during_the_load_keeps_its_code()
    {
        // The host loader returns nothing for the server's own pack. If the operator switches
        // the server to the store's language mid-request, that must not look like a missing pack.
        var server = ("English", (string?)"en");
        var code = await RaffleStorefrontLanguage.ResolveCodeAsync("Slovak", () => server, _ =>
        {
            server = ("Slovak", "sk-SK");
            return Task.FromResult<string?>(null);
        });

        Assert.Equal("sk-SK", code);
    }

    [Fact]
    public async Task Pack_name_is_not_mistaken_for_a_language_code()
    {
        // "Slovak" starts like no supported code; only the pack's own metadata decides.
        Assert.Null(RaffleStringLocalizer.NormalizeLanguageCode("Slovak"));
        Assert.Null(await RaffleStorefrontLanguage.ResolveCodeAsync("slovak", Server("Slovak", "sk-SK"),
            _ => Task.FromResult<string?>(null)));
    }
}
