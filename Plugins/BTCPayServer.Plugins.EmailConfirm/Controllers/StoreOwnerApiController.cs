#nullable enable
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Plugins.EmailConfirm.Services;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.EmailConfirm.Controllers;

/// <summary>
/// Admin Greenfield endpoint that makes an existing user an Owner of a store.
///
/// Since BTCPay 2.5.1 core limits <c>POST /api/v1/stores/{storeId}/users</c> to two
/// calls per minute and IP address, server administrators included. Software that
/// creates stores for its users from one server hits that limit with the second
/// store in a row. The limit protects against mass invitations, which this endpoint
/// cannot send: it takes only a user who already exists and creates no account.
///
/// Idempotent: a user who already is an Owner returns 200 with <c>changed: false</c>.
/// A user with another role is reported as 409 and keeps that role.
/// </summary>
[ApiController]
[Authorize(Policy = Policies.CanModifyServerSettings, AuthenticationSchemes = AuthenticationSchemes.Greenfield)]
public class StoreOwnerApiController(UserManager<ApplicationUser> userManager, IStoreOwnership stores) : ControllerBase
{
    [HttpPut("~/api/v1/plugins/email-confirm/stores/{storeId}/owners/{idOrEmail}")]
    public async Task<IActionResult> AddOwner(string storeId, string idOrEmail)
    {
        // The error codes matter to callers: a 404 without one means this endpoint does not exist.
        if (!await stores.StoreExists(storeId))
            return this.CreateAPIError(404, "store-not-found", "The store was not found");
        var user = await userManager.FindByIdOrEmail(idOrEmail);
        if (user is null)
            return this.CreateAPIError(404, "user-not-found", "The user was not found");

        if (await stores.GetRole(storeId, user.Id) is { } role)
            return ExistingMember(user.Id, role);
        if (await stores.AddOwner(storeId, user.Id))
            return Ok(new StoreOwnerResult { UserId = user.Id, Changed = true });

        // Another request added the user between the check and the insert.
        return await stores.GetRole(storeId, user.Id) is { } addedRole
            ? ExistingMember(user.Id, addedRole)
            : this.CreateAPIError(500, "store-owner-failed", "Could not add the user to the store.");
    }

    private IActionResult ExistingMember(string userId, string role)
        => role == StoreRoleId.Owner.Id
            ? Ok(new StoreOwnerResult { UserId = userId, Changed = false })
            : this.CreateAPIError(409, "already-store-user", "The user is already in the store with another role");
}

public class StoreOwnerResult
{
    public required string UserId { get; set; }
    public bool Changed { get; set; }
}
