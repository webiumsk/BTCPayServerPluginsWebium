using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Plugins.SepaInstantQr.Controllers;
using BTCPayServer.Plugins.SepaInstantQr.Data;
using BTCPayServer.Plugins.SepaInstantQr.Data.Entities;
using BTCPayServer.Plugins.SepaInstantQr.Services;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation.Revolut;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace BTCPayServer.Plugins.SepaInstantQr.Tests;

public class RevolutSourceTests
{
    private const string ValidIban = "LT601010012345678901";
    private const string OtherIban = "SK6807200002891987426353";

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;
        public List<HttpRequestMessage> Requests { get; } = [];

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
            => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return _respond(request, cancellationToken);
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public StubHttpClientFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static (RevolutSource Source, SepaStoreSettings Settings, StubHandler Handler) CreateSource(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond,
        Action<SepaBackendCredentials, SepaStoreSettings>? configure = null)
    {
        var dbFactory = new SepaDbContextFactory(Options.Create(new DatabaseOptions()));
        var config = new SepaConfigService(dbFactory, new EphemeralDataProtectionProvider());
        var settings = new SepaStoreSettings
        {
            StoreId = "store-1",
            Enabled = true,
            Iban = ValidIban,
            ConfirmationBackend = RevolutSource.BackendId,
        };
        var creds = new SepaBackendCredentials
        {
            RevolutEnvironment = "SANDBOX",
            RevolutApiKey = "rev_synthetic_api_key_12345",
            RevolutWebhookSigningSecret = "whsec_synthetic_12345",
            RevolutWebhookToken = "tok_synthetic_1234567890abcdef",
        };
        configure?.Invoke(creds, settings);
        if (settings.EncryptedCredentialsJson is null)
            config.ApplyCredentials(settings, creds);

        var handler = new StubHandler(respond);
        var client = new RevolutApiClient(new StubHttpClientFactory(handler));
        var source = new RevolutSource(
            client,
            new RevolutAccountDirectory(client),
            new RevolutTransactionProcessor(),
            config,
            dbFactory,
            new SepaMatchingService(dbFactory, null!, NullLogger<SepaMatchingService>.Instance),
            NullLogger<RevolutSource>.Instance);
        return (source, settings, handler);
    }

