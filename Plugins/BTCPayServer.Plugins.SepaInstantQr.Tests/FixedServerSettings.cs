#nullable enable
using System.Collections.Generic;
using BTCPayServer.Plugins.SepaInstantQr.Services;
using BTCPayServer.Services;
using Microsoft.Extensions.Configuration;

namespace BTCPayServer.Plugins.SepaInstantQr.Tests;

/// <summary>Server settings with the Base URL the administrator would have set.</summary>
internal sealed class FixedServerSettings(string? baseUrl) : ISettingsAccessor<ServerSettings>
{
    public ServerSettings Settings { get; } = new() { BaseUrl = baseUrl };
}

internal static class ServerConfiguration
{
    /// <summary>Host configuration with the operator's list of alias addresses (none by default).</summary>
    public static IConfiguration WithWebhookAliases(string? aliases = null)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [SepaWebhookDestinations.AliasesConfigKey] = aliases })
            .Build();

    /// <summary>Host configuration of a server behind a reverse proxy that serves it under these host names.</summary>
    public static IConfiguration WithProxyHosts(string proxyHosts, string? rootPath = null)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [SepaWebhookDestinations.ProxyHostsVariable] = proxyHosts,
                ["rootpath"] = rootPath,
            })
            .Build();
}
