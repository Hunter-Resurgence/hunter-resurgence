namespace Resurgence.Services.Mocks;

/// <summary>
/// One active and 19 available missions and 71 packs; activating, favouriting, the two automatic settings and the broken daily streak are kept for as long as the
/// service lives. The streak runs; the resume item is always offered, none owned. Mock "missions:resume" has a broken streak that can be resumed with one item owned, "missions:noresume" with none, "missions:longer" like "missions:resume" with the new streak already longer than the broken one, "missions:owned" owns one with nothing broken,
/// "missions:done" has today's mission done, "missions:streak" is an active streak on its 9th day whose 8th was protected, "missions:soon" ends the day in a few seconds.
/// </summary>
public sealed class MockMissionsService(string? mock = null) : IMissionsService
{
    static readonly string[] Reserves = ["Whitehart Island", "Logger's Point", "Settler Creeks", "Redfeather Falls", "Hirschfelden"];
    static readonly string[] Weapons = ["Rifle Model A", "Shotgun Model B", "Bow Model C"];

    static Mission Make(int id, string name, string state, int i, string? species = null) => new(id, name, state, $"A short briefing for {name}: find the animal, take your time and make a clean shot.",
        [new($"Harvest a {species ?? Names.Species[i % Names.Species.Length].Name}", state == "completed")], "100 gm$", Reserves[i % Reserves.Length], species ?? Names.Species[i % Names.Species.Length].Name, Weapons[i % Weapons.Length], state == "locked" ? [$"{name[..^2]}{int.Parse(name[^2..]) - 1:00}"] : null);

    // a pack of a species has missions of that species; every fifth pack is finished; the mission items mock "missionitems:many" has the second mission of eight packs under way (a crowded agenda)
    static MissionPack Pack(int id, string name, int total, string? species, bool crowded)
    {
        var done = id % 5 == 3;
        return new(id, name, done ? total : 0, total, false, $"Complete every mission of {name} to finish the pack.",
            Enumerable.Range(1, total).Select(n => (id is 1 or 2 || crowded && id <= 10 && id % 5 != 3) && n == 2 ? Active(1000 + id * 20 + n, $"{name} {n:00}", id + n, species, id is 1 or 2) : Make(1000 + id * 20 + n, $"{name} {n:00}", done ? "completed" : n == 1 ? "available" : "locked", id + n, species)).ToList());
    }

    // the second mission of the first two packs is under way, its first objective done (the mission items page shows the progress)
    static Mission Active(int id, string name, int i, string? species, bool firstDone)
    {
        var m = Make(id, name, "active", i, species);
        return m with { Objectives = [new(m.Objectives[0].Title, firstDone), new($"Harvest 5 different {species ?? "animal"}", false, Progress: new(id == 1022 ? 3 : 0, 5))] };
    }

    readonly List<Mission> missions =
    [
        Make(1, "Active Mission 01", "active", 0) with { Solo = true, Placed = [Reserves[0]], Objectives = [new("Harvest 3 different Test Deer", true), new("Spot a Test Deer", true),
            new("Harvest 5 different Test Deer", false, Progress: new(3, 5)), new("Harvest two Test Deer within 5 minutes of one another", false, Progress: new(0, 2)),
            new("Harvest a Test Deer with the Compound Bow \"Test Falcon\"", false, ["Compound Bow \"Test Ember\"", "Compound Bow \"Test Falcon\"", "Test Orion Rifle (Camo, Engraved, Wood)", "Test Vega Carbine", "Test Hollow Pistol (Plain, Dusk)", "Test Pump Shotgun (Carbon, Snow, Wood)", "Test Elk Rifle", "Test Elk Rifle II (Camo, Wood)", "Test Duck Gun (Plain, Royal)", "Test Recurve Bow"])] },
        .. Enumerable.Range(1, 19).Select(n => Make(10 + n, $"Available Mission {n:00}", "available", n) with { Solo = n == 2 }),
    ];

    readonly List<MissionPack> packs = Names.Species.Select(s => (Name: s.Name + " Missions", Species: (string?)s.Name)).Concat(Enumerable.Range(1, 20).Select(n => (Name: $"Special Pack {n:00}", Species: (string?)null))).OrderBy(n => n.Name)
        .Select((n, i) => Pack(i + 1, n.Name, i % 7 == 0 ? 5 : 10, n.Species, mock == "missionitems:many")).ToList();

