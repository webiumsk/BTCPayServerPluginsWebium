#nullable enable
using System.Reflection;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Plugins.EmailConfirm.Controllers;
using BTCPayServer.Plugins.EmailConfirm.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace BTCPayServer.Plugins.EmailConfirm.Tests;

public class StoreOwnerApiControllerTests
{
    private sealed class FakeStores : IStoreOwnership
    {
        public Dictionary<string, string> Roles { get; } = new();
        public int AddCalls { get; private set; }

        /// <summary>The role another request gives the user just before our insert, which then fails.</summary>
        public string? RoleAddedConcurrently { get; init; }
        public bool RejectInsert { get; init; }

        public Task<bool> StoreExists(string storeId) => Task.FromResult(storeId == "s1");

        public Task<string?> GetRole(string storeId, string userId) => Task.FromResult(Roles.GetValueOrDefault(userId));

        public Task<bool> AddOwner(string storeId, string userId)
        {
            AddCalls++;
            if (RoleAddedConcurrently is not null)
                Roles[userId] = RoleAddedConcurrently;
            else if (!RejectInsert)
                Roles[userId] = "Owner";
            return Task.FromResult(RoleAddedConcurrently is null && !RejectInsert);
        }
    }

    private static StoreOwnerApiController CreateController(FakeStores stores)
    {
        var users = new FakeUserStore([new ApplicationUser { Id = "u1", Email = "a@b.c", NormalizedEmail = "A@B.C" }]);
        return new StoreOwnerApiController(new UserManager<ApplicationUser>(
            users, null!, null!, null!, null!, null!, null!, null!, new NullLogger()), stores);
    }

    private static void AssertError(int status, string code, IActionResult result)
    {
        var error = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(code, Assert.IsType<BTCPayServer.Client.Models.GreenfieldAPIError>(error.Value).Code);
    }

    private static StoreOwnerResult AssertOk(IActionResult result)
        => Assert.IsType<StoreOwnerResult>(Assert.IsType<OkObjectResult>(result).Value);

    [Theory]
    [InlineData("u1")]
    [InlineData("a@b.c")]
    public async Task AddsAnExistingUserAsOwner(string selector)
    {
        var stores = new FakeStores();

        var result = AssertOk(await CreateController(stores).AddOwner("s1", selector));

        Assert.True(result.Changed);
        Assert.Equal("u1", result.UserId);
        Assert.Equal("Owner", stores.Roles["u1"]);
    }

    [Fact]
    public async Task IsIdempotentForAnOwner()
    {
        var stores = new FakeStores { Roles = { ["u1"] = "Owner" } };

        Assert.False(AssertOk(await CreateController(stores).AddOwner("s1", "u1")).Changed);
        Assert.Equal(0, stores.AddCalls);
    }

    [Fact]
    public async Task KeepsAnotherRoleOfAnExistingMember()
    {
        var stores = new FakeStores { Roles = { ["u1"] = "Guest" } };

        AssertError(409, "already-store-user", await CreateController(stores).AddOwner("s1", "u1"));
        Assert.Equal("Guest", stores.Roles["u1"]);
        Assert.Equal(0, stores.AddCalls);
    }

    [Fact]
    public async Task TreatsAnOwnerAddedByAConcurrentRequestAsDone()
        => Assert.False(AssertOk(await CreateController(new FakeStores { RoleAddedConcurrently = "Owner" }).AddOwner("s1", "u1")).Changed);

    [Fact]
    public async Task ReportsAnotherRoleAddedByAConcurrentRequest()
        => AssertError(409, "already-store-user",
            await CreateController(new FakeStores { RoleAddedConcurrently = "Guest" }).AddOwner("s1", "u1"));

    [Fact]
    public async Task ReportsAFailedInsert()
        => AssertError(500, "store-owner-failed", await CreateController(new FakeStores { RejectInsert = true }).AddOwner("s1", "u1"));

    [Fact]
    public async Task ReportsUnknownStoreAndUserWithACode()
    {
        var stores = new FakeStores();

        AssertError(404, "store-not-found", await CreateController(stores).AddOwner("missing", "u1"));
        AssertError(404, "user-not-found", await CreateController(stores).AddOwner("s1", "missing"));
        Assert.Equal(0, stores.AddCalls);
    }

    [Fact]
    public void RequiresTheServerSettingsPermission()
        => Assert.Equal(Policies.CanModifyServerSettings,
            typeof(StoreOwnerApiController).GetCustomAttribute<AuthorizeAttribute>()?.Policy);
}
