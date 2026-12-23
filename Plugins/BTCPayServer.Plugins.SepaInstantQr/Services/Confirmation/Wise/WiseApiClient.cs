#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Wise;

public sealed record WiseProfileInfo(long Id, string Type, string Name);

public sealed record WiseBalanceInfo(long Id, string Currency, string Type);

public sealed record WiseAccountDetailInfo(string Currency, string Iban, long? BalanceId);

public sealed record WiseWebhookSubscription(string Id);

/// <summary>
/// Raised when Wise requires Strong Customer Authentication (PSD2 / x-2fa-approval)
/// for balance statements and no RSA signing key is configured (or the key was rejected).
/// </summary>
public sealed class WiseScaRequiredException : Exception
{
    public WiseScaRequiredException(string message) : base(message) { }
}

/// <summary>
/// A Wise API call that came back with an error status. Names the kind of
/// request Wise refused, so a message can tell a refused balance read from a
/// refused statement instead of blaming the token for both.
/// </summary>
public sealed class WiseApiException : HttpRequestException
{
    public WiseApiException(HttpStatusCode statusCode, string operation, string? errorCode = null)
        : base(
            errorCode is null
                ? $"Wise API returned {(int)statusCode} for {operation}."
                : $"Wise API returned {(int)statusCode} for {operation} ({errorCode}).",
            null, statusCode)
    {
        Operation = operation;
        ErrorCode = errorCode;
    }

    public string Operation { get; }

    /// <summary>The short code Wise gave with the refusal, when it gave one.</summary>
    public string? ErrorCode { get; }
}

/// <summary>
/// Thin HTTP client for the Wise Business / Platform API (Bearer API token
/// authentication + automatic RSA-SHA256 SCA challenge-response on balance
/// statements). Supports both PROD and SANDBOX hosts.
/// </summary>
public partial class WiseApiClient
{
    public const string ProdBaseUrl = "https://api.wise.com";
    public const string SandboxBaseUrl = "https://api.wise-sandbox.com";

    // What a failed request was reading, as it appears in a message to the merchant.
    public const string ProfilesOperation = "profiles";
    public const string BalancesOperation = "balances";
    public const string AccountDetailsOperation = "account details";
    public const string StatementsOperation = "balance statements";
    public const string SubscriptionsOperation = "webhook subscriptions";

    [GeneratedRegex("^[A-Za-z0-9_-]{1,128}$")]
    private static partial Regex SafeIdPattern();

    private readonly IHttpClientFactory _httpClientFactory;

    public WiseApiClient(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    public static string BaseUrlFor(string? environment)
        => string.Equals(environment, "SANDBOX", StringComparison.OrdinalIgnoreCase)
            ? SandboxBaseUrl
            : ProdBaseUrl;

    internal static long ValidatePositiveId(long id, string paramName)
    {
        if (id <= 0)
            throw new ArgumentOutOfRangeException(paramName, "Wise numeric identifier must be positive.");
        return id;
    }

    internal static string ValidatePathId(string id, string paramName)
    {
        if (string.IsNullOrWhiteSpace(id) || !SafeIdPattern().IsMatch(id))
            throw new ArgumentException($"Invalid Wise identifier for {paramName}.", paramName);
        return id;
    }

    public async Task<IReadOnlyList<WiseProfileInfo>> GetProfilesAsync(
        SepaBackendCredentials credentials, CancellationToken cancellationToken)
    {
        JsonDocument doc;
        try
        {
            doc = await SendJsonAsync(credentials, HttpMethod.Get, "/v2/profiles", null, ProfilesOperation, allowScaRetry: false, cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            doc = await SendJsonAsync(credentials, HttpMethod.Get, "/v1/profiles", null, ProfilesOperation, allowScaRetry: false, cancellationToken);
        }

        using (doc)
        {
            var profiles = new List<WiseProfileInfo>();
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return profiles;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                if (!TryGetLong(item, "id", out var id) || id <= 0)
                    continue;

                var type = (GetString(item, "type") ?? "").ToUpperInvariant();
                var name = GetString(item, "fullName")
                    ?? (item.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object
                        ? GetString(details, "name") ?? $"{GetString(details, "firstName")} {GetString(details, "lastName")}".Trim()
                        : null)
                    ?? $"Profile {id}";
                profiles.Add(new WiseProfileInfo(id, type, name));
            }

            return profiles;
        }
    }

    public async Task<IReadOnlyList<WiseBalanceInfo>> GetBalancesAsync(
        SepaBackendCredentials credentials, long profileId, CancellationToken cancellationToken)
    {
        var safeProfileId = ValidatePositiveId(profileId, nameof(profileId));
        using var doc = await SendJsonAsync(
            credentials, HttpMethod.Get, $"/v4/profiles/{safeProfileId}/balances?types=STANDARD",
            null, BalancesOperation, allowScaRetry: false, cancellationToken);

        var balances = new List<WiseBalanceInfo>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return balances;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            if (!TryGetLong(item, "id", out var id) || id <= 0)
                continue;

            var currency = (GetString(item, "currency") ?? "").ToUpperInvariant();
            if (currency.Length != 3)
                continue;

            var type = (GetString(item, "type") ?? "STANDARD").ToUpperInvariant();
            balances.Add(new WiseBalanceInfo(id, currency, type));
        }

        return balances;
    }

