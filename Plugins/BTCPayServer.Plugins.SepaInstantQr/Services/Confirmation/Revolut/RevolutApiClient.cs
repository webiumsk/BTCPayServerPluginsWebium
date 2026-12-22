#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Revolut;

public sealed record RevolutAccountInfo(string Id, string Name, string Currency, string State);

public sealed record RevolutWebhookSubscription(string Id, string SigningSecret);

/// <summary>
/// Thin HTTP client for the Revolut Business API (API key authentication with
/// optional Ed25519 request signing). Supports both SANDBOX and PROD hosts.
/// </summary>
public partial class RevolutApiClient
{
    public const string ProdBaseUrl = "https://b2b.revolut.com";
    public const string SandboxBaseUrl = "https://sandbox-b2b.revolut.com";

    [GeneratedRegex("^[A-Za-z0-9_-]{1,128}$")]
    private static partial Regex SafeIdPattern();

    private readonly IHttpClientFactory _httpClientFactory;

    public RevolutApiClient(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    internal static string ValidatePathId(string id, string paramName)
    {
        if (string.IsNullOrWhiteSpace(id) || !SafeIdPattern().IsMatch(id))
            throw new ArgumentException($"Invalid Revolut identifier for {paramName}.", paramName);
        return id;
    }

    public static string BaseUrlFor(string? environment)
        => string.Equals(environment, "SANDBOX", StringComparison.OrdinalIgnoreCase)
            ? SandboxBaseUrl
            : ProdBaseUrl;

    public async Task<IReadOnlyList<RevolutAccountInfo>> GetAccountsAsync(
        SepaBackendCredentials credentials, CancellationToken cancellationToken)
    {
        using var doc = await SendJsonAsync(credentials, HttpMethod.Get, "/api/1.0/accounts", null, null, cancellationToken);
        var accounts = new List<RevolutAccountInfo>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return accounts;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            var id = GetString(item, "id");
            if (string.IsNullOrWhiteSpace(id))
                continue;
            accounts.Add(new RevolutAccountInfo(
                id!,
                GetString(item, "name") ?? "",
                (GetString(item, "currency") ?? "").ToUpperInvariant(),
                (GetString(item, "state") ?? "").ToLowerInvariant()));
        }

        return accounts;
    }

    public async Task<IReadOnlyList<string>> GetAccountIbansAsync(
        SepaBackendCredentials credentials, string accountId, CancellationToken cancellationToken)
    {
        var safeId = ValidatePathId(accountId, nameof(accountId));
        using var doc = await SendJsonAsync(
            credentials, HttpMethod.Get, $"/api/1.0/accounts/{safeId}/bank-details", null, null, cancellationToken);

        var ibans = new List<string>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return ibans;

        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;
            var rawIban = GetString(entry, "iban");
            if (string.IsNullOrWhiteSpace(rawIban) || !IbanValidator.IsValid(rawIban))
                continue;

            var normalized = IbanValidator.Normalize(rawIban);
            if (!ibans.Contains(normalized))
                ibans.Add(normalized);
        }

