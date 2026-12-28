namespace Resurgence.Services;

/// <summary>An item by name: the finishes or variants of one name are one item to the player (<see cref="Items"/>). <paramref name="Ems"/> and <paramref name="Gms"/> are the lowest price of a member the store sells, null when none is sold.</summary>
public sealed record ItemGroup(string Kind, string Name, IReadOnlyList<NeedItem> Items, long? Ems, long? Gms)
{
    public bool Buyable => Gms is not null || Ems is not null;

    /// <summary>What identifies the item whatever the language: its kind and the English name its finishes share.</summary>
    public string Key => $"{Kind}:{Items[0].GroupKey}";

    public bool Unlimited => Items.Any(i => i.Unlimited);
}

/// <summary>What a mission is, given the items: <see cref="Ready"/> every need is met, <see cref="Blocked"/> they are met but an earlier mission of the pack is not, <see cref="PartlyLocked"/> some are, <see cref="Locked"/> none, <see cref="Done"/> completed.</summary>
public enum MissionState { Ready, Blocked, PartlyLocked, Locked, Done }

/// <param name="Missions">The missions of the shown packs that need it. For an item the player has, every mission with a need that accepts it; for one he has not, those not completed with such a need that nothing he has meets.</param>
/// <param name="Essential">Some mission needs this item and no other (not an "either this or that"): the missions cannot all be done without it.</param>
/// <param name="Earns">The gm$ of the missions it makes ready by itself, now; 0 for an item the player has.</param>
public sealed record ItemRow(ItemGroup Group, IReadOnlySet<int> Missions, bool Essential, long Earns)
{
    public int Uses => Missions.Count;
}

/// <summary>What the items open: <see cref="Gms"/> of <see cref="GmsAll"/> gm$, missions, packs, all counting a completed mission as open.</summary>
public sealed record Unlocks(long Gms, long GmsAll, int Missions, int MissionsAll, int Packs, int PacksAll);

public sealed record Evaluation(IReadOnlyDictionary<int, MissionState> States, IReadOnlyList<ItemRow> Rows, Unlocks Unlocks);

/// <summary>The regular missions' item needs, from the server: the packs, their missions in order, what each mission needs and what the items cost. <see cref="Evaluate"/> says, for the items the player has (owned, or tried), which missions
/// are ready and what each item would earn. An objective needs one of the ids of each of its <see cref="Need"/>s, so a mission is ready when every need of every objective has an item the player has; an unlimited ammunition is everyone's.</summary>
public sealed class MissionNeeds
{
    readonly Dictionary<int, NeedItem> byId;
    readonly Dictionary<(string, string), ItemGroup> groups;
    readonly Dictionary<int, NeedMission> missionById;
    readonly Dictionary<int, ItemGroup[][]> needGroups;  // per mission, per need: the items it accepts by name
    readonly Dictionary<int, AnimalStats> animals;

    public MissionNeeds(IReadOnlyList<NeedPack> packs, IReadOnlyList<NeedMission> missions, IReadOnlyList<NeedItem> items, IReadOnlyList<AnimalStats>? animals = null)
    {
        this.animals = animals?.ToDictionary(a => a.Id) ?? [];
        Packs = packs;
        Missions = missions;
        missionById = missions.ToDictionary(m => m.Id);
        byId = items.ToDictionary(i => i.Id);
        groups = items.GroupBy(i => (i.Kind, i.GroupKey)).ToDictionary(g => g.Key, g =>
        {
            var sold = g.Where(i => i.Buyable).ToList();
            // the card is named after the shortest name: the plain gun's, not its magnum's
            return new ItemGroup(g.Key.Kind, g.OrderBy(i => i.Name.Length).ThenBy(i => i.Id).First().Name, [.. g.Alphabetical(i => i.Variant)], sold.Count > 0 ? sold.Min(i => i.Ems) : null, sold.Count > 0 ? sold.Min(i => i.Gms) : null);
        });
        Groups = [.. groups.Values.Alphabetical(g => g.Name)];
        needGroups = missions.ToDictionary(m => m.Id, m => Needs(m).Select(n => GroupsOf(n).ToArray()).ToArray());
    }

    public IReadOnlyList<NeedPack> Packs { get; }

    public IReadOnlyList<NeedMission> Missions { get; }

    /// <summary>Every item a mission needs, by name, A to Z.</summary>
    public IReadOnlyList<ItemGroup> Groups { get; }

    public NeedMission? Mission(int id) => missionById.GetValueOrDefault(id);

    /// <summary>The card of an animal an objective's title names (<see cref="NeedObjective.Animals"/>); null when the server sent none.</summary>
    public AnimalStats? Animal(int species) => animals.GetValueOrDefault(species);

    /// <summary>The same without the missions that have ended by <paramref name="now"/> (an event's own) and the packs left empty; this one when none has.</summary>
    public MissionNeeds Without(DateTimeOffset now)
    {
        if (!Missions.Any(m => m.Until <= now)) return this;
        var left = Missions.Where(m => !(m.Until <= now)).ToList();
        var ids = left.Select(m => m.Id).ToHashSet();
        return new([.. Packs.Select(p => p with { Missions = [.. p.Missions.Where(ids.Contains)] }).Where(p => p.Missions.Count > 0)], left, [.. byId.Values], [.. animals.Values]);
    }

    /// <summary>The items one need accepts (its exact finishes and variants).</summary>
    public IEnumerable<NeedItem> Of(Need n) => n.Ids.Select(i => byId.GetValueOrDefault(i)).OfType<NeedItem>();

    /// <summary>The items one need accepts, by name.</summary>
    public IEnumerable<ItemGroup> GroupsOf(Need need) => Of(need).Select(i => groups[(i.Kind, i.GroupKey)]).Distinct().Alphabetical(g => g.Name);

