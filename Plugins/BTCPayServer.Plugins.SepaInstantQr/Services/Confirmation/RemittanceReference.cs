#nullable enable
using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation;

/// <summary>
/// Finds this plugin's payment reference in the remittance text a bank
/// reports for an incoming transfer. Banks that report only that text (Wise,
/// Revolut) deliver the reference surrounded by whatever else the payer or
/// the merchant's message put there, so it is picked out by its shape instead
/// of compared as a whole.
/// </summary>
public static partial class RemittanceReference
{
    // Either case: banks pass remittance text on in capitals as often as not.
    // Exactly 32 digits: a longer run is another identifier, not a reference
    // with something appended, so its first 32 digits are not taken for one.
    [GeneratedRegex(@"QR-[0-9a-f]{32}(?![0-9a-f])", RegexOptions.IgnoreCase)]
    private static partial Regex EndToEndPattern();

    // Lookahead: the closing slash also opens the next /VS, so "/VS1/VS2/"
    // must yield both symbols and be flagged ambiguous.
    [GeneratedRegex(@"/VS([0-9]{1,10})(?=/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex StructuredVsPattern();

    [GeneratedRegex(@"^\d{1,10}$")]
    private static partial Regex PlainVsPattern();

    /// <summary>
    /// The reference the text carries, or null when it carries none of a known
    /// shape. <paramref name="ambiguous"/> is set when it carries more than
    /// one - such a credit goes to manual review instead of being guessed.
    /// </summary>
    public static string? Resolve(string? remittanceText, out bool ambiguous)
    {
        ambiguous = false;
        if (string.IsNullOrWhiteSpace(remittanceText))
            return null;

        var trimmed = remittanceText.Trim();

        // Back into the shape the reference was issued in ("QR-" + lowercase
        // hex), so that a bank's change of case does not hide it from matching.
        var e2eMatches = EndToEndPattern().Matches(trimmed)
            .Select(m => "QR-" + m.Value[3..].ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var structuredMatches = StructuredVsPattern().Matches(trimmed)
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        // Cross-format ambiguity (both a QR- E2E and a /VS... reference in one
        // payment reference) routes to manual review instead of guessing.
        if (e2eMatches.Length > 0 && structuredMatches.Length > 0)
        {
            ambiguous = true;
            return e2eMatches[0];
        }

        if (e2eMatches.Length > 0)
        {
            ambiguous = e2eMatches.Length > 1;
            return e2eMatches[0];
        }

        if (structuredMatches.Length > 0)
        {
            ambiguous = structuredMatches.Length > 1;
            return structuredMatches[0];
        }

        if (PlainVsPattern().IsMatch(trimmed))
            return trimmed;

        return null;
    }

    /// <summary>
    /// The message to put into a QR code whose format carries the reference
    /// only as the end-to-end id: the reference first, so that it survives a
    /// length cut, then the merchant's own message.
    /// </summary>
    public static string WithReference(string reference, string? merchantMessage)
        => string.IsNullOrWhiteSpace(merchantMessage)
            ? reference
            : reference + " " + merchantMessage.Trim();
}
