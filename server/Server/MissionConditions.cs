// What a mission objective's title asks of a harvest beyond its kind: the species (when it names several or a short name), the weapon, ammunition or sight, the
// shot and the organs it may or may not hit, the harvest value, the distance, the score, the weight, the animal's state and coat, the player's stance and stand, the reserve,
// a named animal. The title is the objective's only definition (docs/server.md,
// "Missions"), so <see cref="Reader"/> reads those conditions from its English words; a title with words it does not understand is `Unknown`, and an unknown
// objective is never met. The checks run over the events of the kill (<see cref="Kill"/>).
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

public sealed partial class State
{
    enum Check
    {
        Weapon, Ammo, NotAmmo, Permitted, OneShot, Organ, OrganOnly, OrganAvoid, Value, Distance, Weight, Score, Points, State, NotState, FirstState, Pose, Stand, Scope, NoScope, Reserve, Named, Species, Clue, Coat, NotCoat,
        Beard, Spurs, Tusks, Place, Within, Each, SameShot, Different, EachSpecies, Spawn, Pickup
    }

    /// <summary>One condition. `Min` and `Max` bound a number (an open bound is the next number up or down); `Ids` are the accepted ids (species, weapon, ammunition, sight,
    /// animal state, stance, stand `location`, reserve, coat), the refused ones (`NotAmmo`, `NotState`, `NotCoat`) or, for the organ checks, the bit masks: `Organ` is met when the killing shot went
    /// through all the organs of one mask, `OrganOnly` when every shot's organs are within the masks together, `OrganAvoid` when no shot touched one. `Clue` is met by a clue of one of the
    /// kinds in `Ids` (none: any clue) when the animal has `Min` clues of those kinds in its hunt. `Within`, `Each`, `SameShot` and `Different` are met when the event is the `Min`-th of its hunt
    /// that meets the rule's other conditions, `Max` the seconds they may span (<see cref="Sequenced"/>). `Across` (`Different` only) counts the animals of every hunt since the mission was activated,
    /// not of one hunt: an animal's number is reused by the next hunt, so the same number in two hunts is two animals. `Place` is met when the player was in the place the game names `Place`.</summary>
    sealed record Test(Check Check, double Min = double.NegativeInfinity, double Max = double.PositiveInfinity, HashSet<long>? Ids = null, string? Place = null, bool Across = false, string? Basis = null, Dictionary<long, HashSet<long>>? When = null, long Count = 1)
    {
        /// <summary>`Spawn`: the whole kilograms the game draws each animal's weight from; (0, 0): the game's free roll.</summary>
        public (long Min, long Max) Kg { get; init; }
        // `Named`, `EachSpecies` and `Spawn` carry a point in `Min` and `Max` and a number in `Count`: these name them (`Min` is infinite for a named animal with no place)
        public double X => Min;
        public double Z => Max;
        /// <summary>`Named` and `Spawn`: the animals of the group the server places (1: one animal).</summary>
        public long Herd => Count;
        /// <summary>`EachSpecies`: the metres around the point a footprint is found within.</summary>
        public long Radius => Count;
    }

    /// <summary>How the weapons of a `Weapon` test (its `Basis`) were chosen, as the weapon tables print it: a class (`any bow`), the weapons the title names (each with its whole weapon family),
    /// both, every weapon but the ones the title refuses, or, from the operator's file only, a finish named exactly (`Test Pistol (Festive)`).</summary>
    static class WeaponBasis
    {
        public const string Class = "class", Name = "named weapon", NameAndClass = "named weapon + class", AllBut = "any weapon but", Finish = "named finish";
    }

    /// <summary>An event of a sequence: its id, when the server received it (null before schema 14), its kill, the first event of the hunt it is in and its <see cref="Hand"/>.</summary>
    sealed record Step(long Id, double? Ts, Kill Kill, long Hunt, Hand Hand = Hand.Own);

    /// <summary>A kill as the conditions see it: its harvest (event 3) and spawn (event 7), its hits (event 1, in order; a spot's own event 11), the reserve of the hunt it
    /// happened in, and, when asked for, whether a hit was not permitted, the score, its trophy event (22; {} when it has none) and whether the player was in a place the game names.
    /// A clue has its own event (12) and, when asked for, the clues of its animal in its hunt up to it. `Id` is its stored event; `Steps` the harvests (a clue: the clues) of its hunt up to it.</summary>
    sealed class Kill(JsonObject e3, JsonObject e7, Func<List<JsonObject>> hits, long? reserve, Func<(bool Disqualified, double? Score)> scored, Func<JsonObject>? trophy = null,
                      JsonObject? e12 = null, Func<List<(long Id, JsonObject Body)>>? clues = null, long id = 0, Func<long, bool, List<Step>>? steps = null, Func<string, bool>? region = null, Func<bool>? possessed = null)
    {
        public readonly JsonObject E3 = e3, E7 = e7, E12 = e12 ?? new();
        public readonly long? Reserve = reserve;
        public readonly long Id = id;
        public readonly Lazy<List<JsonObject>> Hits = new(hits);
        public readonly Lazy<List<(long Id, JsonObject Body)>> Clues = new(clues ?? (() => []));
        public readonly Lazy<(bool Disqualified, double? Score)> Scored = new(scored);
        public readonly Lazy<JsonObject> Trophy = new(trophy ?? (() => new JsonObject()));
        /// <summary>Is its animal possessed by the seasonal event of its hunt, as the kill rule decides it (<see cref="KindOf"/>)? What the coat word `Halloween` asks beyond the event's coats.</summary>
        public readonly Lazy<bool> Possessed = new(possessed ?? (() => false));
        readonly Dictionary<(long, bool), List<Step>> runs = [];
        readonly Dictionary<string, bool> places = [];

        /// <summary>The harvests (a clue: the clues) of its hunt (`across`: of every hunt) after event `after` up to this one, in order, this one last.</summary>
        public List<Step> Steps(long after, bool across = false) => runs.TryGetValue((after, across), out var r) ? r : runs[(after, across)] = steps?.Invoke(after, across) ?? [];

        /// <summary>Was the player in the place `name` (<see cref="InPlace"/>)?</summary>
        public bool In(string name) => places.TryGetValue(name, out var r) ? r : places[name] = region?.Invoke(name) ?? false;
    }

    static double? NumOf(JsonObject? o, string key) => o is not null && Py.IsNum(o[key]) ? Py.D(o[key]) : null;

    /// <summary>Is the animal within 1000 m of the place (x, z in metres)? Its position is where its last hit found it, else where its spawn was sent from.
    /// ponytail: the radius is a guess at "by the large beach"; a title's place has no extent.</summary>
    static bool Near(Kill k, double x, double z, double radius = 1000)
    {
        var at = k.Hits.Value.LastOrDefault() is { } hit && NumOf(hit, "x") is not null ? hit : k.E7;
        return NumOf(at, "x") is { } ax && NumOf(at, "z") is { } az && Math.Sqrt((ax - x) * (ax - x) + (az - z) * (az - z)) <= radius;
    }

    static bool In(Test t, double? v) => v is { } x && x >= t.Min && x <= t.Max;

    /// <summary>The number a threshold test compares with its bounds: the harvest value, the distance of the killing shot in metres, the weight in kilograms, the score, the typical
    /// points (a female has none), and from the trophy event a turkey's beard and the shorter of its spurs (thousandths of a millimetre as sent: millimetres) and a boar's shorter tusk
    /// (the length of the first point of each side, in millimetres); null for another test, or when the kill does not have it.</summary>
    // A turkey hen sends no trophy event (none of 221 seen), so an objective for a hen with a beard cannot be judged.
    static double? Measured(Test t, Kill k) => t.Check switch
    {
        Check.Value => NumOf(k.E3, "harvest_value"),
        Check.Distance => NumOf(k.Hits.Value.LastOrDefault(), "distance_cms") / 100,
        Check.Weight => NumOf(k.E7, "weight_grams") / 1000,
        Check.Score => k.Scored.Value.Score,
        Check.Points => NumOf(k.E7, "gender") != 1 ? TypicalPoints(k.E3, k.Trophy.Value) : null,  // a female never has the rack a title asks for
        Check.Beard => NumOf(k.Trophy.Value, "beard") / 1000,
        Check.Spurs => NumOf(k.Trophy.Value, "left_spur") is { } left && NumOf(k.Trophy.Value, "right_spur") is { } right ? Math.Min(left, right) / 1000 : null,
        Check.Tusks => Tusk(k.Trophy.Value, "left_antler") is { } left && Tusk(k.Trophy.Value, "right_antler") is { } right ? Math.Min(left, right) : null,
        _ => null,
    };

    // a tusk is the first point (type 0) of its side of the trophy event, its length as sent (the score scales it by the species' scale factor)
    static double? Tusk(JsonObject e22, string side) =>
        e22[side] is JsonObject s && s["points"] is JsonArray points && points.OfType<JsonObject>().FirstOrDefault(p => NumOf(p, "type") == 0) is { } tusk ? NumOf(tusk, "length") : null;

    /// <summary>Does the coat test name `Halloween`? It is met by the event's coats and by an animal the kill rule makes possessed (a female axis deer has no event coat).</summary>
    static bool IsHalloween(Test t) => t.Ids!.IsSupersetOf(Reader.Halloween);

    /// <summary>Is the animal `e7` of the event row `eventId` possessed in its hunt by a Halloween event: the decision of the kill rule (<see cref="KindOf"/>); an undecided hunt (the schema-41 step could not tell) proves nothing.
    /// ponytail: the word is read for any event named `halloween_*`; another event kind would need its own word (the only event today is `halloween_2026`).</summary>
    Func<bool> PossessedAt(Db con, JsonObject e7, long eventId) =>
        () => KindOf(e7["species"], e7["texture"], HuntEvent(con, eventId)) is ({ } ev, not "undecided") && ev.StartsWith("halloween", StringComparison.Ordinal);

    static bool Meets(Test t, Kill k, long after = 0, Rule? rule = null)
    {
        var hits = k.Hits.Value;
        var (first, last) = (hits.FirstOrDefault(), hits.LastOrDefault());  // the killing hit is the last: the weapon, ammunition, distance, stand and state are its
        bool Has(double? v) => v is { } x && t.Ids!.Contains((long)x);
        return t.Check switch
        {
            Check.Weapon => Has(NumOf(last, "weapon_id")) && (t.When is null || NumOf(last, "weapon_id") is not { } w || !t.When.TryGetValue((long)w, out var with) || NumOf(last, "ammunition_id") is { } am && with.Contains((long)am)),
            Check.Ammo => Has(NumOf(last, "ammunition_id")),
            Check.NotAmmo => NumOf(last, "ammunition_id") is { } ammunition && !t.Ids!.Contains((long)ammunition),
            Check.Permitted => !k.Scored.Value.Disqualified,
            Check.OneShot => hits.Count == 1,
            Check.Organ => NumOf(last, "organ2") is { } bits && t.Ids!.Any(m => ((long)bits & m) == m),
            Check.OrganOnly => hits.Count > 0 && hits.All(h => NumOf(h, "organ2") is > 0 and var b && ((long)b & ~t.Ids!.Aggregate(0L, (a, m) => a | m)) == 0),
            Check.OrganAvoid => hits.Count > 0 && hits.All(h => NumOf(h, "organ2") is { } b && t.Ids!.All(m => ((long)b & m) == 0)),
            Check.Value or Check.Distance or Check.Weight or Check.Score or Check.Points or Check.Beard or Check.Spurs or Check.Tusks => In(t, Measured(t, k)),
            Check.State => Has(NumOf(last, "animal_state")),
            Check.NotState => NumOf(last, "animal_state") is { } state && !t.Ids!.Contains((long)state),
            Check.FirstState => Has(NumOf(first, "animal_state")),
            // prone (2) is confirmed by stored events; which of 0 and 1 is standing and which crouching they don't tell
            Check.Pose => NumOf(last, "pose") is { } pose && t.Ids!.Contains((long)pose & 15),  // the low nibble: 0 stand, 1 crouch, 2 prone
            Check.Stand => Has(NumOf(last, "location")),
            Check.Scope => NumOf(last, "scope_id") is { } scope && scope != -1 && (t.Ids is null || t.Ids.Contains((long)scope)),
            Check.NoScope => NumOf(last, "scope_id") == -1,
            Check.Reserve => k.Reserve is { } r && t.Ids!.Contains(r),
            Check.Place => k.In(t.Place!),
            // an animal the server placed (<see cref="PlaceNamedAnimals"/>) is met by an animal of its population; else the player's place when the test has one (the operator's `otherwise place`), a title with a place is met by its species (and gender) there, one without a place by an animal that carries `special`
            // `special` was 0 for every stored animal, so what another value means is unknown. 500 m here is half the usual radius; why is not recorded.
            Check.Named => t.Ids is not null ? NumOf(k.E7, "population") is { } population && t.Ids.Contains((long)population) : t.Place is not null ? k.In(t.Place) || Near(k, t.X, t.Z, 500) : double.IsInfinity(t.X) ? NumOf(k.E7, "special") is { } special && special != 0 : Near(k, t.X, t.Z),
            Check.Species => AnimalOf(k.E7, Py.IsNum(k.E3["extended_species"]) ? k.E3["extended_species"] : k.E7["species"]).Species is { } species && t.Ids!.Contains(species),
            Check.Clue => rule is { OrSpot: true } && k.E12.Count == 0 /* a spot, not a clue */ || ClueIs(t, k.E12, k.E7) && (t.Min <= 1 || CluesOf(t, k, after) >= t.Min),
            Check.Coat => Has(NumOf(k.E7, "texture")) || IsHalloween(t) && k.Possessed.Value,
            Check.NotCoat => NumOf(k.E7, "texture") is { } coat && !t.Ids!.Contains((long)coat) && !(IsHalloween(t) && k.Possessed.Value),  // an animal with no spawn has no coat: it is no other coat either
            Check.Within or Check.Each or Check.SameShot or Check.Different => rule is not null && Sequenced(t, k, after, rule).Count >= t.Min,
            // a clue of footprints of each of the species, each within the radius of the point, in the mission (since `after`); the clue met now is one of them
            Check.EachSpecies => t.Ids!.Any(s => FootprintNear(k, s, t)) && t.Ids!.All(s => k.Steps(after, true).Any(st => FootprintNear(st.Kill, s, t))),
            Check.Spawn => true,  // places animals (<see cref="PlaceNamedAnimals"/>), judges nothing
            _ => false,
        };
    }

