namespace Resurgence.Services.Mocks;

/// <summary>Fictional items, among them one with the id 0, one that is counted and one that can be sold back (a sale removes it). <paramref name="mock"/> "inventory:hunting": a hunt is open, so nothing can be sold and the page says so.</summary>
public sealed class MockInventoryService(string? mock = null) : IInventoryService
{
    readonly List<InventoryItem> items =
    [
        new(0, "Test Rifle", "Blue", "0", "Rifles", null, true, Guid: 1),
        new(2, "Test Refill", "", "26", "Consumables", 3, false, Guid: 2),
        new(905, "Test Used-up Kit", "", "26", "Consumables", 0, false, Guid: 5),  // 0 left: the page leaves it out
        new(3, "Test Scope", "", "5", "Rifle Sights", null, false, Guid: 3, Sell: new("gm", 40)),
        new(4, "Test Jacket", "", "117", "Long Night", null, false, Guid: 4),
        new(77, "Test Species License", "7 days", "", "", null, false, Expires: 0),  // what the server lists for every player with all_licenses: the page leaves it out
        new(78, "Test Species License", "28 days", "", "", null, false, Expires: 0),
    ];

    public bool Hunting => mock == "inventory:hunting";

    public Task<IReadOnlyList<InventoryItem>> ItemsAsync() => Task.FromResult<IReadOnlyList<InventoryItem>>([.. items.Select(i => Hunting ? i with { Sell = null } : i)]);

    public Task<Result> SellAsync(long guid, long refund) =>
        Task.FromResult(items.RemoveAll(i => i.Guid == guid && i.Sell is not null) > 0 ? Result.Success : Result.Fail("Inv.SellFailed"));
}