    [Fact]
    public async Task Test_verifies_configured_iban_against_revolut_bank_details_and_signs_when_key_set()
    {
        var (privatePem, publicPem) = RevolutCrypto.GenerateEd25519KeyPair();
        var handler = new StubHandler((req, _) =>
        {
            Assert.Equal("sandbox-b2b.revolut.com", req.RequestUri!.Host);
            Assert.True(req.Headers.Contains("Revolut-Api-Timestamp"));
            Assert.True(req.Headers.Contains("Revolut-Api-Signature"));
            var ts = Assert.Single(req.Headers.GetValues("Revolut-Api-Timestamp"));
            var sig = Assert.Single(req.Headers.GetValues("Revolut-Api-Signature"));
            Assert.True(RevolutCrypto.VerifyRequestSignature(
                publicPem, ts, req.Method.Method, req.RequestUri.AbsolutePath, "", "", sig));

            if (req.RequestUri.AbsolutePath == "/api/1.0/accounts")
                return Task.FromResult(Json(HttpStatusCode.OK,
                    "[{\"id\":\"acc-1\",\"name\":\"EUR Main\",\"currency\":\"EUR\",\"state\":\"active\"}]"));
            if (req.RequestUri.AbsolutePath == "/api/1.0/accounts/acc-1/bank-details")
                return Task.FromResult(Json(HttpStatusCode.OK,
                    $"[ {{\"iban\":\"{ValidIban}\",\"bic\":\"REVOLT21\"}} ]"));
            return Task.FromResult(Json(HttpStatusCode.NotFound, "{}"));
        });

        var dbFactory = new SepaDbContextFactory(Options.Create(new DatabaseOptions()));
        var configService = new SepaConfigService(dbFactory, new EphemeralDataProtectionProvider());
        var signedSettings = new SepaStoreSettings
        {
            StoreId = "store-1",
            Enabled = true,
            Iban = ValidIban,
            ConfirmationBackend = RevolutSource.BackendId,
        };
        configService.ApplyCredentials(signedSettings, new SepaBackendCredentials
        {
            RevolutEnvironment = "SANDBOX",
            RevolutApiKey = "rev_synthetic_api_key_12345",
            RevolutSigningPrivateKeyPem = privatePem,
            RevolutWebhookSigningSecret = "whsec_synthetic_12345",
        });
        var client = new RevolutApiClient(new StubHttpClientFactory(handler));
        var signedSource = new RevolutSource(
            client,
            new RevolutAccountDirectory(client),
            new RevolutTransactionProcessor(),
            configService,
            dbFactory,
            new SepaMatchingService(dbFactory, null!, NullLogger<SepaMatchingService>.Instance),
            NullLogger<RevolutSource>.Instance);

        var result = await signedSource.TestAsync(signedSettings, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Contains(ValidIban, result.Message);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Test_fails_when_configured_store_iban_does_not_belong_to_revolut_accounts()
    {
        var (source, settings, _) = CreateSource((req, _) =>
            req.RequestUri!.AbsolutePath == "/api/1.0/accounts"
                ? Task.FromResult(Json(HttpStatusCode.OK,
                    "[{\"id\":\"acc-1\",\"name\":\"EUR\",\"currency\":\"EUR\",\"state\":\"active\"}]"))
                : Task.FromResult(Json(HttpStatusCode.OK,
                    $"[ {{\"iban\":\"{OtherIban}\",\"bic\":\"REVOLT21\"}} ]")));

        var result = await source.TestAsync(settings, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("not found", result.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "401")]
    [InlineData(HttpStatusCode.Forbidden, "403")]
    [InlineData(HttpStatusCode.TooManyRequests, "429")]
    public async Task Test_maps_http_errors_to_friendly_messages(HttpStatusCode status, string expectedFragment)
    {
        var (source, settings, _) = CreateSource((_, _) => Task.FromResult(Json(status, "{}")));

        var result = await source.TestAsync(settings, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains(expectedFragment, result.Message);
    }

    [Fact]
    public async Task Webhook_rejects_invalid_signature_and_ignores_pending_without_api_calls()
    {
        var (source, settings, handler) = CreateSource((_, _) =>
            throw new InvalidOperationException("Must not call Revolut API for invalid or pending webhooks"));
        var now = DateTimeOffset.FromUnixTimeMilliseconds(1_780_000_000_000);
        source.UtcNow = () => now;

        var rawPending = "{\"event\":\"TransactionCreated\",\"data\":{\"id\":\"tx-p\",\"state\":\"pending\"}}";
        var ts = "1780000000000";

        // Invalid signature -> Unauthorized
        var badResult = await source.HandleWebhookAsync(
            settings,
            new WebhookDelivery(rawPending, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Revolut-Request-Timestamp"] = ts,
                ["Revolut-Signature"] = "v1=0000",
            }),
            CancellationToken.None);
        Assert.Equal(WebhookHandlingStatus.Unauthorized, badResult.Status);

        // Valid signature + pending state -> Ok, zero API calls
        var mac = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes("whsec_synthetic_12345"),
            Encoding.UTF8.GetBytes($"v1.{ts}.{rawPending}"));
        var validSig = "v1=" + Convert.ToHexStringLower(mac);

        var pendingResult = await source.HandleWebhookAsync(
            settings,
            new WebhookDelivery(rawPending, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Revolut-Request-Timestamp"] = ts,
                ["Revolut-Signature"] = validSig,
            }),
            CancellationToken.None);
        Assert.Equal(WebhookHandlingStatus.Ok, pendingResult.Status);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Webhook_returns_retryable_error_when_authoritative_revolut_fetch_fails()
    {
        var (source, settings, _) = CreateSource((_, _) =>
            Task.FromResult(Json(HttpStatusCode.ServiceUnavailable, "{}")));
        var now = DateTimeOffset.FromUnixTimeMilliseconds(1_780_000_000_000);
        source.UtcNow = () => now;

        var rawBody = "{\"event\":\"TransactionStateChanged\",\"data\":{\"id\":\"tx-1\",\"old_state\":\"pending\",\"new_state\":\"completed\"}}";
        var ts = "1780000000000";
        var mac = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes("whsec_synthetic_12345"),
            Encoding.UTF8.GetBytes($"v1.{ts}.{rawBody}"));
        var sig = "v1=" + Convert.ToHexStringLower(mac);

        var result = await source.HandleWebhookAsync(
            settings,
            new WebhookDelivery(rawBody, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Revolut-Request-Timestamp"] = ts,
                ["Revolut-Signature"] = sig,
            }),
            CancellationToken.None);

        Assert.Equal(WebhookHandlingStatus.RetryableError, result.Status);
    }

