using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.SepaInstantQr.Controllers;
using BTCPayServer.Plugins.SepaInstantQr.Data;
using BTCPayServer.Plugins.SepaInstantQr.Data.Entities;
using BTCPayServer.Plugins.SepaInstantQr.Services;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Revolut;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BTCPayServer.Plugins.SepaInstantQr.Tests;

[Collection("SEPA isolation database")]
public class RevolutIsolationTests
{
    private const string Store = "synthetic-revolut-store-a";
    private const string OriginalIban = "LT601010012345678901";
    private const string OtherIban = "SK6807200002891987426353";
    private const string Reference = "QR-00000000000000000000000000000099";
    private const string WebhookSecret = "whsec_synthetic_isolation_secret";
    private const string WebhookToken = "synthetic-webhook-token-256bit-value";

    private readonly SepaIsolationDatabase _database;

    public RevolutIsolationTests(SepaIsolationDatabase database) => _database = database;

    private sealed class RecordingSpy : SepaPaymentRecorder
    {
        private int _calls;
        public int Calls => _calls;

        public RecordingSpy() : base(null!, null!, null!, null!, NullLogger<SepaPaymentRecorder>.Instance) { }

        public override Task<SepaRecordingResult> RecordAsync(SepaPaymentRequest request, decimal amount,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(SepaRecordingResult.Recorded);
        }
    }

