using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.SepaInstantQr.Data;
using BTCPayServer.Plugins.SepaInstantQr.Data.Entities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BTCPayServer.Plugins.SepaInstantQr.Services;

/// <summary>Store settings CRUD + data protection for credential blobs.</summary>
public class SepaConfigService
{
    internal const string ProtectorPurpose = "SepaInstantQr";

    private readonly SepaDbContextFactory _dbContextFactory;
    private readonly IDataProtector _protector;

    public SepaConfigService(SepaDbContextFactory dbContextFactory, IDataProtectionProvider dataProtectionProvider)
    {
        _dbContextFactory = dbContextFactory;
        _protector = dataProtectionProvider.CreateProtector(ProtectorPurpose);
    }

    public virtual async Task<SepaStoreSettings?> GetSettingsAsync(string storeId, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var ctx = _dbContextFactory.CreateContext();
            return await ctx.SepaStoreSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.StoreId == storeId, cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == "42P01")
        {
            // Table not created yet (first run before migrations) - behave
            // like "not configured".
            return null;
        }
    }

    public async Task<SepaStoreSettings?> GetEnabledSettingsAsync(string storeId, CancellationToken cancellationToken = default)
    {
        var settings = await GetSettingsAsync(storeId, cancellationToken);
        return settings is { Enabled: true } ? settings : null;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> StoreWriteGates = new();

    /// <summary>
    /// Serializes settings/credential writers of one store in this process.
    /// Every writer reads the settings row, changes a copy and saves it back,
    /// so two of them running at once would overwrite each other's credentials
    /// or webhook state. Dispose the returned handle to let the next writer in.
    /// A writer in another process on the same database does not pass through
    /// this gate; its save, or this one's, is refused by the version check in
    /// <see cref="StageSettingsAsync"/> instead of overwriting the other.
    /// </summary>
    public static async Task<IDisposable> EnterStoreWriteAsync(string storeId, CancellationToken cancellationToken = default)
    {
        var gate = StoreWriteGates.GetOrAdd(storeId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new StoreWriteHandle(gate);
    }

    private sealed class StoreWriteHandle(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    public async Task SaveSettingsAsync(SepaStoreSettings settings, CancellationToken cancellationToken = default)
    {
        await using var ctx = _dbContextFactory.CreateContext();
        var savedVersion = await StageSettingsAsync(ctx, settings, cancellationToken);
        await SaveStagedAsync(ctx, cancellationToken);
        settings.UpdatedAt = savedVersion ?? settings.UpdatedAt;
    }

    /// <summary>
    /// Saves the settings (with their credentials) and the webhook routing row
    /// of one backend in a single transaction, so the token a delivery is
    /// routed by and the secret it is verified with never disagree. A null
    /// <paramref name="rawToken"/> removes the routing row. The routing rows
    /// are covered by the version check on the settings row they are saved
    /// with (<see cref="StageSettingsAsync"/>).
    /// </summary>
    public Task SaveSettingsWithWebhookAsync(
        SepaStoreSettings settings,
        string backend,
        string? rawToken,
        string? externalWebhookId,
        CancellationToken cancellationToken = default)
        => SaveSettingsWithWebhooksAsync(
            settings, [new SepaWebhookRouteChange(backend, rawToken, externalWebhookId)], cancellationToken);

    /// <summary>
    /// Same as <see cref="SaveSettingsWithWebhookAsync"/> for several backends
    /// at once (the settings page can change Revolut and Wise in one save).
    /// </summary>
    public virtual async Task SaveSettingsWithWebhooksAsync(
        SepaStoreSettings settings,
        IReadOnlyCollection<SepaWebhookRouteChange> routes,
        CancellationToken cancellationToken = default)
    {
        await using var ctx = _dbContextFactory.CreateContext();
        var savedVersion = await StageSettingsAsync(ctx, settings, cancellationToken);

        foreach (var route in routes)
        {
            var normalizedBackend = route.Backend.Trim().ToLowerInvariant();
            var row = await ctx.SepaStoreWebhooks
                .FirstOrDefaultAsync(w => w.StoreId == settings.StoreId && w.Backend == normalizedBackend, cancellationToken);
            if (route.RawToken is null)
            {
                if (row is not null)
                    ctx.SepaStoreWebhooks.Remove(row);
            }
            else if (row is null)
            {
                await ctx.SepaStoreWebhooks.AddAsync(new SepaStoreWebhook
                {
                    StoreId = settings.StoreId,
                    Backend = normalizedBackend,
                    TokenHash = HashWebhookToken(route.RawToken),
                    ExternalWebhookId = route.ExternalWebhookId,
                    CreatedAt = DateTimeOffset.UtcNow,
                }, cancellationToken);
            }
            else
            {
                row.TokenHash = HashWebhookToken(route.RawToken);
                row.ExternalWebhookId = route.ExternalWebhookId;
                row.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }

        // One SaveChanges = one database transaction for all rows.
        await SaveStagedAsync(ctx, cancellationToken);
        settings.UpdatedAt = savedVersion ?? settings.UpdatedAt;
    }

    /// <summary>
    /// Saves what was staged. Two writers that both found no settings row (or
    /// no webhook route) for a store both try to insert one; the one that
    /// comes second hits the row's unique key. That is the same conflict as a
    /// refused update - another writer got there first - and is reported as
    /// one, so callers and the API answer (409) do not tell the two apart.
    /// </summary>
    private static async Task SaveStagedAsync(SepaDbContext ctx, CancellationToken cancellationToken)
    {
        try
        {
            await ctx.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException
                                           && ex.InnerException is PostgresException
                                           {
                                               SqlState: PostgresErrorCodes.UniqueViolation,
                                               ConstraintName: { } constraint,
                                           }
                                           && IsStoreRowKey(ctx, constraint))
        {
            throw new DbUpdateConcurrencyException(
                "The SEPA settings of this store were created by another writer in the meantime.", ex);
        }
    }

    /// <summary>
    /// True for the keys that allow one settings row and one webhook route per
    /// backend for a store. Other unique keys (a Fio token or a webhook token
    /// used elsewhere) mean something else and are left as they are.
    /// </summary>
    private static bool IsStoreRowKey(SepaDbContext ctx, string constraint)
    {
        var settingsKey = ctx.Model.FindEntityType(typeof(SepaStoreSettings))?.FindPrimaryKey()?.GetName();
        var routeKey = ctx.Model.FindEntityType(typeof(SepaStoreWebhook))?.GetIndexes()
            .FirstOrDefault(index => index.IsUnique
                                     && index.Properties.Select(p => p.Name)
                                         .SequenceEqual([nameof(SepaStoreWebhook.StoreId), nameof(SepaStoreWebhook.Backend)]))
            ?.GetDatabaseName();
        return string.Equals(constraint, settingsKey, StringComparison.Ordinal)
               || string.Equals(constraint, routeKey, StringComparison.Ordinal);
    }

    /// <summary>
    /// Stages the settings row for the save. An existing row is updated only
    /// as the caller read it: <see cref="SepaStoreSettings.UpdatedAt"/> is the
    /// row's version (a concurrency token), every save moves it on, and the
    /// UPDATE carries the version on <paramref name="settings"/> in its WHERE
    /// clause. When another writer - a second BTCPay process on the same
    /// database - has saved the row in between, SaveChanges throws
    /// <see cref="DbUpdateConcurrencyException"/> and nothing of this save is
    /// written, routing rows included. A new row gets a version as well, so a
    /// second first-time writer that also found no row does not save over it.
    /// Returns the version this save gives an existing row (null for a new
    /// one, which carries it already); the caller puts it on
    /// <paramref name="settings"/> once the save went through, so the same
    /// object can be saved again.
    /// </summary>
    private static async Task<DateTimeOffset?> StageSettingsAsync(
        SepaDbContext ctx, SepaStoreSettings settings, CancellationToken cancellationToken)
    {
        var existing = await ctx.SepaStoreSettings.FindAsync([settings.StoreId], cancellationToken);
        if (existing is null)
        {
            settings.CreatedAt = DateTimeOffset.UtcNow;
            settings.UpdatedAt = NextVersion(null, settings.CreatedAt);
            await ctx.SepaStoreSettings.AddAsync(settings, cancellationToken);
            return null;
        }
        else
        {
            var readVersion = settings.UpdatedAt;
            ctx.Entry(existing).Property(e => e.UpdatedAt).OriginalValue = readVersion;
            existing.Enabled = settings.Enabled;
            existing.CountryProfile = settings.CountryProfile;
            existing.Iban = settings.Iban;
            existing.Beneficiary = settings.Beneficiary;
            existing.Bic = settings.Bic;
            existing.Message = settings.Message;
            existing.ConfirmationBackend = settings.ConfirmationBackend;
            existing.SkQrVariant = settings.SkQrVariant;
            existing.CheckoutConfirmEnabled = settings.CheckoutConfirmEnabled;
            existing.FioTokenFingerprint = settings.FioTokenFingerprint;
            existing.AmountTolerance = settings.AmountTolerance;
            // NOP identity travels with the certificate - persist both on
            // upload AND on clear (null overwrites stale values).
            existing.NopVatsk = settings.NopVatsk;
            existing.NopPokladnica = settings.NopPokladnica;
            if (settings.EncryptedCredentialsJson is not null)
                existing.EncryptedCredentialsJson = settings.EncryptedCredentialsJson;
            existing.UpdatedAt = NextVersion(readVersion, DateTimeOffset.UtcNow);
            return existing.UpdatedAt;
        }
    }

    /// <summary>
    /// The version a save gives the settings row: the time of the save in the
    /// precision PostgreSQL keeps (microseconds), and always later than the
    /// version that was read, so a version never comes round again - whatever
    /// the clocks of two processes say.
    /// </summary>
    internal static DateTimeOffset NextVersion(DateTimeOffset? readVersion, DateTimeOffset now)
    {
        const long ticksPerMicrosecond = 10;
        var next = new DateTimeOffset(now.UtcTicks - now.UtcTicks % ticksPerMicrosecond, TimeSpan.Zero);
        return readVersion is { } read && next <= read ? read.AddTicks(ticksPerMicrosecond) : next;
    }

    /// <summary>Encrypts a credentials JSON blob at rest (never logged).</summary>
    public string ProtectCredentials(string plaintextJson)
        => _protector.Protect(plaintextJson);

    public string? UnprotectCredentials(string? encrypted)
    {
        if (string.IsNullOrEmpty(encrypted))
            return null;

        try
        {
            return _protector.Unprotect(encrypted);
        }
        catch (Exception)
        {
            // Key ring changed - treat as unset so the merchant re-enters
            // credentials instead of the plugin failing hard.
            return null;
        }
    }

    /// <summary>
    /// Validates and stores the Fio token: trimmed, exactly 64 characters
    /// (Fio API Bankovnictví v1.9), and not already used by another store -
    /// the bank keeps the download cursor per token, so a shared token
    /// would make stores steal each other's movements. Returns null on
    /// success, otherwise a human-readable error. The unique index on the
    /// fingerprint is the transaction-safe backstop for concurrent saves.
    /// </summary>
    public async Task<string?> TrySetFioTokenAsync(
        SepaStoreSettings settings, string rawToken, CancellationToken cancellationToken = default)
    {
        var token = rawToken.Trim();
        if (token.Length != 64)
            return "The Fio API token must be exactly 64 characters.";

        var fingerprint = Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

        await using var ctx = _dbContextFactory.CreateContext();
        var ownedElsewhere = await ctx.SepaStoreSettings
            .AsNoTracking()
            .AnyAsync(s => s.FioTokenFingerprint == fingerprint && s.StoreId != settings.StoreId, cancellationToken);
        if (ownedElsewhere)
            return "This Fio token is already used by another store - generate a separate token per store (the bank keeps the download cursor per token).";

        ApplyCredentials(settings, GetCredentials(settings) with { FioToken = token });
        settings.FioTokenFingerprint = fingerprint;
        return null;
    }

    public void ClearFioToken(SepaStoreSettings settings)
    {
        ApplyCredentials(settings, GetCredentials(settings) with { FioToken = null });
        settings.FioTokenFingerprint = null;
    }

    /// <summary>Decrypted backend credentials of a store (empty record when unset).</summary>
    public SepaBackendCredentials GetCredentials(SepaStoreSettings settings)
        => SepaBackendCredentials.FromJson(UnprotectCredentials(settings.EncryptedCredentialsJson));

    /// <summary>Encrypts and stores the credentials blob on the settings entity (caller saves).</summary>
    public void ApplyCredentials(SepaStoreSettings settings, SepaBackendCredentials credentials)
        => settings.EncryptedCredentialsJson = ProtectCredentials(credentials.ToJson());

    /// <summary>Generates a 256-bit cryptographically random URL-safe webhook token.</summary>
    public static string GenerateWebhookToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    public static string HashWebhookToken(string rawToken)
        => Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(rawToken)));

    public async Task<string?> FindWebhookOwnerAsync(
        string backend, string rawToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(backend) || string.IsNullOrWhiteSpace(rawToken))
            return null;

        var normalizedBackend = backend.Trim().ToLowerInvariant();
        var tokenHash = HashWebhookToken(rawToken);
        try
        {
            await using var ctx = _dbContextFactory.CreateContext();
            return await ctx.SepaStoreWebhooks
                .AsNoTracking()
                .Where(w => w.Backend == normalizedBackend && w.TokenHash == tokenHash)
                .Select(w => w.StoreId)
                .FirstOrDefaultAsync(cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == "42P01")
        {
            return null;
        }
    }

    public async Task UpsertWebhookAsync(
        string storeId,
        string backend,
        string rawToken,
        string? externalWebhookId,
        CancellationToken cancellationToken = default)
    {
        var normalizedBackend = backend.Trim().ToLowerInvariant();
        var tokenHash = HashWebhookToken(rawToken);

        await using var ctx = _dbContextFactory.CreateContext();
        var existing = await ctx.SepaStoreWebhooks
            .FirstOrDefaultAsync(w => w.StoreId == storeId && w.Backend == normalizedBackend, cancellationToken);
        if (existing is null)
        {
            await ctx.SepaStoreWebhooks.AddAsync(new SepaStoreWebhook
            {
                StoreId = storeId,
                Backend = normalizedBackend,
                TokenHash = tokenHash,
                ExternalWebhookId = externalWebhookId,
                CreatedAt = DateTimeOffset.UtcNow,
            }, cancellationToken);
        }
        else
        {
            existing.TokenHash = tokenHash;
            existing.ExternalWebhookId = externalWebhookId;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await ctx.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteWebhookAsync(
        string storeId, string backend, CancellationToken cancellationToken = default)
    {
        var normalizedBackend = backend.Trim().ToLowerInvariant();
        try
        {
            await using var ctx = _dbContextFactory.CreateContext();
            var existing = await ctx.SepaStoreWebhooks
                .FirstOrDefaultAsync(w => w.StoreId == storeId && w.Backend == normalizedBackend, cancellationToken);
            if (existing is not null)
            {
                ctx.SepaStoreWebhooks.Remove(existing);
                await ctx.SaveChangesAsync(cancellationToken);
            }
        }
        catch (PostgresException ex) when (ex.SqlState == "42P01")
        {
            // Table not created yet - nothing to delete.
        }
    }
}

/// <summary>
/// A webhook routing row to write together with the settings: the token a
/// delivery is routed by, or a null token to remove the backend's row.
/// </summary>
public sealed record SepaWebhookRouteChange(string Backend, string? RawToken, string? ExternalWebhookId);
