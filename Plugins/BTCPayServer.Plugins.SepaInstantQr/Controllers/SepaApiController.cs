#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.SepaInstantQr.Data;
using BTCPayServer.Plugins.SepaInstantQr.Data.Entities;
using BTCPayServer.Plugins.SepaInstantQr.Models;
using BTCPayServer.Plugins.SepaInstantQr.PaymentHandler;
using BTCPayServer.Plugins.SepaInstantQr.Services;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Nop;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Revolut;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Wise;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.SepaInstantQr.Controllers;

/// <summary>
/// Greenfield API for managing SEPA Instant QR from external control
/// panels (satflux). Authenticated with a store-scoped API key holding the
/// CanModifyStoreSettings permission - the same trust level as the
/// cookie-auth settings UI. Certificate material travels only inbound;
/// responses expose the *Set flag and the parsed identity, never secrets.
/// </summary>
[ApiController]
[Route("api/v1/stores/{storeId}/plugins/sepa-instant-qr")]
[Authorize(Policy = Policies.CanModifyStoreSettings,
           AuthenticationSchemes = AuthenticationSchemes.Greenfield)]
public class SepaApiController : ControllerBase
{
    private readonly StoreRepository _storeRepository;
    private readonly SepaConfigService _configService;
    private readonly SepaCertificateService _certificateService;
    private readonly SepaDbContextFactory _dbContextFactory;
    private readonly SepaMatchingService _matchingService;
    private readonly PaymentMethodHandlerDictionary _handlers;
    private readonly NopPublicClient _nopPublicClient;
    private readonly RevolutApiClient _revolutApiClient;
    private readonly WiseApiClient _wiseApiClient;
    private readonly ILogger<SepaApiController>? _logger;
    private readonly WiseAccountDirectory _wiseAccountDirectory;
    private readonly SepaWebhookDestinations _webhookDestinations;
    private readonly Dictionary<string, IPaymentConfirmationSource> _confirmationSources;

    public SepaApiController(
        StoreRepository storeRepository,
        SepaConfigService configService,
        SepaCertificateService certificateService,
        SepaDbContextFactory dbContextFactory,
        SepaMatchingService matchingService,
        PaymentMethodHandlerDictionary handlers,
        NopPublicClient nopPublicClient,
        RevolutApiClient revolutApiClient,
        WiseApiClient wiseApiClient,
        WiseAccountDirectory wiseAccountDirectory,
        IEnumerable<IPaymentConfirmationSource> confirmationSources,
        ISettingsAccessor<ServerSettings> serverSettings,
        IConfiguration configuration,
        ILogger<SepaApiController>? logger = null)
    {
        _logger = logger;
        _webhookDestinations = new SepaWebhookDestinations(serverSettings, configuration);
        _storeRepository = storeRepository;
        _configService = configService;
        _certificateService = certificateService;
        _dbContextFactory = dbContextFactory;
        _matchingService = matchingService;
        _handlers = handlers;
        _nopPublicClient = nopPublicClient;
        _revolutApiClient = revolutApiClient;
        _wiseApiClient = wiseApiClient;
        _wiseAccountDirectory = wiseAccountDirectory;
        _confirmationSources = confirmationSources.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
    }

    // A caller that hides the detail of a 502 (a panel in front of this API
    // shows "server error" for all of them) leaves the operator with nothing
    // to go by, so what the bank answered is written to the server log too.
    // The message carries a status, the kind of request and the bank's error
    // code - no address, token or response text.
    // What a caller is told about a request the bank did not carry out, as
    // the `code` of the problem: a caller that cannot show the text of a 502
    // can still say which of the three it was.
    internal const string BankUnauthorizedCode = "sepa-bank-unauthorized";
    internal const string BankRefusedCode = "sepa-bank-refused";
    internal const string BankUnavailableCode = "sepa-bank-unavailable";

    private const string WiseWebhookTokenHint =
        " Wise does not let this API token manage webhooks - a full access token is needed for that."
        + " Payments are still confirmed by polling.";

    // 401 and 403 are the bank refusing the credentials for this request; any
    // other status is the bank refusing the request itself; no status at all
    // means no usable answer came back (network, timeout, malformed reply).
    internal static string BankFailureCode(Exception ex)
        => (ex as HttpRequestException)?.StatusCode switch
        {
            System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden => BankUnauthorizedCode,
            null => BankUnavailableCode,
            _ => BankRefusedCode,
        };

    // The 502 of a bank that did not carry a request out. Next to the text it
    // names the bank, the kind of failure, and - when the bank answered - its
    // status and short error code, each as a member of its own.
    private ObjectResult BankProblem(string bank, Exception ex, string detail)
    {
        var extensions = new Dictionary<string, object?>
        {
            ["code"] = BankFailureCode(ex),
            ["bank"] = bank,
        };
        if ((ex as HttpRequestException)?.StatusCode is { } status)
            extensions["bankStatus"] = (int)status;
        if (ex is WiseApiException { ErrorCode: { } errorCode })
            extensions["bankErrorCode"] = errorCode;

        return Problem(statusCode: 502, detail: detail, extensions: extensions);
    }

    private void LogBankRefusal(string what, string storeId, Exception ex)
        => _logger?.LogWarning(
            "SEPA Instant QR: {What} failed for store {StoreId}: {Reason} ({ExceptionType})",
            what, storeId, ex.Message, ex.GetType().Name);

    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings(string storeId, CancellationToken cancellationToken)
    {
        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        return Ok(Map(settings));
    }

    [HttpPut("settings")]
    [SerializeStoreWrites]
    public async Task<IActionResult> UpdateSettings(
        string storeId, [FromBody] SepaUpdateSettingsRequest request, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);
        if (!IbanValidator.IsValid(request.Iban))
            return Problem(statusCode: 400, detail: "The IBAN is not valid (checksum failed).");

