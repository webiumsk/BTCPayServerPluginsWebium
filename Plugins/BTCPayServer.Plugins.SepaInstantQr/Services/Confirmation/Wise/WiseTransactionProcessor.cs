#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Wise;

public sealed record WiseCredit(
    string BankEventId,
    string Reference,
    decimal Amount,
    string Currency,
    IReadOnlyList<string> StatementCreditorIbans,
    // The remittance text names more than one payment reference: never settled.
    bool AmbiguousReference = false);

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

        var statementIbans = ExtractStatementIbans(root);
        var queryCurrency = root.TryGetProperty("query", out var query) && query.ValueKind == JsonValueKind.Object
            ? GetString(query, "currency")
            : null;
        var defaultCurrency = NormalizeCurrency(queryCurrency ?? fallbackCurrency);

        if (!root.TryGetProperty("transactions", out var transactions) || transactions.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var tx in transactions.EnumerateArray())
        {
            var credit = ParseTransaction(tx, balanceId, statementIbans, defaultCurrency);
            if (credit is not null)
                yield return credit;
        }
    }

    private static WiseCredit? ParseTransaction(
        JsonElement tx, long balanceId, IReadOnlyList<string> statementIbans, string? defaultCurrency)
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
        // The field is the remittance text of the transfer: the reference may
        // stand in it alone or next to the merchant's message, so it is picked
        // out by its shape; a text of no known shape is taken as a whole.
        var remittance = GetString(details, "paymentReference")?.Trim();
        var reference = RemittanceReference.Resolve(remittance, out var ambiguousReference) ?? remittance;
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
            // The whole text, not the reference picked out of it: two credits
            // of one reference that differ only in the rest of the text are
            // two events, not one delivered twice.
            : $"wise:{balanceId}:{ComputeFallbackEventHash(date, amount, currency!, remittance ?? reference)}";

        return new WiseCredit(eventId, reference, amount, currency!, statementIbans, ambiguousReference);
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
    /// <summary>
    /// The receiving IBANs a statement names for its own balance, normalized,
    /// in the order Wise lists them. Wise documents <c>bankDetails</c> only as
    /// "object or null", so both shapes seen in practice are read: an object
    /// with <c>iban</c>, and a list of bank details whose <c>accountNumbers</c>
    /// carry an entry of type IBAN. <c>request.iban</c> counts only when
    /// bankDetails names none.
    /// </summary>
    internal static IReadOnlyList<string> ExtractStatementIbans(JsonElement root)
    {
        var ibans = new List<string>();
        if (root.ValueKind != JsonValueKind.Object)
            return ibans;

        if (root.TryGetProperty("bankDetails", out var bankDetails))
        {
            if (bankDetails.ValueKind == JsonValueKind.Object)
                AddBankDetailIbans(bankDetails, ibans);
            else if (bankDetails.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in bankDetails.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object)
                        AddBankDetailIbans(entry, ibans);
                }
            }
        }

        if (ibans.Count == 0
            && root.TryGetProperty("request", out var request) && request.ValueKind == JsonValueKind.Object)
            AddIban(GetString(request, "iban"), ibans);

        return ibans;
    }

    private static void AddBankDetailIbans(JsonElement bankDetail, List<string> ibans)
    {
        AddIban(GetString(bankDetail, "iban"), ibans);

        if (!bankDetail.TryGetProperty("accountNumbers", out var numbers) || numbers.ValueKind != JsonValueKind.Array)
            return;

        foreach (var number in numbers.EnumerateArray())
        {
            if (number.ValueKind == JsonValueKind.Object
                && string.Equals(GetString(number, "accountType"), "IBAN", StringComparison.OrdinalIgnoreCase))
                AddIban(GetString(number, "accountNumber"), ibans);
        }
    }

    private static void AddIban(string? raw, List<string> ibans)
    {
        if (!IbanValidator.IsValid(raw))
            return;

        var normalized = IbanValidator.Normalize(raw!);
        if (!ibans.Contains(normalized, StringComparer.Ordinal))
            ibans.Add(normalized);
    }

    /// <summary>
    /// The shape of a statement's <c>bankDetails</c> by property names only -
    /// no values - for a message that has to say why no receiving IBAN was found.
    /// </summary>
    internal static string DescribeBankDetailsShape(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("bankDetails", out var bankDetails))
            return "absent";

        return bankDetails.ValueKind switch
        {
            JsonValueKind.Null => "null",
            JsonValueKind.Object => $"object with {PropertyNames(bankDetails)}",
            JsonValueKind.Array when bankDetails.GetArrayLength() == 0 => "empty list",
            JsonValueKind.Array => bankDetails[0].ValueKind == JsonValueKind.Object
                ? $"list of {bankDetails.GetArrayLength()}, the first with {PropertyNames(bankDetails[0])}"
                : $"list of {bankDetails.GetArrayLength()}",
            _ => bankDetails.ValueKind.ToString().ToLowerInvariant(),
        };

        static string PropertyNames(JsonElement element)
        {
            var names = element.EnumerateObject()
                .Select(p => p.Name)
                .Where(n => n.Length <= 40 && n.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                .Take(12)
                .ToList();
            return names.Count == 0 ? "no properties" : string.Join(", ", names);
        }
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
