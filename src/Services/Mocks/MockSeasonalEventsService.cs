namespace Resurgence.Services.Mocks;

/// <summary>The setting is kept in memory. Mock "events:running" has a Halloween 2026 event on the game's reserves 0, 1, 2, 8 and 9, "event:qualified" the same event with a player who has reached the 30 hogs,
/// "events:locked" is "events:running" with an event that has no opt-out: the box shows ticked and cannot be changed,
/// "events:evening" a Christmas event on the game's reserve 5 with the start hours 18:00 to 00:00 (no panel),
/// "events:christmas" a Christmas event on that reserve with the reindeer campaign (10 to qualify, levels 100 to 1,000, the community has 140, the player 6)
/// and the presents (the community has 371 of the levels 300 to 1,500, the player 12 of the 10 that qualify, the first gift in his inventory);
/// "events:christmas:short" the player has 4 presents and the community 129, ":qualified" 12 and 137, ":waiting" 12 and 371 with the first gift not given yet,
/// ":late" 4 and 700 (two gifts open, none for him yet), ":all" 15 and 1,620 (also every campaign level reached, the player qualified and the mission done);
/// every Christmas mock also has the mission, a running and an upcoming competition and the evening start hours; ":qualified" has the player qualified in the campaign too, ":last" is its last day (6 hours left, no competition).</summary>
public sealed class MockSeasonalEventsService(string? mock = null) : ISeasonalEventsService
{
    static readonly string[] Lanterns = ["turquoise", "hematite", "bronze", "silver", "gold"];
    static readonly int[] Ems = [150, 300, 350, 400, 500];

    bool play = true;

    bool Christmas => mock?.StartsWith("events:christmas") == true;

    bool Running => mock is "events:running" or "event:qualified" or "events:locked" || Christmas;

    bool Locked => mock == "events:locked";

    public Task<SeasonalEvents> GetAsync() => Task.FromResult(Christmas ? new SeasonalEvents(play, "christmas", [5], [18, 19, 20, 21, 22, 23, 0], Drawn: [4, 7, 8, 9])
        : Running ? new SeasonalEvents(play || Locked, "halloween_2026", [0, 1, 2, 8, 9], Locked: Locked)
        : mock == "events:evening" ? new SeasonalEvents(play, "christmas", [5], [18, 19, 20, 21, 22, 23, 0], Drawn: [4, 7, 8, 9]) : new SeasonalEvents(play, null, []));

