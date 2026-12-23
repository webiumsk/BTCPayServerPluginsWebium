#nullable enable
using System.Linq;
using System.Text.Json;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Wise;
using Xunit;

namespace BTCPayServer.Plugins.SepaInstantQr.Tests;

public class WiseTransactionProcessorTests
{
    private readonly WiseTransactionProcessor _processor = new();

    [Fact]
    public void ParseStatement_EmitsStructuredDepositAndTransferCredits_WithBankDetailsIban()
    {
        const string json = """
        {
          "bankDetails": { "iban": "BE68 5390 0754 7034" },
          "query": { "currency": "EUR" },
          "transactions": [
            {
              "type": "CREDIT",
              "date": "2026-12-21T10:15:30.000Z",
              "amount": { "value": 42.50, "currency": "EUR" },
              "referenceNumber": "IN-987654",
              "details": {
                "type": "DEPOSIT",
                "description": "Received money from Alice",
                "paymentReference": "SEPA2026ABC01"
              }
            },
            {
              "type": "CREDIT",
              "date": "2026-12-21T10:20:00.000Z",
              "amount": 15.00,
              "referenceNumber": "TR-555555",
              "details": {
                "type": "TRANSFER",
                "description": "Wise transfer",
                "paymentReference": "SEPA2026ABC02"
              }
            }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var credits = _processor.ParseStatement(doc, balanceId: 111, fallbackCurrency: "EUR").ToList();

        Assert.Equal(2, credits.Count);
        Assert.Equal("wise:111:IN-987654", credits[0].BankEventId);
        Assert.Equal("SEPA2026ABC01", credits[0].Reference);
        Assert.Equal(42.50m, credits[0].Amount);
        Assert.Equal("EUR", credits[0].Currency);
        Assert.Equal(["BE68539007547034"], credits[0].StatementCreditorIbans);

        Assert.Equal("wise:111:TR-555555", credits[1].BankEventId);
        Assert.Equal("SEPA2026ABC02", credits[1].Reference);
        Assert.Equal(15.00m, credits[1].Amount);
        Assert.Equal("EUR", credits[1].Currency);
    }

    [Fact]
    public void ParseStatement_SupportsMoneyAdded_StringAmount_FallbackEventId_AndRejectsOverlongReference()
    {
        var tooLongRef = new string('X', 65);
        var json = $$"""
        {
          "query": { "currency": "EUR" },
          "transactions": [
            {
              "type": "CREDIT",
              "date": "2026-12-21T10:25:00.000Z",
              "amount": "19.95",
              "details": {
                "type": "MONEY_ADDED",
                "paymentReference": "SEPA-MONEY-ADDED"
              }
            },
            {
              "type": "CREDIT",
              "date": "2026-12-21T10:30:00.000Z",
              "amount": { "value": "5.00", "currency": "EUR" },
              "referenceNumber": "OVERLONG-1",
              "details": {
                "type": "DEPOSIT",
                "paymentReference": "{{tooLongRef}}"
              }
            }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var credits = _processor.ParseStatement(doc, balanceId: 77, fallbackCurrency: "EUR").ToList();

        Assert.Single(credits);
        Assert.Equal("SEPA-MONEY-ADDED", credits[0].Reference);
        Assert.Equal(19.95m, credits[0].Amount);
        Assert.StartsWith("wise:77:", credits[0].BankEventId);
        Assert.True(credits[0].BankEventId.Length > "wise:77:".Length);
    }

    [Fact]
    public void ParseStatement_IgnoresDebits_DisallowedTypes_AndUnstructuredDescriptions()
    {
        const string json = """
        {
          "query": { "currency": "EUR" },
          "transactions": [
            {
              "type": "DEBIT",
              "amount": { "value": -10.00, "currency": "EUR" },
              "referenceNumber": "OUT-1",
              "details": { "type": "TRANSFER", "paymentReference": "SEPA1" }
            },
            {
              "type": "CREDIT",
              "amount": { "value": 10.00, "currency": "EUR" },
              "referenceNumber": "CONV-1",
              "details": { "type": "CONVERSION", "paymentReference": "SEPA2" }
            },
            {
              "type": "CREDIT",
              "amount": { "value": 10.00, "currency": "EUR" },
              "referenceNumber": "CARD-1",
              "details": { "type": "CARD", "paymentReference": "SEPA3" }
            },
            {
              "type": "CREDIT",
              "amount": { "value": 10.00, "currency": "EUR" },
              "referenceNumber": "DESC-ONLY",
              "details": {
                "type": "DEPOSIT",
                "description": "Payment SEPA4 without structured paymentReference"
              }
            },
            {
              "type": "CREDIT",
              "amount": { "value": 0.00, "currency": "EUR" },
              "referenceNumber": "ZERO-1",
              "details": { "type": "DEPOSIT", "paymentReference": "SEPA5" }
            }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var credits = _processor.ParseStatement(doc, balanceId: 111, fallbackCurrency: "EUR").ToList();
        Assert.Empty(credits);
    }

    [Theory]
    // The shape the parser was written for.
    [InlineData("""{"bankDetails":{"iban":"BE68 5390 0754 7034"}}""", "BE68539007547034")]
    // A list of bank details, each with its account numbers by type.
    [InlineData("""{"bankDetails":[{"accountNumbers":[{"accountType":"IBAN","accountNumber":"BE68 5390 0754 7034"}],"bankCodes":[{"scheme":"Swift/BIC","value":"TRWIBEB1XXX"}]}]}""", "BE68539007547034")]
    // Several IBANs of one balance stay in Wise's order, each once.
    [InlineData("""{"bankDetails":[{"accountNumbers":[{"accountType":"iban","accountNumber":"DE89370400440532013000"}]},{"iban":"BE68539007547034"},{"iban":"DE89 3704 0044 0532 0130 00"}]}""", "DE89370400440532013000,BE68539007547034")]
    // An account number of another type is not an IBAN, whatever it looks like.
    [InlineData("""{"bankDetails":[{"accountNumbers":[{"accountType":"ACCOUNT_NUMBER","accountNumber":"BE68539007547034"}]}]}""", "")]
    // request.iban counts only when bankDetails names none.
    [InlineData("""{"bankDetails":null,"request":{"iban":"BE68539007547034"}}""", "BE68539007547034")]
    [InlineData("""{"bankDetails":{"iban":"DE89370400440532013000"},"request":{"iban":"BE68539007547034"}}""", "DE89370400440532013000")]
    [InlineData("""{"bankDetails":"BE68539007547034"}""", "")]
    [InlineData("""{"transactions":[]}""", "")]
    public void ExtractStatementIbans_ReadsEveryShapeOfBankDetails(string json, string expected)
    {
        using var doc = JsonDocument.Parse(json);

        var ibans = WiseTransactionProcessor.ExtractStatementIbans(doc.RootElement);

        Assert.Equal(expected, string.Join(",", ibans));
    }

    [Theory]
    [InlineData("""{"transactions":[]}""", "absent")]
    [InlineData("""{"bankDetails":null}""", "null")]
    [InlineData("""{"bankDetails":[]}""", "empty list")]
    [InlineData("""{"bankDetails":{"accountHolder":"Secret Name","swift":"TRWIBEB1XXX"}}""", "object with accountHolder, swift")]
    [InlineData("""{"bankDetails":[{"address":{"city":"Brussels"},"deprecated":false},{"x":1}]}""", "list of 2, the first with address, deprecated")]
    public void DescribeBankDetailsShape_NamesPropertiesButNoValues(string json, string expected)
    {
        using var doc = JsonDocument.Parse(json);

        Assert.Equal(expected, WiseTransactionProcessor.DescribeBankDetailsShape(doc.RootElement));
    }

    [Theory]
    // The reference alone, as the EPC code sends it.
    [InlineData("QR-ab29e346f1d841c8a95a63d857490818", "QR-ab29e346f1d841c8a95a63d857490818", false)]
    // Leading the merchant's message, as the Slovak codes send it for Wise.
    [InlineData("QR-ab29e346f1d841c8a95a63d857490818 Dakujeme za nakup v nasej kaviarni na rohu ulice", "QR-ab29e346f1d841c8a95a63d857490818", false)]
    [InlineData("  PLATBA QR-AB29E346F1D841C8A95A63D857490818  ", "QR-ab29e346f1d841c8a95a63d857490818", false)]
    // Two references in one text are never guessed between.
    [InlineData("QR-00000000000000000000000000000001 QR-00000000000000000000000000000002", "QR-00000000000000000000000000000001", true)]
    // A text of no known shape is the reference as a whole.
    [InlineData("SEPA2026ABC01", "SEPA2026ABC01", false)]
    public void ParseStatement_FindsTheReferenceInTheRemittanceText(string paymentReference, string expected, bool ambiguous)
    {
        var json = "{\"query\":{\"currency\":\"EUR\"},\"transactions\":[{\"type\":\"CREDIT\",\"amount\":{\"value\":12.5,\"currency\":\"EUR\"},"
            + "\"referenceNumber\":\"IN-1\",\"details\":{\"type\":\"DEPOSIT\",\"paymentReference\":\"" + paymentReference + "\"}}]}";
        using var doc = JsonDocument.Parse(json);

        var credit = Assert.Single(_processor.ParseStatement(doc, balanceId: 111, fallbackCurrency: "EUR"));

        Assert.Equal(expected, credit.Reference);
        Assert.Equal(ambiguous, credit.AmbiguousReference);
    }

    [Fact]
    public void A_longer_identifier_is_not_cut_down_to_a_reference()
    {
        const string longer = "QR-ab29e346f1d841c8a95a63d857490818f";

        Assert.Null(RemittanceReference.Resolve(longer, out var ambiguous));
        Assert.False(ambiguous);
        Assert.Null(RemittanceReference.Resolve("QR-AB29E346F1D841C8A95A63D857490818F1 thanks", out _));
        // Followed by anything that is not a hex digit it is a reference.
        Assert.Equal("QR-ab29e346f1d841c8a95a63d857490818",
            RemittanceReference.Resolve("QR-ab29e346f1d841c8a95a63d857490818/thanks", out _));

        // Wise then has the text as a whole, which names no request.
        var json = "{\"query\":{\"currency\":\"EUR\"},\"transactions\":[{\"type\":\"CREDIT\",\"amount\":{\"value\":1,\"currency\":\"EUR\"},"
            + "\"referenceNumber\":\"IN-1\",\"details\":{\"type\":\"DEPOSIT\",\"paymentReference\":\"" + longer + "\"}}]}";
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(longer, Assert.Single(_processor.ParseStatement(doc, balanceId: 111, fallbackCurrency: "EUR")).Reference);
    }

    [Fact]
    public void Credits_without_a_reference_number_are_told_apart_by_their_whole_text()
    {
        static string Credit(string paymentReference)
            => "{\"type\":\"CREDIT\",\"date\":\"2026-12-21T10:00:00Z\",\"amount\":{\"value\":5,\"currency\":\"EUR\"},"
               + "\"details\":{\"type\":\"DEPOSIT\",\"paymentReference\":\"" + paymentReference + "\"}}";
        const string reference = "QR-ab29e346f1d841c8a95a63d857490818";
        var json = "{\"query\":{\"currency\":\"EUR\"},\"transactions\":["
            + Credit(reference + " first") + "," + Credit(reference + " second") + "," + Credit(reference + " first") + "]}";
        using var doc = JsonDocument.Parse(json);

        var credits = _processor.ParseStatement(doc, balanceId: 111, fallbackCurrency: "EUR").ToList();

        Assert.Equal(3, credits.Count);
        Assert.All(credits, credit => Assert.Equal(reference, credit.Reference));
        Assert.NotEqual(credits[0].BankEventId, credits[1].BankEventId);
        // The same line read twice is the same event.
        Assert.Equal(credits[0].BankEventId, credits[2].BankEventId);
    }
}
