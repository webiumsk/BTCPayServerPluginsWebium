#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using BTCPayServer.Plugins.SepaInstantQr.Controllers;
using BTCPayServer.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace BTCPayServer.Plugins.SepaInstantQr.Services;

/// <summary>
/// The addresses of this server a bank may be told to deliver webhooks to.
/// Only the server operator decides them: the Base URL from Server Settings >
/// Branding, the aliases listed in the <see cref="AliasesConfigKey"/>
/// setting (environment variable BTCPAY_SEPA_WEBHOOK_BASE_URLS), and the host
/// names the operator's reverse proxy serves this server under
/// (<see cref="ProxyHostsVariable"/>, which a btcpayserver-docker deployment
/// fills from BTCPAY_HOST and BTCPAY_ADDITIONAL_HOSTS - so an alias set up
/// there needs no further setting). Holding
/// store-settings permission does not let a caller choose where a bank sends
/// the store's payment events - and the address of a request is the caller's
/// to choose as well (BTCPay honours forwarded host headers from anyone), so
/// on its own it approves nothing.
/// </summary>
public sealed partial class SepaWebhookDestinations
{
    public const string AliasesConfigKey = "SEPA_WEBHOOK_BASE_URLS";

    /// <summary>
    /// The variable nginx-proxy reads the server's host names from. It is part
    /// of the process environment the operator set up, not of BTCPay's own
    /// (BTCPAY_-prefixed) configuration, so it is read from the environment.
    /// </summary>
    public const string ProxyHostsVariable = "VIRTUAL_HOST";

    private const string RootPathConfigKey = "rootpath";

    // A plain DNS name: no wildcard, no nginx-proxy regex, no IP literal.
    [GeneratedRegex(@"^(?=.{1,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z][a-z0-9-]{0,61}[a-z0-9]$")]
    private static partial Regex PlainHostName();

    private readonly ISettingsAccessor<ServerSettings> _serverSettings;
    private readonly string? _aliases;
    private readonly string? _proxyHosts;
    private readonly string? _rootPath;

    public SepaWebhookDestinations(ISettingsAccessor<ServerSettings> serverSettings, IConfiguration configuration)
    {
        _serverSettings = serverSettings;
        _aliases = configuration[AliasesConfigKey];
        _proxyHosts = configuration[ProxyHostsVariable] ?? Environment.GetEnvironmentVariable(ProxyHostsVariable);
        _rootPath = configuration[RootPathConfigKey];
    }

    /// <summary>Approved base URLs, the server's Base URL first.</summary>
    public IReadOnlyList<string> Approved()
        => ApprovedBaseUrls(_serverSettings.Settings.BaseUrl, _aliases, _proxyHosts, _rootPath);

    /// <summary>The base URL to build a webhook URL on when showing it to this request.</summary>
    public string? Displayed(HttpRequest? request) => DisplayedBaseUrl(Approved(), request);

    internal static IReadOnlyList<string> ApprovedBaseUrls(
        string? serverBaseUrl, string? aliases, string? proxyHosts = null, string? rootPath = null)
    {
        var approved = new List<string>();
        Add(serverBaseUrl);
        foreach (var alias in (aliases ?? string.Empty).Split(
                     [',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            Add(alias);

        // Host names of the reverse proxy come last: they are bare names, so
        // HTTPS and the server's root path are added here.
        var path = (rootPath ?? string.Empty).Trim().TrimEnd('/');
        if (path.Length > 0 && !path.StartsWith('/'))
            path = "/" + path;
        foreach (var entry in (proxyHosts ?? string.Empty).Split(
                     [',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var host = entry.Trim().ToLowerInvariant();
            if (PlainHostName().IsMatch(host))
                Add("https://" + host + path);
        }

        return approved;

        void Add(string? candidate)
        {
            var valid = SepaApiController.ValidatePublicHttpsBaseUrl(candidate);
            if (valid is not null && !approved.Contains(valid, StringComparer.Ordinal))
                approved.Add(valid);
        }
    }

    /// <summary>
    /// The base URL to register a webhook for: the approved address the caller
    /// asked for, or the first approved one when it asked for none. Null when
    /// the requested address is not approved or nothing is approved at all.
    /// </summary>
    internal static string? ChooseBaseUrl(IReadOnlyList<string> approved, string? requestedBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(requestedBaseUrl))
            return approved.Count > 0 ? approved[0] : null;

        var requested = SepaApiController.ValidatePublicHttpsBaseUrl(requestedBaseUrl);
        return requested is not null && approved.Contains(requested, StringComparer.Ordinal) ? requested : null;
    }

    /// <summary>
    /// For a webhook that is not set up yet: the address the request came in
    /// on when that is an approved one (so an alias shows its own URL), else
    /// the first approved address. With nothing approved there is no URL to
    /// show: a merchant must not be told to register one the operator has not
    /// approved.
    /// </summary>
    internal static string? DisplayedBaseUrl(IReadOnlyList<string> approved, HttpRequest? request)
    {
        var origin = request is not null
                     && string.Equals(request.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                     && request.Host.HasValue
            // PathBase carries BTCPay's configured rootpath (empty when root-hosted).
            ? SepaApiController.ValidatePublicHttpsBaseUrl($"https://{request.Host.Value}{request.PathBase.Value}")
            : null;

        if (origin is not null && approved.Contains(origin, StringComparer.Ordinal))
            return origin;

        return approved.Count > 0 ? approved[0] : null;
    }

    /// <summary>
    /// The URL to register for a new manual setup of the given webhook path.
    /// A URL on record stays the one to use while its address is still
    /// approved, so a new signing secret keeps its URL. Once the operator has
    /// withdrawn that address, it is the URL on the address on display now -
    /// or none: a record of where an old subscription delivers is not an
    /// instruction to register there again.
    /// </summary>
    internal static string? SetupWebhookUrl(
        IReadOnlyList<string> approved, string? displayedBaseUrl, string webhookPath, string? readbackUrl)
        => MatchWebhookUrl(approved, webhookPath, readbackUrl)
           ?? (displayedBaseUrl is null ? null : displayedBaseUrl + webhookPath);

    /// <summary>
    /// A webhook URL a client says it registered at the provider: accepted
    /// (and returned in its normal form) only when it is the given webhook path
    /// on an approved address.
    /// </summary>
    internal static string? MatchWebhookUrl(IReadOnlyList<string> approved, string webhookPath, string? statedUrl)
    {
        var stated = statedUrl?.Trim();
        return approved.Select(baseUrl => baseUrl + webhookPath)
            .FirstOrDefault(url => string.Equals(url, stated, StringComparison.Ordinal));
    }
}
