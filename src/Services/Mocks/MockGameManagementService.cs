namespace Resurgence.Services.Mocks;

/// <summary>Fictional lodges (one locked) and feeders (one active and half full, one empty, one inactive while it warms up, one in penalty); a refill fills the feeder and uses a pack or pays, and buys whole stacks of the bait it lacks when asked.</summary>
public sealed class MockGameManagementService : IGameManagementService
{
    readonly List<LodgeRow> lodges = [new("1", "Test Lodge", false, "Hunting Cabin"), new("2", "Test Hideaway", true, "Mountain Lodge")];
    List<FeederRow> feeders = [new("a1", 101, "Test Feeder", 1, "Test Reserve", -13250, 6700, 25, 50, "active", DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds(), null, 30, "Test Bait", 50, new(30, 510)),
                               new("a2", 102, "Test Corn Feeder", 3, "Test Plains", -8700, 3800, 0, 50, "inactive", null, null, 0, "Test Bait", 50, new(30, 510)),
                               new("a3", 101, "Test Feeder", 1, "Test Reserve", -15480, 4600, 25, 50, "inactive", DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds(), DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeSeconds(), 0, "Test Bait", 50, new(30, 510)),
                               new("a4", 102, "Test Corn Feeder", 3, "Test Plains", -8490, 4630, 40, 50, "penalty", DateTimeOffset.UtcNow.AddDays(3).ToUnixTimeSeconds(), null, 0, "Test Bait", 50, new(30, 510), DateTimeOffset.UtcNow.AddMinutes(20).ToUnixTimeSeconds())];
    int packs = 1;

    public Task<IReadOnlyList<LodgeRow>> LodgesAsync() => Task.FromResult<IReadOnlyList<LodgeRow>>([.. lodges]);

    public Task<Result> SaveLodgeAsync(LodgeRow lodge, string name, bool locked)
    {
        var i = lodges.FindIndex(l => l.Id == lodge.Id);
        if (i < 0) return Task.FromResult(Result.Fail("GM.SaveFailed"));
        lodges[i] = lodges[i] with { Name = name, Locked = locked };
        return Task.FromResult(Result.Success);
    }

    public Task<FeederList> FeedersAsync() => Task.FromResult(new FeederList([.. feeders], packs, new(5, 500)));

    public Task<Result<RefillReply>> RefillAsync(string id, string currency, int maxAmount, int? baitCost = null, int? price = null)
    {
        var i = feeders.FindIndex(f => f.Id == id);
        if (i < 0 || feeders[i].BaitOwned == 0 && baitCost is null || feeders[i].BaitAmount >= maxAmount || currency == "pack" && packs == 0) return Task.FromResult(Result<RefillReply>.Fail("GM.RefillFailed"));
        var f = feeders[i];
        var stacks = baitCost is not null ? Math.Max(0, maxAmount - f.BaitAmount - f.BaitOwned + f.BaitUnits - 1) / f.BaitUnits : 0;  // whole stacks of the bait that is missing
        var added = Math.Min(f.BaitOwned + stacks * f.BaitUnits, maxAmount - f.BaitAmount);
        if (currency == "pack") packs--;
        feeders[i] = f with { BaitAmount = f.BaitAmount + added, BaitOwned = f.BaitOwned + stacks * f.BaitUnits - added, Status = f.Status == "penalty" ? "penalty" : "active", ActiveAt = null, EmptyAt = DateTimeOffset.UtcNow.AddSeconds(8640L * (f.BaitAmount + added)).ToUnixTimeSeconds() };
        return Task.FromResult(Result<RefillReply>.Success(new(true, currency == "pack" ? 0 : currency == "em" ? 5 : 500, stacks * (currency == "em" ? f.BaitPrice.Em : f.BaitPrice.Gm), feeders[i].BaitAmount, feeders[i].EmptyAt)));
    }
}