    [Theory]
    [InlineData("https://satflux.org", "https://satflux.org")]
    [InlineData("https://satflux.org/", "https://satflux.org")]
    [InlineData("http://satflux.org", null)]
    [InlineData("https://localhost", null)]
    [InlineData("https://foo.localhost", null)]
    [InlineData("https://localhost.", null)]
    [InlineData("https://foo.local.", null)]
    [InlineData("https://foo.localdomain", null)]
    [InlineData("https://127.0.0.1", null)]
    [InlineData("https://0.0.0.0", null)]
    [InlineData("https://224.0.0.1", null)]
    [InlineData("https://10.0.0.5", null)]
    [InlineData("https://192.168.1.10", null)]
    [InlineData("https://[::ffff:127.0.0.1]", null)]
    [InlineData("https://[::ffff:169.254.169.254]", null)]
    [InlineData("https://[::ffff:10.0.0.1]", null)]
    [InlineData("https://[2606:4700:4700::1111]", "https://[2606:4700:4700::1111]")]
    [InlineData("https://[2606:4700:4700::1111]:8443/btcpay/", "https://[2606:4700:4700::1111]:8443/btcpay")]
    [InlineData("https://8.8.8.8", "https://8.8.8.8")]
    [InlineData("https://[::1]", null)]
    [InlineData("https://[fe80::1]", null)]
    [InlineData("https://[fd00::1]", null)]
    [InlineData("https://[2001:db8::1]", null)]
    [InlineData("https://[2002:0a00:0001::1]", null)]
    [InlineData("https://[64:ff9b::a00:1]", null)]
    [InlineData("https://btcpay", null)]
    [InlineData("https://user:pass@satflux.org", null)]
    [InlineData("https://satflux.org?foo=bar", null)]
    public void Public_webhook_base_url_validation_enforces_public_https(string input, string? expected)
    {
        Assert.Equal(expected, SepaApiController.ValidatePublicHttpsBaseUrl(input));
    }

    [Theory]
    // The server's Base URL first, then the aliases the operator listed.
    [InlineData("https://pay.example.org", null, "https://pay.example.org")]
    [InlineData("https://pay.example.org/btcpay/", "", "https://pay.example.org/btcpay")]
    [InlineData("https://pay.example.org", "https://satflux.org", "https://pay.example.org|https://satflux.org")]
    [InlineData("https://pay.example.org", " https://satflux.org/ ; https://shop.example.org,https://pay.example.org ", "https://pay.example.org|https://satflux.org|https://shop.example.org")]
    [InlineData(null, "https://satflux.org", "https://satflux.org")]
    // Entries that are not public HTTPS addresses approve nothing.
    [InlineData("http://localhost:14142", "http://satflux.org;https://btcpay;not-a-url", "")]
    // Nothing configured approves nothing: the address of a request is the caller's to choose.
    [InlineData(null, null, "")]
    public void Approved_webhook_addresses_are_the_base_url_and_the_listed_aliases(
        string? serverBaseUrl, string? aliases, string expected)
    {
        Assert.Equal(expected, string.Join("|", SepaWebhookDestinations.ApprovedBaseUrls(serverBaseUrl, aliases)));
    }

