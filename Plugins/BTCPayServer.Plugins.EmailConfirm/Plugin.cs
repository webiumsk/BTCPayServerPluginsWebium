#nullable enable
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Plugins.EmailConfirm.Services;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.EmailConfirm;

public class EmailConfirmPlugin : BaseBTCPayServerPlugin
{
    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    {
        new() { Identifier = nameof(BTCPayServer), Condition = ">=2.5.0" }
    };

    public override void Execute(IServiceCollection services)
    {
        // The controllers are picked up automatically as an MVC application part.
        services.AddSingleton<IStoreOwnership, StoreOwnership>();
        base.Execute(services);
    }
}