    /// <summary>Is `k` a clue of footprints of the species `species` found within the test's radius of its point?</summary>
    static bool FootprintNear(Kill k, long species, Test t) =>
        AnimalOf(k.E7, k.E7["species"]).Species == species && ClueKindOf(k.E12, species) == ClueKind.Footprints
        && NumOf(k.E12, "x") is { } x && NumOf(k.E12, "z") is { } z && Math.Sqrt((x - t.X) * (x - t.X) + (z - t.Z) * (z - t.Z)) <= t.Radius;

    /// <summary>Does the kill meet every condition of the rule (an unknown one never)? `after` is the last event the mission's progress is not owed from: the clues a count adds up and the
    /// harvests a sequence counts are later. The sequences come last in the tests, so they are counted only for a kill that meets the rest.</summary>
    static bool Meets(Rule rule, Kill k, long after = 0) => !rule.Unknown && (rule.Tests ?? []).All(t => Meets(t, k, after, rule));

    static bool IsSequence(Check c) => c is Check.Within or Check.Each or Check.SameShot or Check.Different;

    /// <summary>The clues of the kill's animal in its hunt, after event `after`, up to this one, that the clue test accepts.</summary>
    static int CluesOf(Test t, Kill k, long after) => k.Clues.Value.Count(c => c.Id > after && ClueIs(t, c.Body, k.E7));

    /// <summary>Does the condition count up to its `Min` over several events: a sequence, or more than one clue of an animal?</summary>
    static bool IsCount(Test t) => (IsSequence(t.Check) || t.Check == Check.Clue) && t.Min > 1;

    /// <summary>The condition whose count an objective shows; null for a rule that counts nothing, which stays done or not done, and for one with two counted conditions (`3 tracks from a second Deer`), which one number cannot tell.</summary>
    static Test? CountOf(Rule r)
    {
        Test? counted = null;
        foreach (var t in r.Unknown ? [] : r.Tests ?? [])
            if (IsCount(t))
            {
                if (counted is not null)
                    return null;
                counted = t;
            }
        return counted;
    }

    /// <summary>What one event says of a counted objective: how far it got (`Count` of the condition's `Min`), and for a condition with a time window the second each counted event, or animal, stops counting at (`Until`).</summary>
    sealed record Reading(int Count, double[]? Until);

    /// <summary>The count the judge makes of this kill for the rule's counted condition (<see cref="CountOf(Rule)"/>); null when the rule counts nothing or another of its conditions refuses the kill, which
    /// then leaves the count as it was. The kill's species and gender are the caller's (<see cref="Recorded.Read"/>).</summary>
    static Reading? ReadingOf(Rule rule, Kill k, long after)
    {
        if (CountOf(rule) is not { } counted)
            return null;
        foreach (var t in rule.Tests!)
            if (!IsCount(t) ? !Meets(t, k, after, rule) : t.Check == Check.Clue && !ClueIs(t, k.E12, k.E7))
                return null;
        if (counted.Check == Check.Clue)
            return new(CluesOf(counted, k, after), null);
        var steps = Sequenced(counted, k, after, rule);
        if (double.IsPositiveInfinity(counted.Max) || steps.Count == 0)
            return new(steps.Count, null);
        // a chain (`Each`) goes on from its last event alone; a window loses its events one by one
        return new(steps.Count, [.. steps.Select(s => (counted.Check == Check.Each ? steps[^1] : s).Ts).OfType<double>().Select(ts => ts + counted.Max + Grace)]);
    }

    const double Grace = 10;  // seconds: events reach the server in batches some seconds after they happen

    /// <summary>The events of the sequence a test asks for that this one ends, in order (their number is what the test compares). Of the harvests (a clue: the clues) of its hunt after the event `after` that meet the rule's other conditions (its
    /// species, gender and tests), this one included: `Within` takes those received at most `Max` seconds before it, `Each` those that lead to it each at most `Max`
    /// seconds after the one before, `SameShot` those whose killing hit has its killing hit's `shot_id`, `Different` the latest clue of each animal among those received at most `Max` seconds before it.
    /// A window gets 10 seconds of grace; an event with no time (before schema 14) is within none. An earlier harvest counts only when its hand counts for the objective (<see cref="Counts"/>): a mission's objective counts no harvest another member picked up (#2000).</summary>
    static List<Step> Sequenced(Test t, Kill k, long after, Rule rule)
    {
        var steps = k.Steps(after, t.Across);
        if (steps.LastOrDefault() is not { } self || self.Id != k.Id)
            return [];
        var such = steps.Where(s => s.Id == k.Id || Counts(rule, s.Hand) && Such(rule, s.Kill, after)).ToList();
        bool InWindow(Step s) => double.IsPositiveInfinity(t.Max) || s.Ts >= self.Ts - t.Max - Grace;
        switch (t.Check)
        {
            case Check.Each:
                var first = such.Count - 1;
                while (first > 0 && such[first].Ts - such[first - 1].Ts <= t.Max + Grace)
                    first--;
                return such[first..];
            case Check.SameShot:
                return ShotOf(k) is { } shot ? such.FindAll(s => ShotOf(s.Kill) == shot) : [];
            case Check.Different:
                return [.. such.Where(InWindow).GroupBy(s => (s.Hunt, NumOf(s.Kill.E12, "individual") ?? NumOf(s.Kill.E7, "individual"))).Select(g => g.Last())];
            default:
                return such.FindAll(InWindow);
        }
    }

    /// <summary>The shot that killed: the killing hit's `shot_id`.</summary>
    static double? ShotOf(Kill x) => NumOf(x.Hits.Value.LastOrDefault(), "shot_id");

    /// <summary>Does an earlier event of a sequence meet the rule's species, gender and conditions but the sequences?</summary>
    static bool Such(Rule rule, Kill k, long after) =>
        AnimalOf(k.E7, Py.IsNum(k.E3["extended_species"]) ? k.E3["extended_species"] : k.E7["species"]) is var (species, gender)
        && (rule.Species is null || rule.Species == species) && (rule.Gender is null || rule.Gender == gender) && (rule.Tests ?? []).All(t => IsSequence(t.Check) || Meets(t, k, after));

    /// <summary>The reserve of the hunt an event happened in: the latest hunt that started before it.</summary>
    // A hunt opened by a connect with no launch before it (rare) records no reserve: its harvests, spots and clues then meet no objective of a mission that lists reserves.
    static long? ReserveAt(Db con, long eventId) =>
        con.Scalar("SELECT reserve FROM expeditions WHERE account_id = $a AND COALESCE(first_event, 0) < ? ORDER BY id DESC LIMIT 1", eventId) as long?;

    /// <summary>The kill of a harvest (event 3, stored as event `eventId`): its animal's spawn, its hits, its score, its trophy event and the places the player was in at its killing hit are
    /// read from the stored events when a condition asks. The animal is the one of that event: individual ids are reused by the next hunt, and two harvests may carry the same JSON.</summary>
    Kill KillOf(Db con, JsonObject e3, long eventId, JsonObject? e7 = null, bool noShapeIsIn = false)
    {
        var (individual, harvest) = (e3["individual"], Py.Dumps(e3));
        e7 ??= SpawnBefore(con, individual, eventId);
        return new(e3, e7, () => HitsBefore(con, individual, eventId), ReserveAt(con, eventId), () =>
        {
            var r = ScoreKill(con, e3, harvest, Trophy, AmmoCheck);
            return (r.Disqualified, Py.IsNum(r.Score) ? Py.D(r.Score) : null);
        }, () => TrophyOf(con, individual, eventId), id: eventId, steps: (after, across) => StepsOf(con, 3, eventId, after, across, noShapeIsIn), region: place => InPlace(con, place, individual, eventId, shot: true, noShapeIsIn),
            possessed: PossessedAt(con, e7, eventId));
    }

    /// <summary>Was the player in the place `name` at the event `eventId` (a harvest: at its killing hit, the last hit on its animal `individual`)? The game sends an event 101 when the player
    /// enters a place it names (`location_name`, `direction` enter) or leaves it; the latest one of that place in the hunt before decides. For some places it never sends an enter (#2122): with none
    /// in the hunt before the event, the player's position at the event (a harvest: at its killing hit) decides, when the operator's `mission_areas.json` has the place's shape. An enter that comes
    /// later is not looked at, so a stored event is judged the same at the heartbeat and at every later check. `noShapeIsIn`: where a shape would decide and the file has none of the place, the player
    /// was in it (the rollback asks what a missing shape may have confirmed).</summary>
    // Sizes, for judging a complaint: a hunting tower's place is entered within about 30 m of it. The areas of mission titles (`north of ...`, `east of ...`) are in no catalogue; the one named
    // north of a lodge is entered at the line of the tower north of it, so it is the band between the two, not everything north.
    bool InPlace(Db con, string name, JsonNode? individual, long eventId, bool shot, bool noShapeIsIn = false)
    {
        var at = shot ? con.Scalar("SELECT MAX(id) FROM events WHERE account_id = $a AND event = 1 AND individual = ?1 AND id < ?2 AND id > " + AnimalFrom, individual, eventId) as long? : null;
        const string Told = " FROM events WHERE account_id = $a AND event = 101 AND id < ?1 AND id > " + HuntFrom + " AND json_extract(body, '$.location_name') = ?3";
        if (con.Scalar("SELECT json_extract(body, '$.direction')" + Told + " ORDER BY id DESC LIMIT 1", at ?? eventId, eventId, name) as string == "enter")
            return true;
        if (!missionAreas.TryGetValue(name, out var shapes) && !noShapeIsIn || shot && at is null  // a harvest with no hit has no killing hit to stand at
            || con.Scalar("SELECT 1" + Told + " AND json_extract(body, '$.direction') = 'enter' LIMIT 1", at ?? eventId, eventId, name) is not null)  // the game tells of this place: the player had left it
            return false;
        var e = Parse(con.Scalar("SELECT body FROM events WHERE account_id = $a AND id = ?1", at ?? eventId)!);
        return NumOf(e, "player_x") is { } x && NumOf(e, "player_z") is { } z && (shapes is null || shapes.Any(holds => holds(x, NumOf(e, "player_y"), z)));
    }

    // the event id after which the events of the animal `?1` of the event `?2` are: the later of its spawn (the latest event 7 before) and the first event of its hunt
    static readonly string AnimalFrom = $"MAX(COALESCE({SightingId("?1", "?2")}, 0),"
        + " COALESCE((SELECT first_event FROM expeditions WHERE account_id = $a AND COALESCE(first_event, 0) < ?2 ORDER BY id DESC LIMIT 1), 0))";

    /// <summary>The hits (event 1) on the animal of the harvest stored as event `harvestId`, in order.</summary>
    static List<JsonObject> HitsBefore(Db con, JsonNode? individual, long harvestId) =>
        [.. con.Rows("SELECT body FROM events WHERE account_id = $a AND event = 1 AND individual = ?1 AND id < ?2 AND id > " + AnimalFrom + " ORDER BY id", individual, harvestId).Select(r => Parse(r[0]))];

    /// <summary>The trophy event (22) of the animal of the harvest stored as event `harvestId`: the latest one of its individual after its spawn and in its hunt, and before the individual's
    /// next spawn, so the animal of the same number in a later hunt has its own; one sent after the harvest counts. {} when there is none.</summary>
    static JsonObject TrophyOf(Db con, JsonNode? individual, long harvestId) =>
        con.Rows("SELECT body FROM events WHERE account_id = $a AND event = 22 AND individual = ?1 AND id > " + AnimalFrom
            + $" AND id < COALESCE((SELECT MIN(id) FROM events WHERE account_id = $a AND event = 7 AND individual = ?1 AND id > ?2 AND {Facts.AnimalSighting}), 9223372036854775807)"
            + " AND id <= COALESCE((SELECT MIN(first_event) FROM expeditions WHERE account_id = $a AND first_event >= ?2), 9223372036854775807) ORDER BY id DESC LIMIT 1",
            individual, harvestId).Select(r => Parse(r[0])).FirstOrDefault() ?? new JsonObject();

    /// <summary>The typical points of both antlers added (the `points` of the trophy event's `left_antler` and `right_antler`: the main beam and the tines, not the `abnormals`); null for a
    /// kill with no trophy event, a trophy that lacks the list of a side (the total is not known) and a non-typical rack (`extended_species` 100 and up).</summary>
    // Not proven right: no stored event holds a score sheet to compare with (636 of 732 whitetail bucks gave 6, 8, 10 or 12).
    static double? TypicalPoints(JsonObject e3, JsonObject e22)
    {
        var sides = new[] { "left_antler", "right_antler" }.Select(side => e22[side] is JsonObject antler ? antler["points"] as JsonArray : null).ToList();
        return Py.IsNum(e3["extended_species"]) && Py.L(e3["extended_species"]) >= 100 || sides.Any(s => s is null) ? null : sides.Sum(s => s!.Count);
    }

    /// <summary>A spotted animal (event 11, stored as event `eventId`) as a kill with one hit: the spot itself, which carries the player's stand.</summary>
    Kill SpotOf(Db con, JsonObject e11, long eventId, JsonObject e7) =>
        new(new JsonObject(), e7, () => [e11], ReserveAt(con, eventId), () => (false, null), id: eventId, steps: (after, across) => StepsOf(con, 11, eventId, after, across), region: place => InPlace(con, place, null, eventId, shot: false),
            possessed: PossessedAt(con, e7, eventId));

    /// <summary>A found clue (event 12 `e12`, stored as event `eventId`) as a kill with no hit: the reserve of its hunt, its kind, the clues of the same animal in that hunt and the places
    /// the player was in can be checked.</summary>
    Kill ClueOf(Db con, long eventId, JsonObject e12, JsonObject e7, bool noShapeIsIn = false) =>
        new(new JsonObject(), e7, () => [], ReserveAt(con, eventId), () => (false, null), e12: e12, clues: () => ClueEvents(con, e12["individual"], eventId), id: eventId,
            steps: (after, across) => StepsOf(con, 12, eventId, after, across, noShapeIsIn), region: place => InPlace(con, place, null, eventId, shot: false, noShapeIsIn), possessed: PossessedAt(con, e7, eventId));

    // the first event of the hunt that the event `?2` is in (0 before any hunt)
    const string HuntFrom = "COALESCE((SELECT first_event FROM expeditions WHERE account_id = $a AND COALESCE(first_event, 0) < ?2 ORDER BY id DESC LIMIT 1), 0)";

