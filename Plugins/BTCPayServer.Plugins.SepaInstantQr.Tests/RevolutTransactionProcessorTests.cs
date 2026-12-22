using System.Linq;
using System.Text.Json;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Revolut;
using Xunit;

namespace BTCPayServer.Plugins.SepaInstantQr.Tests;

public class RevolutTransactionProcessorTests
{
    private static readonly RevolutTransactionProcessor Processor = new();

    private static JsonDocument Wrap(params object[] transactions)
        => JsonDocument.Parse(JsonSerializer.Serialize(transactions));

    [Theory]
    [InlineData("topup")]
    [InlineData("transfer")]
    public void Parses_completed_incoming_sepa_credit_with_qr_reference(string txType)
    {
        using var doc = Wrap(new
        {
            id = "tx-completed-1",
            type = txType,
            state = "completed",
            reference = "QR-ab29e346f1d841c8a95a63d857490818",
            completed_at = "2026-12-21T10:00:00Z",
            legs = new[]
            {
                new { account_id = "acc-eur-1", amount = 25.50m, currency = "EUR" },
            },
        });

        var credit = Assert.Single(Processor.ParseTransactions(doc));
        Assert.Equal("tx-completed-1", credit.TransactionId);
        Assert.Equal("acc-eur-1", credit.AccountId);
        Assert.Equal("QR-ab29e346f1d841c8a95a63d857490818", credit.Reference);
        Assert.Equal(25.50m, credit.Amount);
        Assert.Equal("EUR", credit.Currency);
        Assert.False(credit.AmbiguousReference);

        var confirmed = credit.ToConfirmedPayment("LT601010012345678901");
        Assert.Equal("revolut:tx-completed-1", confirmed.DedupKey);
        Assert.Equal("LT601010012345678901", confirmed.CreditorIban);
        Assert.True(confirmed.BankOriginVerified);
        Assert.Null(confirmed.IntegrityFailure);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("created")]
    [InlineData("declined")]
    [InlineData("failed")]
    [InlineData("reverted")]
    public void Ignores_non_completed_transaction_states(string state)
    {
        using var doc = Wrap(new
        {
            id = "tx-1",
            type = "transfer",
            state,
            reference = "QR-ab29e346f1d841c8a95a63d857490818",
            legs = new[] { new { account_id = "acc-1", amount = 10.00m, currency = "EUR" } },
        });

        Assert.Empty(Processor.ParseTransactions(doc));
    }

    [Fact]
    public void Skips_outgoing_internal_transfers_exchanges_and_cards()
    {
        using var doc = Wrap(
            new
            {
                id = "tx-outgoing",
                type = "transfer",
                state = "completed",
                reference = "QR-ab29e346f1d841c8a95a63d857490818",
                legs = new[] { new { account_id = "acc-1", amount = -10.00m, currency = "EUR" } },
            },
            new
            {
                id = "tx-internal-move",
                type = "transfer",
                state = "completed",
                reference = "QR-ab29e346f1d841c8a95a63d857490818",
                legs = new[]
                {
                    new { account_id = "acc-1", amount = -10.00m, currency = "EUR" },
                    new { account_id = "acc-2", amount = 10.00m, currency = "EUR" },
                },
            },
            new
            {
                id = "tx-exchange",
                type = "exchange",
                state = "completed",
                reference = "QR-ab29e346f1d841c8a95a63d857490818",
                legs = new[] { new { account_id = "acc-1", amount = 10.00m, currency = "EUR" } },
            },
            new
            {
                id = "tx-card",
                type = "card_payment",
                state = "completed",
                reference = "QR-ab29e346f1d841c8a95a63d857490818",
                legs = new[] { new { account_id = "acc-1", amount = 10.00m, currency = "EUR" } },
            });

        Assert.Empty(Processor.ParseTransactions(doc));
    }

    [Theory]
    [InlineData("refund")]
    [InlineData("topup_return")]
    [InlineData("transfer_return")]
    [InlineData("tax_refund")]
    [InlineData("charge_refund")]
    [InlineData("loan")]
    [InlineData("deposit")]
    [InlineData("fee")]
    [InlineData("exchange")]
    [InlineData("card_payment")]
    [InlineData(null)]
    public void Rejects_non_allowlisted_or_missing_transaction_types(string? txType)
    {
        using var doc = Wrap(new
        {
            id = "tx-disallowed",
            type = txType,
            state = "completed",
            reference = "QR-ab29e346f1d841c8a95a63d857490818",
            legs = new[] { new { account_id = "acc-1", amount = 10.00m, currency = "EUR" } },
        });

        Assert.Empty(Processor.ParseTransactions(doc));
    }

