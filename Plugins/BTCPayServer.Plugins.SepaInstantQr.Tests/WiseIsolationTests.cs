#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.SepaInstantQr.Controllers;
using BTCPayServer.Plugins.SepaInstantQr.Data;
using BTCPayServer.Plugins.SepaInstantQr.Data.Entities;
using BTCPayServer.Plugins.SepaInstantQr.Models;
using BTCPayServer.Plugins.SepaInstantQr.Services;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Revolut;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Wise;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BTCPayServer.Plugins.SepaInstantQr.Tests;

[Collection("SEPA isolation database")]
public class WiseIsolationTests : IAsyncLifetime
{
    private const string StoreAIban = "BE68539007547034";
    private const string StoreBIban = "DE89370400440532013000";

    private readonly SepaIsolationDatabase _database;

    public WiseIsolationTests(SepaIsolationDatabase database) => _database = database;

    public Task InitializeAsync() => _database.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private sealed class RecordingSpy : SepaPaymentRecorder
    {
        public List<(string InvoiceId, string Reference, decimal Amount)> Recorded { get; } = [];
        public RecordingSpy() : base(null!, null!, null!, null!, NullLogger<SepaPaymentRecorder>.Instance) { }

        public override Task<SepaRecordingResult> RecordAsync(
            SepaPaymentRequest request, decimal amount, CancellationToken cancellationToken = default)
        {
            Recorded.Add((request.InvoiceId, request.Reference, amount));
            return Task.FromResult(SepaRecordingResult.Recorded);
        }
    }