    /// <summary>The clues (event 12) of the animal `individual` in the hunt that event `eventId` is in, up to that event, with their event ids.</summary>
    static List<(long Id, JsonObject Body)> ClueEvents(Db con, JsonNode? individual, long eventId) =>
        [.. con.Rows("SELECT id, body FROM events WHERE account_id = $a AND event = 12 AND individual = ?1 AND id <= ?2 AND id > " + HuntFrom + " ORDER BY id", individual, eventId)
            .Select(r => ((long)r[0], Parse(r[1])))];

    /// <summary>The harvests (`ev` 3) or the clues (12) of the hunt that event `eventId` is in (`across`: of every hunt), after event `after` and up to `eventId`, in order, each with when the
    /// server received it, its kill and its hunt.
    /// ponytail: each event of a hunt reloads the hunt's earlier ones (quadratic in a hunt's harvests, only for an objective with a sequence; across hunts, in the mission's), a per-hunt cache if a replay gets slow.</summary>
    List<Step> StepsOf(Db con, long ev, long eventId, long after, bool across, bool noShapeIsIn = false) =>
        [.. con.Rows("SELECT id, body, ts, COALESCE((SELECT first_event FROM expeditions WHERE account_id = $a AND COALESCE(first_event, 0) < events.id ORDER BY id DESC LIMIT 1), 0), picked, hand FROM events"
            + " WHERE account_id = $a AND event = ?1 AND id <= ?2 AND id > ?3 AND id > " + (across ? "0" : HuntFrom) + " AND " + UnflaggedEvent + " ORDER BY id", ev, eventId, after).Select(r =>  // a flagged harvest is no step
        {
            var (id, e) = ((long)r[0], Parse(r[1]));
            return new Step(id, r[2] as double?, ev == 3 ? KillOf(con, e, id, noShapeIsIn: noShapeIsIn) : ev == 11 ? SpotOf(con, e, id, SpawnBefore(con, e["individual"], id)) : ClueOf(con, id, e, SpawnBefore(con, e["individual"], id), noShapeIsIn), (long)r[3], HandOf(r[4], r[5]));
        })];

    /// <summary>The kinds of clue a title names; `Other` (rooting, water bubbles) no title names, and only a trail takes it.</summary>
    enum ClueKind { Blood, Footprints, Droppings, Call, Bedding, Other }

    static Dictionary<long, ClueKind> ClueTable(params (ClueKind Kind, int[] Types)[] kinds) => kinds.SelectMany(k => k.Types.Select(t => ((long)t, k.Kind))).ToDictionary();

    // The `track_type` of an event 12 by the kind of clue it is. 0 (blood trail), 9 (a heard call) and 12 (bedding) are one id each. The other ids come in pairs of one species' clues: its
    // droppings, then its footprints (a trotting or a fleeing animal leaves the footprints' id too): 1 and 2 for a whitetail, 3 and 4 for a mule deer, 16 and 17 for a moose, 5 and 6 for a
    // turkey, and so on up to 102 and 103 for a wood grouse. 38, 39 and 93 (the European rabbit's droppings and footprints, the wendigo's droppings) are unverified entries that no stored
    // clue carries (the European rabbit left 32 and 33, the wendigo 92 and 69); 88 and 89 were never sent either. The other ids are taken as verified. 20 (rooting) and 31 (water
    // bubbles, the id of nearly every species' bubbles) are `Other`: only a trail's count takes them.
    // Some species leave another species' ids (blacktail and Sitka deer a mule deer's, red deer an elk's): the animal's species tells them apart, never the id.
    // A heard call is recorded far from the player (median 182 m), every other clue at his feet, so no distance check fits calls; snow geese left no call.
    static readonly Dictionary<long, ClueKind> ClueKinds = ClueTable(
        (ClueKind.Blood, [0]), (ClueKind.Call, [9]), (ClueKind.Bedding, [12]), (ClueKind.Other, [20, 31]),
        (ClueKind.Droppings, [1, 3, 5, 7, 10, 14, 16, 18, 23, 25, 32, 34, 36, 38, 40, 44, 56, 58, 60, 62, 64, 66, 68, 70, 78, 80, 82, 84, 88, 92, 93, 94, 96, 98, 100, 102, 104, 106]),
        (ClueKind.Footprints, [2, 4, 6, 8, 11, 15, 17, 19, 21, 22, 24, 26, 28, 33, 35, 37, 39, 41, 45, 57, 59, 61, 63, 65, 67, 69, 71, 73, 79, 81, 83, 85, 89, 95, 97, 99, 101, 103, 105, 107]));

    /// <summary>The kind of the clue of event 12 `e12` by an animal of `species`; null for a whole `track_type` no kind is known for, and for any other value. The red deer's water bubbles (25)
    /// and the wendigo's (32) use the ids of the roe deer's and the rabbits' droppings: those two ids are `Other` for the red deer and the wendigo, and have no kind without a known animal.</summary>
    static ClueKind? ClueKindOf(JsonObject e12, long? species) =>
        NumOf(e12, "track_type") is { } type && type == Math.Floor(type) && (long)type is var id && (id, species) is not (25 or 32, null)
            ? (id, species) is (25, 12) or (32, 58) ? ClueKind.Other : ClueKinds.TryGetValue(id, out var kind) ? kind : null
            : null;

    /// <summary>Is the clue `e12` of the animal `e7` one the test accepts: a clue of one of the kinds named, or of any kind but `Other` when it names none?</summary>
    static bool ClueIs(Test t, JsonObject e12, JsonObject e7) =>
        ClueKindOf(e12, AnimalOf(e7, e7["species"]).Species) is { } kind && (t.Ids!.Count == 0 || t.Ids.Contains((long)kind));

    /// <summary>The species (0 to 99) and gender of an animal: the harvest's `extended_species` (or the spawn's `species`) and the spawn's `gender`.</summary>
    static (long? Species, long? Gender) AnimalOf(JsonObject e7, JsonNode? number) =>
        (Py.IsNum(number) ? Mod100(number) : null, Py.IsNum(e7["gender"]) ? Py.L(e7["gender"]) : null);

    /// <summary>Reads a harvest or spot objective's title into its conditions. The title is folded to lower case without accents or apostrophes; each condition's words are
    /// cut out of it, and what is left after the words that carry no condition (articles, "any", "in the same hunt", the species and gender) makes the objective unknown.</summary>
    sealed class Reader
    {
        const RegexOptions Rx = RegexOptions.CultureInvariant;
        const string Number = @"(?<n>\d+(?:[.,]\d+)?)", MoreWords = "more|higher|greater|further|farther|longer|heavier|over|above", LessWords = "less|lower|closer|under|fewer|shorter|lighter|below";
        const string Gt = "more than|greater than|over|above|beyond|farther than|further than|longer than|heavier than|higher than|exceeding";
        const string Ge = @"(?:(?:at|from) )?a minimum(?: distance)? of|minimum(?: distance)? of|at least|minimum|min";
        const string Lt = "less than|under|below|closer than|shorter than|lighter than|lower than|fewer than";
        const string Le = @"(?:(?:at|from) )?a maximum(?: distance)? of|maximum(?: distance)? of|at most|maximum|up to|within|max";
        const string Metres = @"(?:meters?|metres?|m)", Kilos = "(?:kgs?|kilos?|kilograms?)", Pounds = "(?:lbs?|pounds?)";

        static Regex Quantity(string unit) => new(
            @"(?:(?:from|at)\s+)?(?:(?<gt>" + Gt + ")|(?<ge>" + Ge + ")|(?<lt>" + Lt + ")|(?<le>" + Le + @"))\s+(?:(?:a|an|the|of|distance|weight|range|weighing)\s+)*" + Number + @"\s*" + unit
            + @"\b|" + Number + @"\s*" + unit + @"\b\s+(?:or|and)\s+(?:(?<more>" + MoreWords + ")|(?<less>" + LessWords + @"))\b", Rx);

        static Regex Between(string unit) => new(@"(?:between|(?:(?:at|from)\s+)?(?:a\s+)?range\s+of)\s+(?<a>\d+(?:[.,]\d+)?)\s*(?:" + unit + @"\s*)?(?:and|to|-)\s*(?<b>\d+(?:[.,]\d+)?)\s*" + unit + @"\b", Rx);

        // the number words a title may use for a count (a number of typical points, a number of clues): the index is the number
        static readonly string[] NumberWords = "zero one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen sixteen seventeen eighteen nineteen twenty".Split(' ');

        static readonly Regex
            Verb = new(@"\A\s*(?:harvest|take|kill|spot)\b", Rx),
            Conversion = new(@"\([^)]*(?:approx|\bft\b|feet|\blbs?\b|yards?|\byd\b|miles|\bkg\b|\bm\b)[^)]*\)", Rx),
            Coordinates = new(@"\(\s*x\s*:[^)]*\)", Rx),
            Place = new(@"\(\s*x\s*:\s*(?<x>-?\d+(?:[.,]\d+)?)\s*,?\s*y\s*:\s*(?<y>-?\d+(?:[.,]\d+)?)\s*\)", Rx),
            // `from Tower 8`, `from Tower 1 (the south eastern tower)`, `from Tower 4 (x 8504, y -25)`: a tower by its catalogue name, a note or its place in brackets after it
            TowerName = new(@"\s(?:from|on|at|in)\s+(?:the\s+)?tower\s+(?<n>\d+)(?:\s*\((?:the\s+[a-z ]+?\s+tower|x\s*:?\s*(?<x>-?\d+(?:[.,]\d+)?)\s*,?\s*y\s*:?\s*(?<y>-?\d+(?:[.,]\d+)?))\s*\))?(?=[\s.,]|\z)", Rx),
            Notes = new(@"\b(?:other organs may be hit|to blame it for making the noise|on any map)\b\.?", Rx),
            Gauge = new(@"(\d)\s?ga\b", Rx),
            SameHunt = new(@"\b(?:at any point\s+)?(?:during|in|within|throughout)\s+(?:the\s+|a\s+)?(?:same|one|single)\s+(?:hunt|expedition|session|outing)\b|\bat any point\b", Rx),
            Hundred = new(@"\b(?:at|with|on|of)\s+(?:an?\s+)?100\s?%(?:\s+of)?\s+harvest value", Rx),
            TypicalPoints = Quantity(@"typical\s+points?"), PointCount = new(@"(?<![\w.-])(?<n>\d+)(?:-point|\s?pt)\b(?!\s+score)", Rx),
            NumberWord = new(@"\b(?<w>" + string.Join('|', NumberWords[1..]) + @")(?=\s+typical\s+points?\b)", Rx),
            Quoted = new("\"([^\"]+)\"", Rx),
            PlacePhrase = new(@"\b(?:by|at|near|around|last seen at|in)\s+[^()\d]*?\(\s*x\s*:[^)]*\)", Rx),
            Distance = Quantity(Metres), Kg = Quantity(Kilos), Lb = Quantity(Pounds), BetweenMetres = Between(Metres), BetweenKg = Between(Kilos),
            DistanceWords = new(@"\b(?:(?:from|at)\s+)?(?:a\s+)?distance(?:\s+of)?\b", Rx),
            WeightWords = new(@"\b(?:weighing|weighin|weigh|weights?|a weight(?: of)?)\b", Rx),
            // a weight without a unit is kilograms: bounds such as `below 270` and `below 380` then split the species' animals (122 of 350 cows, 52 of 193 bulls pass); pounds would pass none
            WeightPlain = new(@"\bweight\s+(?:of\s+)?(?:(?<gt>" + Gt + ")|(?<ge>" + Ge + ")|(?<lt>" + Lt + ")|(?<le>" + Le + @"))\s+" + Number + @"\b", Rx),
            ScoreAfter = new(@"(?:(?:with|having|bringing in|and|of)\s+)?(?:an?\s+)?(?:(?:trophy|total)\s+)?scor(?:e|ing|in)\s+(?:of\s+)?(?:(?:(?<gt>" + Gt + ")|(?<ge>" + Ge + ")|(?<lt>" + Lt + ")|(?<le>" + Le
                + @"))\s+(?:a\s+|an\s+|the\s+)*)?" + Number + @"(?:\s+(?:or|and)\s+(?:(?<more>" + MoreWords + ")|(?<less>" + LessWords + @")))?(?:\s*points?)?\b", Rx),
            ScoreBefore = new(@"(?:with\s+|and\s+|of\s+)?(?:(?<gt>" + Gt + ")|(?<ge>" + Ge + ")|(?<lt>" + Lt + ")|(?<le>" + Le + @"))\s+(?:an?\s+)?" + Number + @"\s*points?(?:\s+score)?\b", Rx),
            Permitted = new(@"\b(?:any\s+)?(?:permitted|ethical)\b", Rx),
            OneShot = new(@"\b(?:(?:killed|killing)\s+(?:it\s+)?)?(?:(?:with|in|using|by)\s+)?(?:an?\s+)?(?:(?:one|single|1)[ -](?:shots?|arrows?|bolts?)\b|(?:one|single)\s+(?=(?:double lung|heart|lungs?|brain|liver)\s+shots?\b))", Rx),
            HeartKilling = new(@"\b(?:the\s+)?heart\s+must\s+be\s+(?:the\s+)?(?:hit\s+)?(?:with\s+the\s+)?killing\s+(?:shot|hit)\b\.?", Rx),
            Avoid = new(@"\b(?:without\s+(?:hitting|penetrating|damaging|touching)\s+(?:it\s+in\s+)?(?:the\s+|any\s+)?(?<o>skull|liver|intestines?|bones?)|(?:the\s+)?(?<o>skull|liver|intestines?|bones?)\s+must\s+not\s+be\s+hit)\b\.?", Rx),
            Organ = new(@"\b(?:(?:with|using|by|in|through|to|on|hitting)\s+)*(?:an?\s+|the\s+)*(?:(?:shot|hit)\s+(?:(?:to|through|in|on)\s+)*(?:the\s+)*)?(?<o>double lung|(?:(?:heart ?(?=shot)|heart|lungs?|brain)(?:\s+(?:and or|or|and))?\s*)+)(?:\s*shots?)?(?<only>\s+only)?\b", Rx),
            NoScope = new(@"\b(?:without(?:\s+a|\s+the|\s+using\s+a)?\s+scope|no\s+scope|using\s+only\s+iron\s+sights|with\s+iron\s+sights)\b", Rx),
            Scoped = new(@"\b(?:an?\s+)?scoped\b|\b(?:with|using)\s+an?\s+scope\b", Rx),
            WeaponNoun = new(@"\s(?<c>shotguns?|rifles?|handguns?|revolvers?|pistols?|muzzleloaders?|crossbows?|longbows?|guns?|bows?(?<x>\s+(?:including|or|and)\s+crossbows?)?)(?=\s)", Rx),
            Traditional = new(@"\s(?:any\s+)?traditional\s+bows?(?=\s)", Rx),
            AmmoNoun = new(@"\s(?:ammo|ammunition|bullets?|rounds?|arrows?|bolts)(?=\s)", Rx),
            PistolOrRevolver = new(@"\s(?:pistols?\s+or\s+revolvers?|revolvers?\s+or\s+pistols?)(?=\s)", Rx),
            AmmoWord = new(@"\s(?<w>buckshot|slugs?|birdshot)(?:\s+(?:shells?|ammo|ammunition|rounds?))?(?=\s)", Rx),
            MountedWith = new(@"\s(?:mounted|fitted|equipped)\s+with(?=\s)", Rx),
            SightNoun = new(@"\ssights?(?=\s)", Rx),
            ThatWas = new(@"\sthat\s+(?:was|were)\s+(?:shot|killed|hit)(?=\s)", Rx),
            Stance = new(@"\s(?:(?:while\s+)?(?<p>prone|crouching|crouched|standing upright|upright)|while\s+(?<p>standing(?:\s+up)?))(?=\s)", Rx),
            ExceptAnimal = new(@"\s(?:any\s+)?animals?\s+except(?=\s)", Rx),
            SpeciesOf = new(@"\s(?:one\s+of\s+)?(?:any\s+)?species\s+of(?=\s)", Rx),
            Duck = new(@"\sducks?(?=\s)", Rx),
            Alias = new(@"(?<=\s)(?<a>" + AliasNames + @")(?=\s)", Rx),
            NoCrossbows = new(@"\(\s*no crossbows?\s*\)", Rx),
            OnlyOrgans = new(@"\bonly organs may be hit\b\.?", Rx),
            OnlyNamed = new(@"\bno other vital organs or bones should be hit\b\.?", Rx),
            AvoidAmmo = new(@"\swithout\s+using\s+any\s+type\s+of\s+(?<w>buckshot|slugs?|birdshot)(?:\s+(?:shells?|ammo|ammunition|rounds?))?(?=\s)", Rx),
            AvoidState = new(@"\sthe\s+[a-z0-9]+(?:\s+[a-z0-9]+)?\s+should\s+not\s+be\s+(?<s>(?:running away|charging|fleeing)(?:\s+or\s+(?:running away|charging|fleeing))*)(?:\s+you)?(?=\s)", Rx),
            Examples = new(@"(?<=\b(?:shotguns?|rifles?|handguns?|revolvers?|pistols?|bows?|crossbows?))\s*\((?<list>[^()]*)\)", Rx);

