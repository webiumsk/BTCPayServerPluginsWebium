#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Events;
using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.StoreLanguage.Services;

/// <summary>
/// Saves the storefront language into a store's settings blob.
///
/// The blob holds every other store setting too, and the host writes it as a
/// whole, so a plain read-modify-write here could roll back a setting someone
/// saved in between. The write is therefore conditional: it only goes through
/// when the blob is still the one that was read, and otherwise the current blob
/// is read again and only the language is applied to it. The condition is
/// checked by the database, so it also holds against the host's own settings
/// page and against other server instances.
/// </summary>
public class StoreLanguageWriter(ApplicationDbContextFactory contextFactory, EventAggregator eventAggregator)
{
    /// <summary>Every lost round means another write landed in the few milliseconds between read and write.</summary>
    public const int MaxAttempts = 5;

    /// <returns>False when the store does not exist.</returns>
    /// <exception cref="InvalidOperationException">The settings kept changing under every attempt.</exception>
    public async Task<bool> Save(string storeId, string? language)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            await using var ctx = contextFactory.CreateContext();
            var store = await ctx.Stores.AsNoTracking().FirstOrDefaultAsync(s => s.Id == storeId);
            if (store is null)
                return false;

            var readBlob = store.StoreBlob;
            var blob = store.GetStoreBlob();
            blob.StorefrontLanguage = language;
            if (!store.SetStoreBlob(blob))
                return true;
            var newBlob = store.StoreBlob;

            await BeforeWrite();

            // One statement: the row is only written while its blob still equals
            // the one read above (JSONB equality, so formatting does not matter).
            var written = await ctx.Stores
                .Where(s => s.Id == storeId && s.StoreBlob == readBlob)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.StoreBlob, newBlob));
            if (written == 1)
            {
                eventAggregator.Publish(new StoreEvent.Updated(store));
                return true;
            }
        }

        throw new InvalidOperationException($"The settings of store {storeId} kept changing; the storefront language was not saved.");
    }

    /// <summary>Runs between the read and the conditional write. Tests override it to interleave another writer.</summary>
    protected virtual Task BeforeWrite() => Task.CompletedTask;
}
