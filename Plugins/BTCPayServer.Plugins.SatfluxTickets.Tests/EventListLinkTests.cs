using BTCPayServer;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Data;
using BTCPayServer.Plugins.SatfluxTickets.Controllers;
using BTCPayServer.Plugins.SatfluxTickets.Data;
using BTCPayServer.Plugins.SatfluxTickets.Models.Api;
using BTCPayServer.Plugins.SatfluxTickets.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using EntityState = BTCPayServer.Plugins.SatfluxTickets.Data.EntityState;

namespace BTCPayServer.Plugins.SatfluxTickets.Tests;

[Collection("Tickets disposable PostgreSQL")]
public class EventListLinkTests
{
    // The request's IUrlHelper reuses one StringBuilder. Events with a logo resume on pool threads,
    // so mapping them together let two threads build a link at once and the host disabled the plugin.
    [OrderDatabaseFact]
    public async Task Event_list_maps_one_event_at_a_time_because_the_url_helper_is_not_thread_safe()
    {
        var (factory, storeId, ids) = await Seed(12);
        var files = new SlowFiles();
        var controller = new GreenfieldSatfluxTicketsEventsController(null!, files, null!, factory, null!);
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("btcpay.example.test");
        context.SetStoreData(new StoreData { Id = storeId });
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        controller.Url = new EventUrls(controller.ControllerContext);

        var result = Assert.IsType<OkObjectResult>(await controller.GetEvents(storeId));

        var events = Assert.IsAssignableFrom<IEnumerable<EventData>>(result.Value).ToList();
        Assert.Equal(1, files.MostAtOnce);
        Assert.Equal(ids.Order(), events.Select(e => e.Id).Order());
        Assert.All(events, e =>
        {
            Assert.Equal($"https://btcpay.example.test/{storeId}/{e.Id}", e.PurchaseLink);
            Assert.Equal($"https://cdn.example.test/logo-{e.Id}", e.EventLogoUrl);
        });
    }

    private static async Task<(SimpleTicketSalesDbContextFactory Factory, string StoreId, string[] Ids)> Seed(int count)
    {
        var connection = Environment.GetEnvironmentVariable("TICKETS_ORDER_TEST_CONNECTION");
        Assert.False(string.IsNullOrWhiteSpace(connection));
        var parsed = new NpgsqlConnectionStringBuilder(connection);
        Assert.Contains(parsed.Host, new[] { "localhost", "127.0.0.1", "::1" });
        Assert.StartsWith("satflux_tickets_ordering_", parsed.Database);
        var factory = new SimpleTicketSalesDbContextFactory(Options.Create(new DatabaseOptions { ConnectionString = connection! }));
        await using var ctx = factory.CreateContext();
        await ctx.Database.MigrateAsync();
        var storeId = "list-store-" + Guid.NewGuid().ToString("N");
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid().ToString()).ToArray();
        ctx.Events.AddRange(ids.Select(id => new Event
        {
            Id = id, StoreId = storeId, Title = "Synthetic listed event", Currency = "EUR", EventLogo = "logo-" + id,
            EventState = EntityState.Active, StartDate = DateTime.UtcNow.AddDays(30), CreatedAt = DateTimeOffset.UtcNow
        }));
        await ctx.SaveChangesAsync();
        return (factory, storeId, ids);
    }

    private sealed class SlowFiles : IFileService
    {
        private readonly object _gate = new();
        private int _running;
        public int MostAtOnce { get; private set; }

        public async Task<string?> GetFileUrl(Uri baseUri, string fileId)
        {
            lock (_gate)
                MostAtOnce = Math.Max(MostAtOnce, ++_running);
            await Task.Delay(5);
            lock (_gate)
                _running--;
            return "https://cdn.example.test/" + fileId;
        }
        public Task<bool> IsAvailable() => Task.FromResult(true);
        public Task<IStoredFile> AddFile(IFormFile file, string userId) => throw new NotSupportedException();
        public Task RemoveFile(string fileId, string userId) => throw new NotSupportedException();
        public Task<UploadImageResultModel> UploadImage(IFormFile file, string userId, long maxFileSizeInBytes = 1_000_000) => throw new NotSupportedException();
    }

    private sealed class EventUrls(ActionContext context) : IUrlHelper
    {
        public ActionContext ActionContext => context;
        public string? Action(UrlActionContext action)
        {
            var values = new RouteValueDictionary(action.Values);
            return $"{action.Protocol}://{context.HttpContext.Request.Host}/{values["storeId"]}/{values["eventId"]}";
        }
        public string? Content(string? contentPath) => throw new NotSupportedException();
        public bool IsLocalUrl(string? url) => throw new NotSupportedException();
        public string? Link(string? routeName, object? values) => throw new NotSupportedException();
        public string? RouteUrl(UrlRouteContext routeContext) => throw new NotSupportedException();
    }
}
