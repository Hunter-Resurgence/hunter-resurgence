namespace Resurgence.Services.Mocks;

/// <summary>The setting is kept in memory. Mock "events:running" has a Halloween 2026 event on the game's reserves 0, 1, 2, 8 and 9, "event:qualified" the same event with a player who has reached the 30 hogs,
/// "events:locked" is "events:running" with an event that has no opt-out: the box shows ticked and cannot be changed,
/// "events:evening" a Christmas event on the game's reserve 5 with the start hours 18:00 to 00:00 (no panel).</summary>
public sealed class MockSeasonalEventsService(string? mock = null) : ISeasonalEventsService
{
    static readonly string[] Lanterns = ["turquoise", "hematite", "bronze", "silver", "gold"];
    static readonly int[] Ems = [150, 300, 350, 400, 500];

    bool play = true;

    bool Running => mock is "events:running" or "event:qualified" or "events:locked";

    bool Locked => mock == "events:locked";

    public Task<SeasonalEvents> GetAsync() => Task.FromResult(Running ? new SeasonalEvents(play || Locked, "halloween_2026", [0, 1, 2, 8, 9], Locked: Locked)
        : mock == "events:evening" ? new SeasonalEvents(play, "christmas", [5], [18, 19, 20, 21, 22, 23, 0]) : new SeasonalEvents(play, null, []));

    /// <summary>Made-up numbers; the panel shows only for the mocks that run the event. The community has 1,240 hogs of the tiers 500 to 2,500, the player 18 of 30 (34 for "event:qualified").</summary>
    public Task<EventPanelData?> PanelAsync(bool fresh = false)
    {
        if (!Running || !(play || Locked)) return Task.FromResult<EventPanelData?>(null);
        var (own, rank, state) = mock == "event:qualified" ? (34, 5, "active") : (18, 9, "available");
        string[] hunters = ["Nightfall", "OldTom", "PumpkinKing", "HogWhisperer", "Ironside", "SilverBullet", "Lantern99", "BigFoot", "RidgeRunner", "Moonshot", "Crowfeather", "Hollow"];
        var rows = hunters.Select((h, i) => new CampaignRow(i + 1, i == rank - 1 ? "MockHunter" : h, i % 3 == 0 ? null : $"avatar-{i + 1}", i < rank - 1 ? 200 - i * 10 : own - (i - rank + 1))).ToArray();
        var tiers = Lanterns.Select((l, i) => new CampaignTier(i + 1, 500 * (i + 1), Ems[i], $"trophy-halloween-2026-campaign-{l}", 1240 >= 500 * (i + 1))).ToArray();
        MissionReward[] rewards =
        [
            new("gm", 15000, null, "15000 gm$", null), new("em", 450, null, "450 em$", null),
            new("item", null, 122, "6× First Aid Kit", "item-122"), new("item", null, 75, "3× Camping Supplies", "item-75"),
            new("item", null, 161, "Scent Eliminator Mini", "item-161"), new("item", null, 0, "Wind Indicator", "item-0"), new("item", null, 366, "2× Face Paint", "item-366"),
            new("trophy", null, null, "Halloween 2026 Mission", "trophy-halloween-2026-mission"),
        ];
        var now = DateTimeOffset.UtcNow;
        var objectives = Enumerable.Range(1, 30).Select(n => new MissionObjective("Harvest a Halloween Feral Hog.", n <= own)).ToArray();
        return Task.FromResult<EventPanelData?>(new("Halloween 2026", new(2026, 11, 12, 0, 0, 0, TimeSpan.Zero), new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero),
            [new(new(1201, "Progressive Pursuits", state, "Complete the objectives in any order; earlier ones are easier, and they gradually get harder. Finish them all to gain the trophy.", objectives, "", "", "", ""), objectives.Count(o => o.Done), rewards)],
            [new(962, "Silver 12 GA Slug")],
            new(30, own, own >= 30, 1240, tiers, new(rank, rows), new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero)),
            "event-halloween_2026-banner", "event-halloween_2026-background",
            [
                new(1000001, "Top Reindeer", true, now.AddDays(-2), now.AddDays(19), new(4, "812.3400"), [new(1, "Nightfall", "avatar-2", "889.2000"), new(2, "OldTom", "avatar-3", "871.9000"), new(3, "Ironside", "avatar-5", "840.1000")]),
                new(1000002, "Moose of the Week 2", true, now.AddDays(-2), now.AddDays(5), null, [new(1, "BigFoot", "avatar-4", "655.10 kg"), new(2, "RidgeRunner", "avatar-6", "640.80 kg"), new(3, "Hollow", "avatar-8", "611.00 kg")]),
                new(1000004, "Yule Cat", false, now.AddDays(5), now.AddDays(12), null, []),
            ]));
    }

    public Task<Result> SetAsync(bool value)
    {
        play = value;
        return Task.FromResult(Result.Success);
    }
}