    public async Task<IReadOnlyList<WiseAccountDetailInfo>> GetAccountDetailsAsync(
        SepaBackendCredentials credentials, long profileId, CancellationToken cancellationToken)
    {
        var safeProfileId = ValidatePositiveId(profileId, nameof(profileId));
        using var doc = await SendJsonAsync(
            credentials, HttpMethod.Get, $"/v1/profiles/{safeProfileId}/account-details",
            null, AccountDetailsOperation, allowScaRetry: false, cancellationToken);

        return ParseAccountDetails(doc.RootElement);
    }

    internal static IReadOnlyList<WiseAccountDetailInfo> ParseAccountDetails(JsonElement root)
    {
        var results = new List<WiseAccountDetailInfo>();
        if (root.ValueKind != JsonValueKind.Array)
            return results;

        var seen = new HashSet<(string Currency, string Iban)>();
        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            var currency = ExtractCurrencyCode(item);
            long? balanceId = TryGetLong(item, "balanceId", out var bId) && bId > 0 ? bId : null;

            foreach (var rawIban in ExtractIbans(item))
            {
                if (!IbanValidator.IsValid(rawIban))
                    continue;
                var normalized = IbanValidator.Normalize(rawIban);
                if (seen.Add((currency, normalized)))
                    results.Add(new WiseAccountDetailInfo(currency, normalized, balanceId));
            }
        }

