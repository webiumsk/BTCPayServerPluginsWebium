#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.SepaInstantQr.Services;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Wise;
using Xunit;

namespace BTCPayServer.Plugins.SepaInstantQr.Tests;

public class WiseSourceTests
{
    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
        public List<HttpRequestMessage> Requests { get; } = [];

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
            => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(_handler(request));
        }
    }

    private sealed class SingleClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _client;
        public SingleClientFactory(HttpClient client) => _client = client;
        public HttpClient CreateClient(string name) => _client;
    }

    [Fact]
    public async Task WiseApiClient_HandlesSca403Challenge_WithRsaSha256Signature()
    {
        var (privatePem, publicPem) = WiseCrypto.GenerateRsaKeyPair();
        const string ott = "sca-ott-9999-aaaa";
        var calls = 0;

        var handler = new StubHttpMessageHandler(req =>
        {
            calls++;
            if (calls == 1)
            {
                var challenge = new HttpResponseMessage(HttpStatusCode.Forbidden);
                challenge.Headers.Add("x-2fa-approval-result", "REJECTED");
                challenge.Headers.Add("x-2fa-approval", ott);
                return challenge;
            }

            Assert.True(req.Headers.TryGetValues("x-2fa-approval", out var hdrOtt));
            Assert.Equal(ott, string.Join("", hdrOtt));
            Assert.True(req.Headers.TryGetValues("X-Signature", out var hdrSig));
            var sigBytes = Convert.FromBase64String(string.Join("", hdrSig));

            using var verifier = RSA.Create();
            verifier.ImportFromPem(publicPem);
            Assert.True(verifier.VerifyData(
                Encoding.UTF8.GetBytes(ott), sigBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"transactions":[]}""", Encoding.UTF8, "application/json"),
            };
        });

        var client = new WiseApiClient(new SingleClientFactory(new HttpClient(handler)));
        var creds = new SepaBackendCredentials
        {
            WiseApiToken = "wise-synthetic-token-12345",
            WiseEnvironment = "PROD",
            WiseScaPrivateKeyPem = privatePem,
        };

        using var doc = await client.GetBalanceStatementAsync(
            creds, profileId: 222, balanceId: 111, currency: "EUR",
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("transactions").ValueKind);
    }

    [Fact]
    public async Task WiseApiClient_ThrowsWiseScaRequiredException_WhenScaKeyMissing()
    {
        var handler = new StubHttpMessageHandler(_ =>
        {
            var challenge = new HttpResponseMessage(HttpStatusCode.Forbidden);
            challenge.Headers.Add("x-2fa-approval-result", "REJECTED");
            challenge.Headers.Add("x-2fa-approval", "ott-needs-key");
            return challenge;
        });

        var client = new WiseApiClient(new SingleClientFactory(new HttpClient(handler)));
        var creds = new SepaBackendCredentials
        {
            WiseApiToken = "wise-synthetic-token-12345",
            WiseEnvironment = "PROD",
        };

        await Assert.ThrowsAsync<WiseScaRequiredException>(() => client.GetBalanceStatementAsync(
            creds, profileId: 222, balanceId: 111, currency: "EUR",
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow, CancellationToken.None));
    }

    [Fact]
    public async Task WiseApiClient_StopsAfterSingleScaRetry_WhenSignatureRejected()
    {
        var (privatePem, _) = WiseCrypto.GenerateRsaKeyPair();
        var calls = 0;
        var handler = new StubHttpMessageHandler(_ =>
        {
            calls++;
            var challenge = new HttpResponseMessage(HttpStatusCode.Forbidden);
            challenge.Headers.Add("x-2fa-approval-result", "REJECTED");
            challenge.Headers.Add("x-2fa-approval", $"ott-{calls}");
            return challenge;
        });

        var client = new WiseApiClient(new SingleClientFactory(new HttpClient(handler)));
        var creds = new SepaBackendCredentials
        {
            WiseApiToken = "wise-synthetic-token-12345",
            WiseEnvironment = "PROD",
            WiseScaPrivateKeyPem = privatePem,
        };

        await Assert.ThrowsAsync<WiseScaRequiredException>(() => client.GetBalanceStatementAsync(
            creds, profileId: 222, balanceId: 111, currency: "EUR",
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ParseAccountDetails_SupportsBothV1NestedAndReceiveOptionsSchemas()
    {
        const string json = """
        [
          {
            "currency": "EUR",
            "balanceId": 111,
            "internationalDetails": { "iban": "BE68 5390 0754 7034" }
          },
          {
            "currency": { "code": "EUR" },
            "receiveOptions": [
              {
                "details": [
                  { "type": "IBAN", "body": "DE89 3704 0044 0532 0130 00" },
                  { "type": "SWIFT_CODE", "body": "TRWIBEBBXXX" }
                ]
              }
            ]
          }
        ]
        """;

        using var doc = JsonDocument.Parse(json);
        var details = WiseApiClient.ParseAccountDetails(doc.RootElement);

        Assert.Equal(2, details.Count);
        Assert.Contains(details, d => d.Iban == "BE68539007547034" && d.Currency == "EUR" && d.BalanceId == 111);
        Assert.Contains(details, d => d.Iban == "DE89370400440532013000" && d.Currency == "EUR");
    }

    [Fact]
    public void Changing_the_wise_environment_retires_a_registered_webhook()
    {
        var registered = new SepaBackendCredentials
        {
            WiseEnvironment = "PROD",
            WiseApiToken = "wise-token-environment-12345",
            WiseProfileId = 777,
            WiseWebhookId = "sub-prod",
            WiseWebhookToken = "token-prod",
        };

        var same = Controllers.SepaApiController.WithWiseEnvironment(registered, "PROD", out var retiredOnSame);
        Assert.False(retiredOnSame);
        Assert.Equal("sub-prod", same.WiseWebhookId);
        Assert.Equal("token-prod", same.WiseWebhookToken);

        var moved = Controllers.SepaApiController.WithWiseEnvironment(registered, "SANDBOX", out var retiredOnMove);
        Assert.True(retiredOnMove);
        Assert.Equal("SANDBOX", moved.WiseEnvironment);
        Assert.Null(moved.WiseWebhookId);
        Assert.Null(moved.WiseWebhookToken);
        Assert.Equal("wise-token-environment-12345", moved.WiseApiToken);
        Assert.Equal(777, moved.WiseProfileId);

        var unregistered = registered with { WiseWebhookId = null, WiseWebhookToken = null };
        Controllers.SepaApiController.WithWiseEnvironment(unregistered, "SANDBOX", out var retiredWithoutWebhook);
        Assert.False(retiredWithoutWebhook);
    }

    [Fact]
    public void The_record_of_wise_subscriptions_to_withdraw_survives_storage_and_drops_what_does_not_parse()
    {
        var stored = BTCPayServer.Plugins.SepaInstantQr.Controllers.SepaApiController.FormatWiseRetiringWebhooks(
            [(777, "sub-1"), (778, "c0ffee:with-colon"), (777, "sub-1")]);
        Assert.Equal(["777:sub-1", "778:c0ffee:with-colon"], stored!);
        Assert.Equal(
            [(777L, "sub-1"), (778L, "c0ffee:with-colon")],
            BTCPayServer.Plugins.SepaInstantQr.Controllers.SepaApiController.ParseWiseRetiringWebhooks(stored));

        Assert.Null(BTCPayServer.Plugins.SepaInstantQr.Controllers.SepaApiController.FormatWiseRetiringWebhooks([]));
        Assert.Empty(BTCPayServer.Plugins.SepaInstantQr.Controllers.SepaApiController.ParseWiseRetiringWebhooks(null));
        Assert.Equal(
            [(777L, "sub-1")],
            BTCPayServer.Plugins.SepaInstantQr.Controllers.SepaApiController.ParseWiseRetiringWebhooks(
                ["", "no-separator", ":sub", "abc:sub", "-5:sub", "0:sub", "777:", "777:sub-1", "777:sub-1"]));
    }
}