    [Theory]
    // btcpayserver-docker: BTCPAY_HOST first, then BTCPAY_ADDITIONAL_HOSTS.
    [InlineData("https://pay.example.org", "pay.example.org,satflux.org", null, "https://pay.example.org|https://satflux.org")]
    // No additional host leaves a trailing comma.
    [InlineData("https://pay.example.org", "pay.example.org,", null, "https://pay.example.org")]
    [InlineData("https://pay.example.org", " SATFLUX.org , shop.example.net ", null, "https://pay.example.org|https://satflux.org|https://shop.example.net")]
    // Without a Base URL the proxy's host names are all there is.
    [InlineData(null, "pay.example.org,satflux.org", null, "https://pay.example.org|https://satflux.org")]
    // A server under a root path is under it on every host name.
    [InlineData("https://pay.example.org/btcpay", "pay.example.org,satflux.org", "/btcpay/", "https://pay.example.org/btcpay|https://satflux.org/btcpay")]
    [InlineData(null, "satflux.org", "/", "https://satflux.org")]
    // Only plain public DNS names count: no wildcard, no nginx-proxy regex,
    // no IP literal, no local name, nothing with a scheme, port or path.
    [InlineData("https://pay.example.org", "*.example.org,~^(.*)\\.example\\.org$,10.0.0.5,203.0.113.7,localhost,btcpay,btcpay.local,https://satflux.org,satflux.org:8443,satflux.org/x", null, "https://pay.example.org")]
    public void The_reverse_proxys_host_names_are_approved_webhook_addresses(
        string? serverBaseUrl, string proxyHosts, string? rootPath, string expected)
    {
        Assert.Equal(expected, string.Join("|",
            SepaWebhookDestinations.ApprovedBaseUrls(serverBaseUrl, null, proxyHosts, rootPath)));
    }

    [Fact]
    public void An_alias_of_the_reverse_proxy_can_be_asked_for_without_any_further_setting()
    {
        var destinations = new SepaWebhookDestinations(
            new FixedServerSettings("https://pay.example.org"),
            ServerConfiguration.WithProxyHosts("pay.example.org,satflux.org"));

        var approved = destinations.Approved();

        Assert.Equal("https://satflux.org", SepaWebhookDestinations.ChooseBaseUrl(approved, "https://satflux.org"));
        Assert.Equal("https://pay.example.org", SepaWebhookDestinations.ChooseBaseUrl(approved, null));
        // A host the proxy does not serve stays refused.
        Assert.Null(SepaWebhookDestinations.ChooseBaseUrl(approved, "https://collector.example.org"));
    }

    [Theory]
    // No address asked for: the server's Base URL.
    [InlineData(null, "https://pay.example.org")]
    [InlineData("  ", "https://pay.example.org")]
    [InlineData("https://pay.example.org", "https://pay.example.org")]
    // An approved alias may be asked for by name.
    [InlineData("https://SATFLUX.org/", "https://satflux.org")]
    // Anything else is refused.
    [InlineData("https://collector.example.org", null)]
    [InlineData("https://satflux.org:8443", null)]
    [InlineData("https://satflux.org/other", null)]
    [InlineData("http://satflux.org", null)]
    public void A_webhook_is_registered_only_for_an_approved_address(string? requested, string? expected)
    {
        Assert.Equal(expected, SepaWebhookDestinations.ChooseBaseUrl(
            ["https://pay.example.org", "https://satflux.org"], requested));
    }

    [Fact]
    public void Without_an_approved_address_no_webhook_is_registered()
    {
        Assert.Null(SepaWebhookDestinations.ChooseBaseUrl([], null));
        Assert.Null(SepaWebhookDestinations.ChooseBaseUrl([], "https://collector.example.org"));
    }

    [Theory]
    // A request that came in on an approved address is shown that address.
    [InlineData("https://pay.example.org|https://satflux.org", "https", "satflux.org", "https://satflux.org")]
    [InlineData("https://pay.example.org|https://satflux.org", "https", "pay.example.org", "https://pay.example.org")]
    // Any other request is shown the server's Base URL.
    [InlineData("https://pay.example.org|https://satflux.org", "https", "collector.example.org", "https://pay.example.org")]
    [InlineData("https://pay.example.org|https://satflux.org", "http", "btcpay", "https://pay.example.org")]
    // With nothing approved no URL is shown: the address of a request approves nothing.
    [InlineData("", "https", "pay.example.org", null)]
    [InlineData("", "http", "pay.example.org", null)]
    public void Displayed_webhook_base_follows_the_request_only_within_the_approved_addresses(
        string approved, string scheme, string host, string? expected)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Scheme = scheme;
        context.Request.Host = new Microsoft.AspNetCore.Http.HostString(host);

