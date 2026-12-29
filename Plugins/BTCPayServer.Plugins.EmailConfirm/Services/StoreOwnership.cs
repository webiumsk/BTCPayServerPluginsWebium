#nullable enable
using System.Threading.Tasks;
using BTCPayServer.Services.Stores;

namespace BTCPayServer.Plugins.EmailConfirm.Services;

/// <summary>The few store membership calls the endpoint needs, separated so it can be tested without a host.</summary>
public interface IStoreOwnership
{
    Task<bool> StoreExists(string storeId);

    /// <summary>The id of the user's role in the store, or null when the user is not a member.</summary>
    Task<string?> GetRole(string storeId, string userId);

    /// <summary>Adds the user as Owner. False when a membership already exists.</summary>
    Task<bool> AddOwner(string storeId, string userId);
}

public class StoreOwnership(StoreRepository storeRepository) : IStoreOwnership
{
    public async Task<bool> StoreExists(string storeId)
        => await storeRepository.FindStore(storeId) is not null;

    public async Task<string?> GetRole(string storeId, string userId)
        => (await storeRepository.GetStoreUser(storeId, userId))?.StoreRoleId;

    public Task<bool> AddOwner(string storeId, string userId)
        => storeRepository.AddStoreUser(storeId, userId, StoreRoleId.Owner);
}