    static IEnumerable<Need> Needs(NeedMission m) => m.Objectives.SelectMany(o => o.Needs);

    /// <summary>The items a mission needs that nothing else can stand in for, by name.</summary>
    IEnumerable<ItemGroup> Musts(NeedMission m) => needGroups[m.Id].Where(g => g.Length == 1).Select(g => g[0]);

    // whether a need of the mission accepts the item
    bool Accepts(NeedMission m, ItemGroup g) => needGroups[m.Id].Any(n => n.Contains(g));

    // whether the mission needs the item: a need accepts it that nothing the player has meets, and a completed mission needs nothing more. A player who has the item is told everything it serves
    bool Wants(NeedMission m, ItemGroup g, bool has, IReadOnlySet<int> have, IReadOnlySet<int> done) =>
        has ? Accepts(m, g) : !done.Contains(m.Id) && Needs(m).Zip(needGroups[m.Id]).Any(n => n.Second.Contains(g) && !Met(n.First, have));

    /// <summary>The items every mission of the pack needs for sure (no "either this or that"): what clicking the pack's name selects. A mission in <paramref name="done"/> (completed) needs nothing more.</summary>
    public IReadOnlyList<ItemGroup> MustHaves(NeedPack pack, IReadOnlySet<int>? done = null) => [.. pack.Missions.Select(Mission).OfType<NeedMission>().Where(m => done?.Contains(m.Id) != true).SelectMany(Musts).Distinct().Alphabetical(g => g.Name)];

    /// <summary>The ids of every finish and variant of the items: what choosing them adds to what the player has.</summary>
    public static IEnumerable<int> Ids(IEnumerable<ItemGroup> items) => items.SelectMany(g => g.Items.Select(i => i.Id));

    /// <summary>Whether the items <paramref name="have"/> (ids) meet the need: one of the items it accepts, or an ammunition everyone has.</summary>
    public bool Met(Need n, IReadOnlySet<int> have) => Of(n).Any(i => i.Unlimited || have.Contains(i.Id));

    // the states of a pack's missions in order: after a mission whose needs are not all met the rest can only be Blocked (or worse), a completed one blocks nothing
    Dictionary<int, MissionState> PackStates(NeedPack pack, IReadOnlySet<int> have, IReadOnlySet<int> done)
    {
        var states = new Dictionary<int, MissionState>();
        var blocked = false;
        foreach (var m in pack.Missions.Select(Mission).OfType<NeedMission>())
        {
            if (done.Contains(m.Id)) { states[m.Id] = MissionState.Done; continue; }
            var needs = Needs(m).ToList();
            var met = needs.Count(n => Met(n, have));
            if (met == needs.Count) states[m.Id] = blocked ? MissionState.Blocked : MissionState.Ready;
            else
            {
                states[m.Id] = met == 0 ? MissionState.Locked : MissionState.PartlyLocked;
                blocked = true;
            }
        }
        return states;
    }

    static bool Open(MissionState s) => s is MissionState.Ready or MissionState.Done;

    /// <summary>The state of every mission of the packs not in <paramref name="hidden"/>, the items they need with their uses and earnings, and the totals, for the items <paramref name="have"/> (ids) and the completed missions
    /// <paramref name="done"/>. An item's earnings are the gm$ of the missions that become ready when it is added, in the packs that use it: the missions it needs and the ones after them it was blocking.</summary>
    public Evaluation Evaluate(IReadOnlySet<int> hidden, IReadOnlySet<int> have, IReadOnlySet<int> done)
    {
        var shown = Packs.Where(p => !hidden.Contains(p.Id)).ToList();
        var states = new Dictionary<int, MissionState>();
        var perPack = new Dictionary<int, Dictionary<int, MissionState>>();
        foreach (var p in shown)
        {
            perPack[p.Id] = PackStates(p, have, done);
            foreach (var (id, s) in perPack[p.Id]) states[id] = s;
        }
        var rows = new List<ItemRow>();
        foreach (var g in Groups)
        {
            var has = g.Unlimited || g.Items.Any(i => have.Contains(i.Id));
            var wanted = new HashSet<int>();
            var using_ = new List<NeedPack>();
            foreach (var p in shown)
            {
                var accepting = p.Missions.Select(Mission).OfType<NeedMission>().Where(m => Accepts(m, g)).ToList();
                if (accepting.Count == 0) continue;
                using_.Add(p);
                wanted.UnionWith(accepting.Where(m => Wants(m, g, has, have, done)).Select(m => m.Id));
            }
            if (using_.Count == 0) continue;
            var essential = using_.Any(p => MustHaves(p, done).Contains(g));
            long earns = 0;
            if (!has)
            {
                var after = new HashSet<int>(have);
                after.UnionWith(g.Items.Select(i => i.Id));
                foreach (var p in using_)
                {
                    var now = perPack[p.Id];
                    foreach (var (id, s) in PackStates(p, after, done))
                        if (s == MissionState.Ready && now[id] != MissionState.Ready) earns += Mission(id)!.Gms;
                }
            }
            rows.Add(new ItemRow(g, wanted, essential, earns));
        }
        var all = shown.SelectMany(p => p.Missions.Select(Mission).OfType<NeedMission>()).ToList();
        var unlocks = new Unlocks(all.Where(m => Open(states[m.Id])).Sum(m => m.Gms), all.Sum(m => m.Gms), all.Count(m => Open(states[m.Id])), all.Count,
            shown.Count(p => p.Missions.All(id => Open(states[id]))), shown.Count);
        return new Evaluation(states, rows, unlocks);
    }
}