        // spellings of the titles that are no item or species name: a typo, a short form (the title may keep its accents or not, as the platform's text normalising goes); a weight in a
        // made-up unit is read from the kilograms the title gives after it
        static readonly (Regex Spelling, string Name)[] Spellings =
        [
            (new(@"\banch(?=[uü]tz\b)", Rx), "ansch"), (new(@"\bsemi[- ]auto(?!matic)\b", Rx), "semi-automatic"), (new(@"\bcanada moose\b", Rx), "moose"), (new(@"\bthirdn\b", Rx), "third"),
            (new(@"\.357 magnum\b(?!\s+(?:revolver|ammunition))", Rx), ".357 revolver"), (new(@"\d+ (?:[a-z]+ )?libras \(or (\d+(?:[.,]\d+)?) kg[^)]*\)", Rx), "$1 kg"),
        ];

        const string Stand = @"(?:waterfowl blinds?|ground blinds?|blinds?|tree ?stands?|tripod ?stands?|shooting tripod rests?|tripod rifle rests?|rifle rests?|tripods?|hunting towers?|towers?|platforms?|stands?)";
        const string StandList = Stand + @"(?:\s+(?:(?:or|and)\s+)?(?:an?\s+|the\s+)?" + Stand + @")*";
        static readonly Regex
            OnStand = new(@"\s(?:while\s+)?(?:from|in|on|inside|using)\s+(?:an?\s+|the\s+)?(?<s>" + StandList + @")(?=\s)", Rx),
            OffStand = new(@"\s(?:without|with no|no|not using|not from)\s+(?:using\s+)?(?:an?\s+|the\s+)?(?<s>" + StandList + @")(?=\s)", Rx),
            NoStands = new(@"\s(?:an?\s+|the\s+)?(?<s>" + StandList + @")\s+(?:is|are)\s+not\s+allowed(?=\s)", Rx);

        static readonly string[] Classes = ["Rifles", "Shotguns", "Handguns", "Muzzleloaders", "Bows & Crossbows"];  // the sub-categories a title's class noun is made of
        /// <summary>The weapon classes a sub-category's name spells in its words (`<x> Rifle Ammo`: rifles; `Muzzle... Pistols`: muzzleloaders and handguns); none for a name that spells no class.</summary>
        static List<string> ClassesIn(string subcategory)
        {
            var words = Words(subcategory).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            List<string> classes = [];
            if (words.Any(w => w.StartsWith("muzzle", StringComparison.Ordinal)))
                classes.Add("Muzzleloaders");
            if (words.Any(w => w is "pistol" or "pistols" or "handgun" or "handguns" or "revolver" or "revolvers"))
                classes.Add("Handguns");
            if (words.Any(w => w.StartsWith("rifle", StringComparison.Ordinal)))
                classes.Add("Rifles");
            if (words.Any(w => w.StartsWith("shotgun", StringComparison.Ordinal)))
                classes.Add("Shotguns");
            return classes;
        }

        static readonly string[] Stops = "a an the another any one final in with using from at and or of to while by during same hunt then finally first harvest spot killed shot taken kill take it its that is are be on when only just either each also second third fourth last more ammo ammunition rounds shells loaded bullet bullets s weapon weapons but animal animals fine dandy anywhere".Split(' ');

        // words of a clue objective that ask nothing more: each clue finishes one objective, in order (`another set of tracks`, `a third track`, `a pile of droppings`)
        static readonly string[] ClueStops = "set sets pile piles unique".Split(' ');

        const string AliasNames = "elk|whitetail|blacktail|pintail|ptarmigan|sitka";

        static readonly Regex
            ClueVerb = new(@"\A\s*(?:locate|identify|id|find|register)\b", Rx),
            ClueCount = new(@"\b(?<n>\d+|" + string.Join('|', NumberWords[2..11]) + @")\s+(?:\w+\s+){0,4}?(?:tracks?|droppings?|clues?|footprints?|footsteps?|calls?)\b", Rx),
            ClueWord = new(@"\bclues?\b", Rx), Tracks = new(@"\btracks?\b", Rx),
            Trail = new(@"\A\s*(?:locate|find)\b|\bsame\s+animal\b|\bone\s+and\s+the\s+same\b", Rx);

        // several events of one hunt: how many (`two Grey Wolves`, `a fifth Elk`, `three different Elk`) and in what time (`within 5 minutes`,
        // `with 5 minutes of the first harvest`, `within 10 minutes of each harvest`, `in 5 minutes`, `within a span of 5 min`, `5 minutes after another`)
        static readonly string Amount = @"\d+|" + string.Join('|', NumberWords[2..11]);
        static readonly string[] OrdinalWords = "zeroth first second third fourth fifth sixth seventh eighth ninth tenth".Split(' ');
        static readonly Regex
            Many = new(@"\A\s+(?<n>" + Amount + @")(?=\s)", Rx), AnyAmount = new(@"\s(?<n>" + Amount + @")(?=\s)", Rx),
            Minutes = new(@"\s(?:within|with|in)\s+(?:a\s+span\s+of\s+)?(?<m>" + Amount + @")\s+min(?:ute)?s?(?:\s+of\s+(?:(?<each>each\s+harvest)|the\s+first\s+harvest|one\s+another|each\s+other))?(?=\s)", Rx),
            AfterAnother = new(@"\s(?<m>" + Amount + @")\s+min(?:ute)?s?\s+after\s+another(?=\s)", Rx),
            SameTime = new(@"\sat\s+the\s+same\s+time(?=\s)", Rx), Different = new(@"\sdifferent(?=\s)", Rx),
            Ordinal = new(@"\s(?<o>" + string.Join('|', OrdinalWords[2..]) + @")(?=\s)", Rx);

        static double AmountOf(Match m, string group) => long.TryParse(m.Groups[group].Value, out var n) ? n : Array.IndexOf(NumberWords, m.Groups[group].Value);

        // the words of a clue's kind, the most specific first (`blood trail` and `droppings track` before the `tracks` they end with)
        static readonly (Regex Word, ClueKind Kind)[] ClueWords =
        [
            (new(@"\bblood(?:\s+(?:trails?|tracks?))?\b", Rx), ClueKind.Blood), (new(@"\b(?:droppings?|scat)(?:\s+tracks?)?\b", Rx), ClueKind.Droppings),
            (new(@"\b(?:audio(?:\s+(?:clues?|calls?))?|calls?)\b", Rx), ClueKind.Call), (new(@"\b(?:bedding|beds?)\b", Rx), ClueKind.Bedding),
            (new(@"\b(?:footprints?|footsteps?)\b", Rx), ClueKind.Footprints),
        ];

        // An animal state word, the `animal_state`s of a hit it stands for, and whether the animal's first hit (not its last) is the one that tells. A bird in the air has two states:
        // 6, flying, and 11, flying and not spooked (the game's own names of them, as its challenge conditions spell them: `Challenges`). The stored hits agree: 6 follows the player's
        // earlier shot within seconds, 11 is the first shot at birds nobody shot at. Ducks and geese hit within 10 s of an earlier shot read 6 in 2,685 of 2,745 cases, and 11 in 960 of
        // 1,069 with no shot in the 20 s before; birds that fly only once flushed (pheasants, grouse, ptarmigans, turkeys) read 6 in 335 of 343. An earlier rule had the two swapped.
        // `spooked`/`unspooked` on the ground are approximations (nothing else in a hit tells it): the first hit finds the animal fleeing in 183 of 3,623 cases with no shot in the 60 s
        // before, and in only 267 of 820 within 10 s of another shot. `idle`/`still` come from the speeds in stored hits (medians 0 to 0.4 m/s); 14 was never sent, 7 only by ducks and
        // geese, 12 only by hares and rabbits, 13 and 15 only by the burrowing rabbit. These approximations were checked on the live events of 2026-11-23 (13,592 hits, 9,123 harvests,
        // 11,250 spots, 27,614 clues, 22,078 animals).
        public static readonly (string Label, Regex Word, long[] States, bool First)[] States = [.. new (string, string, long[], bool)[]
        {
            ("airborne", "airborne", [6, 11], false), ("standing", "standing", [3], false), ("walking", "walking", [4], false), ("running", "running", [5], false), ("moving", "moving", [4, 5, 10], false),
            ("charging", @"charging(?:\s+(?:at\s+)?you)?", [9], false), ("fleeing", "fleeing", [5, 6, 10, 15], false), ("swimming", "swimming", [7], false),
            ("burrow exit", @"(?:emerging from|diving into)(?:\s+or\s+(?:emerging from|diving into))?\s+an?\s+burrow\s+exit", [13, 14, 15], false),
            ("idle", "idle", [1, 2, 3, 8, 12], false), ("still", "still", [1, 2, 3, 8, 12], false),
            ("unspooked", "unspooked", [1, 2, 3, 4, 7, 8, 11, 12], true), ("spooked", "spooked", [5, 6, 10, 15, 16], false),
        }.Select(x => (x.Item1, new Regex(@"\s(?:(?:while|when)\s+)?(?:(?:it|the animal)\s+(?:s|is)\s+)?" + x.Item2 + @"(?=\s)", Rx), x.Item3, x.Item4))];

        // the `location` of a hit: 1 hunting tower, 2 tree stand, 3 ground blind, 4 tripod, 5 waterfowl blind, 6 tripod rifle rest; a bare "blind" is any blind (ground or waterfowl),
        // a bare "stand" any raised one but the ground blind, a "platform" a raised stand only (tower, tree stand, tripod stand: a blind and the tripod rest are no platform)
        // All six ids are confirmed by the stored events; a spot carries the same value.
        static IEnumerable<long> StandIds(string words)
        {
            bool Has(string pattern) => Regex.IsMatch(words, pattern, Rx);
            var all = Has(@"\bplatforms?\b");
            var raised = Has(@"(?<!tree ?|tripod ?)\bstands?\b");
            if (all || raised || Has("tower")) yield return 1;
            if (all || raised || Has("tree ?stand")) yield return 2;
            if (Has("ground blind") || Has(@"(?<!ground |waterfowl )\bblind\b")) yield return 3;
            if (all || raised || Has(@"tripod ?stand|\btripod\b(?!\s+(?:rifle\s+)?rest)")) yield return 4;
            if (raised || Has("waterfowl blind") || Has(@"(?<!ground |waterfowl )\bblind\b")) yield return 5;
            if (raised || Has("rifle rest|tripod rest")) yield return 6;
        }

        static readonly string[] Male = ["male", "buck", "bull", "stag", "rooster", "tom", "ram"], Female = ["female", "doe", "cow", "hen", "ewe"];
        public static readonly Regex MaleWord = new(@"\b(?:" + string.Join('|', Male) + @")\b", Rx), FemaleWord = new(@"\b(?:" + string.Join('|', Female) + @")\b", Rx);