    /// <summary>Made-up numbers; the panel shows only for the mocks that run the event. The community has 1,240 hogs of the tiers 500 to 2,500, the player 18 of 30 (34 for "event:qualified").</summary>
    public Task<EventPanelData?> PanelAsync(bool fresh = false)
    {
        if (!Running || !(play || Locked)) return Task.FromResult<EventPanelData?>(null);
        if (Christmas) return Task.FromResult<EventPanelData?>(ChristmasPanel(mock!, DateTimeOffset.UtcNow));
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
        return Task.FromResult<EventPanelData?>(new("halloween_2026", "Halloween 2026", new(2026, 11, 12, 0, 0, 0, TimeSpan.Zero), new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero),
            [new(new(1201, "Progressive Pursuits", state, "Complete the objectives in any order; earlier ones are easier, and they gradually get harder. Finish them all to gain the trophy.", objectives, "", "", "", ""), objectives.Count(o => o.Done), rewards)],
            [new(962, "Silver 12 GA Slug")],
            new(30, own, own >= 30, 1240, tiers, new(rank, rows), new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero)),
            "event-halloween_2026-banner", "event-halloween_2026-background", null,
            [
                new(1000001, "Top Reindeer", true, now.AddDays(-2), now.AddDays(19), new(4, "830.8"), [new(1, "Nightfall", "avatar-2", "889.2"), new(2, "OldTom", "avatar-3", "871.9"), new(3, "Ironside", "avatar-5", "840.1")]),
                new(1000002, "Moose of the Week 2", true, now.AddDays(-2), now.AddDays(5), null, [new(1, "BigFoot", "avatar-4", "655.1 kg"), new(2, "RidgeRunner", "avatar-6", "640.8 kg"), new(3, "Hollow", "avatar-8", "611.0 kg")]),
                new(1000004, "Yule Cat", false, now.AddDays(5), now.AddDays(12), null, []),
            ]));
    }

    /// <summary>"events:christmas:full": the numbers of the real event (campaign levels 1,000 to 11,000 with 150 to 900 em$, 15 to qualify, the player 6 at rank 84, the community 3,000; presents 40 to 300 gm$, gifts at 600 to 3,000,
    /// the player 4 of the 10 that qualify, the community 1,440; mission 1301 with 30 objectives, 12 done; the facts' animals with their coats; the competitions with prizes and animals) for the window's screenshots.</summary>
    static EventPanelData FullPanel(DateTimeOffset now)
    {
        const int days = 22;  // to the end: the competitions that run the whole event end with it
        var end = now.AddDays(days);
        string[] hunters = ["Frostbite", "OldTom", "Snowshoe", "Ironside", "Moonshot", "Hollow", "RidgeRunner", "BigFoot", "Crowfeather", "SilverBullet"];
        int[] counts = [88, 71, 60, 52, 47, 40, 33, 29, 24, 23];
        var rows = hunters.Select((h, i) => new CampaignRow(i + 1, h, i % 2 == 0 ? null : $"avatar-{i + 1}", counts[i])).ToArray();
        int[] mins = [1000, 2500, 4500, 7500, 11000], ems = [150, 300, 450, 650, 900];
        var tiers = Lanterns.Select((l, i) => new CampaignTier(i + 1, mins[i], ems[i], $"trophy-christmas-2026-campaign-{l}", 3000 >= mins[i])).ToArray();
        string[] titles =
        [
            "Harvest a Christmas Reindeer", "Pick up 3 presents", "Spot a Christmas Fox in Hirschfelden", "Harvest a Christmas Roe Deer",
            "Harvest a Christmas Reindeer from more than 100 m with one shot to the heart or lungs", "Pick up 5 presents", "Harvest a Christmas Fox",
            "Track a Christmas Moose for 500 m", "Harvest 2 Christmas Reindeer in one hunt", "Pick up a silver present", "Spot Clarice in Hemmeldal",
            "Harvest a Christmas Fox with a bow", "Harvest a Christmas Reindeer with a Nordic coat", "Pick up 14 presents", "Harvest a Christmas Fox in Val-des-Bois",
            "Harvest a Christmas Moose in Whiterime Ridge before it sees, hears or smells you", "Harvest a Yule Cat", "Pick up a purple present", "Harvest 3 Christmas Roe Deer",
            "Spot 5 Christmas Reindeer in one hunt", "Harvest a Christmas Reindeer with a Frost coat", "Pick up 20 presents", "Harvest a Christmas Fox from 150 m",
            "Harvest a Christmas Moose with a Rime coat", "Harvest a Christmas Fox and a Christmas Roe Deer in Hirschfelden in the same hunt", "Pick up a golden present",
            "Harvest Clarice", "Harvest 2 Yule Cats", "Harvest a Christmas Fox with a Solstice coat", "Harvest 10 Christmas Reindeer in Hemmeldal"
        ];
        var objectives = titles.Select((title, i) => new MissionObjective(title, i < 12)).ToArray();
        MissionReward[] rewards =
        [
            new("gm", 20000, null, "20000 gm$", null), new("em", 375, null, "375 em$", null), new("item", null, 971, "Santa Hat", "item-971"), new("item", null, 383, "Holiday Sweater", "item-383"),
            new("item", null, 581, "2× Holiday Mittens", "item-581"), new("trophy", null, null, "Christmas 2026 Mission", "trophy-christmas-2026-mission"),
        ];
        PresentType[] types = [new("Red", 40, 0), new("Green", 50, 0), new("Blue", 60, 0), new("Silver", 100, 0), new("Purple", 150, 0), new("Golden", 300, 10)];
        (int Min, PresentItem[] Items)[] gifts = [(600, [new(383, "Holiday Sweater")]), (1200, [new(811, "Holiday Backpack")]), (2000, [new(521, "Holiday Tripod Stand")]), (3000, [new(1200, "Happy Camper Heated Tent")])];
        var presents = new EventPresents(10, 4, false, 1440, types, [.. gifts.Select((g, i) => new PresentTier(i + 1, g.Min, 1440 >= g.Min, false, g.Items))], []);
        EventPrize[] Prizes(int first, string name) => [new(1, first, 0, $"trophy-{name}-gold"), new(2, first / 2, 0, $"trophy-{name}-silver"), new(3, first / 3, 0, $"trophy-{name}-bronze")];
        EventCompetition Comp(long id, string name, bool running, int from, int until, string? animal, string metric, string order, int first, bool ended = false) => new(id, name, running, now.AddDays(from), now.AddDays(until),
            ended ? new(2, "54.2") : running ? new(14, "30.5") : null, running || ended ? [new(1, "Frostbite", "avatar-2", "88.2"), new(2, "OldTom", "avatar-3", "71.9"), new(3, "Snowshoe", "avatar-5", "60.1")] : [], Prizes(first, "christmas-2026-competition"), animal, metric, order, ended);
        EventCompetition[] competitions =
        [
            Comp(1000011, "Top Reindeer", true, -9, days, "reindeer", "score", "highest", 600), Comp(1000012, "Top Fox", true, -9, days, "fox-hearth", "score", "highest", 600),
            Comp(1000013, "Moose of the Week: Heaviest", true, -2, 5, "moose", "weight", "highest", 450), Comp(1000014, "Moose of the Week: Highest Score", false, 5, 12, "moose", "score", "highest", 450),
            Comp(1000015, "Moose of the Week: Longest Shot", false, 12, 19, "moose", "distance", "highest", 450), Comp(1000016, "Yule Cat", true, -9, days, "yule-cat", "score", "highest", 450),
            Comp(1000017, "Whitetail Week", false, 19, 26, null, "weight", "highest", 450), Comp(1000018, "Roe Deer Week", false, -9, -2, "roe-snowy-spruce", "weight", "highest", 450, ended: true),
        ];
        return new("christmas", "Christmas 2026", now.AddDays(-9), end,
            [new(new(1301, "Christmas in Hemmeldal", "active", "Hunt the event's animals in Hemmeldal and bring the Christmas spirit to the lodge.", objectives, "", "", "", ""), 12, rewards)],
            [new(971, "Santa Hat"), new(1176, "Holiday Beanie"), new(383, "Holiday Sweater"), new(1200, "Happy Camper Heated Tent")],
            new(15, 6, false, 3000, tiers, new(84, rows), end), "event-christmas-banner", "event-christmas-background", presents,
            competitions, Animals, new(6, 10, "Christmas 2026 Daily", "trophy-christmas-2026-daily"));
    }

    static EventPanelData ChristmasPanel(string mock, DateTimeOffset now)
    {
        if (mock == "events:christmas:full") return FullPanel(now);
        var (own, community, state) = mock switch { "events:christmas:qualified" => (12, 140, "active"), "events:christmas:all" => (14, 1100, "completed"), _ => (6, 140, "available") };
        var end = mock == "events:christmas:last" ? now.AddHours(6) : new(2027, 1, 10, 23, 0, 0, TimeSpan.Zero);
        string[] hunters = ["Frostbite", "OldTom", "Snowshoe", "Ironside", "Moonshot", "Hollow"];
        int[] counts = [40, 30, 20, 6, 4, 2];
        var rows = hunters.Select((h, i) => new CampaignRow(i + 1, i == 3 ? "MockHunter" : h, i % 2 == 0 ? null : $"avatar-{i + 1}", counts[i])).ToArray();
        int[] mins = [100, 200, 400, 700, 1000];
        var tiers = Lanterns.Select((l, i) => new CampaignTier(i + 1, mins[i], Ems[i], $"trophy-christmas-2026-campaign-{l}", community >= mins[i])).ToArray();
        MissionObjective[] objectives = [new("Harvest a Christmas Reindeer.", own > 6), new("Harvest a Christmas Fox.", own > 6), new("Pick up 10 presents.", state == "completed")];
        MissionReward[] rewards =
        [
            new("gm", 20000, null, "20000 gm$", null), new("em", 375, null, "375 em$", null), new("item", null, 971, "Santa Hat", "item-971"), new("item", null, 383, "Holiday Sweater", "item-383"),
            new("item", null, 581, "Holiday Mittens", "item-581"), new("item", null, 1168, "Classicly Ugly Sweater", "item-1168"), new("item", null, 1194, "Happy Camper Tent", "item-1194"),
            new("item", null, 1195, "Trapper Tent", "item-1195"), new("item", null, 522, "Tripod Stand", "item-522"), new("trophy", null, null, "Christmas 2026 Mission", "trophy-christmas-2026-mission"),
        ];
        EventCompetition[]? competitions = mock == "events:christmas:last" ? null :
        [
            new(1000011, "Top Reindeer", true, now.AddDays(-1), now.AddDays(8), new(4, "30.5"), [new(1, "Frostbite", "avatar-2", "88.2"), new(2, "OldTom", "avatar-3", "71.9"), new(3, "Snowshoe", "avatar-5", "60.1")]),
            new(1000012, "Moose of the Week", false, now.AddDays(8), now.AddDays(15), null, []),
        ];
        return new("christmas", "Christmas 2026", new(2026, 12, 20, 13, 0, 0, TimeSpan.Zero), end,
            [new(new(1301, "Christmas in Hemmeldal", state, "Hunt the event's animals in Hemmeldal and bring the Christmas spirit to the lodge.", objectives, "", "", "", ""), objectives.Count(o => o.Done), rewards)],
            [new(971, "Santa Hat"), new(1176, "Holiday Beanie"), new(383, "Holiday Sweater"), new(1200, "Happy Camper Heated Tent")],
            new(10, own, own >= 10, community, tiers, new(4, rows), end), "event-christmas-banner", "event-christmas-background", Presents(mock), competitions, Animals);
    }

    // the facts' christmas list (server/facts/facts.json events.christmas.animals)
    static readonly EventAnimal[] Animals =
    [
        new("reindeer", 62, null, [5], null, [new("midnight", 60), new("nordic", 35), new("frost", 4), new("royal", 1)]),
        new("clarice", 62, 90, [5], new(10, "female_reindeer"), [new("common", 55), new("midnight", 20), new("nordic", 15), new("clarice", 10)]),
        new("fox-hearth", 14, 87, [4, 5, 7, 8], new(2, "red_fox")), new("fox-evergreen", 14, 88, [4, 5, 7, 8], new(10, "red_fox")), new("fox-solstice", 14, 89, [4, 5, 7, 8], new(20, "red_fox")),
        new("yule-cat", 49, 14, [5], new(10, "lynx")), new("moose", 63, null, [5, 9], null), new("moose-rime", 63, 92, [5, 9], new(10, "moose")),
        new("roe", 64, null, [4, 5, 7], null), new("roe-snowy-spruce", 64, 94, [4, 5, 7], new(10, "roe_buck")),
    ];

    static EventPresents Presents(string mock)
    {
        var (own, community) = mock switch { "events:christmas:short" => (4, 129), "events:christmas:qualified" => (12, 137), "events:christmas:late" => (4, 700), "events:christmas:all" => (15, 1620), _ => (12, 371) };
        PresentType[] types = [new("Red", 8, 0), new("Green", 10, 0), new("Blue", 12, 0), new("Silver", 20, 0), new("Purple", 30, 0), new("Golden", 60, 2)];
        (int Min, PresentItem[] Items)[] gifts = [(300, [new(1176, "Holiday Beanie")]), (600, [new(383, "Holiday Sweater")]),
            (1000, [new(1170, "Classicly Ugly Sweater"), new(581, "Holiday Mittens")]), (1500, [new(1200, "Happy Camper Heated Tent")])];
        var given = own >= 10 && mock != "events:christmas:waiting";  // a qualified player has had every gift that is open, except in the waiting state
        return new(10, own, own >= 10, community, types, [.. gifts.Select((g, i) => new PresentTier(i + 1, g.Min, community >= g.Min, given && community >= g.Min, g.Items))]);
    }

    public Task<Result> SetAsync(bool value)
    {
        play = value;
        return Task.FromResult(Result.Success);
    }
}
