#nullable enable
using BTCPayServer.Services;

namespace BTCPayServer.Plugins.SepaInstantQr.Tests;

/// <summary>Server settings with the Base URL the administrator would have set.</summary>
internal sealed class FixedServerSettings(string? baseUrl) : ISettingsAccessor<ServerSettings>
{
    public ServerSettings Settings { get; } = new() { BaseUrl = baseUrl };
}
