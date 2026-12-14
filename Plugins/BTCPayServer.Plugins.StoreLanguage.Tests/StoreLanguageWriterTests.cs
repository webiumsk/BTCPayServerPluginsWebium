using BTCPayServer.Abstractions.Models;
using BTCPayServer.Data;
using BTCPayServer.Logging;
using BTCPayServer.Plugins.StoreLanguage.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace BTCPayServer.Plugins.StoreLanguage.Tests;

/// <summary>
/// The conditional write against a real PostgreSQL, because the condition is
/// the database's JSONB comparison. Each test gets its own disposable database
/// on the server STORE_LANGUAGE_TEST_CONNECTION points at.
/// </summary>
public class StoreLanguageWriterTests
{
    const string StoreId = "synthetic-store";

    /// <summary>A writer that lets another write land between its read and its write.</summary>
    sealed class InterleavedWriter(ApplicationDbContextFactory factory, Func<int, Task> between)
        : StoreLanguageWriter(factory, new EventAggregator(new Logs()))
    {
        public int Attempts { get; private set; }

        protected override Task BeforeWrite() => between(++Attempts);
    }

    static async Task WithDatabase(Func<ApplicationDbContextFactory, Task> test)
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("STORE_LANGUAGE_TEST_CONNECTION")
            ?? throw new InvalidOperationException("Set STORE_LANGUAGE_TEST_CONNECTION to a disposable PostgreSQL server."));
        var database = "store_language_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection.ConnectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin))
            await create.ExecuteNonQueryAsync();
        try
        {
            connection.Database = database;
            var factory = new ApplicationDbContextFactory(
                Options.Create(new DatabaseOptions { ConnectionString = connection.ConnectionString }), NullLoggerFactory.Instance);
            await using (var ctx = factory.CreateContext())
                await ctx.Database.EnsureCreatedAsync();
            await test(factory);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var drop = new NpgsqlCommand($"DROP DATABASE \"{database}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    static async Task AddStore(ApplicationDbContextFactory factory, Action<StoreBlob>? configure = null)
    {
        var store = new StoreData { Id = StoreId, StoreName = "Synthetic store" };
        if (configure is not null)
        {
            var blob = store.GetStoreBlob();
            configure(blob);
            store.SetStoreBlob(blob);
        }
        await using var ctx = factory.CreateContext();
        ctx.Stores.Add(store);
        await ctx.SaveChangesAsync();
    }

    static async Task<StoreData?> ReadStore(ApplicationDbContextFactory factory)
    {
        await using var ctx = factory.CreateContext();
        return await ctx.Stores.AsNoTracking().FirstOrDefaultAsync(s => s.Id == StoreId);
    }

    /// <summary>What the host's settings page does: load the store, change a setting, write the blob back.</summary>
    static async Task SaveAnotherSetting(ApplicationDbContextFactory factory, Action<StoreBlob> change)
    {
        await using var ctx = factory.CreateContext();
        var store = await ctx.Stores.FirstAsync(s => s.Id == StoreId);
        var blob = store.GetStoreBlob();
        change(blob);
        store.SetStoreBlob(blob);
        await ctx.SaveChangesAsync();
    }

    static InterleavedWriter Writer(ApplicationDbContextFactory factory, Func<int, Task>? between = null)
        => new(factory, between ?? (_ => Task.CompletedTask));

    [Fact]
    public Task Saves_the_language_and_keeps_the_other_settings() => WithDatabase(async factory =>
    {
        await AddStore(factory, blob => blob.HtmlTitle = "Synthetic title");
        var writer = Writer(factory);

        Assert.True(await writer.Save(StoreId, "Slovak"));

        var blob = (await ReadStore(factory))!.GetStoreBlob();
        Assert.Equal("Slovak", blob.StorefrontLanguage);
        Assert.Equal("Synthetic title", blob.HtmlTitle);
        Assert.Equal(1, writer.Attempts);
    });

    [Fact]
    public Task Saves_into_a_store_that_has_no_settings_yet_and_clears_again() => WithDatabase(async factory =>
    {
        await AddStore(factory);
        Assert.Null((await ReadStore(factory))!.StoreBlob);

        Assert.True(await Writer(factory).Save(StoreId, "Slovak"));
        Assert.Equal("Slovak", (await ReadStore(factory))!.GetStoreBlob().StorefrontLanguage);

        Assert.True(await Writer(factory).Save(StoreId, null));
        Assert.Null((await ReadStore(factory))!.GetStoreBlob().StorefrontLanguage);
    });

    [Fact]
    public Task Does_not_write_when_the_language_is_already_the_one_asked_for() => WithDatabase(async factory =>
    {
        await AddStore(factory, blob => blob.StorefrontLanguage = "Slovak");
        var writer = Writer(factory);

        Assert.True(await writer.Save(StoreId, "Slovak"));

        Assert.Equal(0, writer.Attempts);
    });

    [Fact]
    public Task A_setting_saved_between_read_and_write_is_not_rolled_back() => WithDatabase(async factory =>
    {
        await AddStore(factory, blob => blob.HtmlTitle = "Before");
        // The first attempt read "Before"; the settings page then saves "After".
        var writer = Writer(factory, attempt => attempt == 1
            ? SaveAnotherSetting(factory, blob => blob.HtmlTitle = "After")
            : Task.CompletedTask);

        Assert.True(await writer.Save(StoreId, "Slovak"));

        var blob = (await ReadStore(factory))!.GetStoreBlob();
        Assert.Equal("After", blob.HtmlTitle);
        Assert.Equal("Slovak", blob.StorefrontLanguage);
        Assert.Equal(2, writer.Attempts);
    });

    [Fact]
    public Task A_store_deleted_between_read_and_write_is_reported_as_missing() => WithDatabase(async factory =>
    {
        await AddStore(factory);
        var writer = Writer(factory, async _ =>
        {
            await using var ctx = factory.CreateContext();
            await ctx.Stores.Where(s => s.Id == StoreId).ExecuteDeleteAsync();
        });

        Assert.False(await writer.Save(StoreId, "Slovak"));
        Assert.Null(await ReadStore(factory));
    });

    [Fact]
    public Task An_unknown_store_is_reported_as_missing() => WithDatabase(async factory =>
    {
        Assert.False(await Writer(factory).Save(StoreId, "Slovak"));
    });

    [Fact]
    public Task Gives_up_loudly_when_the_settings_change_under_every_attempt() => WithDatabase(async factory =>
    {
        await AddStore(factory);
        var writer = Writer(factory, attempt => SaveAnotherSetting(factory, blob => blob.HtmlTitle = $"Change {attempt}"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.Save(StoreId, "Slovak"));

        var blob = (await ReadStore(factory))!.GetStoreBlob();
        Assert.Equal(StoreLanguageWriter.MaxAttempts, writer.Attempts);
        Assert.Equal($"Change {StoreLanguageWriter.MaxAttempts}", blob.HtmlTitle);
        Assert.Null(blob.StorefrontLanguage);
    });
}