        Assert.Equal(expected, SepaWebhookDestinations.DisplayedBaseUrl(
            approved.Split('|', StringSplitOptions.RemoveEmptyEntries), context.Request));
    }

    [Theory]
    // The store's webhook path on an approved address, whichever of them.
    [InlineData("https://pay.example.org/hooks/tok", "https://pay.example.org/hooks/tok")]
    [InlineData(" https://satflux.org/hooks/tok ", "https://satflux.org/hooks/tok")]
    // Another host, another store's token or anything else is refused.
    [InlineData("https://collector.example.org/hooks/tok", null)]
    [InlineData("https://satflux.org/hooks/another-token", null)]
    [InlineData("https://satflux.org/hooks/tok?x=1", null)]
    [InlineData("http://satflux.org/hooks/tok", null)]
    [InlineData(null, null)]
    public void A_stated_webhook_url_is_accepted_only_as_the_store_path_on_an_approved_address(
        string? stated, string? expected)
    {
        Assert.Equal(expected, SepaWebhookDestinations.MatchWebhookUrl(
            ["https://pay.example.org", "https://satflux.org"], "/hooks/tok", stated));
    }

    [Theory]
    // Nothing on record yet, or a record on an approved address: that URL.
    [InlineData("https://satflux.org/hooks/tok", "https://pay.example.org", "https://satflux.org/hooks/tok")]
    [InlineData("https://pay.example.org/hooks/tok", "https://pay.example.org", "https://pay.example.org/hooks/tok")]
    // A record on an address the operator has withdrawn is not handed out again.
    [InlineData("https://withdrawn.example.org/hooks/tok", "https://pay.example.org", "https://pay.example.org/hooks/tok")]
    [InlineData("https://withdrawn.example.org/hooks/tok", "https://satflux.org", "https://satflux.org/hooks/tok")]
    [InlineData(null, "https://pay.example.org", "https://pay.example.org/hooks/tok")]
    // With no address to show there is nothing to register.
    [InlineData("https://withdrawn.example.org/hooks/tok", null, null)]
    public void The_url_to_register_by_hand_is_always_on_an_approved_address(
        string? readbackUrl, string? displayedBase, string? expected)
    {
        IReadOnlyList<string> approved = displayedBase is null ? [] : ["https://pay.example.org", "https://satflux.org"];
        Assert.Equal(expected, SepaWebhookDestinations.SetupWebhookUrl(approved, displayedBase, "/hooks/tok", readbackUrl));
    }

    [Theory]
    // A webhook that is set up: the URL recorded for it.
    [InlineData("/hooks/tok", true, "https://old.example.org/hooks/tok", "https://new.example.org", "https://old.example.org/hooks/tok")]
    // A recorded URL of an earlier token or of a retired webhook is not reported.
    [InlineData("/hooks/tok", true, "https://old.example.org/hooks/earlier", "https://new.example.org", "https://new.example.org/hooks/tok")]
    [InlineData("/hooks/tok", false, "https://old.example.org/hooks/tok", "https://new.example.org", "https://new.example.org/hooks/tok")]
    [InlineData("/hooks/tok", true, null, "https://new.example.org", "https://new.example.org/hooks/tok")]
    [InlineData("/hooks/tok", false, null, null, null)]
    [InlineData(null, true, "https://old.example.org/hooks/tok", "https://new.example.org", null)]
    public void Webhook_readback_reports_the_recorded_url_while_the_webhook_is_set_up(
        string? path, bool webhookSetUp, string? recordedUrl, string? approvedBase, string? expected)
    {
        Assert.Equal(expected, SepaApiController.WebhookReadbackUrl(path, webhookSetUp, recordedUrl, approvedBase));
    }

    [Fact]
    public void Only_a_4xx_answer_counts_as_a_refused_webhook_registration()
    {
        Assert.True(SepaApiController.ProviderRefused(
            new System.Net.Http.HttpRequestException("400", null, System.Net.HttpStatusCode.BadRequest)));
        Assert.False(SepaApiController.ProviderRefused(
            new System.Net.Http.HttpRequestException("502", null, System.Net.HttpStatusCode.BadGateway)));
        Assert.False(SepaApiController.ProviderRefused(new System.Net.Http.HttpRequestException("connection reset")));
        Assert.False(SepaApiController.ProviderRefused(new TaskCanceledException("timeout")));
        Assert.False(SepaApiController.ProviderRefused(new InvalidOperationException("answer without an id")));
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("abc/def")]
    [InlineData("abc?x=1")]
    [InlineData("")]
    public async Task Api_client_rejects_path_traversal_identifiers(string badId)
    {
        var handler = new StubHandler((_, _) => throw new InvalidOperationException("must not be called"));
        var client = new RevolutApiClient(new StubHttpClientFactory(handler));
        var creds = new SepaBackendCredentials { RevolutApiKey = "rev_synthetic_12345" };

        await Assert.ThrowsAsync<ArgumentException>(() => client.GetAccountIbansAsync(creds, badId, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetTransactionAsync(creds, badId, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => client.DeleteWebhookAsync(creds, badId, CancellationToken.None));
    }

    [Fact]
    public async Task Account_directory_supports_multi_iban_and_refreshes_cache_on_miss()
    {
        var calls = 0;
        var handler = new StubHandler((_, _) =>
        {
            calls++;
            var body = calls == 1
                ? $"[{{\"iban\":\"{OtherIban}\"}}]"
                : $"[{{\"iban\":\"{OtherIban}\"}},{{\"iban\":\"{ValidIban}\"}}]";
            return Task.FromResult(Json(HttpStatusCode.OK, body));
        });
        var directory = new RevolutAccountDirectory(new RevolutApiClient(new StubHttpClientFactory(handler)));
        var creds = new SepaBackendCredentials { RevolutEnvironment = "SANDBOX", RevolutApiKey = "rev_synthetic_12345" };

        // First call returns OtherIban; expected ValidIban triggers a single refresh and finds ValidIban.
        var resolved = await directory.ResolveCreditorIbanAsync("store-1", creds, "acc-1", ValidIban, CancellationToken.None);
        Assert.Equal(ValidIban, resolved);
        Assert.Equal(2, calls);

        // Second lookup hits warm cache without calling Revolut again.
        var cached = await directory.ResolveCreditorIbanAsync("store-1", creds, "acc-1", ValidIban, CancellationToken.None);
        Assert.Equal(ValidIban, cached);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Changing_the_revolut_environment_retires_a_registered_webhook_and_keeps_its_url_token()
    {
        var auto = new SepaBackendCredentials
        {
            RevolutEnvironment = "SANDBOX",
            RevolutApiKey = "rev_synthetic_api_key_12345",
            RevolutWebhookId = "wh-sandbox",
            RevolutWebhookSigningSecret = "whsec_sandbox_1234567890",
            RevolutWebhookToken = "token-sandbox",
        };

        var same = Controllers.SepaApiController.WithRevolutEnvironment(auto, "sandbox", out var retiredOnSame);
        Assert.False(retiredOnSame);
        Assert.Equal("wh-sandbox", same.RevolutWebhookId);
        Assert.Equal("whsec_sandbox_1234567890", same.RevolutWebhookSigningSecret);

        var moved = Controllers.SepaApiController.WithRevolutEnvironment(auto, "PROD", out var retiredOnMove);
        Assert.True(retiredOnMove);
        Assert.Equal("PROD", moved.RevolutEnvironment);
        Assert.Null(moved.RevolutWebhookId);
        Assert.Null(moved.RevolutWebhookSigningSecret);
        Assert.Equal("token-sandbox", moved.RevolutWebhookToken);
        Assert.Equal("rev_synthetic_api_key_12345", moved.RevolutApiKey);

        // A webhook set up by hand (signing secret, no subscription ID) belongs to its environment too.
        var manual = auto with { RevolutWebhookId = null };
        Assert.Null(Controllers.SepaApiController.WithRevolutEnvironment(manual, "PROD", out var retiredManual).RevolutWebhookSigningSecret);
        Assert.True(retiredManual);

        // A pre-provisioned URL token alone is not a registered webhook.
        var tokenOnly = manual with { RevolutWebhookSigningSecret = null };
        Controllers.SepaApiController.WithRevolutEnvironment(tokenOnly, "PROD", out var retiredTokenOnly);
        Assert.False(retiredTokenOnly);
    }
}
