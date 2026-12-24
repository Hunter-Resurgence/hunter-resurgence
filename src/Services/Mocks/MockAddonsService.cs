namespace Resurgence.Services.Mocks;

/// <summary>Offers both add-ons, on at first; the switches are kept in memory.</summary>
public sealed class MockAddonsService : IAddonsService
{
    readonly Addon[] addons = [new("wolverine", true), new("mandarin_duck", true)];

    public Task<IReadOnlyList<Addon>?> GetAsync() => Task.FromResult<IReadOnlyList<Addon>?>([.. addons]);

    public Task<bool> SetAsync(string id, bool on)
    {
        var i = Array.FindIndex(addons, a => a.Id == id);
        if (i >= 0) addons[i] = addons[i] with { On = on };
        return Task.FromResult(i >= 0);
    }
}
