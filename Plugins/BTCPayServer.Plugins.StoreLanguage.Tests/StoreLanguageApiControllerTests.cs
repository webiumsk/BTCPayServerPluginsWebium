#nullable enable
using System.Reflection;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using BTCPayServer.Plugins.StoreLanguage.Controllers;
using BTCPayServer.Plugins.StoreLanguage.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace BTCPayServer.Plugins.StoreLanguage.Tests;

public class StoreLanguageApiControllerTests
{
    sealed class FakeHost : IStoreLanguageHost
    {
        public Dictionary<string, string?> Stores { get; } = new() { ["store-1"] = null };
        public List<StoreLanguageOption> Installed { get; } =
        [
            new("English", "en", false),
            new("Slovak", "sk-SK", false)
        ];
        public int Saves { get; private set; }
        public string ServerLanguage => "English";

        public Task<IReadOnlyList<StoreLanguageOption>> GetInstalledLanguages()
            => Task.FromResult<IReadOnlyList<StoreLanguageOption>>(Installed.ToArray());

        public Task<(bool Found, string? Language)> ReadStoreLanguage(string storeId)
            => Task.FromResult(Stores.TryGetValue(storeId, out var language) ? (true, language) : (false, null));

        public Task<bool> SaveStoreLanguage(string storeId, string? language)
        {
            if (!Stores.ContainsKey(storeId))
                return Task.FromResult(false);
            Saves++;
            Stores[storeId] = language;
            return Task.FromResult(true);
        }
    }

    static StoreLanguageResult Payload(IActionResult result)
        => Assert.IsType<StoreLanguageResult>(Assert.IsType<OkObjectResult>(result).Value);

    static int? Status(IActionResult result) => Assert.IsAssignableFrom<ObjectResult>(result).StatusCode;

    [Fact]
    public async Task Get_reports_the_saved_language_and_what_can_be_chosen()
    {
        var host = new FakeHost { Stores = { ["store-1"] = "Slovak" } };

        var payload = Payload(await new StoreLanguageApiController(host).Get("store-1"));

        Assert.Equal("Slovak", payload.Language);
        Assert.Equal("English", payload.ServerLanguage);
        Assert.Equal(["English", "Slovak"], payload.Languages.Select(l => l.Name));
        Assert.Equal("sk-SK", payload.Languages.Single(l => l.Name == "Slovak").Code);
    }

    [Fact]
    public async Task Get_keeps_a_saved_language_that_is_not_installed()
    {
        // The host migration can leave the name of a pack nobody installed yet.
        var host = new FakeHost { Stores = { ["store-1"] = "German" } };

        var payload = Payload(await new StoreLanguageApiController(host).Get("store-1"));

        Assert.Equal("German", payload.Language);
        Assert.DoesNotContain(payload.Languages, l => l.Name == "German");
    }

    [Fact]
    public async Task Put_saves_the_installed_spelling_of_the_language()
    {
        var host = new FakeHost();

        var payload = Payload(await new StoreLanguageApiController(host).Put("store-1", new() { Language = " slovak " }));

        Assert.Equal("Slovak", payload.Language);
        Assert.Equal("Slovak", host.Stores["store-1"]);
    }

    [Theory]
    [InlineData("SLOVAK", "SLOVAK")]
    [InlineData("Slovak", "Slovak")]
    [InlineData(" Slovak ", " Slovak ")]
    [InlineData(" SLOVAK ", "SLOVAK")]
    [InlineData("  Slovak", "Slovak")]
    public async Task Put_prefers_an_exact_name_over_a_trimmed_or_case_insensitive_one(string requested, string saved)
    {
        // The host neither trims nor folds names, so all three can be installed.
        // The loosest match comes last in the list to prove order does not decide.
        var host = new FakeHost();
        host.Installed.Insert(0, new("SLOVAK", "sk-SK", false));
        host.Installed.Insert(0, new(" Slovak ", "sk-SK", false));

        var payload = Payload(await new StoreLanguageApiController(host).Put("store-1", new() { Language = requested }));

        Assert.Equal(saved, payload.Language);
        Assert.Equal(saved, host.Stores["store-1"]);
    }

    [Fact]
    public async Task Put_does_not_guess_between_names_that_differ_only_in_case()
    {
        var host = new FakeHost { Stores = { ["store-1"] = "English" } };
        host.Installed.Add(new("SLOVAK", "sk-SK", false));

        var result = await new StoreLanguageApiController(host).Put("store-1", new() { Language = "slovak" });

        Assert.Equal(422, Status(result));
        Assert.Equal("English", host.Stores["store-1"]);
        Assert.Equal(0, host.Saves);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Put_without_a_language_returns_the_store_to_the_server_language(string? language)
    {
        var host = new FakeHost { Stores = { ["store-1"] = "Slovak" } };

        var payload = Payload(await new StoreLanguageApiController(host).Put("store-1", new() { Language = language }));

        Assert.Null(payload.Language);
        Assert.Null(host.Stores["store-1"]);
    }

    [Fact]
    public async Task Put_without_a_body_returns_the_store_to_the_server_language()
    {
        var host = new FakeHost { Stores = { ["store-1"] = "Slovak" } };

        Payload(await new StoreLanguageApiController(host).Put("store-1", null));

        Assert.Null(host.Stores["store-1"]);
    }

    [Fact]
    public async Task Put_refuses_a_language_that_is_not_installed_and_saves_nothing()
    {
        var host = new FakeHost { Stores = { ["store-1"] = "Slovak" } };

        var result = await new StoreLanguageApiController(host).Put("store-1", new() { Language = "German" });

        Assert.Equal(422, Status(result));
        Assert.Equal("Slovak", host.Stores["store-1"]);
        Assert.Equal(0, host.Saves);
    }

    [Fact]
    public async Task Unknown_store_is_not_found()
    {
        var host = new FakeHost();
        var controller = new StoreLanguageApiController(host);

        Assert.Equal(404, Status(await controller.Get("missing")));
        Assert.Equal(404, Status(await controller.Put("missing", new() { Language = "Slovak" })));
        Assert.Equal(0, host.Saves);
    }

    [Theory]
    [InlineData(nameof(StoreLanguageApiController.Get), Policies.CanViewStoreSettings)]
    [InlineData(nameof(StoreLanguageApiController.Put), Policies.CanModifyStoreSettings)]
    public void Actions_require_a_store_scoped_greenfield_permission(string action, string policy)
    {
        var type = typeof(StoreLanguageApiController);
        // The host scopes an API key to a store through the {storeId} route value.
        Assert.Contains("{storeId}", type.GetCustomAttribute<RouteAttribute>()!.Template);

        var authorize = Assert.Single(type.GetMethod(action)!.GetCustomAttributes<AuthorizeAttribute>());
        Assert.Equal(policy, authorize.Policy);
        Assert.Equal(AuthenticationSchemes.Greenfield, authorize.AuthenticationSchemes);
        Assert.Empty(type.GetCustomAttributes<AllowAnonymousAttribute>());
        Assert.Empty(type.GetMethod(action)!.GetCustomAttributes<AllowAnonymousAttribute>());
    }
}
