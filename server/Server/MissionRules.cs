// The rules of the mission objectives in words (`coverage --rules`) and the warnings where a rule disagrees with the data its mission carries beside the titles. Output only: nothing here
// changes what an objective asks (docs/server.md, "Missions").
using System.Globalization;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    // the bit of a hit's `organ2` and the name of the organ it stands for (see Reader.Bits); public, with the stand, pose and coat names, for the mission cases' harness (docs/mission-cases.md)
    public static readonly (int Bit, string Name)[] OrganBits =
        [(0, "heart"), (1, "right lung"), (2, "left lung"), (3, "liver"), (4, "brain"), (5, "intestines"), (10, "spine"), (21, "spine"), (22, "spine"), (23, "shoulder blade"),
         (24, "neck bones"), (25, "neck bones"), (26, "neck bones"), (28, "skull"), (29, "hip bone")];

    public static readonly string[] StandNames = ["no stand", "hunting tower", "tree stand", "ground blind", "tripod", "waterfowl blind", "tripod rifle rest"], PoseNames = ["standing", "crouching", "prone"];

    static string Weights(Test t) => t.Kg.Min > 0 ? $", {t.Kg.Min} to {t.Kg.Max} kg" : "";
    static string Num(double d) => Math.Round(d, 9).ToString("0.#########", CultureInfo.InvariantCulture);

    /// <summary>A test's bounds as `>=100 <=200`; an exclusive bound (the next number up or down) is `>` or `<`.</summary>
    static string Bounds(Test t) => string.Join(' ', new[]
    {
        double.IsNegativeInfinity(t.Min) ? "" : (Math.BitIncrement(Math.Round(t.Min, 9)) == t.Min ? ">" : ">=") + Num(t.Min),
        double.IsPositiveInfinity(t.Max) ? "" : (Math.BitDecrement(Math.Round(t.Max, 9)) == t.Max ? "<" : "<=") + Num(t.Max),
    }.Where(b => b.Length > 0));

    static string Mask(long mask) => mask == Reader.Organs ? "soft organs" : mask == Reader.Bits(10, 21, 22, 23, 24, 25, 26, 28, 29) ? "bones"
        : string.Join('+', OrganBits.Where(o => (mask & 1L << o.Bit) != 0).Select(o => o.Name).Distinct().Concat(Enumerable.Range(0, 63).Where(b => (mask & 1L << b) != 0 && OrganBits.All(o => o.Bit != b)).Select(b => "bit " + b)));

    /// <summary>An item of the catalogue, else of the install's definitions the catalogue lacks.</summary>
    JsonObject? ItemOf(long id) => items.TryGetValue(id, out var item) ? item : installItems.GetValueOrDefault(id);

    string ItemName(long id) => ItemOf(id) is { } item && Py.IsStr(item["name"]) ? (string)item["name"]! : "item " + id;

    /// <summary>The items of a condition by name. A name is printed bare only when the set holds every item of that name and category; otherwise each held item that has a variant is
    /// `Name (Variant)`, as the operator's file picks it (<see cref="ItemsIn"/>), so the printed words read back to the same set.</summary>
    string ItemNames(IEnumerable<long> ids)
    {
        var held = ids.ToHashSet();
        static long? CatOf(JsonNode item) => Py.IsNum(item["cat"]) ? Py.L(item["cat"]) : null;
        string Label(long id)
        {
            if (!items.TryGetValue(id, out var item) || !Py.IsStr(item["variationname"]))
                return ItemName(id);
            var whole = items.All(o => o.Key == id || held.Contains(o.Key) || ItemName(o.Key) != ItemName(id) || CatOf(o.Value) != CatOf(item));
            return whole ? ItemName(id) : $"{ItemName(id)} ({(string)item["variationname"]!})";
        }
        return Names(held.Select(Label));
    }

    string SpeciesName(long id) => species.TryGetValue(id, out var s) && Py.IsStr(s["name"]) ? ((string)s["name"]!).Split(" (")[0] : "species " + id;

    /// <summary>Species by name; more than half of them are `any species except` the others.</summary>
    string SpeciesNames(IEnumerable<long> ids)
    {
        var set = ids.ToHashSet();
        var all = species.Keys.Where(k => k < 100).ToList();
        return IsExcept(set) ? "any species except " + Names(all.Where(k => !set.Contains(k)).Select(SpeciesName)) : Names(set.Select(SpeciesName));
    }

    bool IsExcept(HashSet<long> set) => species.Keys.Count(k => k < 100 && set.Contains(k)) * 2 > species.Keys.Count(k => k < 100);

    static string Names(IEnumerable<string> names) => string.Join(", ", names.Distinct().Order(StringComparer.Ordinal));

    static string StateNames(Test t)
    {
        var ids = t.Ids!;
        if (t.Check == Check.NotState)
            return Names((ids.Contains(9) ? new[] { "charging" } : []).Concat(ids.Contains(5) ? new[] { "running away" } : []).Concat(ids.Except([9, .. Reader.RunningAway]).Select(i => "state " + i)));
        return Reader.States.Where(s => ids.SetEquals(s.States)).OrderByDescending(s => t.Check == Check.FirstState && s.First).FirstOrDefault().Label ?? "states " + string.Join(',', ids.Order());
    }

    /// <summary>A set of coat ids in words that read back as that set: a coat name when the reader reads that name (for the rule's species) as ids all in the set, else `coat <id>` (the game's names are shared by
    /// several ids, and a species may use a name for others).</summary>
    static string CoatWords(IEnumerable<long> ids, IEnumerable<long> animals)
    {
        var held = ids.ToHashSet();
        var words = new List<string>();
        foreach (var name in held.Select(CoatName).Distinct())
            if (Reader.CoatIds(name.ToLowerInvariant(), animals) is { Length: > 0 } of && of.All(held.Contains))
                words.Add(name);
        held.ExceptWith(words.SelectMany(w => Reader.CoatIds(w.ToLowerInvariant(), animals)));
        words.AddRange(held.Order().Select(i => "coat " + i));
        return Names(words);
    }

    /// <summary>One condition in words, with names instead of ids; `animals` are the species a coat word is read for.</summary>
    string Describe(Test t, IEnumerable<long>? animals = null) => t.Check switch
    {
        Check.Weapon => "weapon: " + WeaponNames(t.Ids!) + (t.When is { Count: > 0 } when
            ? "; weapon barrels: " + string.Join(" | ", when.GroupBy(w => ItemName(w.Key)).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} = {ItemNames(g.SelectMany(w => w.Value).Distinct())}")) : ""),
        Check.Ammo => "ammunition: " + ItemNames(t.Ids!),
        Check.NotAmmo => "not ammunition: " + ItemNames(t.Ids!),
        Check.Scope => t.Ids is null ? "any sight" : "sight: " + ItemNames(t.Ids),
        Check.NoScope => "no sight",
        Check.Permitted => "permitted",
        Check.OneShot => "one shot",
        Check.Organ => "organs, one of: " + string.Join(" | ", t.Ids!.Order().Select(Mask)),
        Check.OrganOnly => "organs only: " + Mask(t.Ids!.Aggregate(0L, (a, m) => a | m)),
        Check.OrganAvoid => "avoids: " + Names(t.Ids!.Select(Mask)),
        Check.Value => "harvest value: " + Bounds(t),
        Check.Distance => "distance: " + Bounds(t) + " m",
        Check.Weight => "weight: " + Bounds(t) + " kg",
        Check.Score => "score: " + Bounds(t),
        Check.Points => "typical points: " + Bounds(t),
        Check.Beard => "beard: " + Bounds(t) + " mm",
        Check.Spurs => "spurs: " + Bounds(t) + " mm",
        Check.Tusks => "tusks: " + Bounds(t) + " mm",
        Check.Place => "place: " + t.Place,
        Check.State or Check.FirstState => (t.Check == Check.FirstState ? "first state: " : "state: ") + StateNames(t),
        Check.NotState => "not state: " + StateNames(t),
        Check.Pose => "pose: " + Names(t.Ids!.Select(i => i is >= 0 and < 3 ? PoseNames[i] : "pose " + i)),
        Check.Stand => "stand: " + Names(t.Ids!.Select(i => i is >= 0 and < 7 ? StandNames[i] : "stand " + i)),
        Check.Reserve => "reserve: " + Names(t.Ids!.Select(i => reserves.GetValueOrDefault(i) ?? "reserve " + i)),
        Check.Named => double.IsInfinity(t.X) ? "named animal, no place" : $"named animal near ({Num(t.X)}, {Num(t.Z)}) m" + (t.Herd > 1 ? $", {t.Herd} animals" : "") + Weights(t) + (t.Place is not null ? ", otherwise place " + t.Place : ""),
        Check.Spawn => $"spawn {t.Herd} {SpeciesNames(t.Ids!)} near ({Num(t.X)}, {Num(t.Z)}) m" + Weights(t),
        Check.EachSpecies => $"footprints of each of {SpeciesNames(t.Ids!)} within {t.Radius} m of ({Num(t.X)}, {Num(t.Z)})",
        Check.Species => "species: " + SpeciesNames(t.Ids!),
        Check.Pickup => DescribePresents(t),
        Check.Clue => "clues: " + (t.Ids!.Count == 0 ? "any" : Names(t.Ids.Select(i => ((ClueKind)i).ToString().ToLowerInvariant()))) + " x" + Num(Math.Max(t.Min, 1)),
        Check.Coat => "coat: " + CoatWords(t.Ids!, animals ?? []),
        Check.NotCoat => "not coat: " + CoatWords(t.Ids!, animals ?? []),
        Check.Within => $"in the hunt: {Num(t.Min)}" + (double.IsPositiveInfinity(t.Max) ? "" : $" within {Num(t.Max / 60)} min"),
        Check.Each => $"in the hunt: {Num(t.Min)}, each within {Num(t.Max / 60)} min of the one before",
        Check.SameShot => $"in the hunt: {Num(t.Min)} killed by one shot",
        Check.Different => $"in the {(t.Across ? "mission" : "hunt")}: {Num(t.Min)} different animals" + (double.IsPositiveInfinity(t.Max) ? "" : $" within {Num(t.Max / 60)} min"),
        _ => t.Check.ToString().ToLowerInvariant(),
    };

    public static string CoatName(long id) => id >= 0 && id < Reader.CoatNames.Length ? Reader.CoatNames[id] : "coat " + id;
    /// <summary>The coat ids a coat name or word means in a mission title (for the animals of the objective, none: any).</summary>
    public static long[] CoatIds(string word, params long[] animals) => Reader.CoatIds(word, animals);

    /// <summary>The rule of every objective in words, one line each, sorted by mission and objective: `mission 1 objective 0: <title> => <kind>; <species>; <gender>; ordered; <conditions>`, the
    /// conditions sorted; an objective not understood has `not understood, left over: <words>` before the conditions it did read; an overridden one (`mission_rules.json`, whose entries are
    /// written in these words) has `(override)` after its id.</summary>
    public IEnumerable<string> RuleLines() => missions.Values.OrderBy(m => m.Id).SelectMany(m => m.Objectives.OrderBy(o => o.Id).Select(o => RuleLine(m, o)));

    /// <summary>What every objective's rule judges by, one line each in the order of <see cref="RuleLines"/>, written from the rule itself and not from its printed words: the kind, species, gender, order, `together`, the zone
    /// (point, reserves, places), the words an arrival is also met by (only a rule with no `place` condition has them) and every condition with its numbers, ids and, for a weapon of two classes, the ammunition it counts with.
    /// Two rules with equal lines give every event the same verdict: the check that a printed rule reads back as the same rule compares these.</summary>
    public IEnumerable<string> RuleShapes() => missions.Values.OrderBy(m => m.Id).SelectMany(m => m.Objectives.OrderBy(o => o.Id).Select(o => $"mission {m.Id} objective {o.Id}: {Shape(o.Rule)}"));

    static string Shape(Rule r)
    {
        static string Ids(IEnumerable<long>? ids) => ids is null ? "-" : string.Join(',', ids.Order());
        static string Num(double d) => d.ToString("R", CultureInfo.InvariantCulture);
        static string Of(Test t) => string.Join(':', t.Check, Num(t.Min), Num(t.Max), t.Check == Check.OrganOnly ? Ids([t.Ids!.Aggregate(0L, (a, m) => a | m)]) : Ids(t.Ids), t.Place ?? "-", t.Across, t.Count,  // organs only: the masks are one together
            t.When is null ? "-" : string.Join(';', t.When.OrderBy(w => w.Key).Select(w => $"{w.Key}={Ids(w.Value)}")), t.Kg);
        var species = r.Species ?? (r.Tests ?? []).Where(t => t.Check == Check.Species && t.Ids is { Count: 1 }).Select(t => (long?)t.Ids!.Single()).FirstOrDefault();  // one species is the rule's whatever way it was made
        var tests = (r.Tests ?? []).Where(t => !(t.Check == Check.Species && t.Ids is { Count: 1 } && species is not null)).ToArray();
        var zone = r.Zone is { } z ? $"{(z.Point is { } p ? $"{Num(Math.Round(p.X, 3))},{Num(Math.Round(p.Z, 3))}" : "-")}/{Ids(z.Reserves)}/{string.Join(',', z.Places.Order(StringComparer.Ordinal))}" : "-";  // a point from a title in thousands of metres carries float noise below a millimetre: printed rounded
        var arrive = r.Kind == Kind.Arrive;  // an arrival is met by its place: no species or gender
        return string.Join('|', r.Kind, !arrive ? species?.ToString(CultureInfo.InvariantCulture) ?? "-" : "-", !arrive ? r.Gender?.ToString(CultureInfo.InvariantCulture) ?? "-" : "-", r.Ordered, r.After?.ToString(CultureInfo.InvariantCulture) ?? "-", r.Together, r.Asks, r.Unknown, zone,
            r.Kind == Kind.Arrive && !tests.Any(t => t.Check == Check.Place) ? r.Text : "-", string.Join(';', tests.Select(Of).Order(StringComparer.Ordinal)));
    }

    string RuleLine(MissionDef m, Objective o)
    {
        var r = o.Rule;
        var parts = new List<string> { r.Kind.ToString().ToLowerInvariant() };
        if (r.Unknown || r.Kind == Kind.Other || NoPlaceMeets(r))
            parts.Add("not understood, left over: " + (r.Kind is Kind.Other or Kind.Arrive ? r.Text : r.Left));
        if (r.Species is { } s && r.Kind is Kind.Harvest or Kind.Spot or Kind.Track) parts.Add("species: " + SpeciesName(s));
        if (r.Gender is { } g) parts.Add(g == 1 ? "female" : "male");
        if (r.After is { } after) parts.Add($"after objective {after}");
        else if (r.Ordered) parts.Add("ordered");
        else if (unordered.Contains((m.Id, o.Id))) parts.Add("unordered");
        if (r.Together) parts.Add("together");
        var animals = r.Species is { } own ? new[] { own } : (r.Tests ?? []).Where(t => t.Check == Check.Species).SelectMany(t => t.Ids!).ToArray();  // the species a coat word is read for, as the file's entry does
        parts.AddRange((r.Tests ?? []).Select(t => Describe(t, animals)).Order(StringComparer.Ordinal));
        if (r.Zone?.Point is { } p) parts.Add($"within 200 m of ({Num(p.X)}, {Num(p.Z)})");
        if (r.Zone is { Places.Length: > 0 } zone) parts.Add("places: " + string.Join(", ", zone.Places.Order(StringComparer.Ordinal)));
        return $"mission {m.Id} objective {o.Id}{(overridden.Contains((m.Id, o.Id)) ? " (override)" : "")}: {o.Title} => {string.Join("; ", parts)}";
    }

    /// <summary>What a finished objective keeps of its rule (`missions.rules`): a hash of its line of `coverage --rules`, so an audit can tell a rule that changed since from one that did not.</summary>
    string Fingerprint(MissionDef m, Objective o) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(RuleLine(m, o))))[..16];

    /// <summary>Warnings, one line each, where a rule disagrees with the data its mission carries beside the titles; a lead to look at, not an error. In order: `weapons` (the mission's `weapons`
    /// list has a weapon of the family of one the objectives accept, which none accepts), `description` (the `desc` names a weapon or an ammunition no objective accepts while the
    /// objectives name others), `species` (a rule accepts no species of the mission's `species` list), `never met` (a condition no event can meet) and, with `spawn_named_animals`, `spawn` (a `spawn` clause that places nothing); each by mission, then objective.
    /// A `weapons` warning must not be fixed blindly: a mission's `weapons` is the missions page's filter and is wider than the titles for some missions.</summary>
    public IEnumerable<string> RuleWarnings()
    {
        var found = new List<(long Mission, long Objective, int Kind, string Text)>();
        foreach (var d in Arr(G(application, "missions", null)).OfType<JsonObject>().Where(d => TryKey(d["id"], out _)).OrderBy(d => Py.L(d["id"])))
        {
            if (!missions.TryGetValue(Py.L(d["id"]), out var m))
                continue;
            var read = m.Objectives.Where(o => o.Rule.Kind == Kind.Harvest && !o.Rule.Unknown).ToList();
            // the names of the items the objectives name (those that ask nothing of the item do not count); null when none does
            HashSet<string>? Accepted(Check check, Func<long, string> name) =>
                read.SelectMany(o => o.Rule.Tests!.Where(t => t.Check == check).SelectMany(t => t.Ids!)).Select(name).ToHashSet() is { Count: > 0 } named ? named : null;
            string Weapon(long id) => Reader.Words(ItemName(id));
            string Ammo(long id) => Reader.Core(ItemName(id));
            var (weaponsAccepted, ammoAccepted) = (Accepted(Check.Weapon, Weapon), Accepted(Check.Ammo, Ammo));

            if (weaponsAccepted is not null)
                foreach (var name in Ids(d["weapons"]).Select(Weapon).Where(n => !weaponsAccepted.Contains(n) && weaponsAccepted.Any(a => Related(a, n))).Distinct())
                    found.Add((m.Id, -1, 0, $"warning weapons: mission {m.Id}: the weapons list has \"{name}\", which no objective accepts, and objectives accept {Quoted(weaponsAccepted.Where(a => Related(a, name)))}"));

            var desc = " " + Reader.Words(Unmarked(Py.Str(G(d, "desc", "")))) + " ";
            IEnumerable<string> Named(int category, Func<long, string> name, HashSet<string>? accepted)
            {
                if (accepted is null)
                    yield break;
                var all = items.Where(i => Py.IsNum(i.Value["cat"]) && Py.L(i.Value["cat"]) == category).Select(i => name(i.Key))
                    .Where(n => n.Length > 0 && desc.Contains(" " + n + " ", StringComparison.Ordinal)).Distinct().ToList();
                foreach (var n in all.Where(n => !accepted.Contains(n) && !all.Any(o => o != n && (" " + o + " ").Contains(" " + n + " ", StringComparison.Ordinal))))
                    yield return n;  // the longest names only: `recurve bow` inside `heavy recurve bow` is not another weapon
            }
            foreach (var name in Named(1, Weapon, weaponsAccepted).Concat(Named(3, Ammo, ammoAccepted)).Order(StringComparer.Ordinal))
                found.Add((m.Id, -1, 1, $"warning description: mission {m.Id}: the description names \"{name}\", which no objective accepts, while objectives name other items"));

            var listed = Ids(d["species"]).Select(x => x % 100).ToHashSet();
            foreach (var o in m.Objectives.OrderBy(o => o.Id))
            {
                var r = o.Rule;
                if (r.Kind is Kind.Harvest or Kind.Spot or Kind.Track && !r.Unknown && listed.Count > 0
                    && (r.Tests?.FirstOrDefault(t => t.Check == Check.Species)?.Ids ?? (r.Species is { } s ? new HashSet<long> { s } : null)) is { } accepts && !accepts.Overlaps(listed) && !IsExcept(accepts))  // `any animal except <species>` leaves the mission's own out on purpose
                    found.Add((m.Id, o.Id, 2, $"warning species: mission {m.Id} objective {o.Id}: the rule accepts {SpeciesNames(accepts)}, none of the mission's species ({SpeciesNames(listed)})"));
                if (placesNamedAnimals && !r.Unknown && r.Tests?.Any(t => t.Check == Check.Spawn) == true && !(NamedAnimalOf(r) is { } group && namedPopulations.ContainsKey(group)))
                    found.Add((m.Id, o.Id, 4, $"warning spawn: mission {m.Id} objective {o.Id}: the spawn places nothing (it needs one reserve: a \"reserve\" condition or a mission with one reserve, and a free place among its {NamedSlots})"));
                if (!r.Unknown)
                    foreach (var t in r.Tests ?? [])
                        if (Never(t) is { } why)
                            found.Add((m.Id, o.Id, 3, $"warning never met: mission {m.Id} objective {o.Id}: {why}"));
            }
        }
        return found.OrderBy(w => w.Mission).ThenBy(w => w.Kind).ThenBy(w => w.Objective).ThenBy(w => w.Text, StringComparer.Ordinal).Select(w => w.Text);
    }

    static string Quoted(IEnumerable<string> names) => string.Join(", ", names.Distinct().Order(StringComparer.Ordinal).Select(n => "\"" + n + "\""));

    /// <summary>Are two item names of one family: all the words of one are in the other (`recurve bow` and `heavy recurve bow`)?</summary>
    static bool Related(string a, string b)
    {
        var (x, y) = (a.Split(' '), b.Split(' '));
        return x.All(y.Contains) || y.All(x.Contains);
    }

    /// <summary>Why no event can meet the condition, or null: no id is accepted, the lower bound is above the upper one, a named animal has no place (it needs a `special` other than 0, which
    /// the game never sends).</summary>
    string? Never(Test t) =>
        t.Check == Check.Spawn ? null  // its point is no bound
        : t.Check == Check.Named ? double.IsInfinity(t.Min) ? "a named animal without a place" : null
        : t.Check is not (Check.Clue or Check.NotAmmo or Check.NotState or Check.NotCoat) && t.Ids is { Count: 0 } ? Describe(t) + " accepts nothing"
        : t.Min > t.Max ? Describe(t) + ": the lower bound is above the upper one" : null;
}