        // The coat of an animal is its spawn's (event 7) `texture`. The name of each id, in id order, is the game's own English name of that coat, as its trophy and its harvest
        // show it (several ids share a name: `Common`, `Dark`, `Piebald`, `Chocolate`, `Albino`); the ids from 77 to 82 are coats of the Halloween 2026 event that the game names nowhere; 83 to 111 are coats the community server's own content adds, named as it names them (none is a Halloween coat; 91 and 93 are unused).
        public static readonly string[] CoatNames =
        [
            "common", "common", "albino", "common", "melanistic", "piebald", "blonde", "chocolate", "cinnamon", "glacier", "gold", "silver tipped", "grey", "cross", "mythical",
            "brown hybrid", "leucistic", "black hybrid", "albino", "bald leucistic", "light grey leucistic", "brown leucistic", "amber leucistic", "common blue", "mallard hybrid",
            "piebald black", "dark", "dark red", "dark", "orange", "chocolate", "golden", "dark", "light", "dilute", "common", "common", "piebald", "piebald", "piebald", "belted",
            "belted", "common", "abraxis", "caerbannog", "whiro", "sabbatic", "izuna", "ghostaroo", "pale", "camo", "gangsta", "russet", "candy", "monster", "skinless", "hiiden hirvi",
            "mummy hybrid", "cyborg", "pumpkin", "reptile", "blocky normal", "blocky no cream", "blocky normal", "blocky all cream", "blocky badly stirred", "wendigo", "gyuki",
            "eikthyrnir", "anukite", "nanuq", "mahaha", "tulikettu", "jiibayaabooz", "black shuck", "dryad", "orange shuck",
            "coat 77", "coat 78", "coat 79", "coat 80", "coat 81", "coat 82",  // the Halloween coats with no name: the id is the index, as `MissionRules.CoatName` writes them
            "midnight", "nordic", "frost", "royal", "hearth", "evergreen", "solstice", "clarice", "coat 91", "rime", "coat 93", "snowy spruce",
            "leucistic red-nose", "albino red-nose", "piebald red-nose", "grey hearth", "grey evergreen", "grey solstice", "cross hearth", "cross evergreen", "cross solstice",
            "silver tipped hearth", "silver tipped evergreen", "silver tipped solstice", "albino hearth", "albino evergreen", "grey yule cat", "melanistic yule cat", "albino yule cat",
        ];

        // the words for a coat that the names lack: `blue` is the game's short name of `Common Blue` (the snow goose's blue phase, its only coat of that name); `halloween` is any coat
        // the game's Halloween 2026 event gives an animal (each species there has its own; the snowshoe hare's 73 and the arctic fox's 72 are also worn outside the event, and count there too), and also an animal its hunt's event possesses
        // without one (<see cref="Kill.Possessed"/>)
        public static readonly long[] Halloween = [43, 44, 45, 46, 47, 48, 54, 55, 56, 57, 58, 59, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76, 77, 78, 79, 80, 81, 82];
        static readonly (string Word, long[] Ids)[] CoatWords = [("blue", [23]), ("halloween", Halloween), ("hearth", [87, 98, 101, 104, 107]), ("evergreen", [88, 99, 102, 105, 108]), ("solstice", [89, 100, 103, 106])];

        // a species' own meaning of a coat word, before the global names: the Grey Wolf's (36) four common coats are all `Common`; by their colour 0 is grey (the title's
        // `common`), 1 and 42 (black and tan) dark and 3 brown; the red fox (14), the reindeer (18) and the lynx (49) name a rare type (`grey`, `albino` ...) together with the
        // Christmas looks of that rare type (content v19), as the Grey Hearth fox is a Grey one. A `Christmas` Red Fox is one in any Christmas coat, rare types too
        static readonly Dictionary<long, (string Word, long[] Ids)[]> SpeciesCoats = new()
        {
            [36] = [("common", [0]), ("dark", [1, 42]), ("brown", [3])],
            // a rare animal wearing a Christmas look (content v19) is still its rare type: a Grey Hearth fox is a Grey red fox, a red-nosed Albino reindeer bull an Albino reindeer
            [14] = [("grey", [12, 98, 99, 100]), ("cross", [13, 101, 102, 103]), ("silver tipped", [11, 104, 105, 106]), ("albino", [2, 107, 108]),
                    ("christmas", [87, 88, 89, 98, 99, 100, 101, 102, 103, 104, 105, 106, 107, 108])],
            [18] = [("albino", [2, 96]), ("piebald", [5, 97]), ("leucistic", [16, 95])],
            [49] = [("grey", [12, 109]), ("melanistic", [4, 110]), ("albino", [2, 111])],
        };

        static readonly string CoatAlternatives = string.Join('|', CoatNames.Concat(CoatWords.Select(c => c.Word)).Concat(SpeciesCoats.Values.SelectMany(v => v.Select(c => c.Word)))
            .Distinct().OrderByDescending(w => w.Length).Select(Regex.Escape));  // the longest first: "dark red" before "dark"

        // a coat named with its frame: `with fur variation Grey`, `with any fur variation other than common`, `with a color other than Common`, `Chocolate colored`, `(Blue color variation)`
        static readonly Regex CoatFramed = new(@"\s(?:with\s+(?:an?\s+|any\s+)?(?:fur\s+variation|colou?r)\s+(?<other>other\s+than\s+)?(?<c>" + CoatAlternatives + @")|(?<c>" + CoatAlternatives
            + @")\s+(?:colou?red|colou?r\s+variation))(?=\s)", Rx);

        /// <summary>The ids of a coat word for an animal of one of `animals` (none known: any).</summary>
        public static long[] CoatIds(string word, IEnumerable<long> animals) =>
            animals.SelectMany(a => SpeciesCoats.GetValueOrDefault(a, [])).Where(c => c.Word == word).SelectMany(c => c.Ids).ToArray() is { Length: > 0 } own ? own
                : [.. CoatWords.Where(c => c.Word == word).SelectMany(c => c.Ids), .. Enumerable.Range(0, CoatNames.Length).Where(i => CoatNames[i] == word).Select(i => (long)i)];

        readonly (long Id, string Name)[] species;
        readonly Regex? speciesList, speciesName, coatBefore, anotherAnimal;
        readonly List<(string Name, long[] Ids)> weaponNames, sightNames;
        readonly WeaponFamilies? families;
        readonly HashSet<long> catalogued = [];  // the catalogue's weapon items
        readonly Dictionary<long, Dictionary<string, HashSet<long>?>> also = [];  // a weapon of two classes: the other class and, for a combination gun, the ammunition it is of that class with (null: any)
        readonly Dictionary<string, long[]> longer;
        readonly List<(long Id, string Name, string Class, HashSet<string> Words)> weapons = [], sights = [];
        readonly (long Id, string Core, string[] Words)[] ammo;
        readonly List<(Regex In, long[] Ids)> ammoClasses;  // `rifle ammunition`, `<class> ammo`: the rounds of that class
        readonly List<(Regex In, long[] Ids)> ammoNames;
        readonly (long Id, Regex In)[] reserves;
        readonly (long Reserve, string Name, string Define, double X, double Z)[] towers;

        /// <summary>The catalogue's species (normalised names), items, reserves and hunting towers (their reserve, <see cref="Words"/> of their name, their `define` and position). `families`: a weapon an
        /// objective names is every member of its weapon family (<see cref="Family"/>); none: the weapons of that name.</summary>
        public Reader(IEnumerable<(long Id, string Name)> species, IEnumerable<JsonObject> items, IEnumerable<KeyValuePair<long, string?>> reserves,
                      IEnumerable<(long Reserve, string Name, string Define, double X, double Z)>? towers = null, WeaponFamilies? families = null)
        {
            this.families = families;
            this.species = [.. species.OrderByDescending(s => s.Name.Length)];
            if (this.species.Length > 0)
            {
                var any = string.Join('|', this.species.Select(s => Regex.Escape(s.Name)));  // the longest name first: "mule deer" before "deer"
                speciesName = new Regex(@"(?<![a-z0-9])(?:" + any + @")(?![a-z0-9])", Rx);
                speciesList = new Regex(@"(?<=\s)(?:" + any + @")(?:\s+or\s+(?:an?\s+|the\s+)?(?:" + any + @"))*(?=\s)", Rx);  // "and" is two animals, not one of two
                // a bare coat word is one only right before the species, a gender word between (`a dark Grey Wolf`, `an Orange female Axis Deer`)
                // `another`, `a second`, `a third` right before the animal (a gender word between): another animal, not another clue (`another track`)
                anotherAnimal = new Regex(@"\s(?:one\s+)?(?<w>another|second|third|last|final|unique)(?=\s+(?:(?:" + string.Join('|', Male.Concat(Female)) + @")\s+)?(?:" + any + "|" + AliasNames + @")\s)", Rx);
                coatBefore = new Regex(@"\s(?<c>" + CoatAlternatives + @")(?=\s+(?:(?:" + string.Join('|', Male.Concat(Female)) + @")\s+)?(?<s>" + any + @")\s)", Rx);
            }
            var ammoItems = new List<(long Id, string Core, string Note)>();
            var ammoWords = new Dictionary<long, string[]>();
            var ammoSubcat = new Dictionary<long, string>();
            var cartridges = new Dictionary<long, string[]>();  // a weapon whose name starts with cartridges joined by slashes
            foreach (var i in items.Where(i => Py.IsNum(i["id"]) && Py.IsStr(i["name"])))
            {
                var (id, cat, full) = (Py.L(i["id"]), Py.IsNum(i["cat"]) ? Py.L(i["cat"]) : -1, (string)i["name"]!);
                var name = Words(full);
                if (cat is 1 or 2)
                {
                    (cat == 1 ? weapons : sights).Add((id, name, Py.Str(G(i, "subcat", null) is JsonObject sub ? G(sub, "name", "") : ""), [.. name.Split(' ')]));
                    if (cat == 1 && full.Split(' ')[0].Split('/') is { Length: > 1 } joined)
                        cartridges[id] = joined;
                }
                else if (cat == 3)
                {
                    ammoItems.Add((id, Core(full), Regex.Match(full, @"\(([^)]*)\)") is { Success: true } note ? Words(note.Groups[1].Value) : ""));
                    ammoWords[id] = [.. name.Split(' '), .. Words(Py.Str(G(i, "variationname", ""))).Split(' ', StringSplitOptions.RemoveEmptyEntries)];  // the variation too: a tracer arrow is `Test Arrow` with the variation `Red Tracer`
                    ammoSubcat[id] = Py.Str(G(i, "subcat", null) is JsonObject sub ? G(sub, "name", "") : "");
                }
            }
            // a weapon filed under an event's sub-category (a finish of a seasonal event) is of the class of the rest of its weapon family; one with no such mate is a rifle or a shotgun by the last word of its name;
            // the others keep the sub-category they have
            for (var w = 0; w < weapons.Count; w++)
                if (!Classes.Contains(weapons[w].Class))
                {
                    var members = families?.Of(weapons[w].Id)?.Members ?? [];
                    var of = weapons.Where(m => members.Contains(m.Id) && Classes.Contains(m.Class)).Select(m => m.Class).FirstOrDefault()
                        ?? (weapons[w].Name.EndsWith(" rifle", StringComparison.Ordinal) ? "Rifles" : weapons[w].Name.EndsWith(" shotgun", StringComparison.Ordinal) ? "Shotguns" : null);
                    if (of is not null)
                        weapons[w] = (weapons[w].Id, weapons[w].Name, of, weapons[w].Words);
                }
            // a weapon of two classes, from the catalogue's data: a sub-category whose name spells two classes (a muzzleloading pistol: muzzleloaders and handguns; it keeps its own sub-category, so a name with words
            // does not take it for the muzzleloader of that name), the muzzleloaders (rifles too), a crossbow whose name is a pistol (a handgun too), and a weapon whose name joins two cartridges with a slash
            // (`<cartridge>/<cartridge> ...`) that ammunition of two classes fits: it is of both classes, each with the ammunition of that class
            for (var w = 0; w < weapons.Count; w++)
            {
                var (wid, words, own) = (weapons[w].Id, weapons[w].Words, ClassesIn(weapons[w].Class));
                if (!Classes.Contains(weapons[w].Class) && own.Count > 1)
                    also[wid] = own.ToDictionary(c => c, _ => (HashSet<long>?)null);
                else if (weapons[w].Class == "Muzzleloaders")
                    also[wid] = new() { ["Rifles"] = null };
                else if (weapons[w].Class == "Bows & Crossbows" && words.Contains("crossbow") && words.Contains("pistol"))
                    also[wid] = new() { ["Handguns"] = null };
                else if (!Classes.Contains(weapons[w].Class) && cartridges.TryGetValue(wid, out var parts))
                {
                    Dictionary<string, HashSet<long>?> byClass = [];
                    foreach (var part in parts)
                    {
                        var spelt = Words(part).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        foreach (var aid in ammoWords.Where(a => spelt.All(s => a.Value.Contains(s))).Select(a => a.Key))
                            foreach (var c in ClassesIn(ammoSubcat[aid]))
                                (byClass.TryGetValue(c, out var set) ? set : byClass[c] = [])!.Add(aid);
                    }
                    if (byClass.Count > 1)
                        also[wid] = byClass;
                }
            }
            catalogued = [.. weapons.Select(w => w.Id)];
            weaponNames = ByName(weapons);
            // a name whose words all lie, in order, in a longer name (`.30 Revolver`, `.30 Magnum Revolver`): the title naming the shorter one also accepts the longer. A weapon with a family of its own (more than
            // one item) takes no other family's weapon whose name only has its words in between (`.99 Maker Z9 Bolt Action Rifle` for `.99 Bolt Action Rifle`); a name that holds it whole (`Heavy Test Bow`) stays
            longer = weaponNames.ToDictionary(n => n.Name, n =>
            {
                var ownFamily = n.Ids.Any(i => families?.Of(i) is { Members.Count: > 1 });
                return weapons.Where(w => w.Name != n.Name && InOrder(n.Name.Split(' '), w.Name.Split(' ')) && (!ownFamily || (" " + w.Name + " ").Contains(" " + n.Name + " ", StringComparison.Ordinal))).Select(w => w.Id).ToArray();
            });
            sightNames = ByName(sights);
            ammo = [.. ammoItems.Where(a => a.Core.Length > 0).Select(a => (a.Id, a.Core, ammoWords[a.Id])).OrderByDescending(a => a.Core.Length)];
            ammoClasses = [.. new[] { ("rifle", "Rifles"), ("muzzleloader", "Muzzleloaders") }.Select(c => (c.Item1, Ids: ammoSubcat.Where(a => ClassesIn(a.Value) is var of && (of.Contains(c.Item2) || c.Item2 == "Rifles" && of.Contains("Muzzleloaders"))).Select(a => a.Key).ToArray())).Where(c => c.Ids.Length > 0)  // the muzzleloader rifles are rifles: rifle ammunition holds their rounds
                .Select(c => (new Regex(@"\s" + c.Item1 + @"s?\s+(?:ammo|ammunition)(?=\s)", Rx), c.Ids))];
            // an ammunition is named by its core and, when the title gives it, the bracketed note after it (`7mm-08 Ammunition (HV)`); by the core alone it is every item of that core
            ammoNames = [.. ammoItems.Where(a => a.Core.Length > 0)
                .SelectMany(a => a.Note.Length > 0 ? new[] { (a.Core, Note: a.Note, a.Id), (a.Core, Note: "", a.Id) } : new[] { (a.Core, Note: "", a.Id) })
                .GroupBy(a => (a.Core, a.Note)).OrderByDescending(g => g.Key.Core.Length + g.Key.Note.Length)
                .Select(g => (new Regex(@"\s" + Regex.Escape(g.Key.Core) + @"(?:\s+(?:" + string.Join('|', Generic) + @"))*" + (g.Key.Note.Length > 0 ? @"\s+" + Regex.Escape(g.Key.Note) : "") + @"(?=\s)", Rx),
                                g.Select(a => a.Id).ToArray()))];
            this.reserves = [.. reserves.Where(r => r.Value is not null).Select(r => (r.Key, new Regex(@"\s(?:in|at|on|from)(?:\s+the)?\s+" + Regex.Escape(Words(r.Value!)) + @"(?:\s+reserve)?(?=\s)", Rx)))];
            this.towers = [.. towers ?? []];
        }

