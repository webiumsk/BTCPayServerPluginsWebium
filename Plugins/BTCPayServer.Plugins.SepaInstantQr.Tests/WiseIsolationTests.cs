#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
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
using Microsoft.Extensions.Logging;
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
    public async Task A_refused_webhook_registration_says_what_Wise_answered_and_logs_it()
    {
        var configService = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        const string storeId = "wise-webhook-refused";
        const string apiToken = "wise-token-refused-webhook-12345";
        var settings = new SepaStoreSettings
        {
            StoreId = storeId,
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "Wise Refused",
            ConfirmationBackend = WiseSource.BackendId,
        };
        configService.ApplyCredentials(settings, new SepaBackendCredentials
        {
            WiseEnvironment = "PROD",
            WiseApiToken = apiToken,
            WiseProfileId = 777,
        });
        await configService.SaveSettingsAsync(settings);

        string? webhookUrl = null;
        var httpHandler = new MockWiseHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/profiles"))
                return JsonOk("""[{"id":777,"type":"BUSINESS","fullName":"Wise Refused"}]""");
            if (path.EndsWith("/account-details"))
                return JsonOk("[{\"currency\":\"EUR\",\"balanceId\":111,\"internationalDetails\":{\"iban\":\"" + StoreAIban + "\"}}]");
            if (path.EndsWith("/balances"))
                return JsonOk("""[{"id":111,"currency":"EUR","type":"STANDARD"}]""");
            if (req.Method == HttpMethod.Post && path.EndsWith("/subscriptions"))
            {
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                using var sent = System.Text.Json.JsonDocument.Parse(body);
                webhookUrl = sent.RootElement.GetProperty("delivery").GetProperty("url").GetString();
                // The text beside the code repeats what was sent, as error bodies do.
                return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent(
                        "{\"error\":\"invalid_token\",\"error_description\":\"Invalid access token: " + apiToken + " for " + webhookUrl + "\"}",
                        Encoding.UTF8, "application/json"),
                };
            }
            if (req.Method == HttpMethod.Get && path.EndsWith("/subscriptions"))
                return JsonOk("[]");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var apiClient = new WiseApiClient(new FixedHttpClientFactory(new HttpClient(httpHandler)));
        var log = new RecordingLogger<SepaApiController>();
        var controller = new SepaApiController(
            null!, configService, new SepaCertificateService(configService), _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            null!, null!, null!, apiClient, new WiseAccountDirectory(apiClient), [new ManualConfirmSource()],
            new FixedServerSettings("https://satflux.org"), ServerConfiguration.WithWebhookAliases(), log);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var refused = Assert.IsType<ObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));

        Assert.Equal(502, refused.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(refused.Value);
        Assert.Equal(
            "Wise webhook registration failed: Wise API returned 401 for webhook subscriptions (invalid_token)."
            + " Wise does not let this API token manage webhooks - a full access token is needed for that."
            + " Payments are still confirmed by polling.",
            problem.Detail);
        // The same, as members a caller can act on without reading the text.
        Assert.Equal("sepa-bank-unauthorized", problem.Extensions["code"]);
        Assert.Equal("wise", problem.Extensions["bank"]);
        Assert.Equal(401, problem.Extensions["bankStatus"]);
        Assert.Equal("invalid_token", problem.Extensions["bankErrorCode"]);

        var (level, line) = Assert.Single(log.Lines);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains("Wise webhook registration failed for store " + storeId, line);
        Assert.Contains("Wise API returned 401 for webhook subscriptions (invalid_token).", line);
        // Neither the API token nor the address with the webhook token gets out.
        Assert.NotNull(webhookUrl);
        Assert.DoesNotContain(apiToken, line);
        Assert.DoesNotContain(webhookUrl!, line);
        Assert.DoesNotContain("/webhooks/wise/", line);
    }

    [Theory]
    [InlineData(403, "sepa-bank-unauthorized", 403)]
    [InlineData(422, "sepa-bank-refused", 422)]
    [InlineData(500, "sepa-bank-refused", 500)]
    // No answer at all.
    [InlineData(0, "sepa-bank-unavailable", null)]
    public async Task A_failed_webhook_registration_is_classified_for_the_caller(
        int wiseStatus, string expectedCode, int? expectedBankStatus)
    {
        var configService = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        var storeId = "wise-webhook-classified-" + wiseStatus;
        var settings = new SepaStoreSettings
        {
            StoreId = storeId,
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "Wise Classified",
            ConfirmationBackend = WiseSource.BackendId,
        };
        configService.ApplyCredentials(settings, new SepaBackendCredentials
        {
            WiseEnvironment = "PROD",
            WiseApiToken = "wise-token-classified-" + wiseStatus,
            WiseProfileId = 777,
        });
        await configService.SaveSettingsAsync(settings);

        var httpHandler = new MockWiseHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/profiles"))
                return JsonOk("""[{"id":777,"type":"BUSINESS","fullName":"Wise Classified"}]""");
            if (path.EndsWith("/account-details"))
                return JsonOk("[{\"currency\":\"EUR\",\"balanceId\":111,\"internationalDetails\":{\"iban\":\"" + StoreAIban + "\"}}]");
            if (path.EndsWith("/balances"))
                return JsonOk("""[{"id":111,"currency":"EUR","type":"STANDARD"}]""");
            if (req.Method == HttpMethod.Post && path.EndsWith("/subscriptions"))
                return wiseStatus == 0
                    ? throw new HttpRequestException("Connection refused")
                    : new HttpResponseMessage((HttpStatusCode)wiseStatus);
            if (req.Method == HttpMethod.Get && path.EndsWith("/subscriptions"))
                return JsonOk("[]");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var apiClient = new WiseApiClient(new FixedHttpClientFactory(new HttpClient(httpHandler)));
        var controller = new SepaApiController(
            null!, configService, new SepaCertificateService(configService), _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            null!, null!, null!, apiClient, new WiseAccountDirectory(apiClient), [new ManualConfirmSource()],
            new FixedServerSettings("https://satflux.org"), ServerConfiguration.WithWebhookAliases());
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var failed = Assert.IsType<ObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));

        Assert.Equal(502, failed.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(failed.Value);
        Assert.Equal(expectedCode, problem.Extensions["code"]);
        Assert.Equal("wise", problem.Extensions["bank"]);
        if (expectedBankStatus is { } bankStatus)
            Assert.Equal(bankStatus, problem.Extensions["bankStatus"]);
        else
            Assert.False(problem.Extensions.ContainsKey("bankStatus"));
        Assert.False(problem.Extensions.ContainsKey("bankErrorCode"));
        // The hint about the token belongs to a refused token only.
        Assert.Equal(
            expectedCode == "sepa-bank-unauthorized",
            problem.Detail!.Contains("full access token", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"error":"invalid_token","error_description":"Invalid access token: secret"}""", "invalid_token")]
    [InlineData("""{"errors":[{"code":"NOT_VALID","message":"url https://x/webhooks/wise/secret did not answer","path":"delivery.url"}]}""", "NOT_VALID")]
    [InlineData("""{"code":"error.forbidden","message":"no"}""", "error.forbidden")]
    // Text is not a code: it can repeat what was sent.
    [InlineData("""{"timestamp":"2026-12-22T10:00:00Z","status":404,"error":"Not Found","path":"/v3/profiles/1/subscriptions"}""", null)]
    [InlineData("""{"error":"https://x/webhooks/wise/secret"}""", null)]
    [InlineData("""{"error":{"code":"nested"}}""", null)]
    // Shaped like a token or an id, not like a word.
    [InlineData("""{"error":"3f2b8c1e-9a4d-4c7b-8e21-0d5f6a7b8c9d"}""", null)]
    [InlineData("""{"code":"a1b2c3d4e5f60718293a4b5c6d7e8f90"}""", null)]
    [InlineData("""{"errors":[{"code":"ERR42"}]}""", null)]
    // A value that is no code does not hide a code that follows it.
    [InlineData("""{"errors":[{"code":"ERR42"},{"code":"NOT_VALID"}]}""", "NOT_VALID")]
    [InlineData("""{"errors":[{"code":"https://x/webhooks/wise/secret"}],"code":"unauthorized"}""", "unauthorized")]
    [InlineData("""{"code":"a1b2c3d4e5f60718293a4b5c6d7e8f90","error":"invalid_token"}""", "invalid_token")]
    [InlineData("""{"errors":[{"code":"ERR42"}],"code":"a1b2","error":"Not Found"}""", null)]
    [InlineData("""["invalid_token"]""", null)]
    [InlineData("<html>Bad gateway</html>", null)]
    [InlineData("", null)]
    public void Only_a_code_is_taken_from_a_Wise_error_body(string body, string? expected)
        => Assert.Equal(expected, WiseApiClient.ExtractErrorCode(body));

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Line)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Lines.Add((logLevel, formatter(state, exception)));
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
        SepaBackendCredentials? storedDuringSubscribe = null;
        string? routeOwnerDuringSubscribe = null;
        var routeOwnersAtRemoteDelete = new List<string?>();
        string? liveToken = null;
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
                // What the store has saved while Wise is creating the subscription
                // (the moment Wise sends its test probe to the new URL).
                storedDuringSubscribe = configService.GetCredentials(
                    configService.GetSettingsAsync(storeId).GetAwaiter().GetResult()!);
                routeOwnerDuringSubscribe = configService
                    .FindWebhookOwnerAsync(WiseSource.BackendId, observedTokenDuringSubscribe!).GetAwaiter().GetResult();
                if (failSubscribe)
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);

                nextSubNum++;
                return JsonOk($"{{\"id\":\"sub-{nextSubNum}\"}}");
            }
            if (req.Method == HttpMethod.Delete && path.Contains("/subscriptions/"))
            {
                deletedSubscriptionIds.Add(path.Split('/').Last());
                deletedSubscriptionPaths.Add(path);
                routeOwnersAtRemoteDelete.Add(liveToken is null
                    ? null
                    : configService.FindWebhookOwnerAsync(WiseSource.BackendId, liveToken).GetAwaiter().GetResult());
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

        // The server's Base URL is another address; satflux.org is an alias the
        // operator has approved, and the one this caller asks for.
        var serverSettings = new FixedServerSettings("https://pay.example.org");
        var controller = new SepaApiController(
            null!, configService, new SepaCertificateService(configService), _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            null!, null!, null!, apiClient, directory, [new ManualConfirmSource(), wiseSource], serverSettings,
            ServerConfiguration.WithWebhookAliases("https://satflux.org"));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        // 0. A caller cannot point the subscription at a host of its choosing:
        //    only the server's own Base URL is registered, and Wise is not asked
        var foreignRes = Assert.IsType<ObjectResult>(await controller.RegisterWiseWebhook(
            storeId, new SepaWiseWebhookRegisterRequest { PublicBaseUrl = "https://collector.example.org" }, CancellationToken.None));
        Assert.Equal(400, foreignRes.StatusCode);
        Assert.Null(observedTokenDuringSubscribe);
        await using (var untouched = _database.Factory.CreateContext())
            Assert.Empty(await untouched.SepaStoreWebhooks.ToListAsync());

        // 1. Failing registration rolls back the pre-inserted SepaStoreWebhooks row
        var failRes = await controller.RegisterWiseWebhook(
            storeId, new SepaWiseWebhookRegisterRequest { PublicBaseUrl = "https://satflux.org" }, CancellationToken.None);
        var failObj = Assert.IsType<ObjectResult>(failRes);
        Assert.Equal(502, failObj.StatusCode);
        Assert.NotNull(observedTokenDuringSubscribe);
        Assert.Equal(storeId, routeOwnerDuringSubscribe);
        Assert.Null(await configService.FindWebhookOwnerAsync(WiseSource.BackendId, observedTokenDuringSubscribe!));
        var storedAfterFailure = configService.GetCredentials((await configService.GetSettingsAsync(storeId))!);
        Assert.Null(storedAfterFailure.WiseWebhookId);
        Assert.Null(storedAfterFailure.WiseWebhookToken);

        // 2. Successful registration persists token + sub-1
        failSubscribe = false;
        var ok1 = Assert.IsType<OkObjectResult>(await controller.RegisterWiseWebhook(
            storeId, new SepaWiseWebhookRegisterRequest { PublicBaseUrl = "https://satflux.org" }, CancellationToken.None));
        var data1 = Assert.IsType<SepaSettingsData>(ok1.Value);
        Assert.True(data1.WiseWebhookRegistered);
        var token1 = observedTokenDuringSubscribe!;
        Assert.Equal($"https://satflux.org/plugins/sepa-instant-qr/webhooks/wise/{token1}", data1.WiseWebhookUrl);

        //    Settings keep reporting the URL Wise was given, also after the
        //    server's Base URL has changed
        serverSettings.Settings.BaseUrl = "https://moved.example.org";
        var readback = Assert.IsType<SepaSettingsData>(
            Assert.IsType<OkObjectResult>(await controller.GetSettings(storeId, CancellationToken.None)).Value);
        Assert.Equal(data1.WiseWebhookUrl, readback.WiseWebhookUrl);
        serverSettings.Settings.BaseUrl = "https://pay.example.org";
        Assert.Equal(storeId, await configService.FindWebhookOwnerAsync(WiseSource.BackendId, token1));

        // 3. Re-registering creates sub-2, rotates token, and deletes sub-1 remotely
        var ok2 = Assert.IsType<OkObjectResult>(await controller.RegisterWiseWebhook(
            storeId, new SepaWiseWebhookRegisterRequest { PublicBaseUrl = "https://satflux.org" }, CancellationToken.None));
        var data2 = Assert.IsType<SepaSettingsData>(ok2.Value);
        Assert.True(data2.WiseWebhookRegistered);
        Assert.Contains("sub-1", deletedSubscriptionIds);
        Assert.Null(await configService.FindWebhookOwnerAsync(WiseSource.BackendId, token1));
        var token2 = observedTokenDuringSubscribe!;
        // While sub-2 was being created the store no longer named sub-1: had the
        // process stopped there, it would read as "no webhook registered"
        // instead of pointing at a subscription whose route is gone.
        Assert.Null(storedDuringSubscribe!.WiseWebhookId);
        Assert.Equal(token2, storedDuringSubscribe.WiseWebhookToken);
        Assert.Equal(storeId, routeOwnerDuringSubscribe);

        // 3b. A failed re-registration puts sub-2 back, credentials and route together
        failSubscribe = true;
        var failAgain = Assert.IsType<ObjectResult>(await controller.RegisterWiseWebhook(
            storeId, new SepaWiseWebhookRegisterRequest { PublicBaseUrl = "https://satflux.org" }, CancellationToken.None));
        Assert.Equal(502, failAgain.StatusCode);
        failSubscribe = false;
        Assert.Null(storedDuringSubscribe!.WiseWebhookId);
        var storedAfterFailedReplace = configService.GetCredentials((await configService.GetSettingsAsync(storeId))!);
        Assert.Equal("sub-2", storedAfterFailedReplace.WiseWebhookId);
        Assert.Equal(token2, storedAfterFailedReplace.WiseWebhookToken);
        Assert.Equal(storeId, await configService.FindWebhookOwnerAsync(WiseSource.BackendId, token2));
        Assert.Null(await configService.FindWebhookOwnerAsync(WiseSource.BackendId, observedTokenDuringSubscribe!));
        Assert.DoesNotContain("sub-2", deletedSubscriptionIds);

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

        // 6. Removing the webhook drops the local route before Wise is asked to
        //    withdraw the subscription
        Assert.IsType<OkObjectResult>(await controller.SetWiseCredentials(
            storeId, new SepaWiseCredentialsRequest { ProfileId = 777 }, CancellationToken.None));
        Assert.IsType<OkObjectResult>(await controller.RegisterWiseWebhook(
            storeId, new SepaWiseWebhookRegisterRequest { PublicBaseUrl = "https://satflux.org" }, CancellationToken.None));
        liveToken = observedTokenDuringSubscribe!;
        var removed = Assert.IsType<OkObjectResult>(await controller.DeleteWiseWebhook(storeId, CancellationToken.None));
        Assert.False(Assert.IsType<SepaSettingsData>(removed.Value).WiseWebhookRegistered);
        Assert.Equal("sub-3", deletedSubscriptionIds[^1]);
        Assert.Null(routeOwnersAtRemoteDelete[^1]);

        // 7. Clearing the credentials does the same
        Assert.IsType<OkObjectResult>(await controller.RegisterWiseWebhook(
            storeId, new SepaWiseWebhookRegisterRequest { PublicBaseUrl = "https://satflux.org" }, CancellationToken.None));
        liveToken = observedTokenDuringSubscribe!;
        var cleared = Assert.IsType<OkObjectResult>(await controller.ClearWiseCredentials(storeId, CancellationToken.None));
        Assert.False(Assert.IsType<SepaSettingsData>(cleared.Value).WiseApiTokenSet);
        Assert.Equal("sub-4", deletedSubscriptionIds[^1]);
        Assert.Null(routeOwnersAtRemoteDelete[^1]);
    }

    [Fact]
    public async Task RegisterWiseWebhook_WhoseAnswerWasLost_IsLookedUpByItsUrl_AndWithdrawn()
    {
        var configService = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        const string storeId = "wise-webhook-lost-answer";
        var settings = new SepaStoreSettings
        {
            StoreId = storeId,
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "Wise Lost Answer",
            ConfirmationBackend = WiseSource.BackendId,
        };
        configService.ApplyCredentials(settings, new SepaBackendCredentials
        {
            WiseEnvironment = "PROD",
            WiseApiToken = "wise-token-lost-answer-12345",
            WiseProfileId = 777,
        });
        await configService.SaveSettingsAsync(settings);

        var refuse = false;
        string? postedUrl = null;
        var listCalls = 0;
        var deletedSubscriptionPaths = new List<string>();
        var httpHandler = new MockWiseHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/profiles"))
                return JsonOk("""[{"id":777,"type":"BUSINESS","fullName":"Wise Lost Answer"}]""");
            if (path.EndsWith("/account-details"))
                return JsonOk("[{\"currency\":\"EUR\",\"balanceId\":111,\"internationalDetails\":{\"iban\":\"" + StoreAIban + "\"}}]");
            if (path.EndsWith("/balances"))
                return JsonOk("""[{"id":111,"currency":"EUR","type":"STANDARD"}]""");
            if (req.Method == HttpMethod.Post && path.EndsWith("/subscriptions"))
            {
                using var body = System.Text.Json.JsonDocument.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                postedUrl = body.RootElement.GetProperty("delivery").GetProperty("url").GetString();
                // Wise created the subscription, but the answer never arrived intact.
                return new HttpResponseMessage(refuse ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.BadGateway);
            }
            if (req.Method == HttpMethod.Get && path.EndsWith("/subscriptions"))
            {
                listCalls++;
                return JsonOk(
                    "[{\"id\":\"sub-other-store\",\"delivery\":{\"version\":\"2.0.0\",\"url\":\"https://satflux.org/plugins/sepa-instant-qr/webhooks/wise/another-store-token\"}},"
                    + "{\"id\":\"sub-lost\",\"delivery\":{\"version\":\"2.0.0\",\"url\":\"" + postedUrl + "\"}}]");
            }
            if (req.Method == HttpMethod.Delete && path.Contains("/subscriptions/"))
            {
                deletedSubscriptionPaths.Add(path);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var apiClient = new WiseApiClient(new FixedHttpClientFactory(new HttpClient(httpHandler)));
        var controller = new SepaApiController(
            null!, configService, new SepaCertificateService(configService), _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            null!, null!, null!, apiClient, new WiseAccountDirectory(apiClient), [new ManualConfirmSource()],
            new FixedServerSettings("https://satflux.org"), ServerConfiguration.WithWebhookAliases());
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var lost = Assert.IsType<ObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));
        Assert.Equal(502, lost.StatusCode);
        Assert.StartsWith("https://satflux.org/plugins/sepa-instant-qr/webhooks/wise/", postedUrl);
        var deletedPath = Assert.Single(deletedSubscriptionPaths);
        Assert.Contains("/profiles/777/", deletedPath);
        Assert.EndsWith("/sub-lost", deletedPath);
        Assert.Null(configService.GetCredentials((await configService.GetSettingsAsync(storeId))!).WiseWebhookId);
        await using (var ctx = _database.Factory.CreateContext())
            Assert.Empty(await ctx.SepaStoreWebhooks.ToListAsync());

        // A clear refusal created nothing, so there is nothing to look for
        refuse = true;
        listCalls = 0;
        var refused = Assert.IsType<ObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));
        Assert.Equal(502, refused.StatusCode);
        Assert.Equal(0, listCalls);
        Assert.Single(deletedSubscriptionPaths);
    }

    [Fact]
    public async Task RegisterWiseWebhook_ChecksTheDatabase_BeforeWithdrawingAfterAFailedSave()
    {
        var configService = new FaultySaveConfigService(_database.Factory);
        const string storeId = "wise-webhook-failed-save";
        var settings = new SepaStoreSettings
        {
            StoreId = storeId,
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "Wise Failed Save",
            ConfirmationBackend = WiseSource.BackendId,
        };
        configService.ApplyCredentials(settings, new SepaBackendCredentials
        {
            WiseEnvironment = "PROD",
            WiseApiToken = "wise-token-failed-save-12345",
            WiseProfileId = 777,
        });
        await configService.SaveSettingsAsync(settings);

        var created = 0;
        var deletedSubscriptionIds = new List<string>();
        var httpHandler = new MockWiseHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/profiles"))
                return JsonOk("""[{"id":777,"type":"BUSINESS","fullName":"Wise Failed Save"}]""");
            if (path.EndsWith("/account-details"))
                return JsonOk("[{\"currency\":\"EUR\",\"balanceId\":111,\"internationalDetails\":{\"iban\":\"" + StoreAIban + "\"}}]");
            if (path.EndsWith("/balances"))
                return JsonOk("""[{"id":111,"currency":"EUR","type":"STANDARD"}]""");
            if (req.Method == HttpMethod.Post && path.EndsWith("/subscriptions"))
                return JsonOk($"{{\"id\":\"sub-{++created}\"}}");
            if (req.Method == HttpMethod.Delete && path.Contains("/subscriptions/"))
            {
                deletedSubscriptionIds.Add(path.Split('/').Last());
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var apiClient = new WiseApiClient(new FixedHttpClientFactory(new HttpClient(httpHandler)));
        var controller = new SepaApiController(
            null!, configService, new SepaCertificateService(configService), _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            null!, null!, null!, apiClient, new WiseAccountDirectory(apiClient), [new ManualConfirmSource()],
            new FixedServerSettings("https://satflux.org"), ServerConfiguration.WithWebhookAliases());
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        async Task<SepaBackendCredentials> StoredAsync()
            => configService.GetCredentials((await configService.GetSettingsAsync(storeId))!);

        Assert.IsType<OkObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));
        Assert.Equal("sub-1", (await StoredAsync()).WiseWebhookId);

        // A registration saves twice: the new URL token before Wise is called,
        // the subscription ID after. The second save committed although it
        // reported a failure: the store has recorded sub-2, so sub-2 stays and
        // the replaced sub-1 goes
        configService.Plan(SaveOutcome.Saved, SaveOutcome.FailsAfterCommit);
        var committed = Assert.IsType<SepaSettingsData>(
            Assert.IsType<OkObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None)).Value);
        configService.Reset();
        Assert.True(committed.WiseWebhookRegistered);
        Assert.Equal(["sub-1"], deletedSubscriptionIds);
        var afterCommitted = await StoredAsync();
        Assert.Equal("sub-2", afterCommitted.WiseWebhookId);
        Assert.Equal(storeId, await configService.FindWebhookOwnerAsync(WiseSource.BackendId, afterCommitted.WiseWebhookToken!));

        // The second save never reached the database: sub-3 is withdrawn and
        // sub-2 is put back, credentials and route together
        configService.Plan(SaveOutcome.Saved, SaveOutcome.FailsBeforeCommit);
        var notSaved = Assert.IsType<ObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));
        configService.Reset();
        Assert.Equal(500, notSaved.StatusCode);
        Assert.Contains("unchanged", Assert.IsType<ProblemDetails>(notSaved.Value).Detail);
        Assert.Equal(["sub-1", "sub-3"], deletedSubscriptionIds);
        var afterNotSaved = await StoredAsync();
        Assert.Equal("sub-2", afterNotSaved.WiseWebhookId);
        Assert.Equal(afterCommitted.WiseWebhookToken, afterNotSaved.WiseWebhookToken);
        Assert.Equal(storeId, await configService.FindWebhookOwnerAsync(WiseSource.BackendId, afterNotSaved.WiseWebhookToken!));

        // ... also when putting it back reports a failure but did commit
        configService.Plan(SaveOutcome.Saved, SaveOutcome.FailsBeforeCommit, SaveOutcome.FailsAfterCommit);
        var restoredAfterAll = Assert.IsType<ObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));
        configService.Reset();
        Assert.Equal(500, restoredAfterAll.StatusCode);
        Assert.Contains("unchanged", Assert.IsType<ProblemDetails>(restoredAfterAll.Value).Detail);
        Assert.Equal(["sub-1", "sub-3", "sub-4"], deletedSubscriptionIds);
        Assert.Equal("sub-2", (await StoredAsync()).WiseWebhookId);
        Assert.Equal(afterCommitted.WiseWebhookToken, (await StoredAsync()).WiseWebhookToken);

        // ... and when whether it was put back cannot be read, the answer says so
        configService.Plan(SaveOutcome.Saved, SaveOutcome.FailsBeforeCommit, SaveOutcome.FailsAfterCommit);
        configService.FailReadsAfterFailedSaves = 2;
        var restoreUnknown = Assert.IsType<ObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));
        configService.Reset();
        Assert.Equal(500, restoreUnknown.StatusCode);
        Assert.Contains("could not be confirmed", Assert.IsType<ProblemDetails>(restoreUnknown.Value).Detail);
        Assert.Equal(["sub-1", "sub-3", "sub-4", "sub-5"], deletedSubscriptionIds);
        Assert.Equal("sub-2", (await StoredAsync()).WiseWebhookId);

        // When putting it back fails for real, the store is left with the new
        // URL token and no subscription ID: it names nothing that was
        // withdrawn, and says so
        configService.Plan(SaveOutcome.Saved, SaveOutcome.FailsBeforeCommit, SaveOutcome.FailsBeforeCommit);
        var notRestored = Assert.IsType<ObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));
        configService.Reset();
        Assert.Equal(500, notRestored.StatusCode);
        Assert.Contains("no Wise webhook registered", Assert.IsType<ProblemDetails>(notRestored.Value).Detail);
        Assert.Equal(["sub-1", "sub-3", "sub-4", "sub-5", "sub-6"], deletedSubscriptionIds);
        var afterNotRestored = await StoredAsync();
        Assert.Null(afterNotRestored.WiseWebhookId);
        Assert.NotEqual(afterCommitted.WiseWebhookToken, afterNotRestored.WiseWebhookToken);
        Assert.False(Assert.IsType<SepaSettingsData>(
            Assert.IsType<OkObjectResult>(await controller.GetSettings(storeId, CancellationToken.None)).Value).WiseWebhookRegistered);

        // The outcome cannot be read at all: nothing is withdrawn and nothing
        // is put back, whichever generation the database holds
        Assert.IsType<OkObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));
        Assert.Equal("sub-7", (await StoredAsync()).WiseWebhookId);
        // ... and that registration withdrew sub-2, which the store had stopped
        // naming but had kept on record
        Assert.Equal(["sub-1", "sub-3", "sub-4", "sub-5", "sub-6", "sub-2"], deletedSubscriptionIds);
        configService.Plan(SaveOutcome.Saved, SaveOutcome.FailsAfterCommit);
        configService.FailReadsAfterFailedSaves = 1;
        var unknown = Assert.IsType<ObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));
        configService.Reset();
        Assert.Equal(500, unknown.StatusCode);
        Assert.Contains("could not be confirmed", Assert.IsType<ProblemDetails>(unknown.Value).Detail);
        Assert.Equal(["sub-1", "sub-3", "sub-4", "sub-5", "sub-6", "sub-2"], deletedSubscriptionIds);
        var afterUnknown = await StoredAsync();
        Assert.Equal("sub-8", afterUnknown.WiseWebhookId);
        Assert.Equal(storeId, await configService.FindWebhookOwnerAsync(WiseSource.BackendId, afterUnknown.WiseWebhookToken!));
    }

    [Fact]
    public async Task RegisterWiseWebhook_OvertakenByAWriterInAnotherProcess_DoesNotOverwriteIt()
    {
        var configService = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        const string storeId = "wise-webhook-overtaken";
        var settings = new SepaStoreSettings
        {
            StoreId = storeId,
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "Wise Overtaken",
            ConfirmationBackend = WiseSource.BackendId,
        };
        configService.ApplyCredentials(settings, new SepaBackendCredentials
        {
            WiseEnvironment = "PROD",
            WiseApiToken = "wise-token-overtaken-12345",
            WiseProfileId = 777,
        });
        await configService.SaveSettingsAsync(settings);

        var created = 0;
        var overtake = false;
        var refuseDelete = false;
        var deletedSubscriptionIds = new List<string>();
        var httpHandler = new MockWiseHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (refuseDelete && req.Method == HttpMethod.Delete)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (path.EndsWith("/profiles"))
                return JsonOk("""[{"id":777,"type":"BUSINESS","fullName":"Wise Overtaken"}]""");
            if (path.EndsWith("/account-details"))
                return JsonOk("[{\"currency\":\"EUR\",\"balanceId\":111,\"internationalDetails\":{\"iban\":\"" + StoreAIban + "\"}}]");
            if (path.EndsWith("/balances"))
                return JsonOk("""[{"id":111,"currency":"EUR","type":"STANDARD"}]""");
            if (req.Method == HttpMethod.Post && path.EndsWith("/subscriptions"))
            {
                if (overtake)
                {
                    // While this process waits for Wise, a BTCPay process that
                    // does not share its write gate removes the store's webhook:
                    // its own read of the settings, its own save.
                    var theirs = configService.GetSettingsAsync(storeId).GetAwaiter().GetResult()!;
                    configService.ApplyCredentials(theirs, configService.GetCredentials(theirs) with
                    {
                        WiseWebhookId = null,
                        WiseWebhookToken = null,
                    });
                    configService.SaveSettingsWithWebhookAsync(theirs, WiseSource.BackendId, null, null)
                        .GetAwaiter().GetResult();
                }

                return JsonOk($"{{\"id\":\"sub-{++created}\"}}");
            }
            if (req.Method == HttpMethod.Delete && path.Contains("/subscriptions/"))
            {
                deletedSubscriptionIds.Add(path.Split('/').Last());
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var apiClient = new WiseApiClient(new FixedHttpClientFactory(new HttpClient(httpHandler)));
        var controller = new SepaApiController(
            null!, configService, new SepaCertificateService(configService), _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            null!, null!, null!, apiClient, new WiseAccountDirectory(apiClient), [new ManualConfirmSource()],
            new FixedServerSettings("https://satflux.org"), ServerConfiguration.WithWebhookAliases());
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        Assert.IsType<OkObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));
        var registered = configService.GetCredentials((await configService.GetSettingsAsync(storeId))!);
        Assert.Equal("sub-1", registered.WiseWebhookId);

        // The replacement finds the settings changed under it. It records
        // nothing, withdraws the subscription it has just created and does not
        // put the earlier registration back over the other writer's removal
        overtake = true;
        var overtaken = Assert.IsType<ObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));
        Assert.Equal(409, overtaken.StatusCode);
        Assert.Contains("has been withdrawn", Assert.IsType<ProblemDetails>(overtaken.Value).Detail);
        Assert.Equal(["sub-2"], deletedSubscriptionIds);
        var stored = configService.GetCredentials((await configService.GetSettingsAsync(storeId))!);
        Assert.Null(stored.WiseWebhookId);
        Assert.Null(stored.WiseWebhookToken);
        Assert.Null(await configService.FindWebhookOwnerAsync(WiseSource.BackendId, registered.WiseWebhookToken!));
        await using (var ctx = _database.Factory.CreateContext())
            Assert.Empty(await ctx.SepaStoreWebhooks.Where(w => w.StoreId == storeId).ToListAsync());

        // When Wise does not confirm the withdrawal, the answer does not claim it
        refuseDelete = true;
        var notWithdrawn = Assert.IsType<ObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));
        Assert.Equal(409, notWithdrawn.StatusCode);
        var detail = Assert.IsType<ProblemDetails>(notWithdrawn.Value).Detail;
        Assert.DoesNotContain("has been withdrawn", detail);
        Assert.Contains("was not confirmed", detail);
        Assert.Equal(["sub-2"], deletedSubscriptionIds);
    }

    [Fact]
    public async Task RegisterWiseWebhook_AfterAnInterruptedReplacement_WithdrawsTheSubscriptionItLeftBehind()
    {
        var configService = new FaultySaveConfigService(_database.Factory);
        const string storeId = "wise-webhook-interrupted";
        var settings = new SepaStoreSettings
        {
            StoreId = storeId,
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "Wise Interrupted",
            ConfirmationBackend = WiseSource.BackendId,
        };
        configService.ApplyCredentials(settings, new SepaBackendCredentials
        {
            WiseEnvironment = "PROD",
            WiseApiToken = "wise-token-interrupted-12345",
            WiseProfileId = 777,
        });
        await configService.SaveSettingsAsync(settings);

        var created = 0;
        var failCreate = false;
        var deletedSubscriptionPaths = new List<string>();
        var httpHandler = new MockWiseHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/profiles"))
                return JsonOk("""[{"id":777,"type":"BUSINESS","fullName":"Wise Interrupted"}]""");
            if (path.EndsWith("/account-details"))
                return JsonOk("[{\"currency\":\"EUR\",\"balanceId\":111,\"internationalDetails\":{\"iban\":\"" + StoreAIban + "\"}}]");
            if (path.EndsWith("/balances"))
                return JsonOk("""[{"id":111,"currency":"EUR","type":"STANDARD"}]""");
            if (req.Method == HttpMethod.Post && path.EndsWith("/subscriptions"))
                return failCreate
                    ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                    : JsonOk($"{{\"id\":\"sub-{++created}\"}}");
            if (req.Method == HttpMethod.Delete && path.Contains("/subscriptions/"))
            {
                deletedSubscriptionPaths.Add(path);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var apiClient = new WiseApiClient(new FixedHttpClientFactory(new HttpClient(httpHandler)));
        var controller = new SepaApiController(
            null!, configService, new SepaCertificateService(configService), _database.Factory,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            null!, null!, null!, apiClient, new WiseAccountDirectory(apiClient), [new ManualConfirmSource()],
            new FixedServerSettings("https://satflux.org"), ServerConfiguration.WithWebhookAliases());
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        async Task<SepaBackendCredentials> StoredAsync()
            => configService.GetCredentials((await configService.GetSettingsAsync(storeId))!);

        Assert.IsType<OkObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));
        Assert.Equal("sub-1", (await StoredAsync()).WiseWebhookId);
        Assert.Null((await StoredAsync()).WiseRetiringWebhooks);

        // A replacement gets as far as its first save and then stops for good
        // (here: Wise refuses and the previous state cannot be put back - a
        // process that is stopped at that point leaves the same behind). The
        // store names no subscription as registered, but it has kept the
        // record of the one that was being replaced
        failCreate = true;
        configService.Plan(SaveOutcome.Saved, SaveOutcome.FailsBeforeCommit);
        await Assert.ThrowsAsync<TimeoutException>(() => controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));
        configService.Reset();
        failCreate = false;
        var interrupted = await StoredAsync();
        Assert.Null(interrupted.WiseWebhookId);
        Assert.Equal(["777:sub-1"], interrupted.WiseRetiringWebhooks!);
        Assert.Empty(deletedSubscriptionPaths);

        // The next registration withdraws it along the way and drops the record
        Assert.IsType<OkObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));
        var deletedPath = Assert.Single(deletedSubscriptionPaths);
        Assert.Contains("/profiles/777/", deletedPath);
        Assert.EndsWith("/sub-1", deletedPath);
        var recovered = await StoredAsync();
        Assert.Equal("sub-2", recovered.WiseWebhookId);
        Assert.Null(recovered.WiseRetiringWebhooks);

        // An ordinary replacement leaves no record behind either
        Assert.IsType<OkObjectResult>(await controller.RegisterWiseWebhook(storeId, null, CancellationToken.None));
        Assert.EndsWith("/sub-2", deletedSubscriptionPaths[^1]);
        Assert.Equal(2, deletedSubscriptionPaths.Count);
        Assert.Null((await StoredAsync()).WiseRetiringWebhooks);
    }

    [Fact]
    public async Task A_save_applies_only_to_the_settings_as_they_were_read()
    {
        var configService = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        const string storeId = "wise-settings-version";
        await configService.SaveSettingsAsync(new SepaStoreSettings
        {
            StoreId = storeId,
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "As inserted",
            ConfirmationBackend = "manual",
        });

        // Two writers that do not share a write gate (two BTCPay processes on
        // one database) read the same settings
        var mine = (await configService.GetSettingsAsync(storeId))!;
        var theirs = (await configService.GetSettingsAsync(storeId))!;

        theirs.Beneficiary = "Theirs";
        await configService.SaveSettingsWithWebhookAsync(theirs, WiseSource.BackendId, "their-token", "their-subscription");

        // The other one saves what it read before that: refused, and nothing of
        // it is written - not the settings, not the webhook route
        mine.Beneficiary = "Mine";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(
            () => configService.SaveSettingsWithWebhookAsync(mine, WiseSource.BackendId, "my-token", "my-subscription"));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => configService.SaveSettingsAsync(mine));
        Assert.Equal("Theirs", (await configService.GetSettingsAsync(storeId))!.Beneficiary);
        Assert.Equal(storeId, await configService.FindWebhookOwnerAsync(WiseSource.BackendId, "their-token"));
        Assert.Null(await configService.FindWebhookOwnerAsync(WiseSource.BackendId, "my-token"));

        // The writer whose save went through can save the same object again,
        // and so can anyone who reads the settings anew
        theirs.Beneficiary = "Theirs again";
        await configService.SaveSettingsAsync(theirs);
        var fresh = (await configService.GetSettingsAsync(storeId))!;
        fresh.Beneficiary = "Fresh";
        await configService.SaveSettingsAsync(fresh);
        Assert.Equal("Fresh", (await configService.GetSettingsAsync(storeId))!.Beneficiary);

        // Two first-time writers both found no settings: the one that comes
        // second does not save over the row the first has just created
        SepaStoreSettings FirstTime(string beneficiary) => new()
        {
            StoreId = storeId + "-new",
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = beneficiary,
            ConfirmationBackend = "manual",
        };
        await configService.SaveSettingsAsync(FirstTime("First"));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => configService.SaveSettingsAsync(FirstTime("Second")));
        Assert.Equal("First", (await configService.GetSettingsAsync(storeId + "-new"))!.Beneficiary);

        // ... also when the first one's insert is not committed yet, so the
        // second finds no row and inserts as well: the same conflict, not a
        // bare database error
        var racingStore = storeId + "-racing";
        await using (var other = _database.Factory.CreateContext())
        {
            // The context retries on failure, so a transaction of the test's
            // own has to run inside its execution strategy.
            await other.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var uncommitted = await other.Database.BeginTransactionAsync();
                var theirRow = FirstTime("Theirs");
                theirRow.StoreId = racingStore;
                other.SepaStoreSettings.Add(theirRow);
                await other.SaveChangesAsync();

                var myRow = FirstTime("Mine");
                myRow.StoreId = racingStore;
                var racing = configService.SaveSettingsAsync(myRow);
                await Task.Delay(300);
                Assert.False(racing.IsCompleted);

                await uncommitted.CommitAsync();
                await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => racing);
            });
        }
        Assert.Equal("Theirs", (await configService.GetSettingsAsync(racingStore))!.Beneficiary);
    }

    [Fact]
    public async Task SaveSettingsWithWebhooks_IsAllOrNothing_AcrossSettingsAndEveryRoute()
    {
        var configService = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        const string storeId = "atomic-routes-a";
        var settings = new SepaStoreSettings
        {
            StoreId = storeId,
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "Before",
            ConfirmationBackend = "manual",
        };
        configService.ApplyCredentials(settings, new SepaBackendCredentials { RevolutWebhookSigningSecret = "whsec_before_1234567890" });
        await configService.SaveSettingsWithWebhookAsync(settings, RevolutSource.BackendId, "revolut-token-before", null);

        // Another store already owns this Wise token, so writing it for this
        // store breaks the unique (Backend, TokenHash) index - after the Revolut
        // route of the same save has been staged.
        await configService.UpsertWebhookAsync("atomic-routes-b", WiseSource.BackendId, "wise-token-taken", null);

        settings.Beneficiary = "After";
        configService.ApplyCredentials(settings, new SepaBackendCredentials { RevolutWebhookSigningSecret = "whsec_after_1234567890" });
        await Assert.ThrowsAsync<DbUpdateException>(() => configService.SaveSettingsWithWebhooksAsync(settings,
        [
            new SepaWebhookRouteChange(RevolutSource.BackendId, "revolut-token-after", null),
            new SepaWebhookRouteChange(WiseSource.BackendId, "wise-token-taken", null),
        ]));

        var stored = (await configService.GetSettingsAsync(storeId))!;
        Assert.Equal("Before", stored.Beneficiary);
        Assert.Equal("whsec_before_1234567890", configService.GetCredentials(stored).RevolutWebhookSigningSecret);
        Assert.Equal(storeId, await configService.FindWebhookOwnerAsync(RevolutSource.BackendId, "revolut-token-before"));
        Assert.Null(await configService.FindWebhookOwnerAsync(RevolutSource.BackendId, "revolut-token-after"));
        Assert.Equal("atomic-routes-b", await configService.FindWebhookOwnerAsync(WiseSource.BackendId, "wise-token-taken"));
    }

    [Theory]
    [InlineData("bankDetails", StoreBIban, false)]
    [InlineData("bankDetails", StoreAIban, true)]
    // Statements without bankDetails name the IBAN under request - live
    // settlement reads it from there, so the test has to as well.
    [InlineData("request", StoreBIban, false)]
    [InlineData("request", StoreAIban, true)]
    public async Task WiseTest_ResolvesTheIbanStatementFirst_LikeLiveSettlement(
        string ibanProperty, string statementIban, bool expectedOk)
    {
        var configService = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        var settings = new SepaStoreSettings
        {
            StoreId = $"wise-test-precedence-{ibanProperty}-" + (expectedOk ? "ok" : "conflict"),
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
                return JsonOk("{\"" + ibanProperty + "\":{\"iban\":\"" + statementIban + "\"},\"transactions\":[]}");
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

    // Seen with a live personal token: Wise answers 403 on account details
    // (no SCA challenge) while profiles, balances and statements are served.
    private static WiseSource RefusedAccountDetailsSource(
        SepaConfigService configService,
        SepaMatchingService matching,
        string statementJson,
        List<string> requestedPaths,
        SepaIsolationDatabase database,
        string? refusedPathSuffix = "/account-details")
    {
        var httpHandler = new MockWiseHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            requestedPaths.Add(path);
            if (refusedPathSuffix is not null && path.EndsWith(refusedPathSuffix))
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            if (path.EndsWith("/profiles"))
                return JsonOk("""[{"id":444,"type":"PERSONAL","fullName":"Private Person"},{"id":555,"type":"BUSINESS","fullName":"Refused Details Ltd"}]""");
            if (path.EndsWith("/account-details"))
                return JsonOk("[]");
            if (path.EndsWith("/balances"))
                return JsonOk("""[{"id":333,"currency":"EUR","type":"STANDARD"}]""");
            if (path.EndsWith("/statement.json"))
                return JsonOk(statementJson);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var apiClient = new WiseApiClient(new FixedHttpClientFactory(new HttpClient(httpHandler)));
        return new WiseSource(
            apiClient, new WiseAccountDirectory(apiClient), new WiseTransactionProcessor(), configService, database.Factory,
            matching, NullLogger<WiseSource>.Instance);
    }

    private static string BankDetailsList(params string[] ibans)
        => "[" + string.Join(",", ibans.Select(iban =>
            "{\"accountNumbers\":[{\"accountType\":\"IBAN\",\"accountNumber\":\"" + iban + "\"}],\"deprecated\":false}")) + "]";

    [Theory]
    // The statement names the store IBAN: that alone verifies it.
    [InlineData("A", true, null)]
    // One balance with two IBANs: the store's one counts when it is among them.
    [InlineData("B,A", true, null)]
    // Another IBAN only: refused, and the profile picked blind is pointed out.
    [InlineData("B", false, "set its Profile ID")]
    // No IBAN anywhere: said as such, with the shape Wise sent, not as a wrong IBAN.
    [InlineData("", false, "Wise reports no receiving IBAN")]
    public async Task WiseTest_WithAccountDetailsRefused_JudgesByTheStatementAlone(
        string statementIbans, bool expectedOk, string? expectedInMessage)
    {
        var configService = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        var settings = new SepaStoreSettings
        {
            StoreId = "wise-refused-details-" + (statementIbans.Length == 0 ? "none" : statementIbans.Replace(",", "-")),
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "Refused Details Ltd",
            ConfirmationBackend = WiseSource.BackendId,
        };
        configService.ApplyCredentials(settings, new SepaBackendCredentials
        {
            WiseEnvironment = "PROD",
            WiseApiToken = "wise-token-refused-details-" + statementIbans,
        });

        var ibans = statementIbans.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(name => name == "A" ? StoreAIban : StoreBIban)
            .ToArray();
        var statement = "{\"bankDetails\":" + (ibans.Length == 0 ? "null" : BankDetailsList(ibans)) + ",\"transactions\":[]}";
        var requested = new List<string>();
        var source = RefusedAccountDetailsSource(
            configService,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            statement, requested, _database);

        var result = await source.TestAsync(settings, CancellationToken.None);

        Assert.Equal(expectedOk, result.Ok);
        if (expectedInMessage is not null)
            Assert.Contains(expectedInMessage, result.Message);
        if (ibans.Length == 0)
            Assert.Contains("bankDetails: null", result.Message);
        // Without account details the business profile is the one read.
        Assert.Contains(requested, path => path.EndsWith("/profiles/555/balances"));
        Assert.DoesNotContain(requested, path => path.EndsWith("/profiles/444/balances"));
    }

    [Theory]
    [InlineData("/balances", "Wise denied access to balances (403 Forbidden)")]
    [InlineData("/statement.json", "Wise denied access to balance statements (403 Forbidden)")]
    public async Task WiseTest_NamesTheRequestWiseRefused(string refusedPathSuffix, string expectedMessageStart)
    {
        var configService = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        var settings = new SepaStoreSettings
        {
            StoreId = "wise-refused" + refusedPathSuffix.Replace('/', '-').Replace('.', '-'),
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "Refused Ltd",
            ConfirmationBackend = WiseSource.BackendId,
        };
        configService.ApplyCredentials(settings, new SepaBackendCredentials
        {
            WiseEnvironment = "PROD",
            WiseApiToken = "wise-token-refused" + refusedPathSuffix,
        });

        var source = RefusedAccountDetailsSource(
            configService,
            new SepaMatchingService(_database.Factory, new RecordingSpy(), NullLogger<SepaMatchingService>.Instance),
            "{\"transactions\":[]}", [], _database, refusedPathSuffix);

        var result = await source.TestAsync(settings, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.StartsWith(expectedMessageStart, result.Message);
        Assert.DoesNotContain("SCA RSA public key registration", result.Message);
    }

    [Theory]
    // The statement names the IBAN the payment was requested for: settled.
    [InlineData("own", SepaPaymentRequestState.Confirmed)]
    // It names another one only: never settled on the store's say-so.
    [InlineData("other", SepaPaymentRequestState.ManualReview)]
    // It names none, and account details are refused: no evidence of the
    // receiving account at all, so nothing is recorded.
    [InlineData("none", SepaPaymentRequestState.ManualReview)]
    public async Task WisePoll_WithAccountDetailsRefused_SettlesOnlyByTheStatementIban(
        string statementNames, string expectedState)
    {
        var statementNamesStoreIban = statementNames == "own";
        var configService = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        var recorder = new RecordingSpy();
        var matching = new SepaMatchingService(_database.Factory, recorder, NullLogger<SepaMatchingService>.Instance);
        var storeId = "wise-poll-refused-details-" + statementNames;
        var reference = "WISEREFUSED" + statementNames.ToUpperInvariant();

        var settings = new SepaStoreSettings
        {
            StoreId = storeId,
            Enabled = true,
            CountryProfile = "EU",
            Iban = StoreAIban,
            Beneficiary = "Refused Details Ltd",
            ConfirmationBackend = WiseSource.BackendId,
        };
        configService.ApplyCredentials(settings, new SepaBackendCredentials
        {
            WiseEnvironment = "PROD",
            WiseApiToken = "wise-token-poll-refused-" + reference,
        });
        await configService.SaveSettingsAsync(settings);

        await using (var ctx = _database.Factory.CreateContext())
        {
            ctx.SepaPaymentRequests.Add(new SepaPaymentRequest
            {
                Reference = reference,
                ReferenceKind = "E2E",
                InvoiceId = "inv-" + reference,
                StoreId = storeId,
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

        var bankDetails = statementNames switch
        {
            "own" => BankDetailsList(StoreBIban, StoreAIban),
            "other" => BankDetailsList(StoreBIban),
            _ => "null",
        };
        var statement = "{\"bankDetails\":" + bankDetails
            + ",\"query\":{\"currency\":\"EUR\"},\"transactions\":[{\"type\":\"CREDIT\",\"date\":\"2026-12-21T12:00:00Z\","
            + "\"amount\":{\"value\":30.00,\"currency\":\"EUR\"},\"referenceNumber\":\"IN-" + reference + "\","
            + "\"details\":{\"type\":\"DEPOSIT\",\"paymentReference\":\"" + reference + "\"}}]}";
        var source = RefusedAccountDetailsSource(configService, matching, statement, [], _database);

        await source.PollStoreAsync(settings, CancellationToken.None);

        Assert.Equal(statementNamesStoreIban ? 1 : 0, recorder.Recorded.Count);
        await using var verifyCtx = _database.Factory.CreateContext();
        var stored = await verifyCtx.SepaPaymentRequests.SingleAsync(r => r.Reference == reference);
        Assert.Equal(expectedState, stored.State);
    }

    [Theory]
    // The Slovak codes put the reference in front of the merchant's message,
    // and a bank may pass the text on in capitals.
    [InlineData("QR-5f0c1d2e3a4b49c8a7d6e5f401234567 DAKUJEME ZA NAKUP", SepaPaymentRequestState.Confirmed)]
    [InlineData("PLATBA QR-5F0C1D2E3A4B49C8A7D6E5F401234567", SepaPaymentRequestState.Confirmed)]
    // A text naming this reference and another one is not guessed at.
    [InlineData("QR-5f0c1d2e3a4b49c8a7d6e5f401234567 QR-00000000000000000000000000000002", SepaPaymentRequestState.ManualReview)]
    public async Task WisePoll_FindsTheReferenceInsideTheRemittanceText(string paymentReference, string expectedState)
    {
        const string reference = "QR-5f0c1d2e3a4b49c8a7d6e5f401234567";
        var configService = new SepaConfigService(_database.Factory, new EphemeralDataProtectionProvider());
        var recorder = new RecordingSpy();
        var matching = new SepaMatchingService(_database.Factory, recorder, NullLogger<SepaMatchingService>.Instance);
        var storeId = "wise-poll-remittance-" + Math.Abs(paymentReference.GetHashCode());

        var settings = new SepaStoreSettings
        {
            StoreId = storeId,
            Enabled = true,
            CountryProfile = "SK",
            Iban = StoreAIban,
            Beneficiary = "Remittance Ltd",
            ConfirmationBackend = WiseSource.BackendId,
        };
        configService.ApplyCredentials(settings, new SepaBackendCredentials
        {
            WiseEnvironment = "PROD",
            WiseApiToken = "wise-token-remittance-" + storeId,
        });
        await configService.SaveSettingsAsync(settings);

        await using (var ctx = _database.Factory.CreateContext())
        {
            ctx.SepaPaymentRequests.Add(new SepaPaymentRequest
            {
                Reference = reference,
                ReferenceKind = "E2E",
                InvoiceId = "inv-remittance",
                StoreId = storeId,
                Backend = WiseSource.BackendId,
                State = SepaPaymentRequestState.Pending,
                AmountDue = 30.00m,
                Currency = "EUR",
                Iban = StoreAIban,
                QrPayload = "https://payme.sk/2/m/PME",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        var statement = "{\"bankDetails\":" + BankDetailsList(StoreAIban)
            + ",\"query\":{\"currency\":\"EUR\"},\"transactions\":[{\"type\":\"CREDIT\",\"date\":\"2026-12-21T12:00:00Z\","
            + "\"amount\":{\"value\":30.00,\"currency\":\"EUR\"},\"referenceNumber\":\"IN-REMITTANCE\","
            + "\"details\":{\"type\":\"DEPOSIT\",\"paymentReference\":\"" + paymentReference + "\"}}]}";
        var source = RefusedAccountDetailsSource(configService, matching, statement, [], _database);

        await source.PollStoreAsync(settings, CancellationToken.None);

        Assert.Equal(expectedState == SepaPaymentRequestState.Confirmed ? 1 : 0, recorder.Recorded.Count);
        await using var verifyCtx = _database.Factory.CreateContext();
        var stored = await verifyCtx.SepaPaymentRequests.SingleAsync(r => r.Reference == reference);
        Assert.Equal(expectedState, stored.State);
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