    [Fact]
    public void Fails_closed_on_malformed_legs_and_rejects_comma_amounts_or_overflow()
    {
        // Malformed non-object leg alongside a valid credit leg
        using var malformedLeg = JsonDocument.Parse(
            "[{\"id\":\"tx-m1\",\"type\":\"topup\",\"state\":\"completed\",\"reference\":\"QR-ab29e346f1d841c8a95a63d857490818\",\"legs\":[{\"account_id\":\"acc-1\",\"amount\":10.00,\"currency\":\"EUR\"},\"bad-leg\"]}]");
        Assert.Empty(Processor.ParseTransactions(malformedLeg));

        // Null-amount leg alongside a valid credit leg
        using var nullAmountLeg = JsonDocument.Parse(
            "[{\"id\":\"tx-m2\",\"type\":\"topup\",\"state\":\"completed\",\"reference\":\"QR-ab29e346f1d841c8a95a63d857490818\",\"legs\":[{\"account_id\":\"acc-1\",\"amount\":10.00,\"currency\":\"EUR\"},{\"account_id\":\"acc-2\",\"amount\":null,\"currency\":\"EUR\"}]}]");
        Assert.Empty(Processor.ParseTransactions(nullAmountLeg));

        // Comma-formatted string amount must not parse as 1050
        using var commaAmount = JsonDocument.Parse(
            "[{\"id\":\"tx-m3\",\"type\":\"topup\",\"state\":\"completed\",\"reference\":\"QR-ab29e346f1d841c8a95a63d857490818\",\"legs\":[{\"account_id\":\"acc-1\",\"amount\":\"10,50\",\"currency\":\"EUR\"}]}]");
        Assert.Empty(Processor.ParseTransactions(commaAmount));

        // Overflowing numeric literal must fail closed without throwing
        using var overflow = JsonDocument.Parse(
            "[{\"id\":\"tx-m4\",\"type\":\"topup\",\"state\":\"completed\",\"reference\":\"QR-ab29e346f1d841c8a95a63d857490818\",\"legs\":[{\"account_id\":\"acc-1\",\"amount\":1e100,\"currency\":\"EUR\"}]}]");
        Assert.Empty(Processor.ParseTransactions(overflow));
    }

    [Theory]
    [InlineData("1234567890", "1234567890", false)]
    [InlineData("/VS1234567890/SS/KS", "1234567890", false)]
    [InlineData("Payment QR-ab29e346f1d841c8a95a63d857490818", "QR-ab29e346f1d841c8a95a63d857490818", false)]
    [InlineData("QR-00000000000000000000000000000001 and QR-00000000000000000000000000000002", "QR-00000000000000000000000000000001", true)]
    [InlineData("QR-00000000000000000000000000000001 /VS1234567890", "QR-00000000000000000000000000000001", true)]
    [InlineData("/VS123/VS456/", "123", true)]
    [InlineData("/VS123/VS123/", "123", false)]
    // A bank that passes the text on in capitals, or in lower case throughout,
    // still names the reference as it was issued.
    [InlineData("PLATBA QR-AB29E346F1D841C8A95A63D857490818 DAKUJEME", "QR-ab29e346f1d841c8a95a63d857490818", false)]
    [InlineData("qr-ab29e346f1d841c8a95a63d857490818", "QR-ab29e346f1d841c8a95a63d857490818", false)]
    [InlineData("QR-ab29e346f1d841c8a95a63d857490818 QR-AB29E346F1D841C8A95A63D857490818", "QR-ab29e346f1d841c8a95a63d857490818", false)]
    public void Resolves_references_and_flags_ambiguity(string rawRef, string expectedRef, bool expectedAmbiguous)
    {
        var resolved = RevolutTransactionProcessor.ResolveReference(rawRef, out var ambiguous);
        Assert.Equal(expectedRef, resolved);
        Assert.Equal(expectedAmbiguous, ambiguous);
    }

    [Fact]
    public void Orders_transactions_chronologically()
    {
        using var doc = Wrap(
            new
            {
                id = "tx-2",
                type = "transfer",
                state = "completed",
                reference = "1234567892",
                completed_at = "2026-12-21T11:00:00Z",
                legs = new[] { new { account_id = "acc-1", amount = 2.00m, currency = "CZK" } },
            },
            new
            {
                id = "tx-1",
                type = "transfer",
                state = "completed",
                reference = "1234567891",
                completed_at = "2026-12-21T10:00:00Z",
                legs = new[] { new { account_id = "acc-1", amount = 1.00m, currency = "CZK" } },
            });

        var list = Processor.ParseTransactions(doc);
        Assert.Equal(["tx-1", "tx-2"], list.Select(c => c.TransactionId));
    }
}
