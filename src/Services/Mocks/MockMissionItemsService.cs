namespace Resurgence.Services.Mocks;

/// <summary>Fictional mission packs that need fictional items, and permitted ammunition on a few real species (the names of the other mocks' species): enough to try the item list, the states and the owned items of
/// <see cref="MockInventoryService"/> (Test Rifle, Blue, id 0 here too). <paramref name="mock"/> "missionitems:none" is a server that cannot be read, "missionitems:event" has a running event, "missionitems:many" a full page (packs, ammunitions and an event).</summary>
public sealed class MockMissionItemsService(string? mock = null) : IMissionItemsService
{
    static readonly NeedItem[] Items =
    [
        new(0, "Test Rifle", "Blue", "weapon", 1200, 20400, true, false), new(1, "Test Rifle", "Camo", "weapon", 1300, 22100, true, false), new(7, "Test Carbine", "", "weapon", 800, 13600, true, false),
        new(10, "Test Shotgun", "", "weapon", 900, 15300, true, false), new(11, "Test Longbow", "", "weapon", 400, 6800, true, false), new(12, "Test Revolver", "", "weapon", 1000, 17000, true, false),
        new(13, "Test Pistol", "", "weapon", 600, 10200, true, false), new(14, "Test Muzzleloader", "", "weapon", 700, 11900, true, false),
        new(20, "Test Round", "", "ammo", 30, 510, true, false), new(21, "Test Slug Shells", "", "ammo", 20, 340, true, false), new(22, "Test Tracer Arrows", "", "ammo", 25, 425, true, false),
        new(23, "Test Ball", "", "ammo", 15, 255, true, false), new(30, "Test Scope", "", "sight", 300, 5100, true, false), new(31, "Test Dot", "", "sight", 150, 2550, true, false),
    ];

    static (string Kind, int[] Ids) W(params int[] ids) => ("weapon", ids);

    static (string Kind, int[] Ids) A(params int[] ids) => ("ammo", ids);

    static (string Kind, int[] Ids) S(params int[] ids) => ("sight", ids);

    // the ids of the mock missions page (MockMissionsService): pack k, mission n is 1000 + 20k + n
    static NeedMission M(int pack, int n, string title, long gms, string reserve, params (string Kind, int[] Ids)[] needs) =>
        new(1000 + pack * 20 + n, title, gms, 0, reserve.Length > 0 ? [reserve] : [],
            [new(0, $"Harvest a {title.Split(' ')[1]} animal", [.. needs.Select(x => new Need(x.Kind, x.Ids))], reserve.Length > 0 ? [reserve] : [], title.Split(' ')[1], [new(10, title.Split(' ')[1].Length, pack)]),
             // the second mission of a pack is the one under way in the missions page's mock: its second objective is counted
             new(1, n == 2 ? $"Harvest 5 different {title.Split(' ')[1]} animals" : $"Harvest a second {title.Split(' ')[1]} animal", [], reserve.Length > 0 ? [reserve] : [], title.Split(' ')[1])]);

    // the animals of the first five packs, by the pack's id: the first objective's title names its pack's animal at 10
    static readonly AnimalStats[] Animals =
    [
        new(1, "Test Deer", 25, 215, 196), new(2, "Test Boar", 55, 1310, 1185), new(3, "Test Fox", 4, 34, 31), new(4, "Test Duck", 700, 1600, 1510), new(5, "Test Bear", 12, 24, 22.8),
    ];

    static NeedPack P(int pack, string title, int count) => new(pack, title, [.. Enumerable.Range(1, count).Select(n => 1000 + pack * 20 + n)]);

    static readonly NeedPack[] Packs = [P(1, "Test Deer", 7), P(2, "Test Boar", 5), P(3, "Test Fox", 5), P(4, "Test Duck", 4), P(5, "Test Bear", 6)];

    static readonly NeedMission[] Missions =
    [
        M(1, 1, "Test Deer 01", 100, "Reserve 01") with { Solo = true }, M(1, 2, "Test Deer 02", 200, "Reserve 01", W(0, 1)) with { Solo = true }, M(1, 3, "Test Deer 03", 300, "Reserve 01", W(0, 1), A(20)), M(1, 4, "Test Deer 04", 400, "Reserve 02", W(7, 0, 1)),
        M(1, 5, "Test Deer 05", 600, "Reserve 02", W(0, 1), A(20), S(30)), M(1, 6, "Test Deer 06", 800, "Reserve 02", W(7)), M(1, 7, "Test Deer 07", 1000, "Reserve 02", W(10)),
        M(2, 1, "Test Boar 01", 100, "Reserve 03"), M(2, 2, "Test Boar 02", 200, "Reserve 03", W(10), A(21)), M(2, 3, "Test Boar 03", 300, "Reserve 03", W(10)), M(2, 4, "Test Boar 04", 400, "Reserve 03", W(12)),
        M(2, 5, "Test Boar 05", 600, "Reserve 04", W(12), A(23)),
        M(3, 1, "Test Fox 01", 100, "Reserve 01"), M(3, 2, "Test Fox 02", 200, "Reserve 01", W(11), A(22)), M(3, 3, "Test Fox 03", 300, "Reserve 02", W(11)), M(3, 4, "Test Fox 04", 400, "Reserve 02", S(31)),
        M(3, 5, "Test Fox 05", 600, "Reserve 02", W(13)),
        M(4, 1, "Test Duck 01", 100, "Reserve 04"), M(4, 2, "Test Duck 02", 200, "Reserve 04", W(10)), M(4, 3, "Test Duck 03", 300, "Reserve 04", W(10), A(21)), M(4, 4, "Test Duck 04", 400, "Reserve 04"),
        M(5, 1, "Test Bear 01", 100, "Reserve 05"), M(5, 2, "Test Bear 02", 200, "Reserve 05", W(14), A(23)), M(5, 3, "Test Bear 03", 300, "Reserve 05", W(14)), M(5, 4, "Test Bear 04", 400, "Reserve 05", W(0, 1), S(30)),
        M(5, 5, "Test Bear 05", 600, "Reserve 05", W(7), A(20)), M(5, 6, "Test Bear 06", 800, "Reserve 05"),
    ];