    private sealed class RevolutBankStub : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public RevolutBankStub(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_respond(request));
    }

    private static HttpResponseMessage Json(object payload)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };

    private static string WebhookSignature(string secret, string timestamp, string rawBody)
    {
        var mac = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes($"v1.{timestamp}.{rawBody}"));
        return "v1=" + Convert.ToHexStringLower(mac);
    }

    private async Task<(SepaConfigService Config, RevolutSource Source, SepaWebhookController Controller, RecordingSpy Recorder, SepaStoreSettings Settings)>
        ArrangeAsync(string returnedBankDetailsIban)
    {
        await _database.ResetAsync();

        var config = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        var settings = new SepaStoreSettings
        {
            StoreId = Store,
            Enabled = true,
            Iban = OriginalIban,
            Beneficiary = "Revolut Merchant",
            ConfirmationBackend = RevolutSource.BackendId,
        };
        config.ApplyCredentials(settings, new SepaBackendCredentials
        {
            RevolutEnvironment = "SANDBOX",
            RevolutApiKey = "rev_synthetic_api_key_12345",
            RevolutWebhookSigningSecret = WebhookSecret,
            RevolutWebhookToken = WebhookToken,
        });
        await config.SaveSettingsAsync(settings);
        await config.UpsertWebhookAsync(Store, RevolutSource.BackendId, WebhookToken, "wh-ext-1");

        await using (var ctx = _database.Factory.CreateContext())
        {
            ctx.SepaPaymentRequests.Add(new SepaPaymentRequest
            {
                Reference = Reference,
                InvoiceId = "synthetic-invoice-rev",
                StoreId = Store,
                Iban = OriginalIban,
                AmountDue = 19.90m,
                Currency = "EUR",
                Backend = RevolutSource.BackendId,
                State = SepaPaymentRequestState.Pending,
            });
            await ctx.SaveChangesAsync();
        }

        var transactionPayload = new
        {
            id = "rev-tx-1001",
            type = "transfer",
            state = "completed",
            reference = Reference,
            completed_at = "2026-12-21T12:00:00Z",
            legs = new[] { new { account_id = "acc-eur-main", amount = 19.90m, currency = "EUR" } },
        };

        var bank = new RevolutBankStub(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/1.0/transaction/rev-tx-1001")
                return Json(transactionPayload);
            if (path == "/api/1.0/transactions")
                return Json(new[] { transactionPayload });
            if (path == "/api/1.0/accounts/acc-eur-main/bank-details")
                return Json(new[] { new { iban = returnedBankDetailsIban, bic = "REVOLT21" } });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var recorder = new RecordingSpy();
        var matcher = new SepaMatchingService(_database.Factory, recorder, NullLogger<SepaMatchingService>.Instance);
        var client = new RevolutApiClient(bank);
        var source = new RevolutSource(
            client,
            new RevolutAccountDirectory(client),
            new RevolutTransactionProcessor(),
            config,
            _database.Factory,
            matcher,
            NullLogger<RevolutSource>.Instance);
        source.UtcNow = () => DateTimeOffset.FromUnixTimeMilliseconds(1_780_000_000_000);

        var controller = new SepaWebhookController(config, [source], NullLogger<SepaWebhookController>.Instance);
        return (config, source, controller, recorder, settings);
    }

    private static IActionResult SetRequest(SepaWebhookController controller, string rawBody, string? timestamp, string? signature)
    {
        var http = new DefaultHttpContext();
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(rawBody));
        if (timestamp is not null)
            http.Request.Headers["Revolut-Request-Timestamp"] = timestamp;
        if (signature is not null)
            http.Request.Headers["Revolut-Signature"] = signature;
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        return new EmptyResult();
    }

    private async Task<SepaPaymentRequest> ReadRequestAsync()
    {
        await using var ctx = _database.Factory.CreateContext();
        return await ctx.SepaPaymentRequests.AsNoTracking().SingleAsync(r => r.Reference == Reference);
    }

    [Fact]
    public async Task Webhook_settles_once_and_subsequent_catchup_poll_deduplicates()
    {
        var (_, source, controller, recorder, settings) = await ArrangeAsync(OriginalIban);
        var rawBody = JsonSerializer.Serialize(new
        {
            event_type = "ignored",
            @event = "TransactionStateChanged",
            data = new { id = "rev-tx-1001", old_state = "pending", new_state = "completed" },
        });
        const string ts = "1780000000000";
        var sig = WebhookSignature(WebhookSecret, ts, rawBody);

        // Unknown token -> 404
        SetRequest(controller, rawBody, ts, sig);
        Assert.IsType<NotFoundResult>(await controller.Receive("revolut", "wrong-token-1234567890", CancellationToken.None));

        // Bad signature -> 401
        SetRequest(controller, rawBody, ts, "v1=deadbeef");
        Assert.IsType<UnauthorizedResult>(await controller.Receive("revolut", WebhookToken, CancellationToken.None));
        Assert.Equal(0, recorder.Calls);

        // Valid webhook -> settles
        SetRequest(controller, rawBody, ts, sig);
        Assert.IsType<OkObjectResult>(await controller.Receive("revolut", WebhookToken, CancellationToken.None));
        Assert.Equal(1, recorder.Calls);
        var settled = await ReadRequestAsync();
        Assert.Equal(SepaPaymentRequestState.Confirmed, settled.State);
        Assert.Equal("revolut", settled.ConfirmedBy);

        // Subsequent catch-up poll seeing the exact same transaction must not record twice
        await source.PollStoreAsync(settings, CancellationToken.None);
        Assert.Equal(1, recorder.Calls);
    }

    [Fact]
    public async Task Foreign_revolut_account_iban_routes_to_manual_review_even_with_valid_signature()
    {
        var (_, _, controller, recorder, _) = await ArrangeAsync(OtherIban);
        var rawBody = JsonSerializer.Serialize(new
        {
            @event = "TransactionCreated",
            data = new { id = "rev-tx-1001", state = "completed" },
        });
        const string ts = "1780000000000";
        var sig = WebhookSignature(WebhookSecret, ts, rawBody);

        SetRequest(controller, rawBody, ts, sig);
        Assert.IsType<OkObjectResult>(await controller.Receive("revolut", WebhookToken, CancellationToken.None));

        Assert.Equal(0, recorder.Calls);
        var row = await ReadRequestAsync();
        Assert.Equal(SepaPaymentRequestState.ManualReview, row.State);
        Assert.Null(row.DedupKey);
    }

    [Fact]
    public async Task Generic_polling_hosted_service_drives_revolut_catchup_for_pending_store()
    {
        var (_, source, _, recorder, _) = await ArrangeAsync(OriginalIban);
        var hosted = new SepaPollingHostedService(
            _database.Factory,
            [source],
            NullLogger<SepaPollingHostedService>.Instance);

        await hosted.PollAllAsync(CancellationToken.None);

        Assert.Equal(1, recorder.Calls);
        var row = await ReadRequestAsync();
        Assert.Equal(SepaPaymentRequestState.Confirmed, row.State);
    }

    private sealed class GatedPollingSource(string id, Task release) : IPollingConfirmationSource
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _polls;
        public Task Entered => _entered.Task;
        public int Polls => Volatile.Read(ref _polls);
        public string Id => id;
        public bool RequiresPolling => true;
        public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(60);

        public Task<ConfirmationTestResult> TestAsync(SepaStoreSettings settings, CancellationToken cancellationToken)
            => Task.FromResult(new ConfirmationTestResult(true, null));

        public async Task PollStoreAsync(SepaStoreSettings settings, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _polls);
            _entered.TrySetResult();
            await release.WaitAsync(cancellationToken);
        }
    }

    private async Task SeedLaneStoresAsync()
    {
        await _database.ResetAsync();
        await using var ctx = _database.Factory.CreateContext();
        foreach (var backend in new[] { "stalled-bank", "healthy-bank" })
        {
            ctx.SepaStoreSettings.Add(new SepaStoreSettings
            {
                StoreId = "lane-" + backend,
                Enabled = true,
                Iban = OriginalIban,
                Beneficiary = "Lane Merchant",
                ConfirmationBackend = backend,
            });
            ctx.SepaPaymentRequests.Add(new SepaPaymentRequest
            {
                Reference = "QR-lane-" + backend,
                InvoiceId = "synthetic-invoice-" + backend,
                StoreId = "lane-" + backend,
                Iban = OriginalIban,
                AmountDue = 5m,
                Currency = "EUR",
                Backend = backend,
                State = SepaPaymentRequestState.Pending,
            });
        }
        await ctx.SaveChangesAsync();
    }

    [Fact]
    public async Task A_backend_stalled_across_ticks_does_not_stop_another_backend_from_polling_again()
    {
        await SeedLaneStoresAsync();

        var releaseStalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalled = new GatedPollingSource("stalled-bank", releaseStalled.Task);
        var healthy = new GatedPollingSource("healthy-bank", Task.CompletedTask) { PollInterval = TimeSpan.Zero };
        using var hosted = new SepaPollingHostedService(
            _database.Factory, [stalled, healthy], NullLogger<SepaPollingHostedService>.Instance)
        {
            MasterTickInterval = TimeSpan.FromMilliseconds(50),
        };

        await hosted.StartAsync(CancellationToken.None);
        try
        {
            await stalled.Entered.WaitAsync(TimeSpan.FromSeconds(10));

            // The stalled backend never returns from its first poll; the healthy
            // one has to keep coming round on its own schedule regardless.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (healthy.Polls < 3 && DateTime.UtcNow < deadline)
                await Task.Delay(25);

            Assert.True(healthy.Polls >= 3, $"healthy backend polled {healthy.Polls} time(s)");
            Assert.Equal(1, stalled.Polls);
        }
        finally
        {
            releaseStalled.SetResult();
            await hosted.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_stalled_backend_does_not_hold_up_the_stores_of_another_backend()
    {
        await SeedLaneStoresAsync();

        var releaseStalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalled = new GatedPollingSource("stalled-bank", releaseStalled.Task);
        var healthy = new GatedPollingSource("healthy-bank", Task.CompletedTask);
        var hosted = new SepaPollingHostedService(
            _database.Factory, [stalled, healthy], NullLogger<SepaPollingHostedService>.Instance);

        var pass = hosted.PollAllAsync(CancellationToken.None);
        await stalled.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        // The healthy backend is polled while the stalled one is still waiting on its provider.
        await healthy.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(pass.IsCompleted);

        releaseStalled.SetResult();
        await pass.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Cross_store_webhook_cannot_settle_or_mutate_another_stores_request()
    {
        var (_, _, controller, recorder, _) = await ArrangeAsync(OriginalIban);
        const string foreignRef = "QR-00000000000000000000000000000088";
        await using (var ctx = _database.Factory.CreateContext())
        {
            ctx.SepaPaymentRequests.Add(new SepaPaymentRequest
            {
                Reference = foreignRef,
                InvoiceId = "synthetic-invoice-foreign",
                StoreId = "synthetic-revolut-store-b",
                Iban = OriginalIban,
                AmountDue = 19.90m,
                Currency = "EUR",
                Backend = RevolutSource.BackendId,
                State = SepaPaymentRequestState.Pending,
            });
            await ctx.SaveChangesAsync();
        }

        // Store A's valid signed webhook delivering a transaction whose reference belongs to Store B
        var bank = new RevolutBankStub(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/1.0/transaction/rev-tx-foreign")
                return Json(new
                {
                    id = "rev-tx-foreign",
                    type = "topup",
                    state = "completed",
                    reference = foreignRef,
                    legs = new[] { new { account_id = "acc-eur-main", amount = 19.90m, currency = "EUR" } },
                });
            return Json(new[] { new { iban = OriginalIban, bic = "REVOLT21" } });
        });
        var config = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        var storedSettings = (await config.GetSettingsAsync(Store))!;
        config.ApplyCredentials(storedSettings, new SepaBackendCredentials
        {
            RevolutEnvironment = "SANDBOX",
            RevolutApiKey = "rev_synthetic_api_key_12345",
            RevolutWebhookSigningSecret = WebhookSecret,
            RevolutWebhookToken = WebhookToken,
        });
        await config.SaveSettingsAsync(storedSettings);

        var matcher = new SepaMatchingService(_database.Factory, recorder, NullLogger<SepaMatchingService>.Instance);
        var client = new RevolutApiClient(bank);
        var isolatedSource = new RevolutSource(
            client, new RevolutAccountDirectory(client), new RevolutTransactionProcessor(),
            config, _database.Factory, matcher, NullLogger<RevolutSource>.Instance);
        isolatedSource.UtcNow = () => DateTimeOffset.FromUnixTimeMilliseconds(1_780_000_000_000);
        var isolatedController = new SepaWebhookController(config, [isolatedSource], NullLogger<SepaWebhookController>.Instance);

        var rawBody = JsonSerializer.Serialize(new
        {
            @event = "TransactionCreated",
            data = new { id = "rev-tx-foreign", state = "completed" },
        });
        const string ts = "1780000000000";
        SetRequest(isolatedController, rawBody, ts, WebhookSignature(WebhookSecret, ts, rawBody));

        Assert.IsType<OkObjectResult>(await isolatedController.Receive("revolut", WebhookToken, CancellationToken.None));
        Assert.Equal(0, recorder.Calls);

        await using var verifyCtx = _database.Factory.CreateContext();
        var foreignRow = await verifyCtx.SepaPaymentRequests.AsNoTracking().SingleAsync(r => r.Reference == foreignRef);
        Assert.Equal(SepaPaymentRequestState.Pending, foreignRow.State);
        Assert.Null(foreignRow.DedupKey);
        _ = controller;
    }

    [Fact]
    public async Task Webhook_controller_rejects_oversized_invalid_utf8_and_disabled_store()
    {
        var (config, _, controller, recorder, settings) = await ArrangeAsync(OriginalIban);

        // Invalid UTF-8 bytes -> 400
        var badUtf8Ctx = new DefaultHttpContext();
        badUtf8Ctx.Request.Body = new MemoryStream([0xFF, 0xFE, 0xFD]);
        controller.ControllerContext = new ControllerContext { HttpContext = badUtf8Ctx };
        Assert.IsType<BadRequestResult>(await controller.Receive("revolut", WebhookToken, CancellationToken.None));

        // Oversized body (> 256 KB) -> 413
        var bigCtx = new DefaultHttpContext();
        bigCtx.Request.Body = new MemoryStream(new byte[SepaWebhookController.MaxBodyBytes + 1]);
        controller.ControllerContext = new ControllerContext { HttpContext = bigCtx };
        var tooLarge = Assert.IsType<StatusCodeResult>(await controller.Receive("revolut", WebhookToken, CancellationToken.None));
        Assert.Equal(413, tooLarge.StatusCode);

        // Disabled store -> 404
        settings.Enabled = false;
        await config.SaveSettingsAsync(settings);
        SetRequest(controller, "{}", "1780000000000", "v1=deadbeef");
        Assert.IsType<NotFoundResult>(await controller.Receive("revolut", WebhookToken, CancellationToken.None));
        Assert.Equal(0, recorder.Calls);
    }

    [Fact]
    public async Task Poll_fetches_topup_credits_omits_type_filter_and_does_not_advance_checkpoint_on_failure()
    {
        await _database.ResetAsync();
        var config = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        var settings = new SepaStoreSettings
        {
            StoreId = Store,
            Enabled = true,
            Iban = OriginalIban,
            Beneficiary = "Revolut Merchant",
            ConfirmationBackend = RevolutSource.BackendId,
        };
        config.ApplyCredentials(settings, new SepaBackendCredentials
        {
            RevolutEnvironment = "SANDBOX",
            RevolutApiKey = "rev_synthetic_api_key_12345",
        });
        await config.SaveSettingsAsync(settings);

        await using (var ctx = _database.Factory.CreateContext())
        {
            ctx.SepaPaymentRequests.Add(new SepaPaymentRequest
            {
                Reference = Reference,
                InvoiceId = "inv-topup",
                StoreId = Store,
                Iban = OriginalIban,
                AmountDue = 15.00m,
                Currency = "EUR",
                Backend = RevolutSource.BackendId,
                State = SepaPaymentRequestState.Pending,
                CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_780_000_000_000) - TimeSpan.FromHours(1),
            });
            await ctx.SaveChangesAsync();
        }

        var queries = new List<string>();
        var failBankDetails = true;
        var bank = new RevolutBankStub(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/1.0/transactions")
            {
                queries.Add(req.RequestUri.Query);
                return Json(new[]
                {
                    new
                    {
                        id = "rev-topup-1",
                        type = "topup",
                        state = "completed",
                        reference = Reference,
                        completed_at = "2026-12-21T12:00:00Z",
                        legs = new[] { new { account_id = "acc-eur-main", amount = 15.00m, currency = "EUR" } },
                    },
                });
            }
            if (failBankDetails)
            {
                failBankDetails = false;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            return Json(new[] { new { iban = OriginalIban, bic = "REVOLT21" } });
        });

        var recorder = new RecordingSpy();
        var matcher = new SepaMatchingService(_database.Factory, recorder, NullLogger<SepaMatchingService>.Instance);
        var client = new RevolutApiClient(bank);
        var source = new RevolutSource(
            client, new RevolutAccountDirectory(client), new RevolutTransactionProcessor(),
            config, _database.Factory, matcher, NullLogger<RevolutSource>.Instance);
        source.UtcNow = () => DateTimeOffset.FromUnixTimeMilliseconds(1_780_000_000_000);

        // First poll fails on bank-details -> throws and does not settle or advance checkpoint
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.PollStoreAsync(settings, CancellationToken.None));
        Assert.Equal(0, recorder.Calls);
        Assert.DoesNotContain("type=", Assert.Single(queries));

        // Second poll retries and settles the "topup" SEPA credit
        await source.PollStoreAsync(settings, CancellationToken.None);
        Assert.Equal(1, recorder.Calls);
        Assert.Equal(SepaPaymentRequestState.Confirmed, (await ReadRequestAsync()).State);
    }

    [Fact]
    public async Task Api_controller_revolut_lifecycle_preprovisions_url_rotates_secret_and_cleans_up_remote_webhook()
    {
        await _database.ResetAsync();
        var config = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        var settings = new SepaStoreSettings
        {
            StoreId = Store,
            Enabled = true,
            Iban = OriginalIban,
            Beneficiary = "Revolut Merchant",
            ConfirmationBackend = "manual",
        };
        await config.SaveSettingsAsync(settings);

        var deletedWebhookIds = new List<string>();
        var storedWebhookIdsAtRemoteDelete = new List<string?>();
        var remoteDeleteHosts = new List<string>();
        var nextAutoWebhook = 0;
        var bank = new RevolutBankStub(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/api/2.0/webhooks")
            {
                nextAutoWebhook++;
                return Json(new { id = $"wh-auto-{nextAutoWebhook}", signing_secret = "whsec_auto_1234567890" });
            }
            if (req.Method == HttpMethod.Delete && req.RequestUri!.AbsolutePath.StartsWith("/api/2.0/webhooks/"))
            {
                deletedWebhookIds.Add(req.RequestUri.AbsolutePath["/api/2.0/webhooks/".Length..]);
                remoteDeleteHosts.Add(req.RequestUri.Host);
                // What the store has saved at the moment Revolut is asked to withdraw.
                var stored = config.GetSettingsAsync(Store).GetAwaiter().GetResult();
                storedWebhookIdsAtRemoteDelete.Add(config.GetCredentials(stored!).RevolutWebhookId);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new RevolutApiClient(bank);
        var source = new RevolutSource(
            client, new RevolutAccountDirectory(client), new RevolutTransactionProcessor(),
            config, _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            NullLogger<RevolutSource>.Instance);

        var serverSettings = new FixedServerSettings("https://satflux.org");
        var api = new SepaApiController(
            null!, config, new SepaCertificateService(config), _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            null!, null!, client, null!, null!, [new ManualConfirmSource(), source], serverSettings,
            ServerConfiguration.WithWebhookAliases());
        api.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        // 1. Set credentials -> pre-provisions webhook path (not yet active in SepaStoreWebhooks)
        var credRes = Assert.IsType<OkObjectResult>(await api.SetRevolutCredentials(
            Store, new Models.SepaRevolutCredentialsRequest { ApiKey = "rev_synthetic_api_key_12345", Environment = "SANDBOX" }, CancellationToken.None));
        var credData = Assert.IsType<Models.SepaSettingsData>(credRes.Value);
        Assert.True(credData.RevolutApiKeySet);
        Assert.False(credData.RevolutWebhookRegistered);
        Assert.NotNull(credData.RevolutWebhookPath);
        Assert.Contains("revolut", credData.SupportedBackends);

        // 2. Generate Ed25519 signing key -> returns public PEM only
        var keyRes = Assert.IsType<OkObjectResult>(await api.GenerateRevolutSigningKey(Store, CancellationToken.None));
        var keyData = Assert.IsType<Models.SepaSettingsData>(keyRes.Value);
        Assert.True(keyData.RevolutSigningKeySet);
        Assert.Contains("BEGIN PUBLIC KEY", keyData.RevolutPublicKeyPem);
        Assert.DoesNotContain("PRIVATE KEY", keyData.RevolutPublicKeyPem);

        // 3. A caller cannot point the subscription at a host of its choosing:
        //    only the server's own Base URL is registered, and Revolut is not asked
        var foreignRes = Assert.IsType<ObjectResult>(await api.RegisterRevolutWebhook(
            Store, new Models.SepaRevolutWebhookRegisterRequest { PublicBaseUrl = "https://collector.example.org" }, CancellationToken.None));
        Assert.Equal(400, foreignRes.StatusCode);
        Assert.Equal(0, nextAutoWebhook);

        //    ... nor through the host of its own request when no Base URL is set
        serverSettings.Settings.BaseUrl = null;
        api.HttpContext.Request.Scheme = "https";
        api.HttpContext.Request.Host = new HostString("collector.example.org");
        var spoofedRes = Assert.IsType<ObjectResult>(await api.RegisterRevolutWebhook(Store, null, CancellationToken.None));
        Assert.Equal(400, spoofedRes.StatusCode);
        Assert.Equal(0, nextAutoWebhook);
        api.HttpContext.Request.Scheme = "http";
        api.HttpContext.Request.Host = default;
        serverSettings.Settings.BaseUrl = "https://satflux.org";

        //    Auto-register webhook -> stores hashed token in SepaStoreWebhooks
        var regRes = Assert.IsType<OkObjectResult>(await api.RegisterRevolutWebhook(
            Store, new Models.SepaRevolutWebhookRegisterRequest { PublicBaseUrl = "https://satflux.org" }, CancellationToken.None));
        var regData = Assert.IsType<Models.SepaSettingsData>(regRes.Value);
        Assert.True(regData.RevolutWebhookRegistered);
        Assert.StartsWith("https://satflux.org/plugins/sepa-instant-qr/webhooks/revolut/", regData.RevolutWebhookUrl);
        var autoPath = regData.RevolutWebhookPath;

        //    Settings keep reporting the URL Revolut was given, also after the
        //    server's Base URL has changed
        serverSettings.Settings.BaseUrl = "https://moved.example.org";
        var readback = Assert.IsType<Models.SepaSettingsData>(
            Assert.IsType<OkObjectResult>(await api.GetSettings(Store, CancellationToken.None)).Value);
        Assert.Equal(regData.RevolutWebhookUrl, readback.RevolutWebhookUrl);

        //    ... but that address is no longer approved, so a manual signing
        //    secret is not saved for it: the refusal names the URL to register
        var withdrawnRes = Assert.IsType<ObjectResult>(await api.SetRevolutWebhookSecret(
            Store, new Models.SepaRevolutWebhookSecretRequest { SigningSecret = "whsec_manual_0000000000" }, CancellationToken.None));
        Assert.Equal(400, withdrawnRes.StatusCode);
        Assert.Contains(
            "https://moved.example.org" + autoPath,
            Assert.IsType<ProblemDetails>(withdrawnRes.Value).Detail);
        var untouched = config.GetCredentials((await config.GetSettingsAsync(Store))!);
        Assert.Equal("wh-auto-1", untouched.RevolutWebhookId);
        Assert.Equal(regData.RevolutWebhookUrl, untouched.RevolutWebhookUrl);
        Assert.Empty(deletedWebhookIds);
        serverSettings.Settings.BaseUrl = "https://satflux.org";

        // 4. Replacing the auto-registered webhook with a manual secret keeps the
        //    URL the merchant was shown (and has registered at Revolut) and
        //    withdraws the old remote webhook
        var manualRes = Assert.IsType<OkObjectResult>(await api.SetRevolutWebhookSecret(
            Store, new Models.SepaRevolutWebhookSecretRequest { SigningSecret = "whsec_manual_1234567890" }, CancellationToken.None));
        var manualData = Assert.IsType<Models.SepaSettingsData>(manualRes.Value);
        Assert.True(manualData.RevolutWebhookRegistered);
        Assert.Equal(autoPath, manualData.RevolutWebhookPath);
        Assert.Equal(regData.RevolutWebhookUrl, manualData.RevolutWebhookUrl);
        Assert.Equal(Store, await config.FindWebhookOwnerAsync(RevolutSource.BackendId, autoPath!.Split('/')[^1]));
        Assert.Equal(["wh-auto-1"], deletedWebhookIds);

        // 5. Removing an auto-registered webhook saves the local state before
        //    Revolut is asked to withdraw the subscription
        Assert.IsType<OkObjectResult>(await api.RegisterRevolutWebhook(
            Store, new Models.SepaRevolutWebhookRegisterRequest { PublicBaseUrl = "https://satflux.org" }, CancellationToken.None));
        var removedRes = Assert.IsType<OkObjectResult>(await api.DeleteRevolutWebhook(Store, CancellationToken.None));
        Assert.False(Assert.IsType<Models.SepaSettingsData>(removedRes.Value).RevolutWebhookRegistered);
        Assert.Equal(["wh-auto-1", "wh-auto-2"], deletedWebhookIds);
        Assert.Null(storedWebhookIdsAtRemoteDelete[^1]);

        // 6. Switching the environment retires the webhook registered in the old
        //    one: the route goes with the save, the subscription is withdrawn in
        //    the environment that holds it, and the URL stays for a new setup
        var sandboxRes = Assert.IsType<OkObjectResult>(await api.RegisterRevolutWebhook(
            Store, new Models.SepaRevolutWebhookRegisterRequest { PublicBaseUrl = "https://satflux.org" }, CancellationToken.None));
        var sandboxPath = Assert.IsType<Models.SepaSettingsData>(sandboxRes.Value).RevolutWebhookPath!;
        var movedRes = Assert.IsType<OkObjectResult>(await api.SetRevolutCredentials(
            Store, new Models.SepaRevolutCredentialsRequest { Environment = "PROD" }, CancellationToken.None));
        var movedData = Assert.IsType<Models.SepaSettingsData>(movedRes.Value);
        Assert.Equal("PROD", movedData.RevolutEnvironment);
        Assert.False(movedData.RevolutWebhookRegistered);
        Assert.Equal(sandboxPath, movedData.RevolutWebhookPath);
        Assert.Null(await config.FindWebhookOwnerAsync(RevolutSource.BackendId, sandboxPath.Split('/')[^1]));
        Assert.Equal(["wh-auto-1", "wh-auto-2", "wh-auto-3"], deletedWebhookIds);
        Assert.Equal(new Uri(RevolutApiClient.SandboxBaseUrl).Host, remoteDeleteHosts[^1]);
        Assert.Null(storedWebhookIdsAtRemoteDelete[^1]);
        var storedAfterMove = config.GetCredentials((await config.GetSettingsAsync(Store))!);
        Assert.Null(storedAfterMove.RevolutWebhookSigningSecret);
        Assert.True(storedAfterMove.HasRevolutApiKey);

        // 7. Clear credentials -> removes SepaStoreWebhooks row and resets backend,
        //    again local state first
        Assert.IsType<OkObjectResult>(await api.RegisterRevolutWebhook(
            Store, new Models.SepaRevolutWebhookRegisterRequest { PublicBaseUrl = "https://satflux.org" }, CancellationToken.None));
        var clearRes = Assert.IsType<OkObjectResult>(await api.ClearRevolutCredentials(Store, CancellationToken.None));
        var clearData = Assert.IsType<Models.SepaSettingsData>(clearRes.Value);
        Assert.False(clearData.RevolutApiKeySet);
        Assert.False(clearData.RevolutWebhookRegistered);
        Assert.Equal(["wh-auto-1", "wh-auto-2", "wh-auto-3", "wh-auto-4"], deletedWebhookIds);
        Assert.NotEqual(new Uri(RevolutApiClient.SandboxBaseUrl).Host, remoteDeleteHosts[^1]);
        Assert.Null(storedWebhookIdsAtRemoteDelete[^1]);
        await using var ctx = _database.Factory.CreateContext();
        Assert.Empty(await ctx.SepaStoreWebhooks.ToListAsync());
    }

    [Fact]
    public async Task A_manual_secret_records_the_url_of_a_token_it_creates()
    {
        await _database.ResetAsync();
        var config = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        await config.SaveSettingsAsync(new SepaStoreSettings
        {
            StoreId = Store,
            Enabled = true,
            Iban = OriginalIban,
            Beneficiary = "Revolut Merchant",
            ConfirmationBackend = "manual",
        });

        var serverSettings = new FixedServerSettings("https://satflux.org");
        var api = new SepaApiController(
            null!, config, new SepaCertificateService(config), _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            null!, null!, null!, null!, null!, [new ManualConfirmSource()], serverSettings,
            ServerConfiguration.WithWebhookAliases("https://alias.example.org"));
        api.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        // No token exists yet: the secret creates one, and the URL shown for it
        // is the one the merchant goes on to register at Revolut
        var saved = Assert.IsType<Models.SepaSettingsData>(Assert.IsType<OkObjectResult>(await api.SetRevolutWebhookSecret(
            Store, new Models.SepaRevolutWebhookSecretRequest { SigningSecret = "whsec_manual_1234567890" }, CancellationToken.None)).Value);
        Assert.Equal("https://satflux.org" + saved.RevolutWebhookPath, saved.RevolutWebhookUrl);

        serverSettings.Settings.BaseUrl = "https://moved.example.org";
        var readback = Assert.IsType<Models.SepaSettingsData>(
            Assert.IsType<OkObjectResult>(await api.GetSettings(Store, CancellationToken.None)).Value);
        Assert.Equal(saved.RevolutWebhookUrl, readback.RevolutWebhookUrl);

        // A client that registered the URL on another approved address says so,
        // and that URL is the one recorded
        var aliasUrl = "https://alias.example.org" + saved.RevolutWebhookPath;
        var stated = Assert.IsType<Models.SepaSettingsData>(Assert.IsType<OkObjectResult>(await api.SetRevolutWebhookSecret(
            Store,
            new Models.SepaRevolutWebhookSecretRequest { SigningSecret = "whsec_manual_abcdefghij", WebhookUrl = aliasUrl },
            CancellationToken.None)).Value);
        Assert.Equal(aliasUrl, stated.RevolutWebhookUrl);

        // A URL on an address the operator has not approved is refused and nothing changes
        var foreign = Assert.IsType<ObjectResult>(await api.SetRevolutWebhookSecret(
            Store,
            new Models.SepaRevolutWebhookSecretRequest
            {
                SigningSecret = "whsec_manual_zzzzzzzzzz",
                WebhookUrl = "https://collector.example.org" + saved.RevolutWebhookPath,
            },
            CancellationToken.None));
        Assert.Equal(400, foreign.StatusCode);
        var stored = config.GetCredentials((await config.GetSettingsAsync(Store))!);
        Assert.Equal("whsec_manual_abcdefghij", stored.RevolutWebhookSigningSecret);
        Assert.Equal(aliasUrl, stored.RevolutWebhookUrl);

        // The operator withdraws the alias. The settings still say where the
        // existing subscription delivers ...
        api = new SepaApiController(
            null!, config, new SepaCertificateService(config), _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            null!, null!, null!, null!, null!, [new ManualConfirmSource()], serverSettings,
            ServerConfiguration.WithWebhookAliases());
        api.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        var afterWithdrawal = Assert.IsType<Models.SepaSettingsData>(
            Assert.IsType<OkObjectResult>(await api.GetSettings(Store, CancellationToken.None)).Value);
        Assert.Equal(aliasUrl, afterWithdrawal.RevolutWebhookUrl);

        // ... but a new secret is not saved for that address, stated or not
        foreach (var statedUrl in new[] { null, aliasUrl })
        {
            var refused = Assert.IsType<ObjectResult>(await api.SetRevolutWebhookSecret(
                Store,
                new Models.SepaRevolutWebhookSecretRequest { SigningSecret = "whsec_manual_yyyyyyyyyy", WebhookUrl = statedUrl },
                CancellationToken.None));
            Assert.Equal(400, refused.StatusCode);
        }
        stored = config.GetCredentials((await config.GetSettingsAsync(Store))!);
        Assert.Equal("whsec_manual_abcdefghij", stored.RevolutWebhookSigningSecret);
        Assert.Equal(aliasUrl, stored.RevolutWebhookUrl);

        // With no approved address at all there is no URL to save a secret for
        serverSettings.Settings.BaseUrl = null;
        var nothingApproved = Assert.IsType<ObjectResult>(await api.SetRevolutWebhookSecret(
            Store, new Models.SepaRevolutWebhookSecretRequest { SigningSecret = "whsec_manual_wwwwwwwwww" }, CancellationToken.None));
        Assert.Equal(400, nothingApproved.StatusCode);
        Assert.Equal("whsec_manual_abcdefghij",
            config.GetCredentials((await config.GetSettingsAsync(Store))!).RevolutWebhookSigningSecret);
        serverSettings.Settings.BaseUrl = "https://moved.example.org";

        // The URL on the approved address, registered and stated, is recorded
        var approvedUrl = "https://moved.example.org" + saved.RevolutWebhookPath;
        var movedData = Assert.IsType<Models.SepaSettingsData>(Assert.IsType<OkObjectResult>(await api.SetRevolutWebhookSecret(
            Store,
            new Models.SepaRevolutWebhookSecretRequest { SigningSecret = "whsec_manual_xxxxxxxxxx", WebhookUrl = approvedUrl },
            CancellationToken.None)).Value);
        Assert.Equal(approvedUrl, movedData.RevolutWebhookUrl);
    }

    [Fact]
    public async Task A_failed_save_is_checked_against_the_database_before_the_new_webhook_is_withdrawn()
    {
        await _database.ResetAsync();
        var config = new FaultySaveConfigService(_database.Factory);
        var settings = new SepaStoreSettings
        {
            StoreId = Store,
            Enabled = true,
            Iban = OriginalIban,
            Beneficiary = "Revolut Merchant",
            ConfirmationBackend = "manual",
        };
        config.ApplyCredentials(settings, new SepaBackendCredentials { RevolutApiKey = "rev_synthetic_api_key_12345" });
        await config.SaveSettingsAsync(settings);

        var created = 0;
        var deletedWebhookIds = new List<string>();
        var bank = new RevolutBankStub(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && path == "/api/2.0/webhooks")
                return Json(new { id = $"wh-{++created}", signing_secret = $"whsec_generation_{created}" });
            if (req.Method == HttpMethod.Delete && path.StartsWith("/api/2.0/webhooks/"))
            {
                deletedWebhookIds.Add(path["/api/2.0/webhooks/".Length..]);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var api = new SepaApiController(
            null!, config, new SepaCertificateService(config), _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            null!, null!, new RevolutApiClient(bank), null!, null!, [new ManualConfirmSource()],
            new FixedServerSettings("https://satflux.org"), ServerConfiguration.WithWebhookAliases());
        api.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        Assert.IsType<OkObjectResult>(await api.RegisterRevolutWebhook(Store, null, CancellationToken.None));

        // The replacement was committed although the save reported a failure:
        // the store has recorded wh-2, so wh-2 stays and the replaced wh-1 goes
        config.FailAfterCommit = true;
        var committed = Assert.IsType<Models.SepaSettingsData>(
            Assert.IsType<OkObjectResult>(await api.RegisterRevolutWebhook(Store, null, CancellationToken.None)).Value);
        config.FailAfterCommit = false;
        Assert.True(committed.RevolutWebhookRegistered);
        Assert.Equal(["wh-1"], deletedWebhookIds);
        var afterCommitted = config.GetCredentials((await config.GetSettingsAsync(Store))!);
        Assert.Equal("wh-2", afterCommitted.RevolutWebhookId);
        Assert.Equal("whsec_generation_2", afterCommitted.RevolutWebhookSigningSecret);
        Assert.Equal(Store, await config.FindWebhookOwnerAsync(RevolutSource.BackendId, afterCommitted.RevolutWebhookToken!));

        // The replacement never reached the database: wh-3 is withdrawn and
        // wh-2 keeps working, credentials and route as they were
        config.FailBeforeCommit = true;
        var notSaved = Assert.IsType<ObjectResult>(await api.RegisterRevolutWebhook(Store, null, CancellationToken.None));
        config.FailBeforeCommit = false;
        Assert.Equal(500, notSaved.StatusCode);
        Assert.Equal(["wh-1", "wh-3"], deletedWebhookIds);
        var afterNotSaved = config.GetCredentials((await config.GetSettingsAsync(Store))!);
        Assert.Equal("wh-2", afterNotSaved.RevolutWebhookId);
        Assert.Equal(afterCommitted.RevolutWebhookToken, afterNotSaved.RevolutWebhookToken);
        Assert.Equal(Store, await config.FindWebhookOwnerAsync(RevolutSource.BackendId, afterNotSaved.RevolutWebhookToken!));

        // The outcome cannot be read at all: nothing is withdrawn, whichever
        // generation the database holds
        config.Reset();
        config.FailAfterCommit = true;
        config.FailReadsAfterFailedSaves = 1;
        var unknown = Assert.IsType<ObjectResult>(await api.RegisterRevolutWebhook(Store, null, CancellationToken.None));
        config.Reset();
        Assert.Equal(500, unknown.StatusCode);
        Assert.Contains("could not be confirmed", Assert.IsType<ProblemDetails>(unknown.Value).Detail);
        Assert.Equal(["wh-1", "wh-3"], deletedWebhookIds);
        Assert.Equal("wh-4", config.GetCredentials((await config.GetSettingsAsync(Store))!).RevolutWebhookId);
    }

    [Fact]
    public async Task A_registration_whose_answer_was_lost_is_looked_up_by_its_url_and_withdrawn()
    {
        await _database.ResetAsync();
        var config = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        var settings = new SepaStoreSettings
        {
            StoreId = Store,
            Enabled = true,
            Iban = OriginalIban,
            Beneficiary = "Revolut Merchant",
            ConfirmationBackend = "manual",
        };
        config.ApplyCredentials(settings, new SepaBackendCredentials { RevolutApiKey = "rev_synthetic_api_key_12345" });
        await config.SaveSettingsAsync(settings);

        var refuse = false;
        string? postedUrl = null;
        var listCalls = 0;
        var deletedWebhookIds = new List<string>();
        var bank = new RevolutBankStub(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && path == "/api/2.0/webhooks")
            {
                using var body = JsonDocument.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                postedUrl = body.RootElement.GetProperty("url").GetString();
                // Revolut created the webhook, but the answer carries no signing secret.
                return refuse ? new HttpResponseMessage(HttpStatusCode.BadRequest) : Json(new { id = "wh-lost" });
            }
            if (req.Method == HttpMethod.Get && path == "/api/2.0/webhooks")
            {
                listCalls++;
                return Json(new object[]
                {
                    new { id = "wh-other-store", url = "https://satflux.org/plugins/sepa-instant-qr/webhooks/revolut/another-store-token" },
                    new { id = "wh-lost", url = postedUrl },
                });
            }
            if (req.Method == HttpMethod.Delete && path.StartsWith("/api/2.0/webhooks/"))
            {
                deletedWebhookIds.Add(path["/api/2.0/webhooks/".Length..]);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var api = new SepaApiController(
            null!, config, new SepaCertificateService(config), _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            null!, null!, new RevolutApiClient(bank), null!, null!, [new ManualConfirmSource()],
            new FixedServerSettings("https://satflux.org"), ServerConfiguration.WithWebhookAliases());
        api.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var lost = Assert.IsType<ObjectResult>(await api.RegisterRevolutWebhook(Store, null, CancellationToken.None));
        Assert.Equal(502, lost.StatusCode);
        Assert.StartsWith("https://satflux.org/plugins/sepa-instant-qr/webhooks/revolut/", postedUrl);
        Assert.Equal(["wh-lost"], deletedWebhookIds);
        Assert.Null(config.GetCredentials((await config.GetSettingsAsync(Store))!).RevolutWebhookId);
        await using (var ctx = _database.Factory.CreateContext())
            Assert.Empty(await ctx.SepaStoreWebhooks.ToListAsync());

        // A clear refusal created nothing, so there is nothing to look for
        refuse = true;
        listCalls = 0;
        var refused = Assert.IsType<ObjectResult>(await api.RegisterRevolutWebhook(Store, null, CancellationToken.None));
        Assert.Equal(502, refused.StatusCode);
        Assert.Equal(0, listCalls);
        Assert.Equal(["wh-lost"], deletedWebhookIds);
    }
}