        return results;
    }

    public Task<JsonDocument> GetBalanceStatementAsync(
        SepaBackendCredentials credentials,
        long profileId,
        long balanceId,
        string currency,
        DateTimeOffset intervalStartUtc,
        DateTimeOffset intervalEndUtc,
        CancellationToken cancellationToken)
    {
        var safeProfileId = ValidatePositiveId(profileId, nameof(profileId));
        var safeBalanceId = ValidatePositiveId(balanceId, nameof(balanceId));
        var cleanCurrency = (currency ?? "").Trim().ToUpperInvariant();
        if (cleanCurrency.Length != 3 || !cleanCurrency.All(char.IsAsciiLetter))
            throw new ArgumentException("Invalid ISO currency code.", nameof(currency));

        var start = Uri.EscapeDataString(intervalStartUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        var end = Uri.EscapeDataString(intervalEndUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        var path = $"/v1/profiles/{safeProfileId}/balance-statements/{safeBalanceId}/statement.json?currency={cleanCurrency}&intervalStart={start}&intervalEnd={end}&type=COMPACT";

        return SendJsonAsync(credentials, HttpMethod.Get, path, null, StatementsOperation, allowScaRetry: true, cancellationToken);
    }

    public async Task<WiseWebhookSubscription> CreateWebhookSubscriptionAsync(
        SepaBackendCredentials credentials,
        long profileId,
        string webhookUrl,
        CancellationToken cancellationToken)
    {
        var safeProfileId = ValidatePositiveId(profileId, nameof(profileId));
        var payload = JsonSerializer.Serialize(new
        {
            name = "BTCPay SEPA Instant QR",
            trigger_on = "balances#credit",
            delivery = new
            {
                version = "2.0.0",
                url = webhookUrl,
            },
        });

        using var doc = await SendJsonAsync(
            credentials, HttpMethod.Post, $"/v3/profiles/{safeProfileId}/subscriptions",
            payload, SubscriptionsOperation, allowScaRetry: false, cancellationToken);

        var id = GetString(doc.RootElement, "id");
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidOperationException("Wise webhook registration response did not include subscription id.");

        return new WiseWebhookSubscription(id!);
    }

    /// <summary>IDs of the profile's subscriptions that deliver to exactly this URL.</summary>
    public async Task<IReadOnlyList<string>> FindWebhookSubscriptionIdsByUrlAsync(
        SepaBackendCredentials credentials,
        long profileId,
        string webhookUrl,
        CancellationToken cancellationToken)
    {
        var safeProfileId = ValidatePositiveId(profileId, nameof(profileId));
        using var doc = await SendJsonAsync(
            credentials, HttpMethod.Get, $"/v3/profiles/{safeProfileId}/subscriptions",
            null, SubscriptionsOperation, allowScaRetry: false, cancellationToken);

        var ids = new List<string>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return ids;

        foreach (var subscription in doc.RootElement.EnumerateArray())
        {
            if (subscription.ValueKind != JsonValueKind.Object
                || !subscription.TryGetProperty("delivery", out var delivery)
                || delivery.ValueKind != JsonValueKind.Object)
                continue;

            var id = GetString(subscription, "id");
            if (!string.IsNullOrWhiteSpace(id)
                && string.Equals(GetString(delivery, "url"), webhookUrl, StringComparison.Ordinal))
                ids.Add(id!);
        }

        return ids;
    }

    public async Task DeleteWebhookSubscriptionAsync(
        SepaBackendCredentials credentials,
        long profileId,
        string subscriptionId,
        CancellationToken cancellationToken)
    {
        var safeProfileId = ValidatePositiveId(profileId, nameof(profileId));
        var safeSubId = ValidatePathId(subscriptionId, nameof(subscriptionId));
        var path = $"/v3/profiles/{safeProfileId}/subscriptions/{safeSubId}";

        using var response = await SendRawAsync(
            credentials, HttpMethod.Delete, path, null, ottToken: null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return;
        if (!response.IsSuccessStatusCode)
            throw new WiseApiException(
                response.StatusCode, SubscriptionsOperation,
                ExtractErrorCode(await response.Content.ReadAsStringAsync(cancellationToken)));
    }

    private async Task<JsonDocument> SendJsonAsync(
        SepaBackendCredentials credentials,
        HttpMethod method,
        string pathAndQuery,
        string? bodyJson,
        string operation,
        bool allowScaRetry,
        CancellationToken cancellationToken)
    {
        using var response = await SendRawAsync(
            credentials, method, pathAndQuery, bodyJson, ottToken: null, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Forbidden && allowScaRetry && TryExtractScaChallenge(response, out var ottToken))
        {
            if (!credentials.HasWiseScaKey)
            {
                throw new WiseScaRequiredException(
                    "Wise requires Strong Customer Authentication (SCA) for balance statements on this profile. Generate an RSA signing key in SEPA settings and upload the public key in Wise -> Settings -> API tokens -> Manage public keys.");
            }

            using var retryResponse = await SendRawAsync(
                credentials, method, pathAndQuery, bodyJson, ottToken: ottToken, cancellationToken);

            if (retryResponse.StatusCode == HttpStatusCode.Forbidden && TryExtractScaChallenge(retryResponse, out _))
            {
                throw new WiseScaRequiredException(
                    "Wise rejected the SCA RSA signature (403). Verify that the current SEPA SCA public key is uploaded in Wise -> Settings -> API tokens -> Manage public keys.");
            }

            return await ReadJsonOrThrowAsync(retryResponse, operation, cancellationToken);
        }

        return await ReadJsonOrThrowAsync(response, operation, cancellationToken);
    }

    private static async Task<JsonDocument> ReadJsonOrThrowAsync(
        HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        var raw = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new WiseApiException(response.StatusCode, operation, ExtractErrorCode(raw));

        return JsonDocument.Parse(raw);
    }

    // Words joined by "_", "." or "-", and no digit: an API token, a webhook
    // token or an id of any kind has digits in it and is not taken for a code.
    [GeneratedRegex(@"^[A-Za-z][A-Za-z_.\-]{0,39}$")]
    private static partial Regex ErrorCodePattern();

    /// <summary>
    /// The short code of a Wise error body (<c>errors[].code</c>, <c>code</c>
    /// or <c>error</c>), for the message and the log. Only a value shaped like
    /// a code is taken: the free text next to it can repeat the request, the
    /// webhook address with its token included, or the API token itself - and
    /// a code that is no word (it carries digits) is left out as well, so
    /// that no identifier can pass for one.
    /// </summary>
    internal static string? ExtractErrorCode(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            // The first value shaped like a code wins: one that is not is
            // passed over, it does not hide a usable code further on.
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
            {
                foreach (var error in errors.EnumerateArray())
                {
                    if (error.ValueKind == JsonValueKind.Object && AsErrorCode(GetString(error, "code")) is { } listed)
                        return listed;
                }
            }

            return AsErrorCode(GetString(root, "code")) ?? AsErrorCode(GetString(root, "error"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> SendRawAsync(
        SepaBackendCredentials credentials,
        HttpMethod method,
        string pathAndQuery,
        string? bodyJson,
        string? ottToken,
        CancellationToken cancellationToken)
    {
        if (!credentials.HasWiseApiToken)
            throw new InvalidOperationException("No Wise API token is configured.");

        var baseUrl = BaseUrlFor(credentials.WiseEnvironment);
        var fullUrl = baseUrl + pathAndQuery;

        using var request = new HttpRequestMessage(method, fullUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.WiseApiToken!.Trim());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(ottToken))
        {
            var signature = WiseCrypto.SignScaChallenge(credentials.WiseScaPrivateKeyPem!, ottToken!);
            request.Headers.TryAddWithoutValidation("x-2fa-approval", ottToken);
            request.Headers.TryAddWithoutValidation("X-Signature", signature);
        }

        if (bodyJson is not null)
            request.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

        var client = _httpClientFactory.CreateClient("SepaWise");
        return await client.SendAsync(request, cancellationToken);
    }

    private static bool TryExtractScaChallenge(HttpResponseMessage response, out string ottToken)
    {
        ottToken = "";
        if (!response.Headers.TryGetValues("x-2fa-approval", out var ottValues))
            return false;

        var token = ottValues.FirstOrDefault()?.Trim();
        if (string.IsNullOrWhiteSpace(token))
            return false;

        if (response.Headers.TryGetValues("x-2fa-approval-result", out var resultValues))
        {
            var result = resultValues.FirstOrDefault()?.Trim();
            if (!string.Equals(result, "REJECTED", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        ottToken = token;
        return true;
    }

    private static string ExtractCurrencyCode(JsonElement item)
    {
        if (item.TryGetProperty("currency", out var curr))
        {
            if (curr.ValueKind == JsonValueKind.String)
                return (curr.GetString() ?? "").Trim().ToUpperInvariant();
            if (curr.ValueKind == JsonValueKind.Object)
                return (GetString(curr, "code") ?? "").Trim().ToUpperInvariant();
        }
        return "";
    }

    private static IEnumerable<string> ExtractIbans(JsonElement item)
    {
        // Schema A: top-level iban / bankDetails.iban / internationalDetails.iban / localDetails.iban
        if (GetString(item, "iban") is { Length: > 0 } topIban)
            yield return topIban;

        foreach (var nestedName in new[] { "internationalDetails", "localDetails", "bankDetails" })
        {
            if (item.TryGetProperty(nestedName, out var nested) && nested.ValueKind == JsonValueKind.Object)
            {
                if (GetString(nested, "iban") is { Length: > 0 } nestedIban)
                    yield return nestedIban;
            }
        }

        // Schema B: Wise v1 /account-details receiveOptions[].details[] with type == "IBAN"
        if (item.TryGetProperty("receiveOptions", out var options) && options.ValueKind == JsonValueKind.Array)
        {
            foreach (var opt in options.EnumerateArray())
            {
                if (opt.ValueKind != JsonValueKind.Object)
                    continue;
                if (!opt.TryGetProperty("details", out var details) || details.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var detail in details.EnumerateArray())
                {
                    if (detail.ValueKind != JsonValueKind.Object)
                        continue;
                    var type = GetString(detail, "type");
                    var body = GetString(detail, "body") ?? GetString(detail, "value");
                    if (string.Equals(type, "IBAN", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(body))
                        yield return body!;
                }
            }
        }
    }

    private static string? AsErrorCode(string? value)
        => value is not null && ErrorCodePattern().IsMatch(value) ? value : null;

    private static string? GetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool TryGetLong(JsonElement element, string property, out long value)
    {
        value = 0;
        if (!element.TryGetProperty(property, out var prop))
            return false;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out value))
            return true;
        if (prop.ValueKind == JsonValueKind.String && long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return true;
        return false;
    }
}
