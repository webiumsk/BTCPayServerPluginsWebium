#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.SepaInstantQr.Services;
using BTCPayServer.Plugins.SepaInstantQr.Services.Confirmation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.SepaInstantQr.Controllers;

/// <summary>
/// Public inbound webhook receiver for push-based bank confirmation backends
/// (Revolut Business, and future Wise / RB CZ / SLSP Callback adapters).
/// Store ownership is resolved strictly through the hashed 256-bit URL token
/// in SepaStoreWebhooks, and every backend verifies its own cryptographic
/// signature before processing.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("plugins/sepa-instant-qr/webhooks")]
public class SepaWebhookController : ControllerBase
{
    internal const int MaxBodyBytes = 262_144;

    private readonly SepaConfigService _configService;
    private readonly Dictionary<string, IWebhookConfirmationSource> _webhookSources;
    private readonly ILogger<SepaWebhookController> _logger;

    public SepaWebhookController(
        SepaConfigService configService,
        IEnumerable<IWebhookConfirmationSource> webhookSources,
        ILogger<SepaWebhookController> logger)
    {
        _configService = configService;
        _webhookSources = webhookSources.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        _logger = logger;
    }

    [HttpPost("{backend}/{token}")]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<IActionResult> Receive(string backend, string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(backend)
            || string.IsNullOrWhiteSpace(token)
            || token.Length is < 16 or > 128
            || !_webhookSources.TryGetValue(backend, out var source))
            return NotFound();

        var storeId = await _configService.FindWebhookOwnerAsync(source.Id, token, cancellationToken);
        if (string.IsNullOrEmpty(storeId))
            return NotFound();

        var settings = await _configService.GetSettingsAsync(storeId, cancellationToken);
        var isTestProbe = source.AllowsInactiveTestProbe
            && Request.Headers.TryGetValue("X-Test-Notification", out var testHdr)
            && string.Equals(testHdr.ToString().Trim(), "true", StringComparison.OrdinalIgnoreCase);
        if (settings is null
            || (!isTestProbe && (!settings.Enabled
                || !string.Equals(settings.ConfirmationBackend, source.Id, StringComparison.OrdinalIgnoreCase))))
            return NotFound();

        var (bodyStatus, rawBody) = await ReadBoundedBodyAsync(cancellationToken);
        if (bodyStatus == 413)
            return StatusCode(413);
        if (bodyStatus == 400 || rawBody is null)
            return BadRequest();

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in Request.Headers)
            headers[header.Key] = header.Value.ToString();

        var result = await source.HandleWebhookAsync(
            settings,
            new WebhookDelivery(rawBody, headers),
            cancellationToken);

        return result.Status switch
        {
            WebhookHandlingStatus.Ok => Ok(new { status = "ok" }),
            WebhookHandlingStatus.Unauthorized => Unauthorized(),
            WebhookHandlingStatus.BadRequest => BadRequest(),
            WebhookHandlingStatus.RetryableError => StatusCode(500),
            _ => StatusCode(500),
        };
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private async Task<(int Status, string? Body)> ReadBoundedBodyAsync(CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        var total = 0;
        int read;
        while ((read = await Request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            total += read;
            if (total > MaxBodyBytes)
            {
                _logger.LogWarning("Rejected oversized SEPA webhook payload (> {MaxBytes} bytes)", MaxBodyBytes);
                return (413, null);
            }
            buffer.Write(chunk, 0, read);
        }

        try
        {
            return (200, StrictUtf8.GetString(buffer.ToArray()));
        }
        catch (DecoderFallbackException)
        {
            return (400, null);
        }
    }
}