    // a broken streak that can be resumed: its last date
    DateOnly? resumeUntil = mock is "missions:resume" or "missions:noresume" or "missions:longer" ? DateOnly.FromDateTime(DateTime.UtcNow).AddDays(13) : null;
    bool auto, onlyFavourite, hideCompletedFavourite;
    int resumeOwned = mock is "missions:resume" or "missions:owned" or "missions:longer" ? 1 : 0;
    DateTime dayEnd = DateTime.UtcNow.AddSeconds(mock == "missions:soon" ? 8 : 17407);

    public Task<IReadOnlyList<Mission>> ActiveAsync() => Task.FromResult<IReadOnlyList<Mission>>(missions.Where(m => m.State == "active").ToList());

    // only today's mission is opened (the server gives no other day's): the other days have none
    static readonly DailyMission Today = new("Spot a male Rusa Deer", "Hello, I need a hand with a small job. Help me and you will be rewarded.",
        ["Spot a male Rusa Deer", "Harvest 3 different Rusa Deer", "Harvest a male Rusa Deer"], "Hirschfelden", ["100 gm$"], Species: "RUSA_DEER", Giver: "vera_herzschlag");
    static readonly DailyMission None = new("", "", [], "", []);

    public Task<DailyCalendar> DailyAsync()
    {
        // the day rolls over when the clock runs out
        if (dayEnd <= DateTime.UtcNow) dayEnd = dayEnd.AddDays(1);
        var (first, today) = mock == "missions:streak" ? (8, 9) : (1, 1);  // the block of 7 streak days that holds today
        return Task.FromResult(new DailyCalendar(today, Enumerable.Range(first, 7).Select(d => new DailyDay(d, d % 4 == 0 ? 2 : 1, d % 4 == 0 ? 500 : 100, mock == "missions:streak" && d == 8)).ToList(),
            Enumerable.Range(first, 7).Select(d => d == today ? Today with
            {
                Done = mock == "missions:done",
                ObjectivesDone = [true, mock == "missions:done", mock == "missions:done"],
                ObjectiveCounts = mock == "missions:done" ? null : [null, new(1, 3), null]
            } : None).ToList(), (int)(dayEnd - DateTime.UtcNow).TotalSeconds, new(1051, "Resume Streak", resumeOwned), resumeUntil,
            ProtectionFrom: mock == "missions:streak" ? DateOnly.FromDateTime(DateTime.UtcNow).AddDays(13) : null, StreakLonger: mock == "missions:longer"));
    }

    public Task<RegularMissions> RegularAsync()
    {
        var done = packs.Count(p => p.Done == p.Total);
        return Task.FromResult(new RegularMissions([.. missions], [.. packs], 1 + packs.Sum(p => p.Done), 692, done, 71, auto, onlyFavourite, hideCompletedFavourite));
    }

    public Task<Result> ActivateAsync(int id)
    {
        for (var i = 0; i < missions.Count; i++)
            if (missions[i].State == "available" && (id == 0 || missions[i].Id == id)) missions[i] = missions[i] with { State = "active" };
        return Task.FromResult(Result.Success);
    }

    public Task<Result> SetFavouriteAsync(int pack, bool favourite)
    {
        var i = packs.FindIndex(p => p.Id == pack);
        if (i >= 0) packs[i] = packs[i] with { Favourite = favourite };
        return Task.FromResult(Result.Success);
    }

    // turning one automatic setting on turns the other one off
    public Task<Result> SetAutomaticAsync(string setting, bool on)
    {
        if (setting == "auto") (auto, onlyFavourite) = (on, on ? false : onlyFavourite);
        else (onlyFavourite, auto) = (on, on ? false : auto);
        return Task.FromResult(Result.Success);
    }

    public Task<Result> SetHideCompletedFavouriteAsync(bool hide)
    {
        hideCompletedFavourite = hide;
        return Task.FromResult(Result.Success);
    }

    public Task<Result> ResumeStreakAsync()
    {
        if (resumeUntil is null || resumeOwned == 0) return Task.FromResult(Result.Fail("Mis.Failed"));
        resumeOwned--;
        resumeUntil = null;
        return Task.FromResult(Result.Success);
    }
}
