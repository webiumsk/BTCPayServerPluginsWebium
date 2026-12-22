#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Wise;

public sealed record WiseCredit(
    string BankEventId,
    string Reference,
    decimal Amount,
    string Currency,
    string? StatementCreditorIban);

/// <summary>
/// Parses Wise balance statement responses (GET /v1/profiles/{profileId}/balance-statements/{balanceId}/statement.json)
/// into normalized incoming credits. Only strict CREDIT movements of deposit/transfer
/// types with an explicit structured details.paymentReference are emitted - free-form
/// narrative descriptions are never scraped.
/// </summary>
public class WiseTransactionProcessor
{
    private static readonly HashSet<string> AllowedDetailTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "DEPOSIT",
        "TRANSFER",
        "MONEY_ADDED",
    };

    public IEnumerable<WiseCredit> ParseStatement(JsonDocument document, long balanceId, string? fallbackCurrency = null)
    {
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            yield break;

        var statementIban = ExtractStatementIban(root);
        var queryCurrency = root.TryGetProperty("query", out var query) && query.ValueKind == JsonValueKind.Object
            ? GetString(query, "currency")
            : null;
        var defaultCurrency = NormalizeCurrency(queryCurrency ?? fallbackCurrency);

        if (!root.TryGetProperty("transactions", out var transactions) || transactions.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var tx in transactions.EnumerateArray())
        {
            var credit = ParseTransaction(tx, balanceId, statementIban, defaultCurrency);
            if (credit is not null)
                yield return credit;
        }
    }

    private static WiseCredit? ParseTransaction(
        JsonElement tx, long balanceId, string? statementIban, string? defaultCurrency)
    {
        if (tx.ValueKind != JsonValueKind.Object)
            return null;

        var type = GetString(tx, "type");
        if (!string.Equals(type, "CREDIT", StringComparison.OrdinalIgnoreCase))
            return null;

        if (!tx.TryGetProperty("details", out var details) || details.ValueKind != JsonValueKind.Object)
            return null;

        var detailType = GetString(details, "type");
        if (string.IsNullOrWhiteSpace(detailType) || !AllowedDetailTypes.Contains(detailType!))
            return null;

        // Structured payment reference only - never scrape details.description.
        var reference = GetString(details, "paymentReference")?.Trim();
        if (string.IsNullOrWhiteSpace(reference) || reference.Length > 64)
            return null;

        if (!TryReadAmount(tx, defaultCurrency, out var amount, out var currency))
            return null;
        if (amount <= 0m || string.IsNullOrEmpty(currency))
            return null;

        var referenceNumber = GetString(tx, "referenceNumber")?.Trim();
        var date = GetString(tx, "date") ?? "";
        var eventId = !string.IsNullOrWhiteSpace(referenceNumber)
            ? $"wise:{balanceId}:{referenceNumber}"
            : $"wise:{balanceId}:{ComputeFallbackEventHash(date, amount, currency!, reference)}";

        return new WiseCredit(eventId, reference, amount, currency!, statementIban);
    }

    private static bool TryReadAmount(
        JsonElement tx, string? defaultCurrency, out decimal amount, out string? currency)
    {
        amount = 0m;
        currency = null;
        if (!tx.TryGetProperty("amount", out var amountProp))
            return false;

        if (amountProp.ValueKind == JsonValueKind.Object)
        {
            if (!TryGetDecimal(amountProp, "value", out amount))
                return false;
            currency = NormalizeCurrency(GetString(amountProp, "currency") ?? defaultCurrency);
            return currency is not null;
        }

        if (amountProp.ValueKind == JsonValueKind.Number && amountProp.TryGetDecimal(out amount))
        {
            currency = defaultCurrency;
            return currency is not null;
        }

        if (amountProp.ValueKind == JsonValueKind.String
            && decimal.TryParse(amountProp.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out amount))
        {
            currency = defaultCurrency;
            return currency is not null;
        }

        return false;
    }

    /// <summary>
    /// The receiving IBAN a statement names for its balance: bankDetails.iban,
    /// else request.iban. Shared with the backend test so both read it the same way.
    /// </summary>
    internal static string? ExtractStatementIban(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        if (root.TryGetProperty("bankDetails", out var bankDetails) && bankDetails.ValueKind == JsonValueKind.Object)
        {
            var raw = GetString(bankDetails, "iban");
            if (IbanValidator.IsValid(raw))
                return IbanValidator.Normalize(raw!);
        }

        if (root.TryGetProperty("request", out var request) && request.ValueKind == JsonValueKind.Object)
        {
            var raw = GetString(request, "iban");
            if (IbanValidator.IsValid(raw))
                return IbanValidator.Normalize(raw!);
        }

        return null;
    }

    private static string? NormalizeCurrency(string? raw)
    {
        var clean = raw?.Trim().ToUpperInvariant();
        return clean is { Length: 3 } ? clean : null;
    }

    private static string ComputeFallbackEventHash(string date, decimal amount, string currency, string reference)
    {
        var raw = $"{date}|{amount.ToString("0.00", CultureInfo.InvariantCulture)}|{currency}|{reference}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..32];
    }

    private static string? GetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool TryGetDecimal(JsonElement element, string property, out decimal value)
    {
        value = 0m;
        if (!element.TryGetProperty(property, out var prop))
            return false;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out value))
            return true;
        if (prop.ValueKind == JsonValueKind.String
            && decimal.TryParse(prop.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value))
            return true;
        return false;
    }
}