    private sealed class MockWiseHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _fn;
        public MockWiseHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_fn(request));
    }

    private sealed class FixedHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _client;
        public FixedHttpClientFactory(HttpClient client) => _client = client;
        public HttpClient CreateClient(string name) => _client;
    }

    [Fact]
    public async Task WiseWebhook_VerifiesRsaSignature_EnforcesProfileTenantBinding_AndSettlesIdempotently()
    {
        var (webhookPrivPem, webhookPubPem) = WiseCrypto.GenerateRsaKeyPair();
        var configService = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        var recorder = new RecordingSpy();
        var matching = new SepaMatchingService(_database.Factory, recorder, NullLogger<SepaMatchingService>.Instance);

        var settingsA = new SepaStoreSettings
        {
            StoreId = "wise-store-a",
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "Wise Merchant A",
            ConfirmationBackend = WiseSource.BackendId,
        };
        configService.ApplyCredentials(settingsA, new SepaBackendCredentials
        {
            WiseEnvironment = "PROD",
            WiseApiToken = "wise-token-store-a-12345",
            WiseProfileId = 222,
            WiseWebhookId = "sub-a",
            WiseWebhookToken = "token-store-a-1234567890",
            WiseWebhookPublicKeyPem = webhookPubPem,
        });
        await configService.SaveSettingsAsync(settingsA);

        await using (var ctx = _database.Factory.CreateContext())
        {
            ctx.SepaPaymentRequests.Add(new SepaPaymentRequest
            {
                Reference = "WISEREF0001",
                ReferenceKind = "E2E",
                InvoiceId = "inv-wise-1",
                StoreId = "wise-store-a",
                Backend = WiseSource.BackendId,
                State = SepaPaymentRequestState.Pending,
                AmountDue = 25.00m,
                Currency = "EUR",
                Iban = StoreAIban,
                QrPayload = "BCD",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        var httpHandler = new MockWiseHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/profiles"))
                return JsonOk("""[{"id":222,"type":"BUSINESS","fullName":"Wise Merchant A"}]""");
            if (path.EndsWith("/account-details"))
                return JsonOk("[{\"currency\":\"EUR\",\"balanceId\":111,\"internationalDetails\":{\"iban\":\"" + StoreAIban + "\"}}]");
            if (path.EndsWith("/balances"))
                return JsonOk("""[{"id":111,"currency":"EUR","type":"STANDARD"}]""");
            if (path.EndsWith("/statement.json"))
                return JsonOk($$"""
                {
                  "bankDetails": { "iban": "{{StoreAIban}}" },
                  "query": { "currency": "EUR" },
                  "transactions": [
                    {
                      "type": "CREDIT",
                      "date": "2026-12-21T12:00:00Z",
                      "amount": { "value": 25.00, "currency": "EUR" },
                      "referenceNumber": "IN-WISE-1",
                      "details": { "type": "DEPOSIT", "paymentReference": "WISEREF0001" }
                    }
                  ]
                }
                """);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var apiClient = new WiseApiClient(new FixedHttpClientFactory(new HttpClient(httpHandler)));
        var source = new WiseSource(
            apiClient,
            new WiseAccountDirectory(apiClient),
            new WiseTransactionProcessor(),
            configService,
            _database.Factory,
            matching,
            NullLogger<WiseSource>.Instance);

        // 1. Forged signature on X-Test-Notification must be rejected (fail-closed)
        var testBody = """{"event_type":"balances#credit"}""";
        var forgedTest = await source.HandleWebhookAsync(
            settingsA,
            new WebhookDelivery(testBody, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-Test-Notification"] = "true",
                ["X-Signature-SHA256"] = Convert.ToBase64String(new byte[256]),
            }),
            CancellationToken.None);
        Assert.Equal(WebhookHandlingStatus.Unauthorized, forgedTest.Status);

        // 2. Valid signature on X-Test-Notification succeeds even when store is not enabled yet
        var disabledSettings = new SepaStoreSettings
        {
            StoreId = settingsA.StoreId,
            Enabled = false,
            CountryProfile = settingsA.CountryProfile,
            Iban = settingsA.Iban,
            Beneficiary = settingsA.Beneficiary,
            ConfirmationBackend = "manual",
            EncryptedCredentialsJson = settingsA.EncryptedCredentialsJson,
        };
        var validTest = await source.HandleWebhookAsync(
            disabledSettings,
            new WebhookDelivery(testBody, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-Test-Notification"] = "true",
                ["X-Signature-SHA256"] = SignBody(webhookPrivPem, testBody),
            }),
            CancellationToken.None);
        Assert.Equal(WebhookHandlingStatus.Ok, validTest.Status);

        // 3. Valid signature for a DIFFERENT Wise profile_id (999 != 222) is rejected
        var foreignProfileBody = """
        {
          "event_type": "balances#credit",
          "data": {
            "resource": { "type": "balance-account", "id": 111, "profile_id": 999 },
            "transaction_type": "credit",
            "amount": 25.00,
            "currency": "EUR",
            "occurred_at": "2026-12-21T12:00:00Z"
          }
        }
        """;
        var foreignResult = await source.HandleWebhookAsync(
            settingsA,
            new WebhookDelivery(foreignProfileBody, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-Signature-SHA256"] = SignBody(webhookPrivPem, foreignProfileBody),
            }),
            CancellationToken.None);
        Assert.Equal(WebhookHandlingStatus.Unauthorized, foreignResult.Status);
        Assert.Empty(recorder.Recorded);

        // 4. Valid signature + matching profile_id settles the invoice
        var validBody = """
        {
          "event_type": "balances#credit",
          "data": {
            "resource": { "type": "balance-account", "id": 111, "profile_id": 222 },
            "transaction_type": "credit",
            "amount": 25.00,
            "currency": "EUR",
            "occurred_at": "2026-12-21T12:00:00Z"
          }
        }
        """;
        var okResult = await source.HandleWebhookAsync(
            settingsA,
            new WebhookDelivery(validBody, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-Signature-SHA256"] = SignBody(webhookPrivPem, validBody),
            }),
            CancellationToken.None);
        Assert.Equal(WebhookHandlingStatus.Ok, okResult.Status);
        Assert.Single(recorder.Recorded);
        Assert.Equal(("inv-wise-1", "WISEREF0001", 25.00m), recorder.Recorded[0]);

        // 5. Catch-up poll afterwards is strictly idempotent (does not double-record)
        await source.PollStoreAsync(settingsA, CancellationToken.None);
        Assert.Single(recorder.Recorded);

        await using var verifyCtx = _database.Factory.CreateContext();
        var stored = await verifyCtx.SepaPaymentRequests.SingleAsync(r => r.Reference == "WISEREF0001");
        Assert.Equal(SepaPaymentRequestState.Confirmed, stored.State);
    }

    [Fact]
    public async Task WisePoll_MismatchedReceivingIban_RoutesToManualReview()
    {
        var configService = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        var recorder = new RecordingSpy();
        var matching = new SepaMatchingService(_database.Factory, recorder, NullLogger<SepaMatchingService>.Instance);

        var settings = new SepaStoreSettings
        {
            StoreId = "wise-store-mismatch",
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "Wise Merchant",
            ConfirmationBackend = WiseSource.BackendId,
        };
        configService.ApplyCredentials(settings, new SepaBackendCredentials
        {
            WiseEnvironment = "PROD",
            WiseApiToken = "wise-token-mismatch-12345",
            WiseProfileId = 333,
        });
        await configService.SaveSettingsAsync(settings);

        await using (var ctx = _database.Factory.CreateContext())
        {
            ctx.SepaPaymentRequests.Add(new SepaPaymentRequest
            {
                Reference = "WISEREF0002",
                ReferenceKind = "E2E",
                InvoiceId = "inv-wise-2",
                StoreId = "wise-store-mismatch",
                Backend = WiseSource.BackendId,
                State = SepaPaymentRequestState.Pending,
                AmountDue = 30.00m,
                Currency = "EUR",
                Iban = StoreAIban,
                QrPayload = "BCD",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        // Wise returns a DIFFERENT receiving IBAN (StoreBIban != StoreAIban)
        var httpHandler = new MockWiseHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/profiles"))
                return JsonOk("""[{"id":333,"type":"BUSINESS","fullName":"Wise Merchant"}]""");
            if (path.EndsWith("/account-details"))
                return JsonOk("[{\"currency\":\"EUR\",\"balanceId\":222,\"internationalDetails\":{\"iban\":\"" + StoreBIban + "\"}}]");
            if (path.EndsWith("/balances"))
                return JsonOk("""[{"id":222,"currency":"EUR","type":"STANDARD"}]""");
            if (path.EndsWith("/statement.json"))
                return JsonOk($$"""
                {
                  "bankDetails": { "iban": "{{StoreBIban}}" },
                  "query": { "currency": "EUR" },
                  "transactions": [
                    {
                      "type": "CREDIT",
                      "date": "2026-12-21T12:00:00Z",
                      "amount": { "value": 30.00, "currency": "EUR" },
                      "referenceNumber": "IN-WISE-2",
                      "details": { "type": "DEPOSIT", "paymentReference": "WISEREF0002" }
                    }
                  ]
                }
                """);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var apiClient = new WiseApiClient(new FixedHttpClientFactory(new HttpClient(httpHandler)));
        var source = new WiseSource(
            apiClient,
            new WiseAccountDirectory(apiClient),
            new WiseTransactionProcessor(),
            configService,
            _database.Factory,
            matching,
            NullLogger<WiseSource>.Instance);

        await source.PollStoreAsync(settings, CancellationToken.None);

        Assert.Empty(recorder.Recorded);
        await using var verifyCtx = _database.Factory.CreateContext();
        var stored = await verifyCtx.SepaPaymentRequests.SingleAsync(r => r.Reference == "WISEREF0002");
        Assert.Equal(SepaPaymentRequestState.ManualReview, stored.State);
    }

    [Fact]
    public async Task WisePoll_MultiBalanceProfile_AuthoritativeStatementIbanNeverDilutedByUnlinkedAccountDetails()
    {
        var configService = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        var recorder = new RecordingSpy();
        var matching = new SepaMatchingService(_database.Factory, recorder, NullLogger<SepaMatchingService>.Instance);

        var settings = new SepaStoreSettings
        {
            StoreId = "wise-store-multibal",
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "Wise Merchant A",
            ConfirmationBackend = WiseSource.BackendId,
        };
        configService.ApplyCredentials(settings, new SepaBackendCredentials
        {
            WiseEnvironment = "PROD",
            WiseApiToken = "wise-token-multibal-12345",
            WiseProfileId = 444,
        });
        await configService.SaveSettingsAsync(settings);

        await using (var ctx = _database.Factory.CreateContext())
        {
            ctx.SepaPaymentRequests.Add(new SepaPaymentRequest
            {
                Reference = "WISEREF0003",
                ReferenceKind = "E2E",
                InvoiceId = "inv-wise-3",
                StoreId = "wise-store-multibal",
                Backend = WiseSource.BackendId,
                State = SepaPaymentRequestState.Pending,
                AmountDue = 50.00m,
                Currency = "EUR",
                Iban = StoreAIban,
                QrPayload = "BCD",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        // /account-details lists BOTH StoreAIban and StoreBIban without balanceId,
        // while statement.json for balance 222 authoritatively reports StoreBIban.
        var httpHandler = new MockWiseHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/profiles"))
                return JsonOk("""[{"id":444,"type":"BUSINESS","fullName":"Shared Profile"}]""");
            if (path.EndsWith("/account-details"))
                return JsonOk("[{\"currency\":{\"code\":\"EUR\"},\"receiveOptions\":[{\"details\":[{\"type\":\"IBAN\",\"body\":\"" + StoreAIban + "\"},{\"type\":\"IBAN\",\"body\":\"" + StoreBIban + "\"}]}]}]");
            if (path.EndsWith("/balances"))
                return JsonOk("""[{"id":222,"currency":"EUR","type":"STANDARD"}]""");
            if (path.EndsWith("/statement.json"))
                return JsonOk($$"""
                {
                  "bankDetails": { "iban": "{{StoreBIban}}" },
                  "query": { "currency": "EUR" },
                  "transactions": [
                    {
                      "type": "CREDIT",
                      "date": "2026-12-21T12:00:00Z",
                      "amount": { "value": 50.00, "currency": "EUR" },
                      "referenceNumber": "IN-WISE-3",
                      "details": { "type": "DEPOSIT", "paymentReference": "WISEREF0003" }
                    }
                  ]
                }
                """);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var apiClient = new WiseApiClient(new FixedHttpClientFactory(new HttpClient(httpHandler)));
        var source = new WiseSource(
            apiClient,
            new WiseAccountDirectory(apiClient),
            new WiseTransactionProcessor(),
            configService,
            _database.Factory,
            matching,
            NullLogger<WiseSource>.Instance);

        await source.PollStoreAsync(settings, CancellationToken.None);

        // Must NOT auto-settle because statement.json proved funds landed on StoreBIban
        Assert.Empty(recorder.Recorded);
        await using var verifyCtx = _database.Factory.CreateContext();
        var stored = await verifyCtx.SepaPaymentRequests.SingleAsync(r => r.Reference == "WISEREF0003");
        Assert.Equal(SepaPaymentRequestState.ManualReview, stored.State);
    }

    [Fact]
    public async Task WiseWebhook_ClampsStaleOccurredAtTo24Hours_AndRevolutIgnoresInactiveTestProbe()
    {
        var (webhookPrivPem, webhookPubPem) = WiseCrypto.GenerateRsaKeyPair();
        var configService = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        var fixedNow = new DateTimeOffset(2026, 12, 21, 18, 0, 0, TimeSpan.Zero);

        var settings = new SepaStoreSettings
        {
            StoreId = "wise-store-clamp",
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "Wise Clamp",
            ConfirmationBackend = WiseSource.BackendId,
        };
        configService.ApplyCredentials(settings, new SepaBackendCredentials
        {
            WiseEnvironment = "PROD",
            WiseApiToken = "wise-token-clamp-12345",
            WiseProfileId = 555,
            WiseWebhookPublicKeyPem = webhookPubPem,
        });
        await configService.SaveSettingsAsync(settings);

        string? capturedStatementQuery = null;
        var httpHandler = new MockWiseHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/profiles"))
                return JsonOk("""[{"id":555,"type":"BUSINESS","fullName":"Wise Clamp"}]""");
            if (path.EndsWith("/account-details"))
                return JsonOk("[{\"currency\":\"EUR\",\"balanceId\":111,\"internationalDetails\":{\"iban\":\"" + StoreAIban + "\"}}]");
            if (path.EndsWith("/balances"))
                return JsonOk("""[{"id":111,"currency":"EUR","type":"STANDARD"}]""");
            if (path.EndsWith("/statement.json"))
            {
                capturedStatementQuery = req.RequestUri!.Query;
                return JsonOk("""{"transactions":[]}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var apiClient = new WiseApiClient(new FixedHttpClientFactory(new HttpClient(httpHandler)));
        var source = new WiseSource(
            apiClient,
            new WiseAccountDirectory(apiClient),
            new WiseTransactionProcessor(),
            configService,
            _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            NullLogger<WiseSource>.Instance)
        {
            UtcNow = () => fixedNow,
        };

        // 90-day-old occurred_at must be clamped to >= fixedNow - 24h
        var staleBody = """
        {
          "event_type": "balances#credit",
          "data": {
            "resource": { "type": "balance-account", "id": 111, "profile_id": 555 },
            "transaction_type": "credit",
            "amount": 10.00,
            "currency": "EUR",
            "occurred_at": "2026-09-20T00:00:00Z"
          }
        }
        """;
        var res = await source.HandleWebhookAsync(
            settings,
            new WebhookDelivery(staleBody, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-Signature-SHA256"] = SignBody(webhookPrivPem, staleBody),
            }),
            CancellationToken.None);
        Assert.Equal(WebhookHandlingStatus.Ok, res.Status);
        Assert.NotNull(capturedStatementQuery);
        Assert.Contains("intervalStart=2026-12-20T18%3A00%3A00.000Z", capturedStatementQuery);

        // Disabled Revolut store must return 404 even when X-Test-Notification: true is sent
        var revStore = new SepaStoreSettings
        {
            StoreId = "revolut-inactive-probe",
            Enabled = false,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "Disabled Revolut",
            ConfirmationBackend = "manual",
        };
        await configService.SaveSettingsAsync(revStore);
        await configService.UpsertWebhookAsync(revStore.StoreId, RevolutSource.BackendId, "revolut-token-1234567890", null);

        var revClient = new RevolutApiClient(new FixedHttpClientFactory(new HttpClient(httpHandler)));
        var revSource = new RevolutSource(
            revClient, new RevolutAccountDirectory(revClient), new RevolutTransactionProcessor(),
            configService, _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            NullLogger<RevolutSource>.Instance);

        var webhookController = new SepaWebhookController(
            configService, [revSource, source], NullLogger<SepaWebhookController>.Instance);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers["X-Test-Notification"] = "true";
        webhookController.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var probeResult = await webhookController.Receive(RevolutSource.BackendId, "revolut-token-1234567890", CancellationToken.None);
        Assert.IsType<NotFoundResult>(probeResult);
    }

    [Fact]
    public async Task RegisterWiseWebhook_PreInsertsToken_RollsBackOnFailure_AndDeletesReplacedSubscription()
    {
        var configService = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        const string storeId = "wise-webhook-lifecycle";
        var settings = new SepaStoreSettings
        {
            StoreId = storeId,
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "Wise Lifecycle",
            ConfirmationBackend = WiseSource.BackendId,
        };
        configService.ApplyCredentials(settings, new SepaBackendCredentials
        {
            WiseEnvironment = "PROD",
            WiseApiToken = "wise-token-lifecycle-12345",
            WiseProfileId = 777,
        });
        await configService.SaveSettingsAsync(settings);

        var failSubscribe = true;
        string? observedTokenDuringSubscribe = null;
        var deletedSubscriptionIds = new List<string>();
        var deletedSubscriptionPaths = new List<string>();
        var nextSubNum = 0;

        var httpHandler = new MockWiseHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/profiles"))
                return JsonOk("""[{"id":777,"type":"BUSINESS","fullName":"Wise Lifecycle"}]""");
            if (path.EndsWith("/account-details"))
                return JsonOk("[{\"currency\":\"EUR\",\"balanceId\":111,\"internationalDetails\":{\"iban\":\"" + StoreAIban + "\"}}]");
            if (path.EndsWith("/balances"))
                return JsonOk("""[{"id":111,"currency":"EUR","type":"STANDARD"}]""");
            if (req.Method == HttpMethod.Post && path.EndsWith("/subscriptions"))
            {
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                var marker = "/webhooks/wise/";
                var idx = body.IndexOf(marker, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    var rest = body[(idx + marker.Length)..];
                    observedTokenDuringSubscribe = rest[..rest.IndexOf('"')];
                }
                if (failSubscribe)
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);

                nextSubNum++;
                return JsonOk($"{{\"id\":\"sub-{nextSubNum}\"}}");
            }
            if (req.Method == HttpMethod.Delete && path.Contains("/subscriptions/"))
            {
                deletedSubscriptionIds.Add(path.Split('/').Last());
                deletedSubscriptionPaths.Add(path);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var apiClient = new WiseApiClient(new FixedHttpClientFactory(new HttpClient(httpHandler)));
        var directory = new WiseAccountDirectory(apiClient);
        var wiseSource = new WiseSource(
            apiClient, directory, new WiseTransactionProcessor(), configService, _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            NullLogger<WiseSource>.Instance);

        var controller = new SepaApiController(
            null!, configService, new SepaCertificateService(configService), _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            null!, null!, null!, apiClient, directory, [new ManualConfirmSource(), wiseSource]);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        // 1. Failing registration rolls back the pre-inserted SepaStoreWebhooks row
        var failRes = await controller.RegisterWiseWebhook(
            storeId, new SepaWiseWebhookRegisterRequest { PublicBaseUrl = "https://satflux.org" }, CancellationToken.None);
        var failObj = Assert.IsType<ObjectResult>(failRes);
        Assert.Equal(502, failObj.StatusCode);
        Assert.NotNull(observedTokenDuringSubscribe);
        Assert.Null(await configService.FindWebhookOwnerAsync(WiseSource.BackendId, observedTokenDuringSubscribe!));

        // 2. Successful registration persists token + sub-1
        failSubscribe = false;
        var ok1 = Assert.IsType<OkObjectResult>(await controller.RegisterWiseWebhook(
            storeId, new SepaWiseWebhookRegisterRequest { PublicBaseUrl = "https://satflux.org" }, CancellationToken.None));
        var data1 = Assert.IsType<SepaSettingsData>(ok1.Value);
        Assert.True(data1.WiseWebhookRegistered);
        var token1 = observedTokenDuringSubscribe!;
        Assert.Equal(storeId, await configService.FindWebhookOwnerAsync(WiseSource.BackendId, token1));

        // 3. Re-registering creates sub-2, rotates token, and deletes sub-1 remotely
        var ok2 = Assert.IsType<OkObjectResult>(await controller.RegisterWiseWebhook(
            storeId, new SepaWiseWebhookRegisterRequest { PublicBaseUrl = "https://satflux.org" }, CancellationToken.None));
        var data2 = Assert.IsType<SepaSettingsData>(ok2.Value);
        Assert.True(data2.WiseWebhookRegistered);
        Assert.Contains("sub-1", deletedSubscriptionIds);
        Assert.Null(await configService.FindWebhookOwnerAsync(WiseSource.BackendId, token1));
        var token2 = observedTokenDuringSubscribe!;

        // 4. Saving credentials with the same profile keeps the subscription
        var same = Assert.IsType<OkObjectResult>(await controller.SetWiseCredentials(
            storeId, new SepaWiseCredentialsRequest { ProfileId = 777 }, CancellationToken.None));
        Assert.True(Assert.IsType<SepaSettingsData>(same.Value).WiseWebhookRegistered);
        Assert.Equal(storeId, await configService.FindWebhookOwnerAsync(WiseSource.BackendId, token2));
        Assert.DoesNotContain("sub-2", deletedSubscriptionIds);

        // 5. Moving to another profile withdraws sub-2 at the profile that owns
        //    it and drops the local route - the store is not left marked as
        //    registered for a profile it no longer uses
        var moved = Assert.IsType<OkObjectResult>(await controller.SetWiseCredentials(
            storeId, new SepaWiseCredentialsRequest { ProfileId = 778 }, CancellationToken.None));
        var movedData = Assert.IsType<SepaSettingsData>(moved.Value);
        Assert.False(movedData.WiseWebhookRegistered);
        Assert.Equal(778, movedData.WiseProfileId);
        Assert.Contains(deletedSubscriptionPaths, p => p.Contains("/profiles/777/") && p.EndsWith("/sub-2"));
        Assert.Null(await configService.FindWebhookOwnerAsync(WiseSource.BackendId, token2));
        var storedAfterMove = configService.GetCredentials((await configService.GetSettingsAsync(storeId))!);
        Assert.Null(storedAfterMove.WiseWebhookId);
        Assert.Null(storedAfterMove.WiseWebhookToken);
        Assert.Equal("wise-token-lifecycle-12345", storedAfterMove.WiseApiToken);
    }

    [Theory]
    [InlineData(StoreBIban, false)]
    [InlineData(StoreAIban, true)]
    public async Task WiseTest_ResolvesTheIbanStatementFirst_LikeLiveSettlement(string statementIban, bool expectedOk)
    {
        var configService = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        var settings = new SepaStoreSettings
        {
            StoreId = "wise-test-precedence-" + (expectedOk ? "ok" : "conflict"),
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "Wise Test Precedence",
            ConfirmationBackend = WiseSource.BackendId,
        };
        configService.ApplyCredentials(settings, new SepaBackendCredentials
        {
            WiseEnvironment = "PROD",
            WiseApiToken = "wise-token-precedence-12345",
            WiseProfileId = 555,
        });

        // Account details list the store IBAN without a balance link; the
        // statement of the only EUR balance names its own IBAN. A live credit
        // settles by the statement IBAN, so the test has to judge by it too.
        var httpHandler = new MockWiseHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/profiles"))
                return JsonOk("""[{"id":555,"type":"BUSINESS","fullName":"Precedence"}]""");
            if (path.EndsWith("/account-details"))
                return JsonOk("[{\"currency\":{\"code\":\"EUR\"},\"receiveOptions\":[{\"details\":[{\"type\":\"IBAN\",\"body\":\"" + StoreAIban + "\"},{\"type\":\"IBAN\",\"body\":\"" + StoreBIban + "\"}]}]}]");
            if (path.EndsWith("/balances"))
                return JsonOk("""[{"id":333,"currency":"EUR","type":"STANDARD"}]""");
            if (path.EndsWith("/statement.json"))
                return JsonOk("{\"bankDetails\":{\"iban\":\"" + statementIban + "\"},\"transactions\":[]}");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var apiClient = new WiseApiClient(new FixedHttpClientFactory(new HttpClient(httpHandler)));
        var wiseSource = new WiseSource(
            apiClient, new WiseAccountDirectory(apiClient), new WiseTransactionProcessor(), configService, _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            NullLogger<WiseSource>.Instance);

        var result = await wiseSource.TestAsync(settings, CancellationToken.None);

        Assert.Equal(expectedOk, result.Ok);
        if (!expectedOk)
            Assert.Contains(StoreBIban, result.Message);
    }

    private static HttpResponseMessage JsonOk(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string SignBody(string privatePem, string body)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privatePem);
        return Convert.ToBase64String(
            rsa.SignData(Encoding.UTF8.GetBytes(body), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }
}