        /// <summary>The ids and every other member of their weapon families (docs/server.md, "Weapon families"): a title that names a weapon names its whole type. Only the catalogue's weapons
        /// count, as everywhere in this reader: a weapon only the install defines is no name, no class and no family member of a title.</summary>
        long[] Family(IEnumerable<long> ids) => [.. ids.SelectMany(i => families?.Of(i)?.Members.Where(catalogued.Contains) ?? [i]).Distinct()];

        /// <summary>Are the short name's words all in the long name, in order (a repeated word needs two)?</summary>
        static bool InOrder(string[] shortName, string[] longName)
        {
            var at = 0;
            foreach (var w in longName)
                if (at < shortName.Length && w == shortName[at]) at++;
            return at == shortName.Length;
        }

        /// <summary>The items by name, the longest name first (items of one name are one entry: skins and variants share it).</summary>
        static List<(string Name, long[] Ids)> ByName(IEnumerable<(long Id, string Name, string Class, HashSet<string> Words)> items) =>
            [.. items.Where(i => i.Name.Length > 0).GroupBy(i => i.Name).Select(g => (g.Key, g.Select(i => i.Id).ToArray())).OrderByDescending(n => n.Key.Length)];

        /// <summary>Lower case without accents or apostrophes, `12GA` as `12 GA`, then <see cref="Normalise"/>d.</summary>
        public static string Words(string s) => Normalise(Gauge.Replace(Fold(s), "$1 ga"));

        static string Fold(string s) => new string([.. Letters(s).Where(c => c is not ('\'' or '’' or '‘')).Select(c => c is '“' or '”' ? '"' : c)]);

        static readonly string[] Generic = ["shells", "ammunition", "bullet", "bullets", "ammo", "arrows", "bolts", "shell"];

        /// <summary>An ammunition's name without a bracketed note and its trailing generic words: `.17 HMR HV` names the item whatever follows it.</summary>
        public static string Core(string name)
        {
            var w = Words(Regex.Replace(name, @"\([^)]*\)", "")).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            while (w.Count > 1 && Generic.Contains(w[^1])) w.RemoveAt(w.Count - 1);
            return string.Join(' ', w);
        }

        static bool Take(ref string s, Regex rx, out Match m)
        {
            m = rx.Match(s);
            if (m.Success) s = s[..m.Index] + " " + s[(m.Index + m.Length)..];
            return m.Success;
        }

        // A number written with a point means thousands (6.273 is 6273): 6 of 13 such titles fit so, 1 the other way; the rest name places of animals, which no event marks.
        static double Coordinate(string n) => Parse(n) is var v && (n.Contains('.') || n.Contains(',')) && Math.Abs(v) < 100 ? v * 1000 : v;

        static readonly Regex ArrivePoint = new(@"(?:\bx\s*:?\s*|\(\s*)(?<x>-?\d+(?:[.,]\d+)?)\s*,?\s*y\s*:?\s*(?<y>-?\d+(?:[.,]\d+)?)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>The point a title gives, `(x -4633, y -11152)`, with or without colons, brackets or the first `x`: the map's x and z in metres.</summary>
        // x, z and not swapped or negated: 71 of 119 title points lie within 150 m of where a place is entered, against 2 swapped and 5 with z negated.
        public static (double X, double Z)? PointOf(string title) =>
            ArrivePoint.Match(title) is { Success: true } m ? (Coordinate(m.Groups["x"].Value), Coordinate(m.Groups["y"].Value)) : null;

        static double Parse(string n) => double.Parse(n.Replace(',', '.'), CultureInfo.InvariantCulture);

        /// <summary>The quantity's test, or false (nothing added) when it has no word that says over or under.</summary>
        static bool Bound(Match m, double scale, Check check, List<Test> tests)
        {
            var n = Parse(m.Groups["n"].Value) * scale;
            (double, double)? range = m.Groups["gt"].Success ? (Math.BitIncrement(n), double.PositiveInfinity) : m.Groups["ge"].Success || m.Groups["more"].Success ? (n, double.PositiveInfinity)
                : m.Groups["lt"].Success ? (double.NegativeInfinity, Math.BitDecrement(n)) : m.Groups["le"].Success || m.Groups["less"].Success ? (double.NegativeInfinity, n) : null;
            if (range is { } r) tests.Add(new(check, r.Item1, r.Item2));
            return range is not null;
        }

        /// <summary>The title's reserve (`in <reserve>`) is cut out of `sn` and becomes a test.</summary>
        void TakeReserve(ref string sn, List<Test> tests)
        {
            foreach (var (id, inReserve) in reserves)
                if (Take(ref sn, inReserve, out _))
                {
                    tests.Add(new(Check.Reserve, Ids: [id]));
                    break;
                }
        }

        /// <summary>`from Tower 8`: the one hunting tower of that name in the title's reserve (else in the mission's) becomes a `Place` test of its `define`, the place the game names when the
        /// player is at the tower; coordinates in brackets after it must be the tower's (50 m). No such tower, or other coordinates: the words stay, the objective is not understood.</summary>
        void TakeTower(ref string sn, Match tower, List<Test> tests, long[]? places)
        {
            HashSet<long> inReserve = tests.FirstOrDefault(t => t.Check == Check.Reserve)?.Ids ?? [.. places ?? []];
            var found = towers.Where(t => inReserve.Contains(t.Reserve) && t.Name == "tower " + tower.Groups["n"].Value).ToList();
            if (found is [var one] && (!tower.Groups["x"].Success
                    || Math.Sqrt(Math.Pow(Coordinate(tower.Groups["x"].Value) - one.X, 2) + Math.Pow(Coordinate(tower.Groups["y"].Value) - one.Z, 2)) <= 50))
                tests.Add(new(Check.Place, Place: one.Define));
            else
                sn += " tower_" + tower.Groups["n"].Value + " ";
        }

        /// <summary>The title's coat (`a dark Grey Wolf`, `a Chocolate colored Black Bear`, `with fur variation Piebald Black`, `(Blue color variation)`, `with a color other than Common`)
        /// is cut out of `sn` and becomes a test. A word of one species' coats only (`brown`, the Grey Wolf's) stays for another species, and the objective is not understood; a name of
        /// the game's is read for any species, one that never has that coat too (it is then never met).</summary>
        void TakeCoat(ref string sn, List<Test> tests)
        {
            var m = CoatFramed.Match(sn);
            if (!m.Success && coatBefore?.Match(sn) is { Success: true } before)
                m = before;
            if (!m.Success)
                return;
            var name = m.Groups["s"].Success ? m.Groups["s"].Value : speciesName?.Match(sn).Value;
            var ids = CoatIds(m.Groups["c"].Value, species.Where(x => x.Name == name).Select(x => x.Id));
            sn = sn[..m.Index] + " " + sn[(m.Index + m.Length)..] + (ids.Length == 0 ? " coat " : "");
            if (ids.Length > 0)
                tests.Add(new(m.Groups["other"].Success ? Check.NotCoat : Check.Coat, Ids: [.. ids]));
        }

        /// <summary>The title's species and gender are cut out of `sn`; several species, a short name of some (`Elk`) or `any animal except ...` become a species test.</summary>
        void TakeSpecies(ref string sn, long[]? own, List<Test> tests)
        {
            var except = Take(ref sn, ExceptAnimal, out _);
            var named = new List<long>();
            if (speciesList?.Match(sn) is { Success: true } list)
            {
                sn = sn[..list.Index] + " " + sn[(list.Index + list.Length)..];
                foreach (Match m in speciesName!.Matches(list.Value))
                    named.AddRange(species.Where(x => x.Name == m.Value).Select(x => x.Id));
            }
            long[] like = [], aliased = [];  // a short name of species (`Elk`): the species with that word in their name, the mission's own ones when it lists some of them
            if (named.Count == 0 && Alias.Match(sn) is { Success: true } alias
                && species.Where(x => x.Name.Split(' ').Contains(alias.Groups["a"].Value)).Select(x => x.Id).ToArray() is { Length: > 0 } found)  // a short name no species has stays in the title
            {
                sn = sn[..alias.Index] + " " + sn[(alias.Index + alias.Length)..];
                like = found;
                aliased = like.Intersect(own ?? []).ToArray() is { Length: > 0 } mine ? mine : like;
            }
            if (named.Count > 0 || aliased.Length > 0)
                Take(ref sn, Duck, out _);  // `Mallard duck`
            Take(ref sn, SpeciesOf, out _);  // `one of any species of Ptarmigan`
            if (except && named.Count == 0 && like.Length == 0)
                sn += " animals_except ";  // no species after `any animal except`: the word stays, the objective is not understood
            else if (except) tests.Add(new(Check.Species, Ids: [.. species.Select(x => x.Id).Except(named).Except(like)]));
            else if (named.Count > 1) tests.Add(new(Check.Species, Ids: [.. named]));
            else if (aliased.Length > 0) tests.Add(new(Check.Species, Ids: [.. aliased]));
            if (!Take(ref sn, FemaleWord, out _)) Take(ref sn, MaleWord, out _);
        }

        /// <summary>The conditions of a clue objective's title (its first word is the verb: `ID`, `Locate`, ...): the reserve, the species and the gender as for a harvest, and a `Clue` test:
        /// the kinds the title names (`footprints`, `droppings`, `call`, `audio clue`, `blood trail`, `bedding`, `tracks`; `any clue` names none: any), and how many clues of the one animal it
        /// needs (a number before them, else one). `tracks` are footprints, but the clues of one animal's trail (`Locate 3 ... tracks`, `3 tracks from the same animal`) are any clues. Clues of
        /// `different` animals (a number or an ordinal of them, a time) are a `Different` test, and so are those of `another`, `a second` and `a third` right before the animal (`another Roosevelt Elk`): the
        /// n-th animal, `another` as 1 until <see cref="Settle"/> counts the mission's earlier objectives for the same animal; they are counted in the hunt when `hunt` (a single-hunt mission or a title
        /// that says one hunt), else in every hunt of the mission. `another` before a clue word (`another track`) says nothing more. A clue word it does not read, a place or any other word make it not understood.</summary>
        public (Test[] Tests, string Left) ReadClue(string title, long[]? own = null, bool hunt = false)
        {
            var tests = new List<Test>();
            var folded = Regex.Replace(Fold(title).Trim(), @"\s+", " ");
            var s = ClueVerb.Replace(folded, " ");
            var sn = " " + Normalise(SameHunt.Replace(Coordinates.Replace(s, " "), " ")) + (Coordinates.IsMatch(s) ? " coordinates" : "") + " ";  // a place is not checked: coordinates leave it not understood
            TakeReserve(ref sn, tests);
            var other = anotherAnimal?.Match(sn) is { Success: true } found ? found.Groups["w"].Value : null;
            TakeSpecies(ref sn, own, tests);
            // clues of several animals of the hunt (`tracks from three different Elk within a span of 5 min`, `3 clues from different Axis Deer`, `a second different Feral Goat`)
            Test? different = null;
            var pending = false;
            if (Take(ref sn, Different, out _))
            {
                var window = Take(ref sn, Minutes, out var span) ? AmountOf(span, "m") * 60 : double.PositiveInfinity;
                if (Take(ref sn, Ordinal, out var nth)) different = new(Check.Different, Array.IndexOf(OrdinalWords, nth.Groups["o"].Value), window);
                else if (Take(ref sn, AnyAmount, out var n)) different = new(Check.Different, AmountOf(n, "n"), window);
                else sn += " different ";  // no number of animals: the word stays, the objective is not understood
            }
            else if (other is not null)
            {
                var again = other is "another" or "last" or "final" or "unique";  // `another`, `one last`, `a unique`: the n-th animal, counted by <see cref="Settle"/>
                different = new(Check.Different, again ? 1 : Array.IndexOf(OrdinalWords, other), Across: !hunt);
                pending = again;
            }
            var count = 1L;
            if (ClueCount.Match(sn) is { Success: true } many)
            {
                var n = many.Groups["n"];
                count = Math.Clamp(long.TryParse(n.Value, out var digits) ? digits : Array.IndexOf(NumberWords, n.Value), 1, 100);
                sn = sn[..n.Index] + " " + sn[(n.Index + n.Length)..];
            }
            var kinds = new HashSet<long>();
            foreach (var (word, kind) in ClueWords)
                if (Take(ref sn, word, out _))
                    kinds.Add((long)kind);
            // `tracks` are footprints (the original's daily missions `ID tracks from ...` counted footprints only), but several of one animal followed as a trail (`Locate 3 ... tracks`,
            // `3 tracks from the same animal`: a trail goes on with every clue of its animal, rooting and water bubbles too) are any clues; listed with another kind (`tracks or
            // droppings`) they are the footprints
            var tracks = Take(ref sn, Tracks, out _);
            if (tracks && (kinds.Count > 0 || count < 2 || !Trail.IsMatch(folded)))
                kinds.Add((long)ClueKind.Footprints);
            else if (tracks)
                kinds.UnionWith(Enum.GetValues<ClueKind>().Select(k => (long)k));
            var any = Take(ref sn, ClueWord, out _) || tracks;
            if (kinds.Count == 0 && !any)
                sn += " clue_type ";  // a clue word that names no kind this reader knows (`feeding`): the objective is not understood
            var anyAnimals = count >= 2 && different is null && other is null && !Regex.IsMatch(folded, @"\bsame\s+(?!hunt|expedition|session|outing)\w", Rx);  // `3 tracks from a Test Deer`: three clues of any animals of the species in the hunt; `the same Test Deer`: one animal
            tests.Add(new(Check.Clue, anyAnimals ? 1 : count, Ids: kinds));
            if (anyAnimals) tests.Add(new(Check.Within, count, double.PositiveInfinity));
            if (different is not null && (different.Min >= 2 || pending))  // one animal is no sequence, and the operator's file refuses it too: the clue alone (`another`'s 1 waits for Settle)
                tests.Add(different);
            return ([.. tests], string.Join(' ', sn.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !Stops.Contains(w) && !ClueStops.Contains(w))));
        }

