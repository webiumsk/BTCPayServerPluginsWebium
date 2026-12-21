#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Revolut;

/// <summary>
/// Resolves authenticated receiving IBANs for a Revolut Business account_id via
/// GET /api/1.0/accounts/{id}/bank-details. Never infers an IBAN from store
/// configuration; caches live API results briefly per (store, env, key, account).
/// </summary>
public class RevolutAccountDirectory
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    private readonly RevolutApiClient _client;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new();

    private sealed record CacheEntry(IReadOnlyList<string> Ibans, DateTimeOffset ExpiresAt);

    public RevolutAccountDirectory(RevolutApiClient client)
    {
        _client = client;
    }

    /// <summary>
    /// Returns the verified receiving IBAN for <paramref name="accountId"/>.
    /// When a Revolut account carries multiple bank-detail IBANs (e.g. LT + local)
    /// and the live bank-details list explicitly contains <paramref name="expectedRequestIban"/>,
    /// that proven IBAN is returned; otherwise the account's first observed IBAN is
    /// returned so SepaMatchingService flags any account mismatch for manual review.
    /// </summary>
    public async Task<string?> ResolveCreditorIbanAsync(
        string storeId,
        SepaBackendCredentials credentials,
        string accountId,
        string? expectedRequestIban,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return null;

        var normalizedExpected = string.IsNullOrWhiteSpace(expectedRequestIban)
            ? null
            : IbanValidator.Normalize(expectedRequestIban);

        var ibans = await GetVerifiedIbansAsync(storeId, credentials, accountId, forceRefresh: false, cancellationToken);
        if (normalizedExpected is not null && ibans.Contains(normalizedExpected, StringComparer.Ordinal))
            return normalizedExpected;

        // If the expected IBAN was not in a cached entry, refresh once in case
        // new local bank details were provisioned on the Revolut account.
        if (normalizedExpected is not null)
        {
            ibans = await GetVerifiedIbansAsync(storeId, credentials, accountId, forceRefresh: true, cancellationToken);
            if (ibans.Contains(normalizedExpected, StringComparer.Ordinal))
                return normalizedExpected;
        }

        return ibans.FirstOrDefault();
    }

    private async Task<IReadOnlyList<string>> GetVerifiedIbansAsync(
        string storeId,
        SepaBackendCredentials credentials,
        string accountId,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var key = CacheKey(storeId, credentials, accountId);
        var now = DateTimeOffset.UtcNow;
        if (!forceRefresh && _cache.TryGetValue(key, out var cached) && cached.ExpiresAt > now)
            return cached.Ibans;

        var ibans = await _client.GetAccountIbansAsync(credentials, accountId, cancellationToken);
        if (_cache.Count > 256)
        {
            foreach (var pair in _cache)
            {
                if (pair.Value.ExpiresAt <= now)
                    _cache.TryRemove(pair.Key, out _);
            }
        }
        _cache[key] = new CacheEntry(ibans, now + CacheTtl);
        return ibans;
    }

    private static string CacheKey(string storeId, SepaBackendCredentials credentials, string accountId)
    {
        var keyHash = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(credentials.RevolutApiKey ?? "")));
        return $"{storeId}\0{credentials.RevolutEnvironment}\0{keyHash}\0{accountId}";
    }
}