    static readonly AmmoItem[] Ammo =
    [
        new(20, "Test Round", "", "10", "Rifle Ammo"), new(23, "Test Ball", "", "14", "Muzzleloader Ammo"), new(21, "Test Slug Shells", "", "12", "Shotgun Ammo"), new(22, "Test Tracer Arrows", "", "13", "Bow & Crossbow Ammo"),
    ];

    static AmmoSpecies Row(int id, params int[] ammo) => new(id, Names.Species.First(s => s.Id == id).Name, ammo);

    static readonly AmmoReserve[] Reserves =
    [
        new(1, "Reserve 01", [0, 1, 14, 17]), new(2, "Reserve 02", [1, 5, 14, 36]), new(3, "Reserve 03", [5, 36, 2, 17]), new(4, "Reserve 04", [2, 15, 17, 0]),
    ];

    // "missionitems:many": 20 more packs of the missions page's mock (their ids), to see a full page
    static readonly (NeedPack[] Packs, NeedMission[] Missions) More = Build();

    static (NeedPack[], NeedMission[]) Build()
    {
        var kinds = new (string Kind, int[] Ids)[][] { [], [W(0, 1)], [W(10), A(21)], [W(11)], [W(12), A(23)], [W(7), A(20)], [S(30)], [W(13)], [W(14), A(23)], [W(10)] };
        var packs = Enumerable.Range(6, 20).Select(k => P(k, $"Test Pack {k:00}", k == 10 ? 14 : (k - 1) % 7 == 0 ? 5 : 10)).ToArray();
        var missions = packs.SelectMany(p => p.Missions.Select((id, i) => M(p.Id, i + 1, $"Test Pack{p.Id:00} {i + 1:00}", (i + 1) * 100 + (i > 5 ? 400 : 0), $"Reserve {(p.Id + i) % 5 + 1:00}", kinds[(p.Id + i) % kinds.Length]))).ToArray();
        return (packs, missions);
    }

    public Task<MissionNeeds?> ItemsAsync() => Task.FromResult(mock == "missionitems:none" ? null : mock == "missionitems:many" ? new MissionNeeds([.. Packs, .. More.Packs], [.. Missions, .. More.Missions], Items, Animals) : new MissionNeeds(Packs, Missions, Items, Animals));

    // "missionitems:many": 60 more ammunitions over the four categories (a few with a variant), permitted on the species by turns, and an event, to see a full ammo page
    static readonly AmmoItem[] ManyAmmo = [.. Ammo, .. Enumerable.Range(0, 60).Select(i => new AmmoItem(100 + i, $"{Ammo[i % Ammo.Length].Name} {i:00}", i % 3 == 0 ? "Long Range" : "", Ammo[i % Ammo.Length].Category, Ammo[i % Ammo.Length].CategoryName))];

    static AmmoSpecies Many(int id, params int[] ammo) => Row(id, [.. ammo, .. ManyAmmo.Skip(Ammo.Length).Where(a => (a.Id + id) % 3 == 0).Select(a => a.Id)]);

    public Task<PermittedAmmo?> AmmoAsync() => Task.FromResult(mock == "missionitems:none" ? null : mock == "missionitems:many" ? new PermittedAmmo(ManyAmmo,
        [Many(0, 20, 22), Many(1, 20, 23), Many(5, 20, 21), Many(14, 20), Many(17, 22), Many(36, 20, 21), Many(2, 21), Many(15, 21, 23)], [Many(5, 21), Many(36, 21)], "Test Event", Reserves) : new PermittedAmmo(Ammo,
        [Row(0, 20, 22), Row(1, 20, 23), Row(5, 20, 21), Row(14, 20), Row(17, 22), Row(36, 20, 21), Row(2, 21), Row(15, 21, 23)],
        mock == "missionitems:event" ? [Row(5, 21), Row(36, 21)] : null, mock == "missionitems:event" ? "Test Event" : null, Reserves));
}