        return ibans;
    }

    public async Task<JsonDocument> GetTransactionsAsync(
        SepaBackendCredentials credentials,
        DateTimeOffset fromUtc,
        string? type,
        int count,
        CancellationToken cancellationToken)
    {
        var parts = new List<string>
        {
            "from=" + Uri.EscapeDataString(fromUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)),
            "count=" + Math.Clamp(count, 1, 1000).ToString(CultureInfo.InvariantCulture),
        };
        if (!string.IsNullOrWhiteSpace(type))
            parts.Add("type=" + Uri.EscapeDataString(type));

        var query = string.Join('&', parts);
        return await SendJsonAsync(credentials, HttpMethod.Get, "/api/1.0/transactions", query, null, cancellationToken);
    }

    public async Task<JsonDocument?> GetTransactionAsync(
        SepaBackendCredentials credentials, string transactionId, CancellationToken cancellationToken)
    {
        var safeId = ValidatePathId(transactionId, nameof(transactionId));
        using var response = await SendRawAsync(
            credentials, HttpMethod.Get, $"/api/1.0/transaction/{safeId}", null, null, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    public async Task<RevolutWebhookSubscription> RegisterWebhookAsync(
        SepaBackendCredentials credentials,
        string webhookUrl,
        IReadOnlyList<string> events,
        CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(new { url = webhookUrl, events });
        using var doc = await SendJsonAsync(
            credentials, HttpMethod.Post, "/api/2.0/webhooks", null, body, cancellationToken);

        var id = GetString(doc.RootElement, "id");
        var secret = GetString(doc.RootElement, "signing_secret");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("Revolut webhook registration response did not include id and signing_secret.");

        return new RevolutWebhookSubscription(id!, secret!);
    }

    /// <summary>IDs of the webhooks Revolut holds for exactly this delivery URL.</summary>
    public async Task<IReadOnlyList<string>> FindWebhookIdsByUrlAsync(
        SepaBackendCredentials credentials, string webhookUrl, CancellationToken cancellationToken)
    {
        using var doc = await SendJsonAsync(
            credentials, HttpMethod.Get, "/api/2.0/webhooks", null, null, cancellationToken);

        var ids = new List<string>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return ids;

        foreach (var webhook in doc.RootElement.EnumerateArray())
        {
            var id = GetString(webhook, "id");
            if (!string.IsNullOrWhiteSpace(id)
                && string.Equals(GetString(webhook, "url"), webhookUrl, StringComparison.Ordinal))
                ids.Add(id!);
        }

        return ids;
    }

    public async Task DeleteWebhookAsync(
        SepaBackendCredentials credentials, string webhookId, CancellationToken cancellationToken)
    {
        var safeId = ValidatePathId(webhookId, nameof(webhookId));
        using var response = await SendRawAsync(
            credentials, HttpMethod.Delete, $"/api/2.0/webhooks/{safeId}", null, null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return;
        response.EnsureSuccessStatusCode();
    }

    private async Task<JsonDocument> SendJsonAsync(
        SepaBackendCredentials credentials,
        HttpMethod method,
        string path,
        string? query,
        string? bodyJson,
        CancellationToken cancellationToken)
    {
        using var response = await SendRawAsync(credentials, method, path, query, bodyJson, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private async Task<HttpResponseMessage> SendRawAsync(
        SepaBackendCredentials credentials,
        HttpMethod method,
        string path,
        string? query,
        string? bodyJson,
        CancellationToken cancellationToken)
    {
        if (!credentials.HasRevolutApiKey)
            throw new InvalidOperationException("Revolut API key is not configured.");

        var baseUrl = BaseUrlFor(credentials.RevolutEnvironment);
        var uri = string.IsNullOrEmpty(query) ? $"{baseUrl}{path}" : $"{baseUrl}{path}?{query}";
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.RevolutApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (bodyJson is not null)
            request.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

        if (credentials.HasRevolutSigningKey)
        {
            var timestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            var signature = RevolutCrypto.SignRequest(
                credentials.RevolutSigningPrivateKeyPem!,
                timestampMs,
                method.Method,
                path,
                query ?? string.Empty,
                bodyJson ?? string.Empty);
            request.Headers.TryAddWithoutValidation("Revolut-Api-Timestamp", timestampMs);
            request.Headers.TryAddWithoutValidation("Revolut-Api-Signature", signature);
        }

        // Buffer the body inside SendAsync so the client's 20 s timeout covers
        // it too - a response that stalls after its headers must not hold up
        // the shared polling loop.
        var client = _httpClientFactory.CreateClient("SepaRevolut");
        return await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
    }

    private static string? GetString(JsonElement obj, string property)
        => obj.ValueKind == JsonValueKind.Object
           && obj.TryGetProperty(property, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
