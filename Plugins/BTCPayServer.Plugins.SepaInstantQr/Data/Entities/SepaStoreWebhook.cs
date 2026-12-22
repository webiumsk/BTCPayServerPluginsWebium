#nullable enable
using System;
using System.ComponentModel.DataAnnotations;

namespace BTCPayServer.Plugins.SepaInstantQr.Data.Entities;

/// <summary>
/// Maps an unguessable per-store, per-backend webhook URL token (stored as
/// SHA-256 hex) to its owning store. Raw store IDs never appear in public
/// webhook URLs, and every inbound delivery must still pass the backend's
/// cryptographic signature check.
/// </summary>
public class SepaStoreWebhook
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    [MaxLength(100)]
    public string StoreId { get; set; } = string.Empty;

    [Required]
    [MaxLength(20)]
    public string Backend { get; set; } = string.Empty;

    /// <summary>SHA-256 lowercase hex of the random webhook URL token.</summary>
    [Required]
    [MaxLength(64)]
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>Optional provider-assigned webhook subscription ID (for remote cleanup).</summary>
    [MaxLength(120)]
    public string? ExternalWebhookId { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? UpdatedAt { get; set; }
}