        /// <summary>The conditions the title asks and the words this reader does not understand, empty when it reads all of it (the words of a condition it could not read stay in the title).
        /// `hunt`: the title or its mission keeps to one hunt, so an ordinal (`a fifth Elk`) counts the harvests of the hunt. `places`: the mission's reserves, where a tower the title names
        /// without its reserve is. `spot`: the title is a spotted animal's; `another`, `a second`, `a third`, `one last` before its animal is another animal (<see cref="Settle"/> counts them).</summary>
        public (Test[] Tests, string Left) Read(string title, long[]? own = null, long[]? named = null, bool hunt = false, long[]? places = null, bool spot = false)
        {
            var tests = new List<Test>();
            var s = Gauge.Replace(Regex.Replace(Fold(title).Trim(), @"\s+", " "), "$1 ga");
            foreach (var (spelling, name) in Spellings)
                s = spelling.Replace(s, name);
            s = Verb.Replace(s, " ");
            s = Notes.Replace(s, " ");
            if (Take(ref s, OnlyOrgans, out _)) tests.Add(new(Check.OrganOnly, Ids: [Organs]));  // every hit has organs and none a bone
            var noCrossbows = Take(ref s, NoCrossbows, out _);  // `(no crossbows)`
            var onlyNamed = Take(ref s, OnlyNamed, out _);  // `through the heart and/or lungs. No other vital organs or bones should be hit`
            var tower = TowerName.Match(s);  // `from Tower 8`: a stand, and the tower's place once the reserve is read (below)
            if (tower.Success) s = s[..tower.Index] + " from a tower " + s[(tower.Index + tower.Length)..];
            // weapons listed as examples of the class before them (`any semi-auto shotgun (20 GA Semi-Automatic Shotgun, ...)`) say nothing more: when each is part of an item's name
            s = Examples.Replace(s, m => m.Groups["list"].Value.Split(',').All(p => Words(p) is { Length: > 0 } w && weapons.Any(x => (" " + x.Name + " ").Contains(" " + w + " ", StringComparison.Ordinal))) ? " " : m.Value);
            var place = Place.Match(s);  // a coordinate with a fraction is in thousands of metres (6.273 is 6273), a whole one in metres
            var quotes = Quoted.Matches(s).Select(q => (Q: q.Groups[1].Value, Weapons: WeaponsNamed(q.Groups[1].Value).ToArray())).ToList();
            if (quotes.Any(q => q.Weapons.Length == 0) && Coordinates.IsMatch(s))
                s = PlacePhrase.Replace(s, " ", 1);  // a named animal is where its coordinates say: the words before them name the place
            s = Quoted.Replace(s, m => WeaponsNamed(m.Groups[1].Value).Any() ? " " + Words(m.Groups[1].Value) + " " : " ");
            if (quotes.Any(q => q.Weapons.Length == 0))
                tests.Add(place.Success ? new(Check.Named, Coordinate(place.Groups["x"].Value), Coordinate(place.Groups["y"].Value)) : new(Check.Named));
            s = SameHunt.Replace(Coordinates.Replace(Conversion.Replace(s, " "), " "), " ");
            // `harvest_value` tops at 100000, which is 100 %
            if (Take(ref s, Hundred, out _)) tests.Add(new(Check.Value, 100000));
            s = NumberWord.Replace(s, m => Array.IndexOf(NumberWords, m.Groups["w"].Value).ToString(CultureInfo.InvariantCulture));  // `ten typical points`
            if (Take(ref s, TypicalPoints, out var points))
            {
                Bound(points, 1, Check.Points, tests);  // `at least 8 typical points`: both antlers together, before the score reads "points"
                if (points.Groups["gt"].Success && tests[^1] is { Check: Check.Points } more)
                    tests[^1] = more with { Min = Parse(points.Groups["n"].Value) };  // `more than 12 typical points` counts 12 (the maintainer's reading); `less than` stays strict
            }
            else if (Take(ref s, PointCount, out points)) tests.Add(new(Check.Points, Parse(points.Groups["n"].Value)));  // `a 12-point Elk`: at least 12
            var (distance, weight) = (false, false);
            if (Take(ref s, BetweenMetres, out var between)) { tests.Add(new(Check.Distance, Parse(between.Groups["a"].Value), Parse(between.Groups["b"].Value))); distance = true; }
            else if (Take(ref s, Distance, out var d)) { distance = Bound(d, 1, Check.Distance, tests); if (!distance) s += " " + d.Value; }
            if (Take(ref s, BetweenKg, out between)) { tests.Add(new(Check.Weight, Parse(between.Groups["a"].Value), Parse(between.Groups["b"].Value))); weight = true; }
            else if (Take(ref s, Kg, out var kg)) { weight = Bound(kg, 1, Check.Weight, tests); if (!weight) s += " " + kg.Value; }
            else if (Take(ref s, Lb, out var lb)) { weight = Bound(lb, 0.45359237, Check.Weight, tests); if (!weight) s += " " + lb.Value; }
            else if (Take(ref s, WeightPlain, out var plain)) { weight = Bound(plain, 1, Check.Weight, tests); if (!weight) s += " " + plain.Value; }  // no unit: kilograms
            if (distance) s = DistanceWords.Replace(s, " ");
            if (weight) s = WeightWords.Replace(s, " ");
            if (Take(ref s, ScoreAfter, out var score)) { if (!Bound(score, 1, Check.Score, tests)) s += " " + score.Value; }
            else if (Take(ref s, ScoreBefore, out score) && !Bound(score, 1, Check.Score, tests)) s += " " + score.Value;
            var sn = " " + Normalise(s) + " ";
            if (Take(ref sn, Permitted, out _)) tests.Add(new(Check.Permitted));
            TakeReserve(ref sn, tests);
            if (tower.Success) TakeTower(ref sn, tower, tests, places);
            if (spot && anotherAnimal?.Match(sn) is { Success: true } another)
                tests.Add(new(Check.Different, another.Groups["w"].Value is "another" or "last" or "final" or "unique" ? 1 : Array.IndexOf(OrdinalWords, another.Groups["w"].Value), Across: !hunt));  // across the hunts, unless the title or its mission keeps to one hunt
            TakeCoat(ref sn, tests);  // before the species: a bare coat word is one right before it
            TakeSpecies(ref sn, own, tests);
            // several harvests of the hunt: `two ... within 5 minutes (of each harvest)`, `an Elk 5 minutes after another`, `two ... with a single shot` (below), `a fifth ...` when the title or
            // its mission keeps to one hunt; elsewhere an ordinal says nothing more (each harvest finishes one objective, in order)
            var many = Take(ref sn, Many, out var lead) ? AmountOf(lead, "n") : 1;
            Test? sequence = null;
            if (Take(ref sn, Minutes, out var span)) sequence = new(span.Groups["each"].Success ? Check.Each : Check.Within, many, AmountOf(span, "m") * 60);
            else if (Take(ref sn, AfterAnother, out span)) sequence = new(Check.Within, Math.Max(many, 2), AmountOf(span, "m") * 60);
            else if (Take(ref sn, Ordinal, out var nth) && hunt && !spot) sequence = new(Check.Within, Array.IndexOf(OrdinalWords, nth.Groups["o"].Value));  // a spot's ordinal says nothing, as before
            if (sequence is { Min: < 2 })
            {
                sequence = null;
                sn += " minutes ";  // a time for one harvest: the word stays, the objective is not understood
            }
            var sameTime = Take(ref sn, SameTime, out _);
            // `except` ends what the title allows: the weapons named after it (a class, a name, a list of them) are the ones it refuses; what else is left of the tail is read as the rest of the title
            var refused = new HashSet<long>();
            if (sn.IndexOf(" except ", StringComparison.Ordinal) is var cut and >= 0)
            {
                var tail = sn[(cut + " except".Length)..];
                sn = sn[..cut] + " ";
                foreach (var (name, ids) in weaponNames)
                    if (ReplaceFirst(ref tail, " " + name + " "))
                        refused.UnionWith(Family(ids));
                while (WeaponNoun.Match(tail) is { Success: true } noun)
                    refused.UnionWith(TakeWords(ref tail, noun, 6, WeaponsOf));
                sn += refused.Count == 0 ? " except " + tail : tail;  // no weapon after it: the word stays, the objective is not understood
            }
            if (noCrossbows)
                refused.UnionWith(weapons.Where(w => w.Words.Contains("crossbow")).Select(w => w.Id));
            var weaponIds = new HashSet<long>();
            var byNameIds = new HashSet<long>();  // the weapons the title names (with their families)
            bool byName = false, byClass = false, spelled = false;
            foreach (var (name, ids) in weaponNames)
                if (ReplaceFirst(ref sn, " " + name + " "))
                {
                    byName = true;
                    weaponIds.UnionWith(Family(ids));
                    byNameIds.UnionWith(Family(ids));
                    if (longer[name].Length > 0)  // the longer names and the weapons the mission's own text names are accepted too
                    {
                        weaponIds.UnionWith(Family(longer[name].Concat(named ?? [])));
                        byNameIds.UnionWith(Family(longer[name].Concat(named ?? [])));
                    }
                }
            if (Take(ref sn, Traditional, out _))  // the bows without a compound's wheels or a crossbow's stock
            {
                byClass = true;
                weaponIds.UnionWith(weapons.Where(w => w.Class == "Bows & Crossbows" && !w.Words.Contains("compound") && !w.Words.Contains("crossbow")).Select(w => w.Id));
            }
            if (Take(ref sn, OneShot, out var oneShot))  // after the names (a "Single Shot Shotgun" is a weapon), before the nouns (`a single arrow`)
                if (many > 1 && sequence is null && Regex.IsMatch(oneShot.Value, @"shots?\b|arrows?\b|bolts?\b", Rx)) sequence = new(Check.SameShot, many);  // `two Test Deer (at the same time) with a single shot`: one shot killed them all; `two ... each with one heart shot` (the match is `one `) is one shot each, a count nothing here reads
                else tests.Add(new(Check.OneShot));
            sn = PistolOrRevolver.Replace(sn, " handgun ");  // `any ethical pistol or revolver`: the handgun class, the .308 single-shot handguns too
            var classAmmo = new HashSet<long>();  // `any ethical rifle ammunition`, `<class> ammo`: the rounds of that class, whatever weapon fired them
            foreach (var (classWords, ids) in ammoClasses)
                while (Take(ref sn, classWords, out _))
                    classAmmo.UnionWith(ids);
            var asked = new HashSet<string>();  // the classes the nouns of the title name
            var classIds = new HashSet<long>();  // the weapons the class nouns brought
            while (WeaponNoun.Match(sn) is { Success: true } noun)
            {
                var nounSpelled = false;
                if (TakeWords(ref sn, noun, 6, (phrase, n) =>
                    {
                        var found = WeaponsOf(phrase, n).ToArray();
                        if (found.Length > 0)
                            spelled |= nounSpelled = Alternatives(phrase).Any(g => Spelled(g, n).Any());
                        return found;
                    }) is { Length: > 0 } byNoun)
                {
                    byClass = true;
                    weaponIds.UnionWith(byNoun);
                    (nounSpelled ? byNameIds : classIds).UnionWith(byNoun);
                    asked.UnionWith(ClassesIn(noun.Groups["c"].Value));
                }
            }
            var allBut = refused.Count > 0 && weaponIds.Count == 0;
            if (allBut)
                weaponIds.UnionWith(weapons.Select(w => w.Id));  // `any weapon except a rifle`: every weapon but those
            weaponIds.ExceptWith(refused);
            if (Take(ref sn, AvoidAmmo, out var noAmmo))  // `without using any type of buckshot`
                tests.Add(new(Check.NotAmmo, Ids: [.. ammo.Where(a => a.Core.Split(' ').Contains(noAmmo.Groups["w"].Value.TrimEnd('s'))).Select(a => a.Id)]));
            var ammoIds = new HashSet<long>(classAmmo);
            foreach (var (named_, ids) in ammoNames)
                if (Take(ref sn, named_, out _))
                    ammoIds.UnionWith(ids);
            while (AmmoNoun.Match(sn) is { Success: true } noun)
                ammoIds.UnionWith(TakeWords(ref sn, noun, 4, (phrase, _) => phrase.Length == 0 ? [] : ammo.Where(a => InOrder(phrase, a.Words)).Select(a => a.Id)));  // `.30-30` is two words, in this order: `.30-06` is not it
            if (Take(ref sn, AmmoWord, out var word))
                ammoIds.UnionWith(ammo.Where(a => a.Core.Split(' ').Contains(word.Groups["w"].Value.TrimEnd('s'))).Select(a => a.Id));
            if (Take(ref sn, NoScope, out _)) tests.Add(new(Check.NoScope));  // before the sights: "iron sights" are no sight item
            else if (Take(ref sn, Scoped, out _)) tests.Add(new(Check.Scope));
            Take(ref sn, MountedWith, out _);
            var sightIds = new HashSet<long>();
            foreach (var (name, ids) in sightNames)
                if (ReplaceFirst(ref sn, " " + name + " "))
                    sightIds.UnionWith(ids);
            while (SightNoun.Match(sn) is { Success: true } noun)  // `an Aimpoint sight`
            {
                var found = TakeWords(ref sn, noun, 4, (phrase, _) => Content(phrase) is { Length: > 0 } p ? sights.Where(w => p.All(w.Words.Contains)).Select(w => w.Id) : []);
                if (found.Length == 0 && sightIds.Count == 0)
                {
                    sn += " sight ";  // a sight that is none of the items: the word stays, the objective is not understood
                    break;
                }
                sightIds.UnionWith(found);
            }
            if (Take(ref sn, HeartKilling, out _)) tests.Add(new(Check.Organ, Ids: [1]));
            while (Take(ref sn, Avoid, out var avoid))
                tests.Add(new(Check.OrganAvoid, Ids: AvoidMasks(avoid.Groups["o"].Value)));
            var organTaken = Take(ref sn, Organ, out var organ) && OrganMasks(organ.Groups["o"].Value) is { Count: > 0 };
            if (organTaken)
                tests.Add(new(organ.Groups["only"].Success || onlyNamed ? Check.OrganOnly : Check.Organ, Ids: OrganMasks(organ.Groups["o"].Value)));
            else if (onlyNamed)
                sn += " organs ";  // no organ named for it to be about: the words stay, the objective is not understood
            if (Take(ref sn, Stance, out var stance))
                tests.Add(new(Check.Pose, Ids: [stance.Groups["p"].Value.StartsWith("prone", StringComparison.Ordinal) ? 2 : stance.Groups["p"].Value.StartsWith("crouch", StringComparison.Ordinal) ? 1 : 0]));
            Take(ref sn, ThatWas, out _);
            if (Take(ref sn, AvoidState, out var notNow))  // `the Puma should not be running away or charging you`
                tests.Add(new(Check.NotState, Ids: AvoidedStates(notNow.Groups["s"].Value)));
            foreach (var (_, stateWord, states, first) in States)  // an animal state is the killing shot's; `unspooked` is the animal's state at the first hit (unaware when first shot)
                if (Take(ref sn, stateWord, out _))
                    tests.Add(new(first ? Check.FirstState : Check.State, Ids: [.. states]));
            if (Take(ref sn, OffStand, out var off) || Take(ref sn, NoStands, out off))  // `without a platform or blind`: no stand but those named; `without a stand` (a bare word) refuses every one
                tests.Add(new(Check.Stand, Ids: [.. Enumerable.Range(0, StandNames.Length).Select(i => (long)i).Except(Regex.IsMatch(off.Groups["s"].Value, @"(?<!tree ?|tripod ?)\bstands?\b", Rx) ? Enumerable.Range(1, StandNames.Length - 1).Select(i => (long)i) : StandIds(off.Groups["s"].Value))]));
            else if (Take(ref sn, OnStand, out var stand)) tests.Add(new(Check.Stand, Ids: [.. StandIds(stand.Groups["s"].Value)]));
            if (sightIds.Count > 0) tests.Add(new(Check.Scope, Ids: sightIds));
            Dictionary<long, HashSet<long>>? when = null;  // a combination gun is a shotgun when it fired a shotgun shell and a rifle when it fired its rifle round: only for a class named by its noun
            if (!allBut)
                foreach (var id in classIds.Except(byNameIds))  // only the weapons a class noun brought, not one the title names (`the Test Bolt Rifle or any shotgun`)
                    if (also.TryGetValue(id, out var more) && more.Where(c => asked.Contains(c.Key)).ToArray() is { Length: > 0 } hit && hit.All(c => c.Value is not null))
                        (when ??= [])[id] = [.. hit.SelectMany(c => c.Value!)];
            if (weaponIds.Count > 0) tests.Add(new(Check.Weapon, Ids: weaponIds, Basis: allBut ? WeaponBasis.AllBut : !(byName || spelled) ? WeaponBasis.Class : byClass && !spelled ? WeaponBasis.NameAndClass : WeaponBasis.Name, When: when));
            if (ammoIds.Count > 0) tests.Add(new(Check.Ammo, Ids: ammoIds));
            if (many > 1 && sequence is null) sn += lead.Value + " ";  // a number with no time and no shot: it stays, the objective is not understood
            if (sameTime && sequence?.Check != Check.SameShot) sn += " same_time ";
            if (sequence is not null) tests.Add(sequence);  // last: it is counted only for a harvest that meets the rest
            return ([.. tests], string.Join(' ', sn.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !Stops.Contains(w))));
        }