        var store = await _storeRepository.FindStore(storeId);
        if (store is null)
            return NotFound();

        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken)
                       ?? new SepaStoreSettings { StoreId = storeId };
        var previousIban = settings.Iban;
        settings.Enabled = request.Enabled;
        settings.CountryProfile = request.CountryProfile.ToUpperInvariant();
        settings.Iban = IbanValidator.Normalize(request.Iban);
        settings.Beneficiary = request.Beneficiary.Trim();
        settings.Bic = string.IsNullOrWhiteSpace(request.Bic) ? null : request.Bic.Trim().ToUpperInvariant();
        settings.Message = string.IsNullOrWhiteSpace(request.Message) ? null : request.Message.Trim();
        settings.ConfirmationBackend = request.ConfirmationBackend;
        settings.SkQrVariant = request.SkQrVariant;
        settings.CheckoutConfirmEnabled = request.CheckoutConfirmEnabled;
        settings.AmountTolerance = request.AmountTolerance;

        if (!_confirmationSources.ContainsKey(request.ConfirmationBackend))
            return Problem(statusCode: 400,
                detail: $"Unknown confirmation backend '{request.ConfirmationBackend}'.");

        if (request.ConfirmationBackend.StartsWith("nop-", StringComparison.Ordinal)
            && string.IsNullOrEmpty(settings.NopVatsk))
            return Problem(statusCode: 400,
                detail: "NOP backends need the eKasa cash-register certificate - upload it first (POST certificate).");

        if (request.ConfirmationBackend == Services.Confirmation.Fio.FioSource.BackendId
            && !_configService.GetCredentials(settings).HasFioToken)
            return Problem(statusCode: 400,
                detail: "The Fio backend needs an API token - store it first (POST fio-token).");

        if (request.ConfirmationBackend == RevolutSource.BackendId
            && !_configService.GetCredentials(settings).HasRevolutApiKey)
            return Problem(statusCode: 400,
                detail: "The Revolut backend needs an API key - store it first (POST revolut/credentials).");

        if (request.ConfirmationBackend == WiseSource.BackendId
            && !_configService.GetCredentials(settings).HasWiseApiToken)
            return Problem(statusCode: 400,
                detail: "The Wise backend needs an API token - store it first (POST wise/credentials).");

        // Environment changes without re-uploading material go through the
        // certificate service so the encrypted blob stays consistent; an
        // omitted nopEnvironment keeps the stored one instead of silently
        // resetting a PROD store to INT.
        var existingCredentials = _configService.GetCredentials(settings);
        var environment = request.NopEnvironment ?? existingCredentials.NopEnvironment;
        var error = _certificateService.Apply(settings,
            new SepaCertificateUpload(null, null, null, null, environment));
        if (error is not null)
            return Problem(statusCode: 400, detail: error);

        // A webhook belongs to the environment it was registered in (same rule
        // as POST revolut/credentials and POST wise/credentials). Switching the
        // environment here drops the route with the save and then withdraws the
        // subscription with the credentials that created it.
        var routeChanges = new List<SepaWebhookRouteChange>();
        SepaBackendCredentials? retiredRevolutCredentials = null;
        if (!string.IsNullOrEmpty(request.RevolutEnvironment))
        {
            var currentCredentials = _configService.GetCredentials(settings);
            var updatedCredentials = WithRevolutEnvironment(
                currentCredentials, request.RevolutEnvironment.ToUpperInvariant(), out var webhookRetired);
            if (webhookRetired)
            {
                retiredRevolutCredentials = currentCredentials;
                routeChanges.Add(new SepaWebhookRouteChange(RevolutSource.BackendId, null, null));
            }
            _configService.ApplyCredentials(settings, updatedCredentials);
        }

        SepaBackendCredentials? retiredWiseCredentials = null;
        if (!string.IsNullOrEmpty(request.WiseEnvironment))
        {
            var currentCredentials = _configService.GetCredentials(settings);
            var updatedCredentials = WithWiseEnvironment(
                currentCredentials, request.WiseEnvironment.ToUpperInvariant(), out var webhookRetired);
            if (webhookRetired)
            {
                retiredWiseCredentials = currentCredentials;
                routeChanges.Add(new SepaWebhookRouteChange(WiseSource.BackendId, null, null));
            }
            _configService.ApplyCredentials(settings, updatedCredentials);
        }

        await _configService.SaveSettingsWithWebhooksAsync(settings, routeChanges, cancellationToken);

        // Straight after the save: the stored credentials no longer name the
        // subscriptions, so nothing that fails later may skip their withdrawal.
        if (retiredRevolutCredentials is not null)
            await TryDeleteRemoteRevolutWebhookAsync(retiredRevolutCredentials);
        if (retiredWiseCredentials is not null)
            await TryDeleteRemoteWiseWebhookAsync(storeId, previousIban, retiredWiseCredentials, CancellationToken.None);

        await SyncPaymentMethodConfigAsync(store, request.Enabled);

        return Ok(Map(await _configService.GetSettingsAsync(storeId, cancellationToken)));
    }

    [HttpPost("certificate")]
    [SerializeStoreWrites]
    public async Task<IActionResult> UploadCertificate(
        string storeId, [FromBody] SepaUploadCertificateRequest request, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);
        if (string.IsNullOrWhiteSpace(request.PfxBase64)
            && string.IsNullOrWhiteSpace(request.CertPem)
            && string.IsNullOrWhiteSpace(request.KeyPem))
            return Problem(statusCode: 400,
                detail: "Provide either pfxBase64 (with pfxPassword if set) or the certPem/keyPem pair.");

        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return Problem(statusCode: 400, detail: "Save the settings first (PUT settings).");

        var error = _certificateService.Apply(settings, new SepaCertificateUpload(
            request.PfxBase64, request.PfxPassword, request.CertPem, request.KeyPem,
            request.NopEnvironment ?? _configService.GetCredentials(settings).NopEnvironment));
        if (error is not null)
            return Problem(statusCode: 400, detail: error);

        await _configService.SaveSettingsAsync(settings, cancellationToken);
        return Ok(Map(settings));
    }

    [HttpDelete("certificate")]
    [SerializeStoreWrites]
    public async Task<IActionResult> ClearCertificate(string storeId, CancellationToken cancellationToken)
    {
        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return NotFound();

        var environment = _configService.GetCredentials(settings).NopEnvironment;
        _certificateService.Clear(settings, environment);

        // A NOP backend without a certificate cannot confirm anything -
        // fall back to manual so the store keeps working.
        if (settings.ConfirmationBackend.StartsWith("nop-", StringComparison.Ordinal))
            settings.ConfirmationBackend = "manual";

        await _configService.SaveSettingsAsync(settings, cancellationToken);
        return Ok(Map(settings));
    }

    [HttpPost("fio-token")]
    [SerializeStoreWrites]
    public async Task<IActionResult> SetFioToken(
        string storeId, [FromBody] SepaFioTokenRequest request, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return Problem(statusCode: 400, detail: "Save the settings first (PUT settings).");

        var error = await _configService.TrySetFioTokenAsync(settings, request.Token, cancellationToken);
        if (error is not null)
            return Problem(statusCode: 400, detail: error);

        await _configService.SaveSettingsAsync(settings, cancellationToken);
        return Ok(Map(settings));
    }

    [HttpDelete("fio-token")]
    [SerializeStoreWrites]
    public async Task<IActionResult> ClearFioToken(string storeId, CancellationToken cancellationToken)
    {
        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return NotFound();

        _configService.ClearFioToken(settings);

        if (settings.ConfirmationBackend == Services.Confirmation.Fio.FioSource.BackendId)
            settings.ConfirmationBackend = "manual";

        await _configService.SaveSettingsAsync(settings, cancellationToken);
        return Ok(Map(settings));
    }

    [HttpPost("revolut/credentials")]
    [SerializeStoreWrites]
    public async Task<IActionResult> SetRevolutCredentials(
        string storeId, [FromBody] SepaRevolutCredentialsRequest request, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return Problem(statusCode: 400, detail: "Save the settings first (PUT settings).");

        var credentials = _configService.GetCredentials(settings);

        var apiKey = credentials.RevolutApiKey;
        if (!string.IsNullOrWhiteSpace(request.ApiKey))
        {
            var trimmedKey = request.ApiKey.Trim();
            if (trimmedKey.Length < 10 || trimmedKey.Any(char.IsWhiteSpace))
                return Problem(statusCode: 400, detail: "The Revolut API key format is invalid.");
            apiKey = trimmedKey;
        }

        var signingKey = credentials.RevolutSigningPrivateKeyPem;
        if (!string.IsNullOrWhiteSpace(request.SigningPrivateKeyPem))
        {
            try
            {
                _ = RevolutCrypto.DerivePublicKeyPem(request.SigningPrivateKeyPem);
                signingKey = request.SigningPrivateKeyPem.Trim();
            }
            catch (FormatException ex)
            {
                return Problem(statusCode: 400, detail: ex.Message);
            }
        }

        var env = !string.IsNullOrWhiteSpace(request.Environment)
            ? request.Environment.Trim().ToUpperInvariant()
            : credentials.RevolutEnvironment;

        if (string.IsNullOrWhiteSpace(apiKey))
            return Problem(statusCode: 400, detail: "A Revolut API key is required.");

        // Pre-provision a URL token (without inserting into SepaStoreWebhooks yet)
        // so manual webhook setup can display the store's webhook URL before the
        // merchant copies back Revolut's signing secret.
        var webhookToken = !string.IsNullOrWhiteSpace(credentials.RevolutWebhookToken)
            ? credentials.RevolutWebhookToken
            : SepaConfigService.GenerateWebhookToken();

        // A registered webhook does not carry over to another environment: its
        // route goes with the save, then the subscription is withdrawn with the
        // credentials that created it. The URL token stays for a new setup.
        var updated = WithRevolutEnvironment(credentials, env, out var webhookRetired) with
        {
            RevolutApiKey = apiKey,
            RevolutSigningPrivateKeyPem = signingKey,
            RevolutWebhookToken = webhookToken,
        };
        _configService.ApplyCredentials(settings, updated);

        if (webhookRetired)
        {
            await _configService.SaveSettingsWithWebhookAsync(
                settings, RevolutSource.BackendId, rawToken: null, externalWebhookId: null, cancellationToken);
            await TryDeleteRemoteRevolutWebhookAsync(credentials);
            return Ok(Map(settings));
        }

        await _configService.SaveSettingsAsync(settings, cancellationToken);
        return Ok(Map(settings));
    }

    [HttpDelete("revolut/credentials")]
    [SerializeStoreWrites]
    public async Task<IActionResult> ClearRevolutCredentials(string storeId, CancellationToken cancellationToken)
    {
        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return NotFound();

        var credentials = _configService.GetCredentials(settings);
        _configService.ApplyCredentials(settings, credentials with
        {
            RevolutApiKey = null,
            RevolutSigningPrivateKeyPem = null,
            RevolutWebhookSigningSecret = null,
            RevolutWebhookId = null,
            RevolutWebhookToken = null,
        });

        if (settings.ConfirmationBackend == RevolutSource.BackendId)
            settings.ConfirmationBackend = "manual";

        // Local state first: if the save fails, the subscription at Revolut is
        // still the one the stored credentials describe.
        await _configService.SaveSettingsWithWebhookAsync(
            settings, RevolutSource.BackendId, rawToken: null, externalWebhookId: null, cancellationToken);
        await TryDeleteRemoteRevolutWebhookAsync(credentials);
        return Ok(Map(settings));
    }

    [HttpPost("revolut/signing-key/generate")]
    [SerializeStoreWrites]
    public async Task<IActionResult> GenerateRevolutSigningKey(string storeId, CancellationToken cancellationToken)
    {
        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return Problem(statusCode: 400, detail: "Save the settings first (PUT settings).");

        var (privatePem, _) = RevolutCrypto.GenerateEd25519KeyPair();
        var credentials = _configService.GetCredentials(settings);
        _configService.ApplyCredentials(settings, credentials with { RevolutSigningPrivateKeyPem = privatePem });

        await _configService.SaveSettingsAsync(settings, cancellationToken);
        return Ok(Map(settings));
    }

    [HttpPost("revolut/webhook/register")]
    [SerializeStoreWrites]
    public async Task<IActionResult> RegisterRevolutWebhook(
        string storeId, [FromBody] SepaRevolutWebhookRegisterRequest? request, CancellationToken cancellationToken)
    {
        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return Problem(statusCode: 400, detail: "Save the settings first (PUT settings).");

        var credentials = _configService.GetCredentials(settings);
        if (!credentials.HasRevolutApiKey)
            return Problem(statusCode: 400, detail: "Store the Revolut API key first.");

        var approvedBaseUrls = _webhookDestinations.Approved();
        if (approvedBaseUrls.Count == 0)
            return Problem(statusCode: 400, detail: MissingBaseUrlDetail);
        var baseUrl = SepaWebhookDestinations.ChooseBaseUrl(approvedBaseUrls, request?.PublicBaseUrl);
        if (baseUrl is null)
            return Problem(statusCode: 400, detail: ForeignBaseUrlDetail);

        var previousWebhookId = credentials.RevolutWebhookId;
        var token = SepaConfigService.GenerateWebhookToken();
        var webhookUrl = $"{baseUrl}/plugins/sepa-instant-qr/webhooks/{RevolutSource.BackendId}/{token}";

        // Once the create call is on its way the caller going away must not
        // leave a subscription behind that nobody recorded, so nothing from
        // here on is cancellable.
        RevolutWebhookSubscription subscription;
        try
        {
            subscription = await _revolutApiClient.RegisterWebhookAsync(
                credentials,
                webhookUrl,
                ["TransactionCreated", "TransactionStateChanged"],
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            LogBankRefusal("Revolut webhook registration", storeId, ex);
            await TryWithdrawUnrecordedRevolutWebhookAsync(ex, credentials, webhookUrl);
            return BankProblem(RevolutSource.BackendId, ex, $"Revolut webhook registration failed: {ex.Message}");
        }

        // The routing token and the signing secret are saved together.
        try
        {
            _configService.ApplyCredentials(settings, credentials with
            {
                RevolutWebhookId = subscription.Id,
                RevolutWebhookSigningSecret = subscription.SigningSecret,
                RevolutWebhookToken = token,
                RevolutWebhookUrl = webhookUrl,
            });
            await _configService.SaveSettingsWithWebhookAsync(
                settings, RevolutSource.BackendId, token, subscription.Id, CancellationToken.None);
        }
        catch (Exception saveFailure)
        {
            // A save that reports a failure may still have committed. Ask the
            // database which generation it holds before touching the provider:
            // withdrawing a subscription the store has recorded would leave it
            // with a webhook that never delivers.
            switch (await IsWebhookRecordedAsync(storeId, stored => stored.RevolutWebhookId, subscription.Id))
            {
                case true:
                    // Recorded after all - carry on as the success it is.
                    break;
                case false:
                    var withdrawn = true;
                    try
                    {
                        await _revolutApiClient.DeleteWebhookAsync(credentials, subscription.Id, CancellationToken.None);
                    }
                    catch
                    {
                        // The unsaved subscription points at a token that routes nowhere.
                        withdrawn = false;
                    }

                    // Refused because another writer changed the settings: what
                    // is saved now is that writer's, not "the previous setup".
                    if (saveFailure is DbUpdateConcurrencyException)
                        return Problem(statusCode: 409, detail: OvertakenRegistrationDetail("Revolut", "Revolut Business", withdrawn));

                    return Problem(statusCode: 500,
                        detail: "Revolut accepted the webhook, but it could not be saved. The previous webhook setup is unchanged; try again."
                                + (withdrawn ? string.Empty : UnwithdrawnSubscriptionNote("Revolut Business")));
                default:
                    // Neither generation can be confirmed, so nothing is
                    // withdrawn: an extra subscription only delivers to a
                    // token that routes nowhere.
                    return Problem(statusCode: 500,
                        detail: "Revolut accepted the webhook, but the save could not be confirmed. Read the settings again: if the webhook is not shown as registered, register it again and remove the unused subscription in Revolut Business.");
            }
        }

        if (!string.IsNullOrWhiteSpace(previousWebhookId)
            && !string.Equals(previousWebhookId, subscription.Id, StringComparison.Ordinal))
        {
            try
            {
                await _revolutApiClient.DeleteWebhookAsync(credentials, previousWebhookId!, CancellationToken.None);
            }
            catch
            {
                // Best-effort cleanup of replaced webhook subscription.
            }
        }

        return Ok(Map(settings));
    }

    [HttpPost("revolut/webhook/secret")]
    [SerializeStoreWrites]
    public async Task<IActionResult> SetRevolutWebhookSecret(
        string storeId, [FromBody] SepaRevolutWebhookSecretRequest request, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        var secret = request.SigningSecret.Trim();
        if (secret.Length < 8)
            return Problem(statusCode: 400, detail: "Webhook signing secret is too short.");

        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return Problem(statusCode: 400, detail: "Save the settings first (PUT settings).");

        var credentials = _configService.GetCredentials(settings);
        var previousWebhookId = credentials.RevolutWebhookId;
        var replacingAutoRegistered = !string.IsNullOrWhiteSpace(previousWebhookId);
        // Keep the URL the merchant was shown and has just registered at
        // Revolut. A replaced auto-registered subscription is withdrawn below;
        // should that fail, its deliveries are signed with the old secret and
        // no longer verify.
        var token = !string.IsNullOrWhiteSpace(credentials.RevolutWebhookToken)
            ? credentials.RevolutWebhookToken!
            : SepaConfigService.GenerateWebhookToken();

        // The URL to record is the one registered at Revolut. A client that
        // states it is taken at its word when it is this store's URL on an
        // approved address; otherwise it is the URL on display for this token.
        var webhookPath = RevolutWebhookPath(token);
        var approvedBaseUrls = _webhookDestinations.Approved();
        var displayedBaseUrl = SepaWebhookDestinations.DisplayedBaseUrl(approvedBaseUrls, Request);
        string? recordedUrl;
        if (!string.IsNullOrWhiteSpace(request.WebhookUrl))
        {
            recordedUrl = SepaWebhookDestinations.MatchWebhookUrl(approvedBaseUrls, webhookPath, request.WebhookUrl);
            if (recordedUrl is null)
                return Problem(statusCode: 400,
                    detail: "webhookUrl is not this store's Revolut webhook URL on an approved address of this server. Read revolutWebhookUrl from the settings and register that URL.");
        }
        else
        {
            recordedUrl = RevolutWebhookReadbackUrl(credentials with { RevolutWebhookToken = token }, displayedBaseUrl);
            // A secret is saved only for a URL on an approved address. With
            // nothing approved there is none. And the URL on record may sit on
            // an address the operator has since withdrawn: it still says where
            // the old subscription delivers, but the client has to register
            // the URL on an approved address and say that it did.
            if (SepaWebhookDestinations.MatchWebhookUrl(approvedBaseUrls, webhookPath, recordedUrl) is null)
            {
                return Problem(statusCode: 400, detail: displayedBaseUrl is null
                    ? MissingBaseUrlDetail
                    : $"The webhook URL on record for this store is on an address this server no longer approves for webhooks. Register {displayedBaseUrl + webhookPath} in Revolut Business and send it as webhookUrl with the signing secret.");
            }
        }

        _configService.ApplyCredentials(settings, credentials with
        {
            RevolutWebhookId = null,
            RevolutWebhookSigningSecret = secret,
            RevolutWebhookToken = token,
            RevolutWebhookUrl = recordedUrl,
        });
        // Routing token and signing secret go in together or not at all.
        await _configService.SaveSettingsWithWebhookAsync(
            settings, RevolutSource.BackendId, token, externalWebhookId: null, cancellationToken);

        if (replacingAutoRegistered && credentials.HasRevolutApiKey)
        {
            try
            {
                await _revolutApiClient.DeleteWebhookAsync(credentials, previousWebhookId!, CancellationToken.None);
            }
            catch
            {
                // Best-effort cleanup of replaced remote webhook.
            }
        }

        return Ok(Map(settings));
    }

    [HttpDelete("revolut/webhook")]
    [SerializeStoreWrites]
    public async Task<IActionResult> DeleteRevolutWebhook(string storeId, CancellationToken cancellationToken)
    {
        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return NotFound();

        var credentials = _configService.GetCredentials(settings);
        _configService.ApplyCredentials(settings, credentials with
        {
            RevolutWebhookId = null,
            RevolutWebhookSigningSecret = null,
            RevolutWebhookToken = null,
        });
        // Local state first, then the subscription at Revolut (see ClearRevolutCredentials).
        await _configService.SaveSettingsWithWebhookAsync(
            settings, RevolutSource.BackendId, rawToken: null, externalWebhookId: null, cancellationToken);
        await TryDeleteRemoteRevolutWebhookAsync(credentials);

        return Ok(Map(settings));
    }

    /// <summary>
    /// Credentials with the Revolut environment set. A webhook set up in
    /// another environment (auto-registered or by a pasted signing secret) does
    /// not carry over: its ID and secret are dropped and
    /// <paramref name="webhookRetired"/> tells the caller to remove the route
    /// and withdraw the subscription with the previous credentials. The URL
    /// token is kept so the same URL can be registered in the new environment.
    /// </summary>
    internal static SepaBackendCredentials WithRevolutEnvironment(
        SepaBackendCredentials current, string environment, out bool webhookRetired)
    {
        var updated = current with { RevolutEnvironment = environment };
        webhookRetired = (!string.IsNullOrWhiteSpace(current.RevolutWebhookId) || current.HasRevolutWebhookSecret)
                         && !string.Equals(current.RevolutEnvironment, environment, StringComparison.OrdinalIgnoreCase);
        return webhookRetired
            ? updated with { RevolutWebhookId = null, RevolutWebhookSigningSecret = null }
            : updated;
    }

    /// <summary>
    /// Withdraws the auto-registered subscription the given (previous)
    /// credentials describe. Runs after the local save and ignores the
    /// caller's cancellation - the local state no longer knows the ID.
    /// </summary>
    private async Task TryDeleteRemoteRevolutWebhookAsync(SepaBackendCredentials credentials)
    {
        if (!credentials.HasRevolutApiKey || string.IsNullOrWhiteSpace(credentials.RevolutWebhookId))
            return;

        try
        {
            await _revolutApiClient.DeleteWebhookAsync(credentials, credentials.RevolutWebhookId!, CancellationToken.None);
        }
        catch
        {
            // Best-effort remote cleanup.
        }
    }

    [HttpPost("wise/credentials")]
    [SerializeStoreWrites]
    public async Task<IActionResult> SetWiseCredentials(
        string storeId, [FromBody] SepaWiseCredentialsRequest request, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return Problem(statusCode: 400, detail: "Save the settings first (PUT settings).");

        var credentials = _configService.GetCredentials(settings);

        var apiToken = credentials.WiseApiToken;
        if (!string.IsNullOrWhiteSpace(request.ApiToken))
        {
            var trimmedToken = request.ApiToken.Trim();
            if (trimmedToken.Length < 10 || trimmedToken.Any(char.IsWhiteSpace))
                return Problem(statusCode: 400, detail: "The Wise API token format is invalid.");
            apiToken = trimmedToken;
        }

        var scaKey = credentials.WiseScaPrivateKeyPem;
        if (!string.IsNullOrWhiteSpace(request.ScaPrivateKeyPem))
        {
            try
            {
                _ = WiseCrypto.DerivePublicKeyPem(request.ScaPrivateKeyPem);
                scaKey = request.ScaPrivateKeyPem.Trim();
            }
            catch (FormatException ex)
            {
                return Problem(statusCode: 400, detail: ex.Message);
            }
        }

        var env = !string.IsNullOrWhiteSpace(request.Environment)
            ? request.Environment.Trim().ToUpperInvariant()
            : credentials.WiseEnvironment;

        var profileId = request.ClearProfileId
            ? null
            : request.ProfileId ?? credentials.WiseProfileId;

        if (string.IsNullOrWhiteSpace(apiToken))
            return Problem(statusCode: 400, detail: "A Wise API token is required.");

        var updated = credentials with
        {
            WiseApiToken = apiToken,
            WiseEnvironment = env,
            WiseProfileId = profileId,
            WiseScaPrivateKeyPem = scaKey,
        };

        // A subscription belongs to the profile and environment it was created
        // for. When either changes, drop the local route and withdraw the
        // subscription with the credentials that created it, so the store is not
        // shown as webhook-registered for a profile it no longer uses. The save
        // comes first: if it fails, the old subscription is still in place.
        // Polling carries on; the merchant registers a webhook for the new
        // profile when ready.
        if (WiseWebhookTargetChanged(credentials, updated))
        {
            _configService.ApplyCredentials(settings, updated with { WiseWebhookId = null, WiseWebhookToken = null });
            await _configService.SaveSettingsWithWebhookAsync(
                settings, WiseSource.BackendId, rawToken: null, externalWebhookId: null, cancellationToken);
            await TryDeleteRemoteWiseWebhookAsync(storeId, settings.Iban, credentials, CancellationToken.None);
            return Ok(Map(settings));
        }

        _configService.ApplyCredentials(settings, updated);
        await _configService.SaveSettingsAsync(settings, cancellationToken);
        return Ok(Map(settings));
    }

    [HttpDelete("wise/credentials")]
    [SerializeStoreWrites]
    public async Task<IActionResult> ClearWiseCredentials(string storeId, CancellationToken cancellationToken)
    {
        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return NotFound();

        var credentials = _configService.GetCredentials(settings);
        _configService.ApplyCredentials(settings, credentials with
        {
            WiseApiToken = null,
            WiseProfileId = null,
            WiseScaPrivateKeyPem = null,
            WiseWebhookId = null,
            WiseWebhookToken = null,
            WiseWebhookPublicKeyPem = null,
        });

        if (settings.ConfirmationBackend == WiseSource.BackendId)
            settings.ConfirmationBackend = "manual";

        // Local state first (see SetWiseCredentials): if the save fails, the
        // subscription at Wise is still the one the stored credentials describe.
        await _configService.SaveSettingsWithWebhookAsync(
            settings, WiseSource.BackendId, rawToken: null, externalWebhookId: null, cancellationToken);
        await TryDeleteRemoteWiseWebhookAsync(storeId, settings.Iban, credentials, CancellationToken.None);
        return Ok(Map(settings));
    }

    [HttpPost("wise/sca-key/generate")]
    [SerializeStoreWrites]
    public async Task<IActionResult> GenerateWiseScaKey(string storeId, CancellationToken cancellationToken)
    {
        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return Problem(statusCode: 400, detail: "Save the settings first (PUT settings).");

        var (privatePem, _) = WiseCrypto.GenerateRsaKeyPair();
        var credentials = _configService.GetCredentials(settings);
        _configService.ApplyCredentials(settings, credentials with { WiseScaPrivateKeyPem = privatePem });

        await _configService.SaveSettingsAsync(settings, cancellationToken);
        return Ok(Map(settings));
    }

    [HttpDelete("wise/sca-key")]
    [SerializeStoreWrites]
    public async Task<IActionResult> ClearWiseScaKey(string storeId, CancellationToken cancellationToken)
    {
        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return NotFound();

        var credentials = _configService.GetCredentials(settings);
        _configService.ApplyCredentials(settings, credentials with { WiseScaPrivateKeyPem = null });
        await _configService.SaveSettingsAsync(settings, cancellationToken);
        return Ok(Map(settings));
    }

    [HttpPost("wise/webhook/register")]
    [SerializeStoreWrites]
    public async Task<IActionResult> RegisterWiseWebhook(
        string storeId, [FromBody] SepaWiseWebhookRegisterRequest? request, CancellationToken cancellationToken)
    {
        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return Problem(statusCode: 400, detail: "Save the settings first (PUT settings).");

        var credentials = _configService.GetCredentials(settings);
        if (!credentials.HasWiseApiToken)
            return Problem(statusCode: 400, detail: "Store the Wise API token first.");

        var approvedBaseUrls = _webhookDestinations.Approved();
        if (approvedBaseUrls.Count == 0)
            return Problem(statusCode: 400, detail: MissingBaseUrlDetail);
        var baseUrl = SepaWebhookDestinations.ChooseBaseUrl(approvedBaseUrls, request?.PublicBaseUrl);
        if (baseUrl is null)
            return Problem(statusCode: 400, detail: ForeignBaseUrlDetail);

        WiseProfileContext? profileContext;
        try
        {
            profileContext = await _wiseAccountDirectory.ResolveProfileContextAsync(
                storeId, credentials, settings.Iban, forceRefresh: true, cancellationToken);
        }
        catch (Exception ex)
        {
            LogBankRefusal("Wise profile lookup for a webhook registration", storeId, ex);
            return BankProblem(WiseSource.BackendId, ex, $"Could not resolve Wise profile: {ex.Message}");
        }

        if (profileContext is null)
            return Problem(statusCode: 400, detail: "Could not find a Wise profile for this API token.");

        var previousProfileId = credentials.WiseProfileId;
        var previousWebhookId = credentials.WiseWebhookId;
        var previousWebhookToken = credentials.WiseWebhookToken;
        var token = SepaConfigService.GenerateWebhookToken();
        var webhookUrl = $"{baseUrl}/plugins/sepa-instant-qr/webhooks/{WiseSource.BackendId}/{token}";

        // Wise sends a signed X-Test-Notification probe to webhookUrl while the
        // subscription is being created, so the new token has to route before
        // the call. The route is written together with credentials that carry
        // the new token and no subscription ID: if the process stops before the
        // registration is recorded, the store reads as "no webhook registered"
        // (polling carries on) instead of naming a subscription whose route is
        // gone.
        // The subscriptions to withdraw once the new one is recorded - the one
        // being replaced and any that an earlier, interrupted replacement left
        // behind - are saved with this state: the store no longer names the
        // old subscription as registered, but it does not forget it either.
        var retiring = ParseWiseRetiringWebhooks(credentials.WiseRetiringWebhooks);
        if (!string.IsNullOrWhiteSpace(previousWebhookId))
            retiring.Add((previousProfileId ?? profileContext.ProfileId, previousWebhookId!));
        var pendingCredentials = credentials with
        {
            WiseWebhookId = null,
            WiseWebhookToken = token,
            WiseRetiringWebhooks = FormatWiseRetiringWebhooks(retiring),
        };
        _configService.ApplyCredentials(settings, pendingCredentials);
        await _configService.SaveSettingsWithWebhookAsync(
            settings, WiseSource.BackendId, token, externalWebhookId: null, cancellationToken);

        // Once the create call is on its way the caller going away must not
        // leave a subscription behind that nobody recorded, so nothing from
        // here on is cancellable.
        WiseWebhookSubscription subscription;
        try
        {
            subscription = await _wiseApiClient.CreateWebhookSubscriptionAsync(
                credentials, profileContext.ProfileId, webhookUrl, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The lookup first: it never throws, while putting the previous
            // registration back is refused when another writer has changed
            // the settings in the meantime.
            // Logged first: putting the previous registration back can fail
            // in its own right, and the bank's answer must not be lost with it.
            LogBankRefusal("Wise webhook registration", storeId, ex);
            await TryWithdrawUnrecordedWiseWebhookAsync(ex, credentials, profileContext.ProfileId, webhookUrl);
            await RestorePreviousRegistrationAsync();
            return BankProblem(
                WiseSource.BackendId, ex,
                $"Wise webhook registration failed: {ex.Message}"
                + (BankFailureCode(ex) == BankUnauthorizedCode ? WiseWebhookTokenHint : ""));
        }

        // Record the subscription ID on the route and in the credentials
        // together. If that fails and the database confirms nothing was
        // recorded, withdraw the new subscription and put the previous
        // registration back.
        try
        {
            _configService.ApplyCredentials(settings, pendingCredentials with
            {
                WiseProfileId = profileContext.ProfileId,
                WiseWebhookId = subscription.Id,
                WiseWebhookUrl = webhookUrl,
            });
            await _configService.SaveSettingsWithWebhookAsync(
                settings, WiseSource.BackendId, token, subscription.Id, CancellationToken.None);
        }
        catch (Exception saveFailure)
        {
            // A save that reports a failure may still have committed. Ask the
            // database which generation it holds before touching Wise:
            // withdrawing a subscription the store has recorded would leave it
            // naming a webhook that never delivers.
            switch (await IsWebhookRecordedAsync(storeId, stored => stored.WiseWebhookId, subscription.Id))
            {
                case true:
                    // Recorded after all - carry on as the success it is.
                    break;
                case false:
                    var withdrawn = true;
                    try
                    {
                        await _wiseApiClient.DeleteWebhookSubscriptionAsync(
                            credentials, profileContext.ProfileId, subscription.Id, CancellationToken.None);
                    }
                    catch
                    {
                        // The route is put back below, so the unsaved subscription cannot reach the store.
                        withdrawn = false;
                    }

                    // Refused because another writer changed the settings: what
                    // is saved now is that writer's, and nothing is put back
                    // over it.
                    if (saveFailure is DbUpdateConcurrencyException)
                        return Problem(statusCode: 409, detail: OvertakenRegistrationDetail("Wise", "Wise", withdrawn));

                    try
                    {
                        await RestorePreviousRegistrationAsync();
                    }
                    catch (Exception)
                    {
                        // This save, too, may have committed although it
                        // reported a failure, so the answer names the state
                        // the database holds: the previous registration, the
                        // state written before the create call (its URL token
                        // and no subscription ID - it names nothing that was
                        // withdrawn), or whatever another writer has saved.
                        SepaBackendCredentials storedNow;
                        try
                        {
                            var stored = await _configService.GetSettingsAsync(storeId, CancellationToken.None);
                            storedNow = stored is null ? new SepaBackendCredentials() : _configService.GetCredentials(stored);
                        }
                        catch
                        {
                            return Problem(statusCode: 500,
                                detail: "Wise accepted the webhook, but it could not be saved, and whether the previous webhook setup was put back could not be confirmed. Read the settings again: if no webhook is shown as registered, register it again.");
                        }

                        var restored = SameValue(storedNow.WiseWebhookToken, previousWebhookToken)
                                       && SameValue(storedNow.WiseWebhookId, previousWebhookId);
                        if (!restored)
                        {
                            return SameValue(storedNow.WiseWebhookToken, token) && SameValue(storedNow.WiseWebhookId, null)
                                ? Problem(statusCode: 500,
                                    detail: "Wise accepted the webhook, but it could not be saved, and the previous webhook setup could not be put back. The store now has no Wise webhook registered (polling carries on); register it again."
                                            + (withdrawn ? string.Empty : UnwithdrawnSubscriptionNote("Wise")))
                                : Problem(statusCode: 409, detail: OvertakenRegistrationDetail("Wise", "Wise", withdrawn));
                        }
                    }

                    return Problem(statusCode: 500,
                        detail: "Wise accepted the webhook, but it could not be saved. The previous webhook setup is unchanged; try again."
                                + (withdrawn ? string.Empty : UnwithdrawnSubscriptionNote("Wise")));
                default:
                    // Neither generation can be confirmed, so nothing is
                    // withdrawn and nothing is put back: the database holds
                    // either the new registration or the new URL token without
                    // a subscription ID, and both go with a subscription that
                    // still exists at Wise.
                    return Problem(statusCode: 500,
                        detail: "Wise accepted the webhook, but the save could not be confirmed. Read the settings again: if the webhook is not shown as registered, register it again and remove the unused subscription in Wise.");
            }
        }

        // Puts back the credentials and the route as they were before this
        // request, in one transaction. Runs inside the store's write gate, so
        // no other writer in this process can have changed either in between;
        // had a writer in another process done so, this save is refused.
        async Task RestorePreviousRegistrationAsync()
        {
            _configService.ApplyCredentials(settings, credentials);
            await _configService.SaveSettingsWithWebhookAsync(
                settings,
                WiseSource.BackendId,
                string.IsNullOrWhiteSpace(previousWebhookToken) ? null : previousWebhookToken,
                previousWebhookId,
                CancellationToken.None);
        }

        if (retiring.Count > 0)
        {
            foreach (var (retiringProfileId, retiringId) in retiring)
            {
                if (string.Equals(retiringId, subscription.Id, StringComparison.Ordinal))
                    continue;

                try
                {
                    await _wiseApiClient.DeleteWebhookSubscriptionAsync(
                        credentials, retiringProfileId, retiringId, CancellationToken.None);
                }
                catch
                {
                    // Best-effort cleanup of replaced subscription.
                }
            }

            // The withdrawal is attempted once, like every other one, so the
            // record goes whatever Wise answered.
            try
            {
                _configService.ApplyCredentials(
                    settings, _configService.GetCredentials(settings) with { WiseRetiringWebhooks = null });
                await _configService.SaveSettingsAsync(settings, CancellationToken.None);
            }
            catch
            {
                // The record stays; the next registration works it off again.
            }
        }

        return Ok(Map(settings));
    }

    /// <summary>Reads <see cref="SepaBackendCredentials.WiseRetiringWebhooks"/>; entries that do not parse are dropped.</summary>
    internal static List<(long ProfileId, string SubscriptionId)> ParseWiseRetiringWebhooks(string[]? entries)
    {
        var parsed = new List<(long, string)>();
        foreach (var entry in entries ?? [])
        {
            var separator = entry?.IndexOf(':') ?? -1;
            if (separator > 0
                && long.TryParse(entry![..separator], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var profileId)
                && profileId > 0
                && entry[(separator + 1)..] is { Length: > 0 } subscriptionId
                && !parsed.Contains((profileId, subscriptionId)))
                parsed.Add((profileId, subscriptionId));
        }
        return parsed;
    }

    internal static string[]? FormatWiseRetiringWebhooks(IReadOnlyCollection<(long ProfileId, string SubscriptionId)> retiring)
        => retiring.Count == 0
            ? null
            : retiring.Select(r => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{r.ProfileId}:{r.SubscriptionId}"))
                .Distinct(StringComparer.Ordinal).ToArray();

    [HttpDelete("wise/webhook")]
    [SerializeStoreWrites]
    public async Task<IActionResult> DeleteWiseWebhook(string storeId, CancellationToken cancellationToken)
    {
        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return NotFound();

        var credentials = _configService.GetCredentials(settings);
        _configService.ApplyCredentials(settings, credentials with
        {
            WiseWebhookId = null,
            WiseWebhookToken = null,
        });
        // Local state first, then the subscription at Wise (see ClearWiseCredentials).
        await _configService.SaveSettingsWithWebhookAsync(
            settings, WiseSource.BackendId, rawToken: null, externalWebhookId: null, cancellationToken);
        await TryDeleteRemoteWiseWebhookAsync(storeId, settings.Iban, credentials, CancellationToken.None);

        return Ok(Map(settings));
    }

    /// <summary>
    /// True when a registered Wise webhook would be left pointing at a profile
    /// or environment the updated credentials no longer use.
    /// </summary>
    internal static bool WiseWebhookTargetChanged(SepaBackendCredentials current, SepaBackendCredentials updated)
        => (!string.IsNullOrWhiteSpace(current.WiseWebhookId) || !string.IsNullOrWhiteSpace(current.WiseWebhookToken))
           && (current.WiseProfileId != updated.WiseProfileId
               || !string.Equals(current.WiseEnvironment, updated.WiseEnvironment, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Credentials with the Wise environment set. A webhook registered in
    /// another environment does not carry over: its ID and token are dropped
    /// and <paramref name="webhookRetired"/> tells the caller to remove the
    /// route and withdraw the subscription with the previous credentials.
    /// </summary>
    internal static SepaBackendCredentials WithWiseEnvironment(
        SepaBackendCredentials current, string environment, out bool webhookRetired)
    {
        var updated = current with { WiseEnvironment = environment };
        webhookRetired = WiseWebhookTargetChanged(current, updated);
        return webhookRetired
            ? updated with { WiseWebhookId = null, WiseWebhookToken = null }
            : updated;
    }

    private async Task TryDeleteRemoteWiseWebhookAsync(
        string storeId, string? storeIban, SepaBackendCredentials credentials, CancellationToken cancellationToken)
    {
        if (!credentials.HasWiseApiToken || string.IsNullOrWhiteSpace(credentials.WiseWebhookId))
            return;

        try
        {
            var profileId = credentials.WiseProfileId;
            if (profileId is not > 0)
            {
                var ctx = await _wiseAccountDirectory.ResolveProfileContextAsync(
                    storeId, credentials, storeIban, forceRefresh: false, cancellationToken);
                profileId = ctx?.ProfileId;
            }
            if (profileId is > 0)
            {
                await _wiseApiClient.DeleteWebhookSubscriptionAsync(
                    credentials, profileId.Value, credentials.WiseWebhookId!, cancellationToken);
            }
        }
        catch
        {
            // Best-effort remote cleanup; never block clearing local secrets.
        }
    }

    [HttpPost("test")]
    public async Task<IActionResult> TestBackend(string storeId, CancellationToken cancellationToken)
    {
        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return Problem(statusCode: 400, detail: "Save the settings first (PUT settings).");

        if (!_confirmationSources.TryGetValue(settings.ConfirmationBackend, out var source))
            return Problem(statusCode: 400,
                detail: $"Unknown confirmation backend '{settings.ConfirmationBackend}'.");

        var result = await source.TestAsync(settings, cancellationToken);
        return Ok(new SepaTestResultData { Ok = result.Ok, Message = result.Message });
    }

    [HttpGet("payment-requests")]
    public async Task<IActionResult> ListPaymentRequests(
        string storeId, [FromQuery] string? state, CancellationToken cancellationToken)
    {
        string[]? states = state?.ToLowerInvariant() switch
        {
            null or "" => [SepaPaymentRequestState.Pending, SepaPaymentRequestState.ManualReview],
            "pending" => [SepaPaymentRequestState.Pending],
            "review" => [SepaPaymentRequestState.ManualReview],
            _ => null,
        };
        if (states is null)
            return Problem(statusCode: 400, detail: "state must be 'pending' or 'review'.");

        try
        {
            await using var ctx = _dbContextFactory.CreateContext();
            var rows = await ctx.SepaPaymentRequests
                .AsNoTracking()
                .Where(r => r.StoreId == storeId && states.Contains(r.State))
                .OrderByDescending(r => r.CreatedAt)
                .Take(100)
                .ToListAsync(cancellationToken);

            return Ok(rows.Select(r => new SepaPaymentRequestData
            {
                Reference = r.Reference,
                InvoiceId = r.InvoiceId,
                State = r.State,
                AmountDue = r.AmountDue,
                Currency = r.Currency,
                CreatedAt = r.CreatedAt,
                ReviewReason = r.ReviewReason,
            }));
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == "42P01")
        {
            return Ok(Array.Empty<SepaPaymentRequestData>());
        }
    }

    /// <summary>
    /// Amount-verified confirmation report from an external channel
    /// (satflux b-mail): runs through the shared matching service, so a
    /// mismatched amount or currency routes to manual review and never
    /// settles - unlike the trusted manual confirm below.
    /// </summary>
    [HttpPost("payment-requests/report")]
    public async Task<IActionResult> ReportPayment(
        string storeId, [FromBody] SepaReportPaymentRequest request, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        if (settings is null)
            return Problem(statusCode: 400, detail: "Save the settings first (PUT settings).");

        // Verify the reference belongs to the authenticated route store.
        // The matcher independently enforces this same store boundary.
        // (same scoped lookup as ConfirmManually). Unknown references are an
        // EXPECTED case on this channel (the b-mail flow probes variable-
        // symbol candidates), so they answer outcome=unknown, not 404 -
        // matching is skipped either way, which is what isolation needs.
        await using var ctx = _dbContextFactory.CreateContext();
        var ownsReference = await ctx.SepaPaymentRequests
            .AsNoTracking()
            .AnyAsync(r => r.Reference == request.Reference && r.StoreId == storeId, cancellationToken);
        if (!ownsReference)
            return Ok(new { outcome = "unknown" });

        var outcome = await _matchingService.ProcessAsync(
            storeId,
            "bmail",
            new ConfirmedPayment(
                request.Reference,
                request.Amount,
                request.Currency.ToUpperInvariant(),
                RawJson: null,
                DedupKey: string.IsNullOrWhiteSpace(request.DedupKey) ? null : $"bmail:{request.DedupKey}",
                CreditorIban: request.CreditorIban,
                BankOriginVerified: request.BankOriginVerified),
            settings.AmountTolerance,
            cancellationToken);

        return Ok(new { outcome = outcome switch
        {
            MatchOutcome.Settled => "settled",
            MatchOutcome.Duplicate => "duplicate",
            MatchOutcome.ManualReview => "review",
            _ => "unknown",
        } });
    }

    /// <summary>
    /// "Kde je moja platba": the public NOP diagnostics timeline of one
    /// payment request (no certificate needed). Read-only, nothing is
    /// persisted and nothing is settled - the answer is a support hint:
    /// NOP only knows ids it issued (NOP backends) or ids a bank reported,
    /// and it never exposes the creditor account.
    /// </summary>
    [HttpGet("payment-requests/{reference}/nop-history")]
    public async Task<IActionResult> NopHistory(
        string storeId, string reference, CancellationToken cancellationToken)
    {
        await using var ctx = _dbContextFactory.CreateContext();
        var request = await ctx.SepaPaymentRequests
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Reference == reference && r.StoreId == storeId, cancellationToken);
        if (request is null)
            return NotFound();

        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        return Ok(await LookupNopHistoryAsync(settings, reference, cancellationToken));
    }

    private async Task<SepaNopHistoryData> LookupNopHistoryAsync(
        SepaStoreSettings? settings, string reference, CancellationToken cancellationToken)
    {
        var credentials = settings is null ? null : _configService.GetCredentials(settings);
        var (environment, result) = await _nopPublicClient.LookupForStoreAsync(credentials, reference, cancellationToken);
        return SepaNopHistoryData.From(reference, environment, result);
    }

    /// <summary>
    /// Manual confirmation - same path as the settings UI: the shared
    /// matching service settles through BTCPay's normal invoice lifecycle
    /// (webhooks fire, POS flips to paid).
    /// </summary>
    [HttpPost("payment-requests/{reference}/confirm")]
    public async Task<IActionResult> ConfirmManually(
        string storeId, string reference, CancellationToken cancellationToken)
    {
        await using var ctx = _dbContextFactory.CreateContext();
        var request = await ctx.SepaPaymentRequests
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Reference == reference && r.StoreId == storeId, cancellationToken);
        if (request is null)
            return NotFound();

        var outcome = await _matchingService.ConfirmManuallyAsync(
            storeId,
            User.Identity?.Name ?? "greenfield",
            reference,
            cancellationToken);

        return outcome switch
        {
            MatchOutcome.Settled => Ok(new { outcome = "settled" }),
            MatchOutcome.Duplicate => Ok(new { outcome = "duplicate" }),
            _ => Problem(statusCode: 409, detail: $"Payment {reference} could not be settled ({outcome})."),
        };
    }

    private SepaSettingsData Map(SepaStoreSettings? settings)
    {
        var supportedBackends = OrderedBackends();
        if (settings is null)
            return new SepaSettingsData { Configured = false, SupportedBackends = supportedBackends };

        var credentials = _configService.GetCredentials(settings);
        string? publicKeyPem = null;
        if (credentials.HasRevolutSigningKey)
        {
            try
            {
                publicKeyPem = RevolutCrypto.DerivePublicKeyPem(credentials.RevolutSigningPrivateKeyPem!);
            }
            catch (FormatException)
            {
                publicKeyPem = null;
            }
        }

        var webhookPath = !string.IsNullOrWhiteSpace(credentials.RevolutWebhookToken)
            ? $"/plugins/sepa-instant-qr/webhooks/{RevolutSource.BackendId}/{credentials.RevolutWebhookToken}"
            : null;
        var displayedBase = DisplayedWebhookBaseUrl();
        var webhookUrl = RevolutWebhookReadbackUrl(credentials, displayedBase);

        string? wiseScaPublicKeyPem = null;
        if (credentials.HasWiseScaKey)
        {
            try
            {
                wiseScaPublicKeyPem = WiseCrypto.DerivePublicKeyPem(credentials.WiseScaPrivateKeyPem!);
            }
            catch (FormatException)
            {
                wiseScaPublicKeyPem = null;
            }
        }

        var wiseWebhookPath = !string.IsNullOrWhiteSpace(credentials.WiseWebhookToken)
            ? $"/plugins/sepa-instant-qr/webhooks/{WiseSource.BackendId}/{credentials.WiseWebhookToken}"
            : null;
        var wiseWebhookUrl = WiseWebhookReadbackUrl(credentials, displayedBase);

        return new SepaSettingsData
        {
            Configured = true,
            Enabled = settings.Enabled,
            CountryProfile = settings.CountryProfile,
            Iban = settings.Iban,
            Beneficiary = settings.Beneficiary,
            Bic = settings.Bic,
            Message = settings.Message,
            ConfirmationBackend = settings.ConfirmationBackend,
            SupportedBackends = supportedBackends,
            SkQrVariant = settings.SkQrVariant,
            AmountTolerance = settings.AmountTolerance,
            NopEnvironment = credentials.NopEnvironment,
            NopCertSet = credentials.HasNopCertificate,
            FioTokenSet = credentials.HasFioToken,
            RevolutEnvironment = credentials.RevolutEnvironment,
            RevolutApiKeySet = credentials.HasRevolutApiKey,
            RevolutSigningKeySet = credentials.HasRevolutSigningKey,
            RevolutPublicKeyPem = publicKeyPem,
            RevolutWebhookRegistered = credentials.HasRevolutWebhookSecret && webhookPath is not null,
            RevolutWebhookPath = webhookPath,
            RevolutWebhookUrl = webhookUrl,
            WiseEnvironment = credentials.WiseEnvironment,
            WiseApiTokenSet = credentials.HasWiseApiToken,
            WiseProfileId = credentials.WiseProfileId,
            WiseScaKeySet = credentials.HasWiseScaKey,
            WiseScaPublicKeyPem = wiseScaPublicKeyPem,
            WiseWebhookRegistered = !string.IsNullOrWhiteSpace(credentials.WiseWebhookId) && wiseWebhookPath is not null,
            WiseWebhookPath = wiseWebhookPath,
            WiseWebhookUrl = wiseWebhookUrl,
            CheckoutConfirmEnabled = settings.CheckoutConfirmEnabled,
            NopVatsk = settings.NopVatsk,
            NopPokladnica = settings.NopPokladnica,
        };
    }

    private string[] OrderedBackends()
    {
        string[] preferred = ["manual", "fio", "revolut", "wise", "nop-mqtt", "nop-rest"];
        var ordered = new List<string>();
        foreach (var id in preferred)
        {
            if (_confirmationSources.ContainsKey(id))
                ordered.Add(id);
        }
        foreach (var id in _confirmationSources.Keys)
        {
            if (!ordered.Contains(id, StringComparer.OrdinalIgnoreCase))
                ordered.Add(id);
        }
        return ordered.ToArray();
    }

    /// <summary>
    /// Whether the store's saved credentials name this provider subscription;
    /// null when the database cannot be read. Called inside the store's write
    /// gate, so no other writer in this process changes the answer.
    /// </summary>
    private async Task<bool?> IsWebhookRecordedAsync(
        string storeId, Func<SepaBackendCredentials, string?> recordedId, string webhookId)
    {
        try
        {
            var stored = await _configService.GetSettingsAsync(storeId, CancellationToken.None);
            return stored is not null
                   && string.Equals(recordedId(_configService.GetCredentials(stored)), webhookId, StringComparison.Ordinal);
        }
        catch
        {
            return null;
        }
    }

    private static bool SameValue(string? left, string? right)
        => string.Equals(left ?? string.Empty, right ?? string.Empty, StringComparison.Ordinal);

    /// <summary>
    /// What a registration answers when another writer changed the settings
    /// under it. Says what happened to the subscription it created: withdrawn,
    /// or - when the provider did not confirm that - still to be removed by hand.
    /// </summary>
    internal static string OvertakenRegistrationDetail(string provider, string console, bool withdrawn)
        => $"{provider} accepted the webhook, but the settings of this store were changed by another request in the meantime. The webhook from this request was not saved"
           + (withdrawn ? " and has been withdrawn." : "." + UnwithdrawnSubscriptionNote(console))
           + " Read the settings again and register it again if it is still needed.";

    private static string UnwithdrawnSubscriptionNote(string console)
        => $" Withdrawing the unsaved subscription was not confirmed: check in {console} that it is gone and remove it if it is not.";

    private const string MissingBaseUrlDetail =
        "No public HTTPS address of this server is approved for webhooks. Set the Base URL in Server Settings > Branding.";

    private const string ForeignBaseUrlDetail =
        "publicBaseUrl is not an approved address of this server. A webhook is registered only for the Base URL set in Server Settings > Branding, for a host name the server's reverse proxy serves it under (VIRTUAL_HOST - in btcpayserver-docker BTCPAY_HOST and BTCPAY_ADDITIONAL_HOSTS), or for an alias the server operator listed in SEPA_WEBHOOK_BASE_URLS (environment variable BTCPAY_SEPA_WEBHOOK_BASE_URLS).";

    private string? DisplayedWebhookBaseUrl() => _webhookDestinations.Displayed(Request);

    /// <summary>
    /// The webhook URL to report for a store. While a webhook is set up it is
    /// the URL recorded for it - the one sent to the provider at registration,
    /// or the one on display when a manual signing secret was pasted - because
    /// that is where the provider delivers, whatever address the current
    /// request used. Otherwise (nothing set up, nothing recorded) it is the
    /// URL built on the base that is on display now.
    /// </summary>
    internal static string? WebhookReadbackUrl(
        string? webhookPath, bool webhookSetUp, string? recordedUrl, string? displayedBaseUrl)
    {
        if (webhookPath is null)
            return null;

        if (webhookSetUp
            && !string.IsNullOrWhiteSpace(recordedUrl)
            && recordedUrl.EndsWith(webhookPath, StringComparison.Ordinal))
            return recordedUrl;

        return displayedBaseUrl is null ? null : displayedBaseUrl + webhookPath;
    }

    internal static string RevolutWebhookPath(string token)
        => $"/plugins/sepa-instant-qr/webhooks/{RevolutSource.BackendId}/{token}";

    internal static string? RevolutWebhookReadbackUrl(SepaBackendCredentials credentials, string? displayedBaseUrl)
        => WebhookReadbackUrl(
            string.IsNullOrWhiteSpace(credentials.RevolutWebhookToken)
                ? null
                : RevolutWebhookPath(credentials.RevolutWebhookToken),
            credentials.HasRevolutWebhookSecret, credentials.RevolutWebhookUrl, displayedBaseUrl);

    internal static string? WiseWebhookReadbackUrl(SepaBackendCredentials credentials, string? displayedBaseUrl)
        => WebhookReadbackUrl(
            string.IsNullOrWhiteSpace(credentials.WiseWebhookToken)
                ? null
                : $"/plugins/sepa-instant-qr/webhooks/{WiseSource.BackendId}/{credentials.WiseWebhookToken}",
            !string.IsNullOrWhiteSpace(credentials.WiseWebhookId), credentials.WiseWebhookUrl, displayedBaseUrl);

    /// <summary>
    /// True when the provider answered a create call with a clear refusal, so
    /// nothing was created. Anything else (timeout, dropped connection, an
    /// answer that could not be read) leaves the outcome open.
    /// </summary>
    internal static bool ProviderRefused(Exception ex)
        => ex is System.Net.Http.HttpRequestException { StatusCode: { } status }
           && (int)status is >= 400 and < 500;

    /// <summary>
    /// After a create call with an open outcome: looks for a subscription that
    /// delivers to the URL of this attempt and withdraws it. The URL carries a
    /// token made for this attempt only, so nothing else can match. Best effort -
    /// when the provider cannot be reached now either, the subscription stays
    /// until it is removed in the provider's dashboard; its token routes nowhere.
    /// </summary>
    private async Task TryWithdrawUnrecordedRevolutWebhookAsync(
        Exception createFailure, SepaBackendCredentials credentials, string webhookUrl)
    {
        if (ProviderRefused(createFailure))
            return;

        try
        {
            foreach (var id in await _revolutApiClient.FindWebhookIdsByUrlAsync(credentials, webhookUrl, CancellationToken.None))
                await _revolutApiClient.DeleteWebhookAsync(credentials, id, CancellationToken.None);
        }
        catch
        {
            // Best effort, see the summary.
        }
    }

    private async Task TryWithdrawUnrecordedWiseWebhookAsync(
        Exception createFailure, SepaBackendCredentials credentials, long profileId, string webhookUrl)
    {
        if (ProviderRefused(createFailure))
            return;

        try
        {
            foreach (var id in await _wiseApiClient.FindWebhookSubscriptionIdsByUrlAsync(credentials, profileId, webhookUrl, CancellationToken.None))
                await _wiseApiClient.DeleteWebhookSubscriptionAsync(credentials, profileId, id, CancellationToken.None);
        }
        catch
        {
            // Best effort, see TryWithdrawUnrecordedRevolutWebhookAsync.
        }
    }

    internal static string? ValidatePublicHttpsBaseUrl(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return null;

        if (!Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var uri))
            return null;

        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            return null;

        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return null;

        // IP literals are judged by address range; the dotted-name rules below
        // are for DNS names only (an IPv6 literal has no dot at all).
        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            if (!System.Net.IPAddress.TryParse(uri.DnsSafeHost, out var ip) || IsNonPublicAddress(ip))
                return null;
        }
        else
        {
            var host = uri.Host.Trim().TrimEnd('.').ToLowerInvariant();
            if (string.IsNullOrEmpty(host)
                || host == "localhost"
                || host.EndsWith(".localhost", StringComparison.Ordinal)
                || host.EndsWith(".local", StringComparison.Ordinal)
                || host.EndsWith(".localdomain", StringComparison.Ordinal)
                || host.EndsWith(".internal", StringComparison.Ordinal)
                || !host.Contains('.'))
                return null;
        }

        var builder = new UriBuilder(uri.Scheme, uri.Host, uri.IsDefaultPort ? -1 : uri.Port, uri.AbsolutePath.TrimEnd('/'));
        return builder.Uri.AbsoluteUri.TrimEnd('/');
    }

    private static bool IsNonPublicAddress(System.Net.IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (System.Net.IPAddress.IsLoopback(ip)
            || ip.Equals(System.Net.IPAddress.Any)
            || ip.Equals(System.Net.IPAddress.IPv6Any)
            || ip.Equals(System.Net.IPAddress.IPv6None)
            || ip.IsIPv6LinkLocal
            || ip.IsIPv6SiteLocal
            || ip.IsIPv6UniqueLocal
            || ip.IsIPv6Multicast)
            return true;

        var bytes = ip.GetAddressBytes();
        if (bytes.Length == 16)
        {
            // Documentation (2001:db8::/32), 6to4 (2002::/16) and NAT64
            // (64:ff9b::/96) are not addresses a provider can deliver to, and the
            // last two can wrap a private IPv4 address.
            return (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8)
                   || (bytes[0] == 0x20 && bytes[1] == 0x02)
                   || (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b);
        }

        if (bytes.Length == 4)
        {
            return bytes[0] == 0
                   || bytes[0] == 10
                   || bytes[0] == 127
                   || bytes[0] >= 224
                   || (bytes[0] == 169 && bytes[1] == 254)
                   || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                   || (bytes[0] == 192 && bytes[1] == 168)
                   || (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127)
                   || (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 2)
                   || (bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100)
                   || (bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113)
                   || (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19));
        }

        return false;
    }

    private async Task SyncPaymentMethodConfigAsync(StoreData store, bool enabled)
    {
        if (!_handlers.Support(SepaInstantQrPlugin.SepaPaymentMethodId))
            return;

        store.SetPaymentMethodConfig(
            _handlers[SepaInstantQrPlugin.SepaPaymentMethodId],
            new SepaPaymentMethodConfig { Enabled = enabled });
        await _storeRepository.UpdateStore(store);
    }
}
