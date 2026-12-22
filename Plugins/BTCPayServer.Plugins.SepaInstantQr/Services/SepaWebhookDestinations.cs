#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using BTCPayServer.Plugins.SepaInstantQr.Controllers;
using BTCPayServer.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace BTCPayServer.Plugins.SepaInstantQr.Services;

/// <summary>
/// The addresses of this server a bank may be told to deliver webhooks to.
/// Only the server operator decides them: the Base URL from Server Settings >
/// Branding, plus the aliases listed in the <see cref="AliasesConfigKey"/>
/// setting (environment variable BTCPAY_SEPA_WEBHOOK_BASE_URLS). Holding
/// store-settings permission does not let a caller choose where a bank sends
/// the store's payment events - and the address of a request is the caller's
/// to choose as well (BTCPay honours forwarded host headers from anyone), so
/// on its own it approves nothing.
/// </summary>
public sealed class SepaWebhookDestinations
{
    public const string AliasesConfigKey = "SEPA_WEBHOOK_BASE_URLS";

    private readonly ISettingsAccessor<ServerSettings> _serverSettings;
    private readonly string? _aliases;

    public SepaWebhookDestinations(ISettingsAccessor<ServerSettings> serverSettings, IConfiguration configuration)
    {
        _serverSettings = serverSettings;
        _aliases = configuration[AliasesConfigKey];
    }

    /// <summary>Approved base URLs, the server's Base URL first.</summary>
    public IReadOnlyList<string> Approved() => ApprovedBaseUrls(_serverSettings.Settings.BaseUrl, _aliases);

    /// <summary>The base URL to build a webhook URL on when showing it to this request.</summary>
    public string? Displayed(HttpRequest? request) => DisplayedBaseUrl(Approved(), request);

    internal static IReadOnlyList<string> ApprovedBaseUrls(string? serverBaseUrl, string? aliases)
    {
        var approved = new List<string>();
        Add(serverBaseUrl);
        foreach (var alias in (aliases ?? string.Empty).Split(
                     [',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            Add(alias);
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
