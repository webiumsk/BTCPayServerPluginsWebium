#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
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
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.SepaInstantQr.Controllers;

[Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[AutoValidateAntiforgeryToken]
[Route("plugins/{storeId}/sepainstantqr")]
public class UISepaController : Controller
{
    // The view renders fields with the "Settings." page-model prefix, so
    // manual ModelState errors must use the prefixed key to attach to the
    // field's asp-validation-for span (the summary shows any key either way).
    private const string NopCertFieldKey = $"Settings.{nameof(Models.SepaSettingsViewModel.NopPfxFile)}";

    private readonly StoreRepository _storeRepository;
    private readonly SepaConfigService _configService;
    private readonly SepaCertificateService _certificateService;
    private readonly SepaDbContextFactory _dbContextFactory;
    private readonly SepaMatchingService _matchingService;
    private readonly PaymentMethodHandlerDictionary _handlers;
    private readonly NopPublicClient _nopPublicClient;
    private readonly RevolutApiClient _revolutApiClient;
    private readonly WiseApiClient _wiseApiClient;
    private readonly WiseAccountDirectory _wiseAccountDirectory;
    private readonly SepaWebhookDestinations _webhookDestinations;
    private readonly System.Collections.Generic.Dictionary<string, IPaymentConfirmationSource> _confirmationSources;

    public UISepaController(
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
        System.Collections.Generic.IEnumerable<IPaymentConfirmationSource> confirmationSources,
        BTCPayServer.Services.ISettingsAccessor<BTCPayServer.Services.ServerSettings> serverSettings,
        Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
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

    [HttpGet("")]
    public async Task<IActionResult> Settings(string storeId)
    {
        var store = await _storeRepository.FindStore(storeId);
        if (store is null)
            return NotFound();

        var model = await BuildPageModelAsync(storeId);
        return View(model);
    }

    [HttpPost("")]
    [SerializeStoreWrites]
    public async Task<IActionResult> Settings(
        string storeId,
        // The view binds fields as "Settings.X" (page model) - without the
        // prefix nothing binds and Required validation silently rejects the
        // save (same pattern as UICashuMeltController).
        [Microsoft.AspNetCore.Mvc.Bind(Prefix = "Settings")] SepaSettingsViewModel model)
    {
        var store = await _storeRepository.FindStore(storeId);
        if (store is null)
            return NotFound();

        if (!ModelState.IsValid)
        {
            return await RedisplayAsync(storeId, model);
        }

        var settings = await _configService.GetSettingsAsync(storeId) ?? new SepaStoreSettings { StoreId = storeId };
        // The IBAN as stored: a Wise subscription being withdrawn below belongs
        // to the profile of this IBAN, not of the one just submitted.
        var storedIban = settings.Iban;
        settings.Enabled = model.Enabled;
        settings.CountryProfile = model.CountryProfile.ToUpperInvariant();
        settings.Iban = IbanValidator.Normalize(model.Iban);
        settings.Beneficiary = model.Beneficiary.Trim();
        settings.Bic = string.IsNullOrWhiteSpace(model.Bic) ? null : model.Bic.Trim().ToUpperInvariant();
        settings.Message = string.IsNullOrWhiteSpace(model.Message) ? null : model.Message.Trim();
        settings.ConfirmationBackend = model.ConfirmationBackend;
        settings.SkQrVariant = model.SkQrVariant;
        settings.CheckoutConfirmEnabled = model.CheckoutConfirmEnabled;
        settings.AmountTolerance = model.AmountTolerance;

        if (!await ApplyNopCertificateAsync(settings, model))
        {
            return await RedisplayAsync(storeId, model);
        }

        var fioError = await ApplyFioTokenAsync(settings, model, cancellationToken: default);
        if (fioError is not null)
        {
            ModelState.AddModelError($"Settings.{nameof(model.FioToken)}", fioError);
            return await RedisplayAsync(storeId, model);
        }

        var (revolutError, revolutRoute, revolutCleanup) = PrepareRevolutSettings(settings, model);
        if (revolutError is not null)
        {
            ModelState.AddModelError($"Settings.{nameof(model.RevolutApiKey)}", revolutError);
            return await RedisplayAsync(storeId, model);
        }

        var (wiseError, wiseRoute, wiseCleanup) = PrepareWiseSettings(settings, model, storedIban);
        if (wiseError is not null)
        {
            ModelState.AddModelError($"Settings.{nameof(model.WiseApiToken)}", wiseError);
            return await RedisplayAsync(storeId, model);
        }

        if (model.ConfirmationBackend == Services.Confirmation.Fio.FioSource.BackendId
            && !_configService.GetCredentials(settings).HasFioToken)
        {
            ModelState.AddModelError($"Settings.{nameof(model.FioToken)}",
                "The Fio backend needs an API token - generate one in Fio internetbanking (read-only scope) and paste it here.");
            return await RedisplayAsync(storeId, model);
        }

        if (settings.ConfirmationBackend == RevolutSource.BackendId
            && !_configService.GetCredentials(settings).HasRevolutApiKey)
        {
            ModelState.AddModelError($"Settings.{nameof(model.RevolutApiKey)}",
                "The Revolut Business backend needs an API key - paste one from the Revolut API Console below.");
            return await RedisplayAsync(storeId, model);
        }

        if (settings.ConfirmationBackend == WiseSource.BackendId
            && !_configService.GetCredentials(settings).HasWiseApiToken)
        {
            ModelState.AddModelError($"Settings.{nameof(model.WiseApiToken)}",
                "The Wise backend needs an API token - generate one in Wise Settings -> API tokens and paste it below.");
            return await RedisplayAsync(storeId, model);
        }

        if (model.ConfirmationBackend.StartsWith("nop-", StringComparison.Ordinal)
            && string.IsNullOrEmpty(settings.NopVatsk))
        {
            ModelState.AddModelError(NopCertFieldKey,
                "NOP backends need the eKasa cash-register certificate - upload it below.");
            return await RedisplayAsync(storeId, model);
        }

        // Credentials and the webhook routes they describe go in together;
        // subscriptions at the provider are withdrawn only once that is saved.
        var routeChanges = new List<SepaWebhookRouteChange>();
        if (revolutRoute is not null)
            routeChanges.Add(revolutRoute);
        if (wiseRoute is not null)
            routeChanges.Add(wiseRoute);
        await _configService.SaveSettingsWithWebhooksAsync(settings, routeChanges);
        if (revolutCleanup is not null)
            await revolutCleanup();
        if (wiseCleanup is not null)
            await wiseCleanup();

        if (_handlers.Support(SepaInstantQrPlugin.SepaPaymentMethodId))
        {
            store.SetPaymentMethodConfig(
                _handlers[SepaInstantQrPlugin.SepaPaymentMethodId],
                new SepaPaymentMethodConfig { Enabled = model.Enabled });
            await _storeRepository.UpdateStore(store);
        }

        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Success,
            Message = "SEPA Instant QR settings saved.",
        });
        return RedirectToAction(nameof(Settings), new { storeId });
    }

    /// <summary>
    /// Shows the page again with what was submitted. The webhook URLs are the
    /// server's to state, so the rebuilt ones replace whatever the form sent
    /// back - after a stale-URL refusal the merchant sees the current URL.
    /// </summary>
    private async Task<IActionResult> RedisplayAsync(string storeId, SepaSettingsViewModel submitted)
    {
        var page = await BuildPageModelAsync(storeId);
        submitted.RevolutWebhookUrl = page.Settings.RevolutWebhookUrl;
        submitted.RevolutWebhookUnapprovedUrl = page.Settings.RevolutWebhookUnapprovedUrl;
        submitted.WiseWebhookUrl = page.Settings.WiseWebhookUrl;
        page.Settings = submitted;
        return View(page);
    }

    /// <summary>
    /// Applies the uploaded/cleared NOP certificate via the shared
    /// SepaCertificateService (also used by the Greenfield API). Returns
    /// false with a ModelState error when the upload is invalid.
    /// </summary>
    private async Task<bool> ApplyNopCertificateAsync(SepaStoreSettings settings, SepaSettingsViewModel model)
    {
        if (model.ClearNopCertificate)
        {
            _certificateService.Clear(settings, model.NopEnvironment);
            return true;
        }

        string? pfxBase64 = null;
        if (model.NopPfxFile is not null)
        {
            using var stream = new System.IO.MemoryStream();
            await model.NopPfxFile.CopyToAsync(stream);
            pfxBase64 = Convert.ToBase64String(stream.ToArray());
        }

        var error = _certificateService.Apply(settings, new SepaCertificateUpload(
            pfxBase64,
            model.NopPfxPassword,
            model.NopCertPemFile is not null ? await ReadFormFileAsync(model.NopCertPemFile) : null,
            model.NopKeyPemFile is not null ? await ReadFormFileAsync(model.NopKeyPemFile) : null,
            model.NopEnvironment));
        if (error is null)
            return true;

        ModelState.AddModelError(NopCertFieldKey, error);
        return false;
    }

    /// <summary>
    /// Applies the write-only Fio token field: a pasted token overwrites the
    /// stored one (validated + ownership-checked by the config service),
    /// the clear checkbox removes it. Never rendered back.
    /// </summary>
    private async Task<string?> ApplyFioTokenAsync(
        SepaStoreSettings settings, SepaSettingsViewModel model, CancellationToken cancellationToken)
    {
        if (model.ClearFioToken)
        {
            _configService.ClearFioToken(settings);
            return null;
        }

        if (string.IsNullOrWhiteSpace(model.FioToken))
            return null;

        return await _configService.TrySetFioTokenAsync(settings, model.FioToken, cancellationToken);
    }

    /// <summary>
    /// Stages the Revolut fields on <paramref name="settings"/>. Route is the
    /// webhook routing row to write in the same save; RemoteCleanup withdraws a
    /// replaced subscription at Revolut and runs after that save.
    /// </summary>
    private (string? Error, SepaWebhookRouteChange? Route, Func<Task>? RemoteCleanup) PrepareRevolutSettings(
        SepaStoreSettings settings, SepaSettingsViewModel model)
    {
        var credentials = _configService.GetCredentials(settings);
        if (model.ClearRevolutCredentials)
        {
            var previousCredentials = credentials;
            var previousWebhookId = credentials.RevolutWebhookId;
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

            return (null, new SepaWebhookRouteChange(RevolutSource.BackendId, null, null), async () =>
            {
                if (previousCredentials.HasRevolutApiKey && !string.IsNullOrWhiteSpace(previousWebhookId))
                {
                    try
                    {
                        await _revolutApiClient.DeleteWebhookAsync(previousCredentials, previousWebhookId!, CancellationToken.None);
                    }
                    catch
                    {
                        // Best-effort remote cleanup.
                    }
                }
            });
        }

        var apiKey = credentials.RevolutApiKey;
        if (!string.IsNullOrWhiteSpace(model.RevolutApiKey))
        {
            var trimmed = model.RevolutApiKey.Trim();
            if (trimmed.Length < 10 || trimmed.Any(char.IsWhiteSpace))
                return ("The Revolut API key format is invalid.", null, null);
            apiKey = trimmed;
        }

        var webhookSecret = credentials.RevolutWebhookSigningSecret;
        var webhookToken = credentials.RevolutWebhookToken;
        var webhookId = credentials.RevolutWebhookId;
        var webhookUrl = credentials.RevolutWebhookUrl;
        SepaWebhookRouteChange? route = null;
        Func<Task>? remoteCleanup = null;

        if (!string.IsNullOrWhiteSpace(model.RevolutWebhookSecret))
        {
            var trimmedSecret = model.RevolutWebhookSecret.Trim();
            if (trimmedSecret.Length < 8)
                return ("Webhook signing secret is too short.", null, null);

            var previousCredentials = credentials;
            var previousWebhookId = credentials.RevolutWebhookId;
            var replacingAuto = !string.IsNullOrWhiteSpace(previousWebhookId);
            webhookSecret = trimmedSecret;
            webhookId = null;
            // Keep the URL shown on this page - the merchant has just registered
            // it at Revolut. A replaced auto-registered subscription is withdrawn
            // after the save; its deliveries no longer verify against the new secret.
            if (string.IsNullOrWhiteSpace(webhookToken))
                webhookToken = SepaConfigService.GenerateWebhookToken();
            // The URL on display for this token is the one the merchant registers:
            // always on an address the operator approves now (see RevolutSetupUrl).
            webhookUrl = RevolutSetupUrl(credentials with { RevolutWebhookToken = webhookToken }, out _);
            // Without an approved address there is no URL the merchant can have
            // registered: nothing is saved and nothing set up before is replaced.
            if (webhookUrl is null)
                return ("A webhook signing secret cannot be saved: this server has no public HTTPS address approved for webhooks. Set the Base URL in Server Settings > Branding.", null, null);
            // The merchant registered what the page showed when it was loaded. If
            // the server's address was changed in between, that is another URL:
            // nothing is saved, the reloaded page shows the current one.
            if (!string.IsNullOrWhiteSpace(model.RevolutWebhookUrl)
                && !string.Equals(model.RevolutWebhookUrl.Trim(), webhookUrl, StringComparison.Ordinal))
                return ("The webhook URL changed while this page was open. Register the URL shown now in Revolut Business, then paste its signing secret again.", null, null);

            route = new SepaWebhookRouteChange(RevolutSource.BackendId, webhookToken, null);
            if (replacingAuto && previousCredentials.HasRevolutApiKey)
            {
                remoteCleanup = async () =>
                {
                    try
                    {
                        await _revolutApiClient.DeleteWebhookAsync(previousCredentials, previousWebhookId!, CancellationToken.None);
                    }
                    catch
                    {
                        // Best-effort cleanup of replaced remote webhook.
                    }
                };
            }
        }
        else if (!string.IsNullOrWhiteSpace(apiKey) && string.IsNullOrWhiteSpace(webhookToken))
        {
            // Pre-provision token so the webhook URL is shown for manual setup.
            webhookToken = SepaConfigService.GenerateWebhookToken();
        }

        var env = string.Equals(model.RevolutEnvironment, "SANDBOX", StringComparison.OrdinalIgnoreCase)
            ? "SANDBOX"
            : "PROD";

        // Same rule as the Greenfield API: a webhook set up in another
        // environment is withdrawn instead of staying marked as registered. A
        // secret pasted in this save is already meant for the new environment
        // and is handled above.
        if (route is null)
        {
            SepaApiController.WithRevolutEnvironment(credentials, env, out var webhookRetired);
            if (webhookRetired)
            {
                var previousCredentials = credentials;
                webhookSecret = null;
                webhookId = null;
                route = new SepaWebhookRouteChange(RevolutSource.BackendId, null, null);
                if (previousCredentials.HasRevolutApiKey && !string.IsNullOrWhiteSpace(previousCredentials.RevolutWebhookId))
                {
                    remoteCleanup = async () =>
                    {
                        try
                        {
                            await _revolutApiClient.DeleteWebhookAsync(
                                previousCredentials, previousCredentials.RevolutWebhookId!, CancellationToken.None);
                        }
                        catch
                        {
                            // Best-effort cleanup of the webhook left in the old environment.
                        }
                    };
                }
            }
        }

        if (apiKey != credentials.RevolutApiKey
            || webhookSecret != credentials.RevolutWebhookSigningSecret
            || webhookToken != credentials.RevolutWebhookToken
            || webhookId != credentials.RevolutWebhookId
            || webhookUrl != credentials.RevolutWebhookUrl
            || env != credentials.RevolutEnvironment)
        {
            _configService.ApplyCredentials(settings, credentials with
            {
                RevolutApiKey = apiKey,
                RevolutEnvironment = env,
                RevolutWebhookSigningSecret = webhookSecret,
                RevolutWebhookId = webhookId,
                RevolutWebhookToken = webhookToken,
                RevolutWebhookUrl = webhookUrl,
            });
        }

        return (null, route, remoteCleanup);
    }

    /// <summary>
    /// The Revolut webhook URL the page tells the merchant to register, and
    /// the only one a pasted signing secret is saved for. It is the URL on
    /// record while that sits on an approved address, else the URL on the
    /// approved address on display; null without a URL token or an approved
    /// address. <paramref name="unapprovedUrl"/> is the URL a webhook that is
    /// set up delivers to when the operator has withdrawn its address - shown
    /// as a fact, not as something to register again.
    /// </summary>
    private string? RevolutSetupUrl(SepaBackendCredentials credentials, out string? unapprovedUrl)
    {
        unapprovedUrl = null;
        if (string.IsNullOrWhiteSpace(credentials.RevolutWebhookToken))
            return null;

        var approved = _webhookDestinations.Approved();
        var displayedBase = SepaWebhookDestinations.DisplayedBaseUrl(approved, Request);
        var readbackUrl = SepaApiController.RevolutWebhookReadbackUrl(credentials, displayedBase);
        var setupUrl = SepaWebhookDestinations.SetupWebhookUrl(
            approved, displayedBase, SepaApiController.RevolutWebhookPath(credentials.RevolutWebhookToken), readbackUrl);
        if (!string.Equals(readbackUrl, setupUrl, StringComparison.Ordinal))
            unapprovedUrl = readbackUrl;
        return setupUrl;
    }

    /// <summary>Wise counterpart of <see cref="PrepareRevolutSettings"/>.</summary>
    private (string? Error, SepaWebhookRouteChange? Route, Func<Task>? RemoteCleanup) PrepareWiseSettings(
        SepaStoreSettings settings, SepaSettingsViewModel model, string? storedIban)
    {
        var credentials = _configService.GetCredentials(settings);
        if (model.ClearWiseCredentials)
        {
            var previousCredentials = credentials;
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

            return (null, new SepaWebhookRouteChange(WiseSource.BackendId, null, null),
                () => WithdrawWiseSubscriptionAsync(settings.StoreId, storedIban, previousCredentials));
        }

        var apiToken = credentials.WiseApiToken;
        if (!string.IsNullOrWhiteSpace(model.WiseApiToken))
        {
            var trimmed = model.WiseApiToken.Trim();
            if (trimmed.Length < 10 || trimmed.Any(char.IsWhiteSpace))
                return ("The Wise API token format is invalid.", null, null);
            apiToken = trimmed;
        }

        var env = string.Equals(model.WiseEnvironment, "SANDBOX", StringComparison.OrdinalIgnoreCase)
            ? "SANDBOX"
            : "PROD";

        var profileId = model.WiseProfileId;

        if (apiToken != credentials.WiseApiToken
            || env != credentials.WiseEnvironment
            || profileId != credentials.WiseProfileId)
        {
            var updated = credentials with
            {
                WiseApiToken = apiToken,
                WiseEnvironment = env,
                WiseProfileId = profileId,
            };

            // Same rule as the Greenfield API: a webhook registered for another
            // profile or environment is withdrawn instead of staying marked as
            // registered. Polling carries on until a new webhook is registered.
            if (SepaApiController.WiseWebhookTargetChanged(credentials, updated))
            {
                _configService.ApplyCredentials(settings, updated with { WiseWebhookId = null, WiseWebhookToken = null });
                return (null, new SepaWebhookRouteChange(WiseSource.BackendId, null, null),
                    () => WithdrawWiseSubscriptionAsync(settings.StoreId, storedIban, credentials));
            }

            _configService.ApplyCredentials(settings, updated);
        }

        return (null, null, null);
    }

    /// <summary>
    /// Withdraws the subscription at Wise with the credentials (and profile)
    /// that created it. The local route is removed by the settings save.
    /// </summary>
    private async Task WithdrawWiseSubscriptionAsync(
        string storeId, string? storeIban, SepaBackendCredentials previousCredentials)
    {
        if (!previousCredentials.HasWiseApiToken || string.IsNullOrWhiteSpace(previousCredentials.WiseWebhookId))
            return;

        try
        {
            var profileId = previousCredentials.WiseProfileId;
            if (profileId is not > 0)
            {
                var ctx = await _wiseAccountDirectory.ResolveProfileContextAsync(
                    storeId, previousCredentials, storeIban, forceRefresh: false, CancellationToken.None);
                profileId = ctx?.ProfileId;
            }
            if (profileId is > 0)
            {
                await _wiseApiClient.DeleteWebhookSubscriptionAsync(
                    previousCredentials, profileId.Value, previousCredentials.WiseWebhookId!, CancellationToken.None);
            }
        }
        catch
        {
            // Best-effort remote cleanup.
        }
    }

    [HttpPost("wise/generate-sca-key")]
    [SerializeStoreWrites]
    public async Task<IActionResult> GenerateWiseScaKey(string storeId)
    {
        var settings = await _configService.GetSettingsAsync(storeId);
        if (settings is null)
        {
            TempData.SetStatusMessageModel(new StatusMessageModel
            {
                Severity = StatusMessageModel.StatusSeverity.Warning,
                Message = "Save the settings first.",
            });
            return RedirectToAction(nameof(Settings), new { storeId });
        }

        var (privatePem, _) = WiseCrypto.GenerateRsaKeyPair();
        var credentials = _configService.GetCredentials(settings);
        _configService.ApplyCredentials(settings, credentials with { WiseScaPrivateKeyPem = privatePem });
        await _configService.SaveSettingsAsync(settings);

        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Success,
            Message = "Wise RSA-2048 SCA key generated. Upload the public key in Wise -> Settings -> API tokens -> Manage public keys.",
        });
        return RedirectToAction(nameof(Settings), new { storeId });
    }

    private static async Task<string> ReadFormFileAsync(Microsoft.AspNetCore.Http.IFormFile file)
    {
        using var reader = new System.IO.StreamReader(file.OpenReadStream());
        return await reader.ReadToEndAsync();
    }

    [HttpPost("test-backend")]
    public async Task<IActionResult> TestBackend(string storeId, CancellationToken cancellationToken)
    {
        var settings = await _configService.GetSettingsAsync(storeId);
        if (settings is null)
        {
            TempData.SetStatusMessageModel(new StatusMessageModel
            {
                Severity = StatusMessageModel.StatusSeverity.Warning,
                Message = "Save the settings first.",
            });
            return RedirectToAction(nameof(Settings), new { storeId });
        }

        if (!_confirmationSources.TryGetValue(settings.ConfirmationBackend, out var source))
        {
            TempData.SetStatusMessageModel(new StatusMessageModel
            {
                Severity = StatusMessageModel.StatusSeverity.Error,
                Message = $"Unknown confirmation backend '{settings.ConfirmationBackend}'.",
            });
            return RedirectToAction(nameof(Settings), new { storeId });
        }

        var result = await source.TestAsync(settings, cancellationToken);
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = result.Ok ? StatusMessageModel.StatusSeverity.Success : StatusMessageModel.StatusSeverity.Error,
            Message = result.Message ?? (result.Ok ? "Backend test passed." : "Backend test failed."),
        });
        return RedirectToAction(nameof(Settings), new { storeId });
    }

    /// <summary>
    /// "Kde je moja platba": public NOP diagnostics timeline of one payment
    /// request. Read-only; the merchant still confirms in the bank.
    /// </summary>
    [HttpGet("nop-history/{reference}")]
    public async Task<IActionResult> NopHistory(string storeId, string reference, CancellationToken cancellationToken)
    {
        await using var ctx = _dbContextFactory.CreateContext();
        var request = await ctx.SepaPaymentRequests
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Reference == reference && r.StoreId == storeId, cancellationToken);
        if (request is null)
            return NotFound();

        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        var credentials = settings is null ? null : _configService.GetCredentials(settings);
        var (environment, result) = await _nopPublicClient.LookupForStoreAsync(credentials, reference, cancellationToken);

        return View(new SepaNopHistoryPageViewModel
        {
            StoreId = storeId,
            InvoiceId = request.InvoiceId,
            Result = SepaNopHistoryData.From(reference, environment, result),
        });
    }

    /// <summary>
    /// ManualConfirm: the merchant verified the transfer in their banking
    /// app. Settles the invoice through the shared matching path so the
    /// normal BTCPay lifecycle (webhooks, POS paid screen) runs.
    /// </summary>
    [HttpPost("confirm/{reference}")]
    public async Task<IActionResult> ConfirmManually(string storeId, string reference, CancellationToken cancellationToken)
    {
        await using var ctx = _dbContextFactory.CreateContext();
        var request = await ctx.SepaPaymentRequests
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Reference == reference && r.StoreId == storeId, cancellationToken);
        if (request is null)
            return NotFound();

        var outcome = await _matchingService.ConfirmManuallyAsync(
            storeId,
            User.Identity?.Name ?? "unknown",
            reference,
            cancellationToken);

        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = outcome == MatchOutcome.Settled
                ? StatusMessageModel.StatusSeverity.Success
                : StatusMessageModel.StatusSeverity.Warning,
            Message = outcome switch
            {
                MatchOutcome.Settled => $"Payment {reference} marked as paid.",
                MatchOutcome.Duplicate => $"Payment {reference} was already confirmed.",
                _ => $"Payment {reference} could not be settled ({outcome}).",
            },
        });
        return RedirectToAction(nameof(Settings), new { storeId });
    }

    private async Task<SepaSettingsPageViewModel> BuildPageModelAsync(string storeId)
    {
        var settings = await _configService.GetSettingsAsync(storeId);
        var credentials = settings is null ? new SepaBackendCredentials() : _configService.GetCredentials(settings);
        string? revolutPublicKeyPem = null;
        if (credentials.HasRevolutSigningKey)
        {
            try
            {
                revolutPublicKeyPem = RevolutCrypto.DerivePublicKeyPem(credentials.RevolutSigningPrivateKeyPem!);
            }
            catch (FormatException)
            {
                revolutPublicKeyPem = null;
            }
        }
        // Revolut: the URL to register by hand (see RevolutSetupUrl). Wise has
        // no manual setup, so its URL is the same one the Greenfield API
        // reports: the one recorded for a webhook that is set up, else the URL
        // on an approved address.
        var displayedBase = _webhookDestinations.Displayed(Request);
        var webhookUrl = RevolutSetupUrl(credentials, out var revolutUnapprovedUrl);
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
        var wiseWebhookUrl = SepaApiController.WiseWebhookReadbackUrl(credentials, displayedBase);

        var model = new SepaSettingsPageViewModel
        {
            StoreId = storeId,
            Settings = settings is null
                ? new SepaSettingsViewModel()
                : new SepaSettingsViewModel
                {
                    Enabled = settings.Enabled,
                    CountryProfile = settings.CountryProfile,
                    Iban = settings.Iban,
                    Beneficiary = settings.Beneficiary,
                    Bic = settings.Bic,
                    Message = settings.Message,
                    ConfirmationBackend = settings.ConfirmationBackend,
                    SkQrVariant = settings.SkQrVariant,
                    AmountTolerance = settings.AmountTolerance,
                    NopEnvironment = credentials.NopEnvironment,
                    NopCertSet = credentials.HasNopCertificate,
                    NopVatsk = settings.NopVatsk,
                    NopPokladnica = settings.NopPokladnica,
                    FioTokenSet = credentials.HasFioToken,
                    RevolutEnvironment = credentials.RevolutEnvironment,
                    RevolutApiKeySet = credentials.HasRevolutApiKey,
                    RevolutSigningKeySet = credentials.HasRevolutSigningKey,
                    RevolutPublicKeyPem = revolutPublicKeyPem,
                    RevolutWebhookRegistered = credentials.HasRevolutWebhookSecret && !string.IsNullOrWhiteSpace(credentials.RevolutWebhookToken),
                    RevolutWebhookUrl = webhookUrl,
                    RevolutWebhookUnapprovedUrl = revolutUnapprovedUrl,
                    WiseEnvironment = credentials.WiseEnvironment,
                    WiseApiTokenSet = credentials.HasWiseApiToken,
                    WiseProfileId = credentials.WiseProfileId,
                    WiseScaKeySet = credentials.HasWiseScaKey,
                    WiseScaPublicKeyPem = wiseScaPublicKeyPem,
                    WiseWebhookRegistered = !string.IsNullOrWhiteSpace(credentials.WiseWebhookId) && !string.IsNullOrWhiteSpace(credentials.WiseWebhookToken),
                    WiseWebhookUrl = wiseWebhookUrl,
                    CheckoutConfirmEnabled = settings.CheckoutConfirmEnabled,
                },
        };

        try
        {
            await using var ctx = _dbContextFactory.CreateContext();
            var rows = await ctx.SepaPaymentRequests
                .AsNoTracking()
                .Where(r => r.StoreId == storeId &&
                            (r.State == SepaPaymentRequestState.Pending || r.State == SepaPaymentRequestState.ManualReview))
                .OrderByDescending(r => r.CreatedAt)
                .Take(100)
                .ToListAsync();

            foreach (var row in rows)
            {
                var vm = new SepaPendingRowViewModel
                {
                    Reference = row.Reference,
                    InvoiceId = row.InvoiceId,
                    State = row.State,
                    AmountDue = row.AmountDue,
                    Currency = row.Currency,
                    CreatedAt = row.CreatedAt,
                    ReviewReason = row.ReviewReason,
                };
                if (row.State == SepaPaymentRequestState.ManualReview)
                    model.ReviewRequests.Add(vm);
                else
                    model.PendingRequests.Add(vm);
            }
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == "42P01")
        {
            // Tables not migrated yet - show empty lists.
        }

        return model;
    }
}
