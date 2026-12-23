#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Revolut;

/// <summary>
/// A parsed, completed incoming credit from the Revolut Business API before
/// live account_id -> IBAN verification.
/// </summary>
public sealed record RevolutCredit(
    string TransactionId,
    string AccountId,
    string Reference,
    decimal Amount,
    string Currency,
    string RawJson,
    bool AmbiguousReference)
{
    public ConfirmedPayment ToConfirmedPayment(string? verifiedCreditorIban)
        => new(
            Reference,
            Amount,
            Currency,
            RawJson,
            DedupKey: $"revolut:{TransactionId}",
            IntegrityFailure: AmbiguousReference ? "ambiguous payment references" : null,
            CreditorIban: verifiedCreditorIban,
            BankOriginVerified: true);
}

/// <summary>
/// Maps Revolut Business API transaction payloads (both GET /api/1.0/transactions
/// and Webhook v2 data objects) into strictly validated incoming credits.
/// Per Revolut Business API docs, incoming SEPA/SWIFT bank credits carry type
/// "topup" and Revolut-to-Revolut incoming credits carry type "transfer". Only
/// those two types in state "completed" with a single positive leg and zero
/// debit/malformed legs qualify.
/// </summary>
public partial class RevolutTransactionProcessor
{
    private static readonly HashSet<string> AllowedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "topup",
        "transfer",
    };

    public IReadOnlyList<RevolutCredit> ParseTransactions(JsonDocument document)
    {
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        var items = new List<(DateTimeOffset SortAt, RevolutCredit Credit)>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            var credit = ParseTransaction(element);
            if (credit is null)
                continue;

            var sortAt = GetDateTime(element, "completed_at")
                         ?? GetDateTime(element, "created_at")
                         ?? DateTimeOffset.MinValue;
            items.Add((sortAt, credit));
        }

        return items.OrderBy(i => i.SortAt).Select(i => i.Credit).ToList();
    }

    public RevolutCredit? ParseTransaction(JsonElement transaction)
    {
        if (transaction.ValueKind != JsonValueKind.Object)
            return null;

        // Pending, created, declined, failed or reverted transactions never confirm.
        var state = GetString(transaction, "state");
        if (!string.Equals(state, "completed", StringComparison.OrdinalIgnoreCase))
            return null;

        // Strict allowlist: reject refunds, topup_return, exchanges, loans, fees, cards, or missing type.
        var type = GetString(transaction, "type");
        if (string.IsNullOrWhiteSpace(type) || !AllowedTypes.Contains(type!))
            return null;

        var id = GetString(transaction, "id");
        if (string.IsNullOrWhiteSpace(id))
            return null;

        if (!transaction.TryGetProperty("legs", out var legs) || legs.ValueKind != JsonValueKind.Array)
            return null;

        string? creditAccountId = null;
        decimal creditAmount = 0m;
        string? creditCurrency = null;
        var positiveLegs = 0;

        foreach (var leg in legs.EnumerateArray())
        {
            // Fail closed on any malformed leg so a debit leg can never be hidden.
            if (leg.ValueKind != JsonValueKind.Object)
                return null;

            var amount = GetDecimal(leg, "amount");
            if (amount is null)
                return null;

            if (amount.Value < 0m)
                return null; // Outgoing or internal own-account move (has a debit leg)

            if (amount.Value == 0m)
                continue;

            positiveLegs++;
            if (positiveLegs > 1)
                return null; // Ambiguous multi-credit transaction

            creditAccountId = GetString(leg, "account_id");
            creditAmount = amount.Value;
            creditCurrency = GetString(leg, "currency");
        }

        if (positiveLegs != 1
            || creditAmount <= 0m
            || string.IsNullOrWhiteSpace(creditAccountId)
            || string.IsNullOrWhiteSpace(creditCurrency))
            return null;

        var rawReference = GetString(transaction, "reference");
        var reference = ResolveReference(rawReference, out var ambiguous);
        if (reference is null)
            return null;

        return new RevolutCredit(
            id!.Trim(),
            creditAccountId!.Trim(),
            reference,
            creditAmount,
            creditCurrency!.Trim().ToUpperInvariant(),
            transaction.GetRawText(),
            ambiguous);
    }

    internal static string? ResolveReference(string? rawReference, out bool ambiguous)
        => RemittanceReference.Resolve(rawReference, out ambiguous);

    private static string? GetString(JsonElement obj, string property)
        => obj.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static decimal? GetDecimal(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var value))
            return null;

        const NumberStyles strictDecimal = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetDecimal(out var numeric) ? numeric : null,
            JsonValueKind.String when decimal.TryParse(
                value.GetString(), strictDecimal, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null,
        };
    }

    private static DateTimeOffset? GetDateTime(JsonElement obj, string property)
        => GetString(obj, property) is { } raw
           && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
}
