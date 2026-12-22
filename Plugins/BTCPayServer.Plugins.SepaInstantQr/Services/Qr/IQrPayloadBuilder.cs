namespace BTCPayServer.Plugins.SepaInstantQr.Services.Qr;

public interface IQrPayloadBuilder
{
    /// <summary>Country profile the builder serves: SK | CZ | EU.</summary>
    string Profile { get; }

    string Build(SepaQrRequest request);

    /// <summary>
    /// True when the format carries the payment reference only as the SEPA
    /// end-to-end id, outside the message the payee's bank shows.
    /// </summary>
    bool CarriesReferenceOnlyAsEndToEndId => false;
}
