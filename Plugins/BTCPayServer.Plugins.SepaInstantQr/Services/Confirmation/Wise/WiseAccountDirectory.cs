#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Wise;

public sealed record WiseProfileContext(
    long ProfileId,
    string ProfileType,
    string ProfileName,
    IReadOnlyList<WiseBalanceInfo> Balances,
    IReadOnlyList<WiseAccountDetailInfo> AccountDetails,
    // Wise refused this token the profile's account details (403). The
    // receiving IBAN is then known from the balance statement alone.
    bool AccountDetailsRefused = false);

/// <summary>
/// Resolves and briefly caches the authenticated Wise profile, its STANDARD
/// balances, and its live bank account details (IBANs) from Wise's API.
/// Never infers receiving IBANs from store configuration. A token Wise does
/// not let read account details (personal tokens of EEA/UK accounts) still
/// resolves: the profile is then picked without them and the receiving IBAN
/// has to come from the balance statement.
/// </summary>
public class WiseAccountDirectory
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    private readonly WiseApiClient _client;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new();

    private sealed record CacheEntry(WiseProfileContext Context, DateTimeOffset ExpiresAt);

    public WiseAccountDirectory(WiseApiClient client)
    {
        _client = client;
    }

    public async Task<WiseProfileContext?> ResolveProfileContextAsync(
        string storeId,
        SepaBackendCredentials credentials,
        string? configuredStoreIban,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var key = CacheKey(storeId, credentials, configuredStoreIban);
        var now = DateTimeOffset.UtcNow;
        if (!forceRefresh && _cache.TryGetValue(key, out var cached) && cached.ExpiresAt > now)
            return cached.Context;

        var profiles = await _client.GetProfilesAsync(credentials, cancellationToken);
        if (profiles.Count == 0)
            return null;

        WiseProfileInfo? selectedProfile = null;
        IReadOnlyList<WiseAccountDetailInfo>? selectedDetails = null;
        var selectedDetailsRefused = false;

        if (credentials.WiseProfileId is > 0)
        {
            selectedProfile = profiles.FirstOrDefault(p => p.Id == credentials.WiseProfileId.Value);
            if (selectedProfile is null)
                return null;
            selectedDetails = await ReadAccountDetailsAsync(credentials, selectedProfile.Id, cancellationToken);
            selectedDetailsRefused = selectedDetails is null;
        }
        else
        {
            var normalizedStoreIban = IbanValidator.IsValid(configuredStoreIban)
                ? IbanValidator.Normalize(configuredStoreIban!)
                : null;

            // Prefer BUSINESS profiles first, and prefer whichever profile owns
            // the configured store IBAN when multiple profiles exist on the token.
            var ordered = profiles
                .OrderByDescending(p => string.Equals(p.Type, "BUSINESS", StringComparison.OrdinalIgnoreCase))
                .ThenBy(p => p.Id)
                .ToList();

            foreach (var candidate in ordered)
            {
                var details = await ReadAccountDetailsAsync(credentials, candidate.Id, cancellationToken);
                if (normalizedStoreIban is not null
                    && details is not null
                    && details.Any(d => string.Equals(d.Iban, normalizedStoreIban, StringComparison.Ordinal)))
                {
                    selectedProfile = candidate;
                    selectedDetails = details;
                    selectedDetailsRefused = false;
                    break;
                }

                if (selectedProfile is null)
                {
                    selectedProfile = candidate;
                    selectedDetails = details;
                    selectedDetailsRefused = details is null;
                }
            }
        }

        if (selectedProfile is null)
            return null;

        var balances = await _client.GetBalancesAsync(credentials, selectedProfile.Id, cancellationToken);
        var context = new WiseProfileContext(
            selectedProfile.Id,
            selectedProfile.Type,
            selectedProfile.Name,
            balances,
            selectedDetails ?? [],
            selectedDetailsRefused);

        if (_cache.Count > 256)
        {
            foreach (var pair in _cache)
            {
                if (pair.Value.ExpiresAt <= now)
                    _cache.TryRemove(pair.Key, out _);
            }
        }
        _cache[key] = new CacheEntry(context, now + CacheTtl);
        return context;
    }

    /// <summary>
    /// The profile's account details, or null when Wise refuses them to this
    /// token (403). Any other failure is the caller's to report.
    /// </summary>
    private async Task<IReadOnlyList<WiseAccountDetailInfo>?> ReadAccountDetailsAsync(
        SepaBackendCredentials credentials, long profileId, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.GetAccountDetailsAsync(credentials, profileId, cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            return null;
        }
    }

    /// <summary>
    /// Resolves the live verified receiving IBAN for a given currency/balance from
    /// Wise's statement.json bankDetails or live /account-details response. Never
    /// infers an IBAN from store config and never dilutes an authoritative
    /// statement IBAN with unlinked multi-balance entries.
    /// </summary>
    public static string? ResolveVerifiedIban(
        WiseProfileContext context,
        long balanceId,
        string currency,
        IReadOnlyList<string> statementIbans,
        string? expectedRequestIban)
    {
        var normalizedExpected = IbanValidator.IsValid(expectedRequestIban)
            ? IbanValidator.Normalize(expectedRequestIban!)
            : null;

        // When statement.json itself names the IBANs of this exact balanceId,
        // treat them as authoritative - never mix in other balances' IBANs. A
        // balance can have several; the expected one counts when it is among them.
        if (statementIbans.Count > 0)
        {
            return normalizedExpected is not null && statementIbans.Contains(normalizedExpected, StringComparer.Ordinal)
                ? normalizedExpected
                : statementIbans[0];
        }

        if (string.IsNullOrWhiteSpace(currency))
            return null;

        var currencyMatches = context.AccountDetails
            .Where(d => !string.IsNullOrEmpty(d.Currency)
                        && string.Equals(d.Currency, currency, StringComparison.OrdinalIgnoreCase))
            .ToList();

        // If any entries explicitly carry this exact balanceId, restrict strictly
        // to those instead of mixing in unlinked (BalanceId == null) entries.
        var exactBalance = currencyMatches.Where(d => d.BalanceId == balanceId).ToList();
        var candidates = (exactBalance.Count > 0
                ? exactBalance
                : currencyMatches.Where(d => d.BalanceId is null))
            .Select(d => d.Iban)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (normalizedExpected is not null && candidates.Contains(normalizedExpected))
            return normalizedExpected;

        return candidates.FirstOrDefault();
    }

    private static string CacheKey(string storeId, SepaBackendCredentials credentials, string? configuredStoreIban)
    {
        var normalizedIban = IbanValidator.IsValid(configuredStoreIban)
            ? IbanValidator.Normalize(configuredStoreIban!)
            : "";
        var raw = $"{storeId}\0{credentials.WiseEnvironment}\0{credentials.WiseProfileId}\0{normalizedIban}\0{credentials.WiseApiToken}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }
}