        /// <summary>The first occurrence of `what` (words with a space on each side) in `s` becomes one space; false when there is none.</summary>
        static bool ReplaceFirst(ref string s, string what)
        {
            var at = s.IndexOf(what, StringComparison.Ordinal);
            if (at >= 0) s = s[..at] + " " + s[(at + what.Length)..];
            return at >= 0;
        }

        /// <summary>The weapon items whose name a text (a mission's description) holds whole, the longest name first: `Heavy Recurve Bow` is not also `Recurve Bow`.</summary>
        public long[] WeaponsIn(string text)
        {
            var rest = " " + Words(text) + " ";
            var found = new List<long>();
            foreach (var (name, ids) in weaponNames)
                if (ReplaceFirst(ref rest, " " + name + " "))
                    found.AddRange(ids);
            return [.. found];
        }

        /// <summary>The weapon items whose name has the quoted words (`"Snakebite"` names the compound bows of that name).</summary>
        IEnumerable<long> WeaponsNamed(string quoted)
        {
            var q = Words(quoted);
            return q.Length == 0 ? [] : weapons.Where(w => (" " + w.Name + " ").Contains(" " + q + " ", StringComparison.Ordinal)).Select(w => w.Id);
        }

        static readonly string[] Articles = ["a", "an", "the", "any"];

        static string[] Content(string[] phrase) => [.. phrase.Where(w => !Articles.Contains(w))];

        // the alternatives of a phrase before a class noun (`any 243 or 223 rifle`): the name words of each, an empty phrase being one empty alternative
        static string[][] Alternatives(string[] phrase) => [.. string.Join(' ', phrase).Split(" or ").Select(g => Content(g.Split(' ', StringSplitOptions.RemoveEmptyEntries)))];

        /// <summary>The weapons of a class noun with the name words before it; with alternatives (`any .243 or .223 rifle`) the weapons of each, and none when one of them names none.</summary>
        IEnumerable<long> WeaponsOf(string[] phrase, Match noun)
        {
            var groups = Alternatives(phrase);
            if (groups.Length > 1 && groups.Any(g => g.Length == 0))
                return [];
            var found = groups.Select(g => weapons.Where(w => WeaponOf(w, noun, g)).Select(w => w.Id).Concat(Family(Spelled(g, noun))).Distinct().ToArray()).ToArray();
            return found.All(f => f.Length > 0) ? found.SelectMany(f => f) : [];
        }

        /// <summary>The weapons whose whole name the words and the noun spell, in any order (`a Maker Model Compound Bow` is the `Compound Bow "Maker Model"`): the title names them, so it names their weapon family too.
        /// A name only some of whose words are there (`any .243 rifle`, `any semi-auto shotgun`) is a class.</summary>
        IEnumerable<long> Spelled(string[] words, Match noun) =>
            words.Length == 0 ? [] : weapons.Where(w => WeaponOf(w, noun, words) && w.Words.All(x => words.Contains(x) || x == noun.Groups["c"].Value.Split(' ')[0].TrimEnd('s'))).Select(w => w.Id);

        // does the weapon fit a class noun and the name words before it? (a bare "bow" is not a crossbow; "bow or crossbow" is both)
        bool WeaponOf((long Id, string Name, string Class, HashSet<string> Words) w, Match noun, string[] words)
        {
            var word = noun.Groups["c"].Value.Split(' ')[0].TrimEnd('s');
            bool Is(string c) => w.Class == c || words.Length == 0 && also.TryGetValue(w.Id, out var more) && more.ContainsKey(c);  // a weapon of two classes (a muzzleloading pistol is a muzzleloader and a handgun): for the bare class noun, not when name words narrow it (`an Inline Muzzleloader`)
            var fits = word switch
            {
                "shotgun" => Is("Shotguns"),
                "rifle" => Is("Rifles"),
                "handgun" => Is("Handguns"),
                "muzzleloader" => Is("Muzzleloaders"),
                "revolver" or "pistol" => Is("Handguns") && w.Words.Contains(word),
                "crossbow" or "longbow" => w.Words.Contains(word),
                "gun" => w.Class != "Bows & Crossbows" && !w.Words.Contains("crossbow"),
                _ => w.Class == "Bows & Crossbows" && (noun.Groups["x"].Success || w.Words.Contains("bow") || w.Words.Contains("longbow")),
            };
            return fits && words.All(w.Words.Contains);
        }

        /// <summary>Cuts the noun (a match in `s`) and the longest run of up to `most` words before it that `find` accepts (it gets the words and the noun) out of `s`; the ids it found.</summary>
        static long[] TakeWords(ref string s, Match noun, int most, Func<string[], Match, IEnumerable<long>> find)
        {
            var before = s[..noun.Index].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (var k = Math.Min(most, before.Length); k >= 0; k--)
                if (find(before[^k..], noun).ToArray() is { Length: > 0 } ids)
                {
                    s = " " + string.Join(' ', before[..^k]) + " " + s[(noun.Index + noun.Length)..];
                    return ids;
                }
            s = s[..noun.Index] + " " + s[(noun.Index + noun.Length)..];  // a noun no weapon or ammunition fits is left out of the words: it names nothing
            return [];
        }

        // the `animal_state`s a title refuses: charging 9, and running away (fleeing) 5, 6, 10 and 15: running, flying once spooked, trotting, fleeing to a burrow
        public static readonly long[] RunningAway = [5, 6, 10, 15];

        static HashSet<long> AvoidedStates(string words) =>
            [.. (words.Contains("charging") ? new long[] { 9 } : []).Concat(words.Contains("running") || words.Contains("fleeing") ? RunningAway : [])];

        // Known limit, kept on purpose (#1481): a shotgun shot has one hit event, sent for the first pellet that hits, so organs crossed by later pellets never reach the server and an
        // organ objective may stay open after a shot that did cross the organ.
        // the bits of a hit's `organ2` (bit n is 1 << n): heart 0, right lung 1, left lung 2, liver 3, brain 4, intestines 5, the spine 10, 21 and 22, the shoulder blade 23, the neck
        // bones 24 to 26, the skull 28, the hip bone 29
        public static long Bits(params int[] bits) => bits.Aggregate(0L, (m, b) => m | 1L << b);

        // the soft organs of a hit's `organ2`: every bit but the bones (and the antlers' 27)
        public static readonly long Organs = Bits([.. Enumerable.Range(0, 30).Where(b => b is not (10 or 21 or 22 or 23 or 24 or 25 or 26 or 27 or 28 or 29))]);

        // a mask is met when all its bits are: the heart, either lung, a double lung shot both, the brain
        static HashSet<long> OrganMasks(string words) =>
            words.Contains("double lung") ? [Bits(1, 2)]
            : [.. (words.Contains("heart") ? new[] { Bits(0) } : []).Concat(words.Contains("lung") ? [Bits(1), Bits(2)] : []).Concat(words.Contains("brain") ? [Bits(4)] : [])];

        static HashSet<long> AvoidMasks(string word) => [word switch
        {
            "skull" => Bits(28), "liver" => Bits(3), var w when w.StartsWith("intestine", StringComparison.Ordinal) => Bits(5),
            _ => Bits(10, 21, 22, 23, 24, 25, 26, 28, 29),  // the bones
        }];
    }

    /// <summary>The coverage report of the catalogue's missions: how many objectives the server understands (its kind, species, gender and conditions), how many it does not,
    /// and the objectives it does not, with their mission ids (those objectives are never met); with `rules` every objective's rule in words (<see cref="RuleLines"/>), then the warnings (<see cref="RuleWarnings"/>) when there are any.
    /// With daily templates in the facts file it also counts those the server reads. The `coverage` command prints it.</summary>
    public IEnumerable<string> MissionCoverage(bool rules = false)
    {
        if (missions.Count == 0)
        {
            yield return "missions: none (no catalogue file, or a local server)";
            yield break;
        }
        var all = missions.Values.SelectMany(m => m.Objectives.Select(o => (Mission: m.Id, Objective: o))).ToList();
        bool Understood(Rule r) => r.Kind != Kind.Other && !r.Unknown && !NoPlaceMeets(r);
        var byKind = all.GroupBy(x => x.Objective.Rule.Kind).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count(x => Understood(x.Objective.Rule))}/{g.Count()}");
        var not = all.Where(x => !Understood(x.Objective.Rule)).ToList();
        yield return $"missions: {missions.Count}, objectives: {all.Count}";
        yield return $"understood: {all.Count - not.Count}, not understood: {not.Count} (never met until a version reads them)";
        yield return $"missions fully readable: {missions.Count - not.Select(x => x.Mission).Distinct().Count()} of {missions.Count}";
        if (facts.DailyTemplates.Length > 0)
            yield return $"daily templates read: {dailies.Count} of {facts.DailyTemplates.Length} (an event's: {dailies.Count(d => d.Template.Event is not null)} of {facts.DailyTemplates.Count(t => t.Event is not null)})";
        yield return "understood by kind: " + string.Join(", ", byKind);
        yield return "conditions read: " + string.Join(", ", all.SelectMany(x => x.Objective.Rule.Tests ?? []).GroupBy(t => t.Check).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}"));
        yield return "not understood: of a kind the server does not read " + not.Count(x => x.Objective.Rule.Kind == Kind.Other) + ", with a condition it does not read " + not.Count(x => x.Objective.Rule.Kind != Kind.Other);
        if (overridden.Count > 0)
            yield return $"objectives overridden by {MissionRulesFile}: {overridden.Count}";
        foreach (var m in missions.Values.Where(m => m.FinishAll).OrderBy(m => m.Id))
            yield return $"mission {m.Id} finishes every open objective an event meets (finish_all in {MissionRulesFile})";
        foreach (var (mission, objective) in overridden.Order())
            yield return $"mission {mission} objective {objective} (override): {missions[mission].Objectives.First(o => o.Id == objective).Title}";
        if (placesNamedAnimals)
        {
            var named = all.Select(x => x.Objective.Rule.Tests?.FirstOrDefault(t => t.Check == Check.Named)).Where(t => t is not null).ToList();
            var spawned = all.Count(x => x.Objective.Rule.Tests?.Any(t => t.Check == Check.Spawn) == true && NamedAnimalOf(x.Objective.Rule) is { } a && namedPopulations.ContainsKey(a));
            yield return $"named animals placed (spawn_named_animals): {named.Count(t => t!.Ids is not null) + spawned} objectives in {namedPopulations.Count} populations, {named.Count(t => t!.Ids is null)} named-animal objectives keep the 1000 m guess or are never met";
        }
        yield return "objectives not understood, by mission:";
        foreach (var x in not.OrderBy(x => x.Mission))
            yield return $"mission {x.Mission} objective {x.Objective.Id}: {x.Objective.Title}" + (NoPlaceMeets(x.Objective.Rule) ? " (no place of the catalogue matches it)" : "");
        if (rules)
        {
            yield return "weapons:";  // before the rules: the rules end at the warnings, or at the end of the report
            foreach (var line in WeaponLines())
                yield return line;
            yield return "rules:";
            foreach (var line in RuleLines())
                yield return line;
        }
        var warnings = RuleWarnings().ToList();
        if (warnings.Count > 0)
            yield return "warnings:";
        foreach (var warning in warnings)
            yield return warning;
    }
}
