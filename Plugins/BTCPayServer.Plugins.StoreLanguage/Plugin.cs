#nullable enable
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Plugins.StoreLanguage.Services;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.StoreLanguage;

public class StoreLanguagePlugin : BaseBTCPayServerPlugin
{
    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    {
        new() { Identifier = nameof(BTCPayServer), Condition = ">=2.5.0" }
    };

    public override void Execute(IServiceCollection services)
    {
        // The controller is picked up automatically as an MVC application part.
        services.AddSingleton<StoreLanguageWriter>();
        services.AddSingleton<IStoreLanguageHost, StoreLanguageHost>();
        base.Execute(services);
    }
}
