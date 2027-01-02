// The facts file (server/facts/facts.json): game facts the operator's install does not carry, in this project's own
// format (docs/server.md#the-facts-file). Read once; the code asks it for its tables instead of keeping them.
// The file is public: it holds names, numbers and positions of the game's world only, no id or handle of a person, no saved reply of a server, no host name.
// Add to it only what no install file has: the install is the source of everything it already carries.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed class Facts
{
    /// <summary>The file shipped next to the server.</summary>
    public static Facts Default => defaultFacts.Value;
    static readonly Lazy<Facts> defaultFacts = new(() => Load(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")));

    readonly JsonObject root;

    /// <summary>The first 8 hex digits of the SHA-256 of the file's text: which facts a kill was judged and scored by (<see cref="State.RecordKill"/>).</summary>
    public string Version { get; private init; } = "";

    Facts(JsonObject root)
    {
        this.root = root;
        Animals = [.. Arr("animals").Select(a => (string)a!)];
        foreach (var (family, ids) in Obj("families"))
            foreach (var id in ids!.AsArray())
                Families[(int)Py.L(id)] = family;
        foreach (var (id, rule) in Obj("species_rules"))
        {
            var at = $"facts: species_rules.{id}";
            // an empty list is refused: no list means no rule, which only `no_rule` may say
            if (!int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var species) || species > 99 || rule is not JsonObject o
                || (o["ammo"] is null ? !Py.IsStr(o["no_rule"]) : o["no_rule"] is not null || o["ammo"] is not JsonArray { Count: > 0 } list || !list.All(WholeId)))
                throw new InvalidDataException($"{at}: a species id below 100 with either `ammo` (a non-empty list of item ids) or `no_rule` (why it has none)");
            SpeciesAmmo[species] = [.. (o["ammo"] as JsonArray ?? []).Select(Py.L)];
            if (WholeId(o["like"])) SpeciesLike[species] = (int)Py.L(o["like"]);
        }
        for (var i = 0; i < Animals.Length; i++)
            if (!SpeciesAmmo.ContainsKey(i))
                throw new InvalidDataException($"facts: species_rules: no row for species {i} ({Animals[i]})");
        foreach (var (id, v) in Obj("variants"))
            Variants[int.Parse(id, CultureInfo.InvariantCulture)] = (Py.D(v!["min_score"]), Py.D(v["max_score"]), Py.D(v["css_multiplier"]));
        foreach (var (id, def) in Section("collectables"))
        {
            var at = $"facts: collectables.{id}";
            if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var type)) throw new InvalidDataException($"{at}: the key is not a whole type id");
            if (def is not JsonObject o || o["score"] is not JsonObject range) throw new InvalidDataException($"{at}: an object with a `score: {{min, max}}`");
            if (o["cat"] is { } cat && !Py.IsStr(cat)) throw new InvalidDataException($"{at}.cat: a text");
            if (!Py.IsNum(range["min"]) || !Py.IsNum(range["max"]) || !double.IsFinite(Py.D(range["min"])) || !double.IsFinite(Py.D(range["max"])) || Py.D(range["min"]) > Py.D(range["max"]))
                throw new InvalidDataException($"{at}.score: `min` and `max` finite numbers, min not above max");
            Collectables[type] = o;
        }
        foreach (var (define, def) in Section("items"))
        {
            var at = $"facts: items.{define}";
            if (def is not JsonObject o || !WholeId(o["id"])) throw new InvalidDataException($"{at}: an object with an `id` that is a whole number from 0");
            if (define.StartsWith('#') && define != "#" + Py.L(o["id"]).ToString(CultureInfo.InvariantCulture)) throw new InvalidDataException($"{at}: the key `#<id>` must name the item's own id");
            Items[define] = o;
        }
        var ranks = Obj("ranks");
        RankCap = ranks["cap"] is { } cap ? Py.L(cap) : 0;
        Ranks = [.. (ranks["rows"] as JsonArray ?? []).Select(r => (string?)r!["category"] switch
        {
            "animal" => new Rank(Py.L(r["id"]), (string?)r["title"] ?? "", "animal", [Py.L(r["species"])]),
            "weapon" => new Rank(Py.L(r["id"]), (string?)r["title"] ?? "", "weapon", [.. r["items"]!.AsArray().Select(Py.L)]),
            "collectable" => new Rank(Py.L(r["id"]), (string?)r["title"] ?? "", "collectable", [.. r["types"]!.AsArray().Select(Py.L)]),
            var c => throw new InvalidDataException($"facts: unknown rank category {c}"),
        })];
        var daily = Obj("daily_missions");
        DailyCycle = [.. (daily["cycle"] as JsonArray ?? []).Select(Py.L)];
        DailyDifficulties = [.. (daily["difficulties"] as JsonArray ?? []).Select(d => new DailyDifficulty(Py.L(d!["id"]), (string)d["title"]!, (string)d["alias"]!,
            Py.L(d["cooldown"]), (string)d["color"]!, Py.L(d["reward_id"]), Py.L(d["reward"])))];
        DailyTemplates = [.. (daily["templates"] as JsonArray ?? []).Select(t => new DailyTemplate(Py.L(t!["id"]), Py.L(t["difficulty"]), (string)t["title"]!,
            Py.L(t["giver"]!["id"]), (string)t["giver"]!["alias"]!, (string?)t["giver"]!["name"], (string?)t["giver"]!["image"] ?? ((string)t["giver"]!["alias"]!).ToLowerInvariant() + ".jpg", [.. t["objectives"]!.AsArray().Select(o => (string)o!)], (string?)t["event"], t["needs_content"] is JsonValue nc && nc.GetValue<bool>()))];
        foreach (var (name, t) in daily["event_trophies"] as JsonObject ?? [])
            DailyTrophies[name] = new DailyTrophy(Py.L(t!["count"]), (string)t["name"]!, (string)t["image"]!);
        if (daily["special_rewards"] is JsonObject special)
            Special = new(Py.L(special["difficulty"]), Py.L(special["em"]), special["steps"]!.AsObject().ToDictionary(s => long.Parse(s.Key, CultureInfo.InvariantCulture),
                s => s.Value!["trophy"] is { } t ? new SpecialStep(null, new(Py.L(t["id"]), (string)t["name"]!, (string)t["image"]!)) : new SpecialStep(Py.L(s.Value["item"]), null)));
        StoreAvatars = [.. Arr("store_avatars").Select(a => new StoreAvatar(Py.L(a!["item"]), Py.L(a["id"]), (string)a["name"]!, (string)a["gender"]!))];
        foreach (var (type, rule) in Obj("own_limits")["client_types"] as JsonObject ?? [])
            OwnByType[long.Parse(type, CultureInfo.InvariantCulture)] = Py.IsStr(rule) ? null : Py.L(rule);
        foreach (var (id, rule) in Obj("own_limits")["items"] as JsonObject ?? [])
            OwnByItem[long.Parse(id, CultureInfo.InvariantCulture)] = Py.IsStr(rule) ? null : Py.L(rule);
        foreach (var (name, ev) in Obj("events"))
            CheckRule(name, ev as JsonObject ?? []);
        // the coats 83 to 86 are needed here only by a trophy without a content record (a harvest made before the record); 92 and 94 have no entry because a harvest of them always has one
        // `coat_mounts`, `content_coats` and `client_species` stay in the facts after their event: mounts need them to get their look
        foreach (var (sp, coats) in Obj("coat_mounts"))
            foreach (var (coat, model) in coats as JsonObject ?? throw new InvalidDataException($"facts: coat_mounts.{sp}: an object of {{coat id: species id}}"))
                CoatMounts[(long.Parse(sp, CultureInfo.InvariantCulture), long.Parse(coat, CultureInfo.InvariantCulture))] = WholeId(model) ? Py.L(model)
                    : throw new InvalidDataException($"facts: coat_mounts.{sp}.{coat}: a whole species id");
        foreach (var (at, model) in CoatMounts)
            MountedBase[(model, at.Coat)] = at.Species;
        foreach (var (sp, def) in Obj("content_coats"))
        {
            var at = $"facts: content_coats.{sp}";
            if (!long.TryParse(sp, NumberStyles.None, CultureInfo.InvariantCulture, out var species) || def is not JsonObject d || !Py.IsStr(d["event"]) || !Py.IsStr(d["base_texture"]) || d["base_texture_female"] is { } f && !Py.IsStr(f)
                || d["coats"] is not JsonArray coats || coats.Any(c => !WholeId(c)))
                throw new InvalidDataException($"{at}: {{event: an event name, base_texture: a texture name, base_texture_female: a texture name (optional), coats: [coat id, ...]}}");
            ContentEvents.Add((string)d["event"]!);
            foreach (var coat in coats)
                ContentCoats[(species, Py.L(coat))] = ((string)d["base_texture"]!, (string?)d["base_texture_female"]);
            if (d["min_content_version"] is not { } needed)
                continue;
            foreach (var (coat, version) in needed as JsonObject ?? throw new InvalidDataException($"{at}.min_content_version: an object of {{coat id: version}} (optional)"))
                CoatVersions[long.TryParse(coat, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && coats.Any(c => Py.L(c) == id) && MinContentVersion(version) is { } from ? (species, id)
                    : throw new InvalidDataException($"{at}.min_content_version.{coat}: a coat of `coats` with a whole number from 1")] = (from, (string)d["event"]!);
        }
        foreach (var (sp, list) in Obj("rare_coats"))
            RareCoats[long.TryParse(sp, NumberStyles.None, CultureInfo.InvariantCulture, out var rareSpecies) ? rareSpecies : throw new InvalidDataException($"facts: rare_coats.{sp}: a species id")] =
                list is JsonArray coatIds && coatIds.All(WholeId) ? [.. coatIds.Select(Py.L)] : throw new InvalidDataException($"facts: rare_coats.{sp}: [coat id, ...]");
        foreach (var (id, def) in Obj("client_species"))
        {
            var at = $"facts: client_species.{id}";
            if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var species) || species is < 1 or > 99 || Animals.Length > 0 && species < Animals.Length)
                throw new InvalidDataException($"{at}: a species id from 1 to 99 that `animals` does not list");
            if (def is not JsonObject d || !WholeId(d["base"]) || Animals.Length > 0 && Py.L(d["base"]) >= Animals.Length || !Py.IsStr(d["type"]) || !Py.IsStr(d["event"]))
                throw new InvalidDataException($"{at}: `base` (a species of `animals`), `type` (an animal_types name) and `event` (an event name) are needed");
            // a variant's own list: never widen the event's `reserves` to show it on more of them, which also moves the start hours, the game's event behaviour and the event ammunition rules
            int[]? reserves = null;
            if (d["reserves"] is { } list)
            {
                reserves = list is JsonArray { Count: > 0 } a && a.All(WholeId) ? [.. a.Select(r => (int)Py.L(r))] : throw new InvalidDataException($"{at}.reserves: a list of game reserve numbers (optional)");
                var animal = Animals.ElementAtOrDefault((int)Py.L(d["base"]));
                foreach (var r in reserves)
                    if (reserves.Count(x => x == r) > 1 || Arr("reserves").FirstOrDefault(x => Py.L(x!["id"]) == r + 1L)?["populations"] is not JsonArray pops || !pops.Any(p => animal is not null && Py.Str(p?["animal"]) == animal))
                        throw new InvalidDataException($"{at}.reserves: {r} is listed twice or is no reserve where the base species lives");
            }
            var from = d["min_content_version"] is not { } version ? 0
                : MinContentVersion(version) ?? throw new InvalidDataException($"{at}.min_content_version: a whole number from 1 (optional)");
            ClientSpecies[species] = new(species, Py.L(d["base"]), Py.Str(d["type"]), Py.Str(d["event"]), reserves, from);
            ContentEvents.Add(Py.Str(d["event"]));
        }
        var addons = new Dictionary<string, Addon>(StringComparer.Ordinal);
        foreach (var (id, def) in Obj("addons"))
        {
            var at = $"facts: addons.{id}";
            if (def is not JsonObject d || !WholeId(d["species"]) || MinContentVersion(d["min_content_version"]) is not { } from)
                throw new InvalidDataException($"{at}: {{species: a species of `animals`, min_content_version: a whole number from 1}}");
            var species = Py.L(d["species"]);
            if (species >= Animals.Length || addons.Values.Any(a => a.Species == species))
                throw new InvalidDataException($"{at}.species: {species} is no species of `animals` of its own");
            int[] rows = [.. Arr("reserves").SelectMany(r => r!["populations"] as JsonArray ?? []).Where(p => Py.Str(p?["animal"]) == Animals[species]).Select(p => (int)Py.L(p!["index"]))];
            if (rows.Length == 0) throw new InvalidDataException($"{at}: no population row names {Animals[species]}");
            int[] on = [.. Arr("reserves").Where(r => (r!["populations"] as JsonArray ?? []).Any(p => Py.Str(p?["animal"]) == Animals[species])).Select(r => (int)Py.L(r!["id"]) - 1)];
            addons[id] = new(id, (int)species, from, rows, on);
        }
        Addons = addons;
    }

    /// <summary>An animal a player can switch off for his hunts (`addons`): its species, the first version of the permanent content package that holds it, and the population rows that name it, and the game reserve numbers those rows are on.</summary>
    public sealed record Addon(string Id, int Species, int MinContentVersion, IReadOnlyList<int> Rows, IReadOnlyList<int> Reserves);

    /// <summary>`addons` by id, in the file's order.</summary>
    public IReadOnlyDictionary<string, Addon> Addons { get; }

    /// <summary>The one filter of the add-ons: whether a list that has the add-ons <paramref name="ids"/> (those on offer, or a hunt's) shows the species. True for every species that is no add-on's.</summary>
    public bool HasSpecies(long species, IReadOnlyCollection<string> ids)
    {
        foreach (var addon in Addons.Values)
            if (addon.Species == species)
                return ids.Contains(addon.Id);
        return true;
    }

    /// <summary>A species only a patched client knows: <paramref name="Id"/> is recorded as its base species <paramref name="Base"/> (<see cref="Facts.Folded"/>), its animal_types name is <paramref name="Type"/> (the population rows of the base species
    /// swap to it) and the connect sends its per-species data (a copy of the base's) only while the event <paramref name="Event"/> runs, on the game's reserve numbers <paramref name="Reserves"/> (null: the event's own), to a game whose
    /// content version reaches <paramref name="MinContentVersion"/> (0: every game with the event's content). That version is the `community` package's alone: new or changed event animals and coats go into a new
    /// version of it, also when a seasonal package changes with them.</summary>
    public sealed record Variant(long Id, long Base, string Type, string Event, int[]? Reserves = null, int MinContentVersion = 0);

    /// <summary>`client_species`: the species ids a patched client uses for variants of a base species. Nothing the server stores or judges carries one: <see cref="Folded"/> turns it into its base at every client request.</summary>
    public readonly Dictionary<long, Variant> ClientSpecies = [];

    /// <summary>The species id with a client-side variant turned into its base species, a non-typical rack's 100 and up kept (162 is 118); every other id as it is.</summary>
    public long Folded(long species) => species >= 0 && ClientSpecies.TryGetValue(species % 100, out var v) ? species - species % 100 + v.Base : species;

    /// <summary>The event kinds' species fields of a heartbeat's events (1 `species`, the catalogue id + 1; 3 `extended_species`; 7 `species`; 36 `species_id`) folded in place (<see cref="Folded"/>): what is stored is the base species.
    /// A harvest (event 3) or a shot (event 1) whose species was folded keeps the species as the game sent it under <see cref="RawSpeciesKey"/> (the client never sends that key: one it sends is dropped), which the harvest page's `content` record is made from
    /// (the game reports the moose's and the roe deer's kill under the base species and only their shots under the variant: <see cref="State.ShotSpecies"/>).</summary>
    public void FoldEvents(JsonArray events)
    {
        foreach (var e in events.OfType<JsonObject>())  // a carcass (<see cref="Carcasses"/>) arrives under no number of its own
            if (PickedUp(e) is { } picked)
                e["extended_species"] = picked.Species;
            else if (Sighted(e) is { } sighted)
                e["species"] = sighted.Species;
        if (ClientSpecies.Count == 0) return;
        foreach (var e in events.OfType<JsonObject>())
        {
            e.Remove(RawSpeciesKey);  // whatever the event's kind (a kind sent as text is stored as its number): only a species that was folded here is kept
            var kind = Py.IsNum(e["event"]) ? Py.L(e["event"]) : -1;
            (string? key, long plus) = kind switch { 1 => ("species", 1L), 3 => ("extended_species", 0L), 7 => ("species", 0L), 36 => ("species_id", 0L), _ => (null, 0L) };
            var keeps = kind is 1 or 3;
            if (key is not null && Py.IsNum(e[key]))
            {
                var (raw, folded) = (Py.L(e[key]) - plus, Folded(Py.L(e[key]) - plus));
                if (keeps && folded != raw) e[RawSpeciesKey] = raw;
                e[key] = folded + plus;
            }
        }
    }

    /// <summary>The key of a harvest event (3) or a shot event (1) that holds the species the game sent when it was a client-side species (<see cref="FoldEvents"/>), whole as sent (a non-typical rack's hundreds kept).</summary>
    public const string RawSpeciesKey = "client_species";

    // The carcasses a game can place dead for a hunter to pick up: the elk wolves have left on the reserve (#2175) and the doe of a content package (#2224). The game gives them no species number (0, 101 and 1852142194
    // have arrived with the elk), so they are told by what it does send: the pick-up (event 3) by the carcass's own skin; the sighting (event 7), which names no texture, by the carcass's coat and female,
    // and for the elk also by population 0 and an elk's weight. Population 0 is also the first reserve's deer's, so the weight is what keeps their coat 6 does out: no whitetail or mule deer doe weighs 150 kg.
    // The doe's coat is no other animal's, and its sighting can carry junk for the species, individual and population.
    // It is its species on the hunt page and counts for nothing: no statistics, hunterscore, achievements, missions, challenges, competitions, bests, community goal or gm$.

    /// <summary>A carcass: its skin, its coat and the species stored for it; what its sighting must also hold besides coat and female: population 0 and at least <paramref name="MinGrams"/>.</summary>
    public sealed record CarcassKind(string Texture, long Coat, long Species, bool PopulationZero = false, long MinGrams = 0);

    /// <summary>The elk's, which `admin carcasses` looks for in what was stored before (<see cref="State.CorrectCarcasses"/>).</summary>
    public const long CarcassSpecies = 38, CarcassCoat = 6;
    public const string CarcassTexture = "rocky_mountains_elk_tset6_dif.dds";

    // Coat 112 is reserved for the doe carcass: female plus coat 112 alone tells its sighting, so no other animal may ever get that number, a new content package's included.
    // Release order for a new kind of carcass: first the server that knows it, then the launcher, then `min_launcher`, then the content package that places it; in another order it is
    // stored as a whitetail harvest, and `admin carcasses`, which corrects the elk only, repairs none.
    static readonly CarcassKind[] Carcasses =
    [
        new(CarcassTexture, CarcassCoat, CarcassSpecies, PopulationZero: true, MinGrams: 150_000),
        new("deer_female_carcass_dif.dds", 112, 0),
    ];

    /// <summary>The SQL condition that the sighting (event 7) in the column `body` is an animal's, no carcass's (<see cref="IsCarcassSighting"/>). A carcass can carry the number of a living animal of its hunt, and the living animal
    /// wins (<see cref="State.SightingId"/>).</summary>
    internal static readonly string AnimalSighting = string.Join(" AND ", Carcasses.Select(c =>
        $"NOT (json_extract(body, '$.gender') IS 1 AND json_extract(body, '$.texture') IS {c.Coat}"
        + (c.PopulationZero ? " AND json_extract(body, '$.population') IS 0" : "")
        // a text is above every number to SQLite, so the weight's type is asked too, as <see cref="Sighted"/> does
        + (c.MinGrams > 0 ? $" AND IFNULL(json_type(body, '$.weight_grams') IN ('integer', 'real'), 0) AND json_extract(body, '$.weight_grams') >= {c.MinGrams}" : "") + ")"));

    /// <summary>The SQL condition that the harvest page or harvest event in the JSON column <paramref name="body"/> is no carcass pick-up.</summary>
    internal static string NotCarcass(string body) => string.Join(" AND ", Carcasses.Select(c => $"json_extract({body}, '$.base_texture') IS NOT '{c.Texture}'"));

    static CarcassKind? PickedUp(JsonObject e) =>
        e["base_texture"] is JsonValue t && t.TryGetValue<string>(out var name) ? Array.Find(Carcasses, c => c.Texture == name) : null;

    static CarcassKind? Sighted(JsonObject e) =>
        State.Is(e["event"], 7) && State.Is(e["gender"], 1)
            ? Array.Find(Carcasses, c => State.Is(e["texture"], c.Coat) && (!c.PopulationZero || State.Is(e["population"], 0))
                                         && (c.MinGrams == 0 || Py.IsNum(e["weight_grams"]) && Py.D(e["weight_grams"]) >= c.MinGrams))
            : null;

    /// <summary>Is the harvest event (or its page) <paramref name="e"/> the pick-up of a carcass? Only a harvest has a `base_texture`.</summary>
    public static bool IsCarcass(JsonObject e) => PickedUp(e) is not null;

    /// <summary>Is the event <paramref name="e"/> the sighting (event 7) of a carcass?</summary>
    public static bool IsCarcassSighting(JsonObject e) => Sighted(e) is not null;

    /// <summary>The species field <paramref name="key"/> of <paramref name="node"/> as its base species, in place: a client-side species (<see cref="Folded"/>), or a species a mount model stands for with the coat in <paramref name="coatKey"/>
    /// (`coat_mounts`, reversed: the model a lodge reply names for that coat is the species it was made from). The field is read as the wire reads it (<see cref="State.WireId"/>), and keeps its kind: text stays text.</summary>
    public void FoldSpecies(JsonObject node, string key, string? coatKey = null)
    {
        if (ClientSpecies.Count == 0 && MountedBase.Count == 0 || State.WireId(node[key], key) is not { } id) return;
        var folded = BaseOf(id, coatKey is null ? null : State.WireId(node[coatKey], coatKey));
        if (folded != id)
            node[key] = Py.IsStr(node[key]) ? folded.ToString(System.Globalization.CultureInfo.InvariantCulture) : folded;
    }

    /// <summary>The base species of <paramref name="species"/> worn with the coat <paramref name="coat"/> (when known): the species a mount model of that coat stands for, else <see cref="Folded"/>. A species that is no model of a mount keeps its number, whatever its hundreds.</summary>
    public long BaseOf(long species, long? coat) => coat is { } c && MountedBase.TryGetValue((species, c), out var from) ? from : Folded(species);

    /// <summary>`coat_mounts` the other way round: (mount model, coat) to the species the coat belongs to.</summary>
    readonly Dictionary<(long Model, long Coat), long> MountedBase = [];

    /// <summary>`coat_mounts`: a coat can have its own mount model. The species id the lodge replies send for a trophy of (species, coat) instead of its own, so the game picks that species' mount entity.</summary>
    readonly Dictionary<(long Species, long Coat), long> CoatMounts = [];

    /// <summary>`content_coats`: the coats a game has only with the event's content, per species: `{species id: {"event": the event's name, "base_texture": the plain coat's texture name, "base_texture_female": the female's, when it differs, "coats": [coat id, ...], "min_content_version": {coat id: version}}}` (the last optional, for the coats a later content package added).</summary>
    readonly Dictionary<(long Species, long Coat), (string Plain, string? Female)> ContentCoats = [];

    /// <summary>The coats of `content_coats` that need a newer content than the first (`min_content_version`), with their event.</summary>
    // Versions of the `community` content package: 11 is the first published (reindeer, moose and roe deer, coats 83 to 94), 13 brought coats 95 to 111, 14 was current when the version numbers came in.
    // A new animal or coat must get the version that first carries it: an entry without a number is never held back.
    readonly Dictionary<(long Species, long Coat), (int Version, string Event)> CoatVersions = [];

    /// <summary>The lowest content version of a game that shows this species (a client-side species' own `min_content_version`) in this coat; 0 for what no later content package added. A coat of `content_coats` needs its own number
    /// and that of the client-side species of its base, which draw it (the lowest of them).</summary>
    // Competitions are not checked against this on purpose: they give a player nothing to hunt and send his game nothing; without the animal he just has no harvest to rank.
    public int NeededVersion(long species, long? coat = null)
    {
        var own = ClientSpecies.GetValueOrDefault(species % 100)?.MinContentVersion ?? 0;
        if (coat is not { } c)
            return own;
        var key = (Species: Folded(species) % 100, c);
        var drawn = ContentCoats.ContainsKey(key) ? ClientSpecies.Values.Where(v => v.Base == key.Species).Select(v => v.MinContentVersion).DefaultIfEmpty().Min() : 0;
        return Math.Max(Math.Max(own, drawn), CoatVersions.GetValueOrDefault(key).Version);
    }

    /// <summary><see cref="NeededVersion"/> of a trophy's mount as <see cref="ForViewer"/> sends it: its coat's, and that of the species it is built from (the coat's mount model, else <paramref name="kin"/>).</summary>
    public int MountVersion(long species, long? coat, long? kin) => Math.Max(NeededVersion(species, coat),
        (coat is { } c && CoatMounts.TryGetValue((species, c), out var model) ? model : kin) is { } shown ? NeededVersion(shown) : 0);

    /// <summary>`rare_coats`: the coats of each species the trophy feed posts for (#2053): albino, melanistic, piebald, leucistic and dilute coats, the species' event coats (the Yule Cat's 14 too) and the coats of `content_coats` but the commonest ones (the reindeer's Midnight 83 and Nordic 84).</summary>
    // Made from the server's harvests and restored trophies (#2053). A coat that is regular for its own species is not listed even where it is rare elsewhere (coat 2 of species 25),
    // and the commonest event coats are left out because they would fill the Discord channel. Add the rare coats of every new species or event here, or the rare rule never posts them.
    readonly Dictionary<long, HashSet<long>> RareCoats = [];

    public bool IsRareCoat(long species, long coat) => RareCoats.TryGetValue(species, out var coats) && coats.Contains(coat);

    /// <summary>The events that have content a game must have installed (`content_coats` or `client_species` name them).</summary>
    readonly HashSet<string> ContentEvents = [];

    /// <summary>Whether the event <paramref name="name"/> has content only a game with the event's content can show (<see cref="ForViewer"/>): what the event adds to a connect of another game is left out (<see cref="State.AddSeasonal"/>), and
    /// a joiner of such a game must have it too (<see cref="State.JoinGame"/>).</summary>
    public bool NeedsContent(string name) => ContentEvents.Contains(name);

    /// <summary>A trophy's `trophy_details` (or a placing-list row) as the viewer's game can show it, changed in place. A viewer whose game has the content (<paramref name="content"/>, <see cref="State.HasSpeciesContent"/>) gets the
    /// mount model of its coat (`coat_mounts`: the species id of the model, a <see cref="ClientSpecies"/> id included); any other viewer gets a coat that needs the content as the plain one (coat 0, the species' own texture, no
    /// hat texture) and no model of its own, since its game has neither: it would draw the missing-texture colour or find no model. <paramref name="mount"/> false leaves the species as it is (the placing list: the editor previews the animal as its own species). Only the reply changes: the stored kill and row keep the real coat.
    /// <paramref name="kin"/> is the client-side species a harvest's `content` record names (its typical id): a viewer with the content gets the coat's own mount model when the coat has one (`coat_mounts`: the fox's 1014, the reindeer Clarice's 1062, a model of the same animal with its accessory), else the record's species whatever the coat; without a record (an older harvest) the coat's mount model decides.</summary>
    /// A skull (<paramref name="skull"/>) never gets an accessory model (an id of 1000 and up: the fox's hats 1014, the Clarice collar 1062, the Yule lynx 1049): the game finds a skull's features under the model id + 1000, which no type has, and does not check for none (a crash); it gets the model's own species (id − 1000) instead.
    public void ForViewer(JsonObject details, bool content, bool mount = true, long? kin = null, bool skull = false)
    {
        if (State.WireId(details["species"], "species") is not { } species || State.WireId(details["texture_id"], "texture_id") is not { } coat) return;  // the ids as the wire reads them (text and signs included); a row the reply does not override stays as it is
        var key = (species, coat);
        if (content)
        {
            if (mount && (CoatMounts.TryGetValue(key, out var model) ? model : kin is { } k && ClientSpecies.ContainsKey(k) ? k : (long?)null) is { } shown) details["species"] = skull && shown >= 1000 ? shown - 1000 : shown;
        }
        else if (ContentCoats.TryGetValue(key, out var plain))
        {
            details["texture_id"] = 0;
            details["base_texture"] = plain.Female is { } female && State.WireId(details["gender"], "gender") == 1 ? female : plain.Plain;
            if (details["fur_texture"] is not null) details["fur_texture"] = "";
        }
    }

    /// <summary>The ammunition rule's data of the event <paramref name="name"/> (#582) is refused at load, naming the entry, rather than misjudging kills: `ethical` with a non-empty `ammo` and `species` of
    /// whole ids, every species id one of `animals` (when the file has them); `creatures` and the species of `coats` among `ethical.species`, a creature with no coats; each `coats` entry with `possessed` and
    /// `normal` lists of whole coat ids, not both empty, no coat in both.</summary>
    void CheckRule(string name, JsonObject ev)
    {
        var at = $"facts: events.{name}";
        bool Id(JsonNode? n) => n is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number && Py.D(v) is var d && d == Math.Floor(d) && d >= 0;
        long[] Ids(JsonNode? list, string where, bool species)
        {
            if (list is not JsonArray a || a.Any(n => !Id(n)))
                throw new InvalidDataException($"{at}.{where}: a list of whole ids");
            if (species && Animals.Length > 0 && a.FirstOrDefault(n => Py.L(n) >= Animals.Length) is { } unknown)
                throw new InvalidDataException($"{at}.{where}: {unknown} is no species of `animals`");
            return [.. a.Select(Py.L)];
        }
        foreach (var key in (string[])["missions", "mission_packs"])
            if (ev[key] is { } listed)
                Ids(listed, key, false);
        // written into the trophy row when the mission completes, for good: a name the picture route does not answer is refused here
        if (ev["mission_trophy_image"] is { } image && !(Py.IsStr(image) && Competition.TrophyName.IsMatch(Py.Str(image))))
            throw new InvalidDataException($"{at}.mission_trophy_image: a picture name of lower-case letters, digits and _");
        // the list must name every coat the campaign's reindeer spawn with (0 the common cow; 2, 5 and 16 the rare ones; 83 to 86 the winter coats; 90 Clarice; 95 to 97 the red-nosed bulls):
        // the event has no `ethical` list to take the coats from, so a reindeer in an unlisted coat doesn't count. Add a new coat here too.
        if (ev["campaign"]?["coats"] is { } own && Ids(own, "campaign.coats", false).Length == 0)
            throw new InvalidDataException($"{at}.campaign.coats: empty");
        if (ev["presents"] is { } presents)
            Presents[name] = ReadPresents($"{at}.presents", presents);
        if (ev["animals"] is { } animals)
        {
            // the panel sends the list as it is (#2028): the card's `key` names its picture and its texts, `reserves` are the game's reserve numbers (empty: every reserve), `rarity` is `one_in` of `of`
            if (animals is not JsonArray list || list.Count == 0 || list.Any(a => a is not JsonObject o || !Py.IsStr(o["key"]) || !Id(o["species"]) || (o["coat"] is { } c && !Id(c))
                    || (o["rarity"] is { } q && (q is not JsonObject ro || !Id(ro["one_in"]) || Py.L(ro["one_in"]) < 2 || !Py.IsStr(ro["of"]) || !RarityWords.Contains(Py.Str(ro["of"]))))))
                throw new InvalidDataException($"{at}.animals: a list of objects with a `key`, a whole `species`, an optional whole `coat`, `reserves` and a `rarity` of `one_in` (2 or more) and `of` (one of {string.Join(", ", RarityWords)}), every `key` once");
            if (list.Select(a => Py.Str(a!["key"])).Distinct().Count() != list.Count)
                throw new InvalidDataException($"{at}.animals: a `key` twice");
            foreach (var a in list)
            {
                if (a!["reserves"] is { } r)
                    Ids(r, "animals.reserves", false);
                // `coats`: the animal's coats and the share of the animal's kind each has, in percent (the card's chance bars); the shares add up to 100 at most
                if (a["coats"] is { } shares && (shares is not JsonArray cl || cl.Count == 0 || cl.Any(c => c is not JsonObject co || !Py.IsStr(co["key"]) || !Py.IsNum(co["percent"]) || Py.D(co["percent"]) is <= 0 or > 100)
                        || cl.Select(c => Py.Str(c!["key"])).Distinct().Count() != cl.Count || cl.Sum(c => Py.D(c!["percent"])) > 100.001))
                    throw new InvalidDataException($"{at}.animals: `coats` is a list of objects with a `key` (each once) and a `percent` above 0 and at most 100, adding up to 100 at most");
            }
        }
        if (ev["ethical"] is null && ev["creatures"] is null && ev["coats"] is null)
            return;
        if (ev["ethical"] is not JsonObject ethical)
            throw new InvalidDataException($"{at}.ethical: missing, and `creatures` or `coats` need it");
        if (Ids(ethical["ammo"], "ethical.ammo", false).Length == 0)
            throw new InvalidDataException($"{at}.ethical.ammo: empty");
        var named = Ids(ethical["species"], "ethical.species", true).ToHashSet();
        if (named.Count == 0)
            throw new InvalidDataException($"{at}.ethical.species: empty");
        var creatures = ev["creatures"] is null ? [] : Ids(ev["creatures"], "creatures", true);
        if (creatures.FirstOrDefault(c => !named.Contains(c), -1) is var stray and >= 0)
            throw new InvalidDataException($"{at}.creatures: {stray} is not in ethical.species");
        if (ev["coats"] is null)
            return;
        if (ev["coats"] is not JsonObject coats)
            throw new InvalidDataException($"{at}.coats: an object of species ids");
        foreach (var (key, entry) in coats)
        {
            var where = $"coats.{key}";
            if (!long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var sp) || sp.ToString(CultureInfo.InvariantCulture) != key || Animals.Length > 0 && sp >= Animals.Length)
                throw new InvalidDataException($"{at}.{where}: not a species id of `animals`");
            if (!named.Contains(sp) || creatures.Contains(sp))
                throw new InvalidDataException($"{at}.{where}: a species with a possessed version (in ethical.species, not a creature)");
            if (entry is not JsonObject lists)
                throw new InvalidDataException($"{at}.{where}: an object of a `possessed` and a `normal` list");
            // a missing list is an empty one, as Proves reads it
            var possessed = Ids(lists["possessed"] ?? new JsonArray(), where + ".possessed", false);
            var normal = Ids(lists["normal"] ?? new JsonArray(), where + ".normal", false);
            if (possessed.Length == 0 && normal.Length == 0)
                throw new InvalidDataException($"{at}.{where}: both lists empty: the entry decides nothing");
            if (possessed.Intersect(normal).FirstOrDefault(-1) is var both and >= 0)
                throw new InvalidDataException($"{at}.{where}: coat {both} is in both lists");
        }
    }

    /// <summary>The shipped file: besides what <see cref="Parse"/> checks, it must hold `collectables` and `items` (a server that lost them would score every pickup 0 and serve the install's numbers unchecked).</summary>
    public static Facts Load(string path)
    {
        var facts = Parse(File.ReadAllText(path));
        return facts.Collectables.Count == 0 || facts.Items.Count == 0 ? throw new InvalidDataException($"{path}: facts: `collectables` and `items` are missing or empty") : facts;
    }

    public static Facts Parse(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("facts: not a JSON object");
        return root["format"] is JsonValue f && Py.Eq(f, JsonValue.Create(1)) ? new Facts(root) { Version = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json)))[..8] } : throw new InvalidDataException("facts: unknown format");
    }

    JsonObject Obj(string key) => root[key] as JsonObject ?? [];
    /// <summary>A table of the numbers the server scores with: absent is empty, but present it must be an object (an array or text is refused, not read as empty).</summary>
    JsonObject Section(string key) => root[key] is null ? [] : root[key] as JsonObject ?? throw new InvalidDataException($"facts: `{key}` is not an object");
    static bool WholeId(JsonNode? n) => Py.IsNum(n) && Py.D(n) is var d && d == Math.Floor(d) && d >= 0 && d < 9007199254740992;
    // a number above the published `community` version hides the animal or coat from everyone, silently; a missing one sends it to games with an older package
    static int? MinContentVersion(JsonNode? n) => WholeId(n) && Py.L(n) is >= 1 and <= int.MaxValue ? (int)Py.L(n) : null;
    JsonArray Arr(string key) => root[key] as JsonArray ?? [];

    /// <summary>The animal ids in id order: the index is the catalogue id and the index of `spawn_licenses`.</summary>
    public readonly string[] Animals;

    /// <summary>Species id → score family (Scoring).</summary>
    public readonly Dictionary<int, string> Families = [];

    /// <summary>The permitted ammunition of each species (`species_rules`, by species id), which kills are judged by and the store shows; empty for a species that has no rule by design
    /// (`no_rule`: the dogs, ...). A species without an entry is one the file does not know.</summary>
    // A kill of a species without a row is disqualified (it would score nothing anyway, with no family or variant here): look for the row first when a new species scores nothing.
    public readonly Dictionary<int, long[]> SpeciesAmmo = [];

    /// <summary><see cref="SpeciesAmmo"/> as a list per species id, empty where the species has no rule or no row: what the server judges by, and, without the add-ons' rows, the connect reply's `ethical`.</summary>
    public JsonArray AmmoTable() => new([.. Enumerable.Range(0, SpeciesAmmo.Count == 0 ? 0 : SpeciesAmmo.Keys.Max() + 1)
        .Select(id => (JsonNode?)new JsonArray([.. SpeciesAmmo.GetValueOrDefault(id, []).Select(a => (JsonNode?)a)]))]);

    /// <summary>`species_rules.<id>.like`: the species whose connect `species` row (behaviour and scale) a species the connect sample does not list takes.</summary>
    public readonly Dictionary<int, int> SpeciesLike = [];

    /// <summary>Per variant id (the species id, or 100 and up for a non-typical one): the min and max score of its trophies and the css multiplier of its gm$ (`variants`). A species with no row is not scored (the dogs, the sasquatch).</summary>
    public readonly Dictionary<int, (double Lo, double Hi, double Mult)> Variants = [];

    /// <summary>Per collectable type id (`collectables`): `{cat, score: {min, max}}`, the score range of a pickup and the `cat` that picks the text of its score.</summary>
    // Two ranges are estimates, not the game's numbers: 2055 (40.6 to 88.9) is the range of the original scores of restored single antlers, and the pancake items 1041 to 1045 (1 to 3)
    // take the range of comparable seasonal items (pot of gold, valentine, rose), since the install lists no other item of their event. The pancakes have no `cat`: their text has no unit.
    public readonly Dictionary<long, JsonObject> Collectables = [];

    /// <summary>Per item `define` (`items`): the item's id and the non-text fields of its install definition that the server reads (<see cref="ItemNumbers"/>). The one item whose define names the game is under `#<id>`: the repository never holds that name.</summary>
    public readonly Dictionary<string, JsonObject> Items = [];

    /// <summary>The key in <see cref="Items"/> of an install definition: its `define`, else `#<id>` when the definition has the identity the file recorded under it (`cat`, `group`, `type` and `parent` the same: an
    /// unrelated item that a build gave that id is not taken for it); null when the file has neither.</summary>
    public string? ItemKey(JsonObject d)
    {
        if (d["define"] is JsonValue define && Py.IsStr(define) && Items.ContainsKey((string)define!)) return (string)define!;
        if (!Py.IsNum(d["id"])) return null;
        var key = "#" + Py.L(d["id"]).ToString(CultureInfo.InvariantCulture);
        if (!Items.TryGetValue(key, out var f)) return null;
        return new[] { "cat", "group", "type", "parent" }.All(k => Py.Eq(f[k], d[k])) ? key : null;
    }

    static readonly string[] ItemFields = ["id", "cat", "group", "type", "price", "silver_price", "units", "client_type", "translation_id", "parent"];
    static readonly string[] ItemTexts = ["name", "description", "variationname", "shortname", "unit_name", "image", "sponsor_image"];

    /// <summary>The fields of an install item definition that <see cref="Items"/> holds: `id`, `cat`, `group`, `type`, `price`, `silver_price`, `units`, `client_type`, `translation_id`, `parent`,
    /// `weight` (`inventory.weight`), `ammo` (`extra.ammo`, the ballistics) and `attachments` (`extra.weapon.attachments`).</summary>
    public static JsonObject ItemNumbers(JsonObject d)
    {
        var n = new JsonObject();
        foreach (var key in ItemFields)
            if (d[key] is { } v) n[key] = v.DeepClone();
        if ((d["inventory"] as JsonObject)?["weight"] is { } weight) n["weight"] = weight.DeepClone();
        var extra = d["extra"] as JsonObject;
        if (extra?["ammo"] is { } ammo) n["ammo"] = ammo.DeepClone();
        if ((extra?["weapon"] as JsonObject)?["attachments"] is { } attachments) n["attachments"] = attachments.DeepClone();
        return n;
    }

    /// <summary>The install's item definitions (`item.json`, the array is changed and returned) with the facts file's numbers: a definition whose `define` (or `#<id>`) the file holds keeps only its texts (name, description, variation,
    /// short name, unit name, picture names) and gets every other field from <see cref="Items"/>, so a build of the install with other numbers serves the same; one the file lacks stays as the install has it.</summary>
    public JsonArray ItemDefinitions(JsonArray install)
    {
        for (var i = 0; i < install.Count; i++)
        {
            if (install[i] is not JsonObject d || ItemKey(d) is not { } at) continue;
            var f = Items[at];
            var merged = new JsonObject { ["define"] = d["define"]?.DeepClone() };
            foreach (var key in ItemTexts)
                if (d[key] is { } text) merged[key] = text.DeepClone();
            foreach (var key in ItemFields)
                if (f[key] is { } v) merged[key] = v.DeepClone();
            if (f["weight"] is { } weight) merged["inventory"] = new JsonObject { ["weight"] = weight.DeepClone() };
            var extra = new JsonObject();
            if (f["ammo"] is { } ammo) extra["ammo"] = ammo.DeepClone();
            if (f["attachments"] is { } attachments) extra["weapon"] = new JsonObject { ["attachments"] = attachments.DeepClone() };
            if (extra.Count > 0) merged["extra"] = extra;
            install[i] = merged;
        }
        return install;
    }

    /// <summary>A row of the hunterscore: its `id` (the game's ranks reply names it so) and `title`; `animal` (Ids = the species id), `weapon` (the weapon
    /// item ids, all ammo summed) or `collectable` (the collectable type ids). Its value counts up to <see cref="RankCap"/>.</summary>
    public sealed record Rank(long Id, string Title, string Category, long[] Ids);
    /// <summary>The rank rows of the hunterscore (`ranks.rows`); empty when the file has none.</summary>
    public readonly Rank[] Ranks;
    /// <summary>The most a rank row adds to the hunterscore (`ranks.cap`); 0 when the file has no table.</summary>
    public readonly long RankCap;

    /// <summary>A difficulty of the daily missions (`daily_missions.difficulties`): its id, names, the cooldown and colour the calendar shows, the id of its reward row and its gm$ reward in the first 16-day cycle.</summary>
    public sealed record DailyDifficulty(long Id, string Title, string Alias, long Cooldown, string Color, long RewardId, long Reward);
    // Which daily numbers are the game's own and which this project made up (only the latter may be changed freely): the EASY templates 49, 113, 121, 154, 174, 196, 245, 273, 291, 324, 335
    // and the MEDIUM ones 381 and 510 are the game's, with their givers, species, genders and objectives, and so is the MEDIUM difficulty row (cooldown 20, blue, reward row 131, 500 gm$).
    // Made up: MEDIUM 301 to 303, the HARD templates, HARD's cooldown (10) and its reward row id (132).
    // A daily mission has no list of reserves: a Christmas template names its reserve in the objective texts (not always one of the event's own `reserves`); one that names none counts on any map.
    /// <summary>A daily mission template (`daily_missions.templates`): its id (a sequence of its own), difficulty id, title, the giver's character id, alias, name (`name`, else made from the alias) and picture name (`image`, else the alias in lower case and `.jpg`), the English titles of its objectives `event` (the seasonal event it is offered in, null for a year-round template) and `needs_content` (it names a coat or species only a game with the event's content has: offered only to an account with such a game, <see cref="State.AccountHasSpeciesContent"/>).</summary>
    public sealed record DailyTemplate(long Id, long Difficulty, string Title, long Giver, string GiverAlias, string? GiverName, string GiverImage, string[] Objectives, string? Event, bool NeedsContent);
    /// <summary>The difficulty id of each day of the streak cycle (`daily_missions.cycle`); empty when the file has no daily missions.</summary>
    public readonly long[] DailyCycle;
    public readonly DailyDifficulty[] DailyDifficulties;
    public readonly DailyTemplate[] DailyTemplates;
    /// <summary>An event's daily trophy (`daily_missions.event_trophies.<event>`): the `count` of daily missions completed while the event runs, the trophy's `name` and picture slot `image`.</summary>
    public sealed record DailyTrophy(long Count, string Name, string Image);
    public readonly Dictionary<string, DailyTrophy> DailyTrophies = [];
    /// <summary>The special rewards of a streak's Hard missions (`daily_missions.special_rewards`): the difficulty id that counts, and by the count in the streak (`steps`) an `item` or a `trophy` (the original's id, its name
    /// and picture slot); every other count up to the last step pays `em` em$.</summary>
    public sealed record SpecialRewards(long Difficulty, long Em, Dictionary<long, SpecialStep> Steps);
    public sealed record SpecialStep(long? Item, SpecialTrophy? Trophy);
    public sealed record SpecialTrophy(long Id, string Name, string Image);
    /// <summary>Null when the file has none.</summary>
    public readonly SpecialRewards? Special;

    /// <summary>An avatar the store sells (`store_avatars`): the catalogue item that unlocks it, the id of its picture (`256/<id>.png`), its name and its `gender` (`m` or `f`).</summary>
    public sealed record StoreAvatar(long Item, long Id, string Name, string Gender);
    /// <summary>The avatars the store sells, which the avatar list lacks (empty when the file has none).</summary>
    public readonly StoreAvatar[] StoreAvatars;

    readonly Dictionary<long, long?> OwnByType = [], OwnByItem = [];

    /// <summary>What `own_limits` says of an item (its own entry in `items`, else its client type's in `client_types`): the most copies a player owns, 0 for no limit, null for the catalogue's own
    /// (`ownMultiple` and `ownLimit`; also an item and a type the table lacks).</summary>
    // The client types of `client_types`: 1, 22 rifles, shotguns, handguns; 0, 4 binoculars, rangefinders, camera, callers, scents, baits, consumables; 43 Electronic Caller add-ons;
    // 7 to 11, 34, 35, 36 clothing, glasses, scarves, backpacks; 15, 21, 39 upgrades, pouches, holster, lanyard; 31, 40, 24, 6 trophy-shot poses, styles, gun racks, avatars, minigame;
    // 42 vehicles; 26, 27, 29, 30 dog collars, vests, GPS, dog backpacks; without a limit 2, 3, 25, 12, 32, 14, 28, 38: scopes, ammunition, dogs, placeables, lodges, bait refills,
    // camping supplies, treats. In `items`: 619 is the Hunting Horn (limit 1) and 792 the Electronic Caller, a placeable without a limit; both differ from the rule of their client type.
    public long? OwnRule(long item, long clientType) => OwnByItem.TryGetValue(item, out var rule) || OwnByType.TryGetValue(clientType, out rule) ? rule : null;

    /// <summary>Whether `own_limits` leaves the client type to the catalogue (`"catalogue"`: binoculars, callers and the consumables among them).</summary>
    bool FollowsCatalogue(long clientType) => OwnByType.TryGetValue(clientType, out var rule) && rule is null;

    /// <summary>The reserves of the facts file in id order: their web id, name and the species ids they hold.</summary>
    public IEnumerable<(long Id, string Name, long[] Species)> ReserveSpecies =>
        Arr("reserves").OrderBy(r => Py.L(r!["id"])).Select(r => (Py.L(r!["id"]), (string?)r["name"] ?? "", (r["species"] as JsonArray ?? []).Select(Py.L).ToArray()));

    /// <summary>The names of the reserves (in id order, joined by ", ") whose `species` holds the species id; with `coats`, only those where an animal of one of them can be met.</summary>
    public string ReserveNames(long species, IReadOnlyCollection<long>? coats = null)
    {
        var only = coats is null ? null : CoatReserves(species, coats);
        return string.Join(", ", Arr("reserves").Where(r => (r!["species"] as JsonArray ?? []).Any(s => Py.L(s) == species) && only?.Contains(Py.L(r!["id"])) != false)
            .OrderBy(r => Py.L(r!["id"])).Select(r => (string)r!["name"]!));
    }

    /// <summary>The reserves (web ids: an event's are the game's, one less) on which the events place an animal of the species in one of `coats`; null (every reserve of the species) when one of them is not a coat the content adds, or no
    /// event names where it is.</summary>
    HashSet<long>? CoatReserves(long species, IReadOnlyCollection<long> coats)
    {
        if (!coats.All(c => ContentCoats.ContainsKey((species, c)))) return null;
        HashSet<long> on = [.. Obj("events").SelectMany(e => e.Value!["animals"] as JsonArray ?? [])
            .Where(a => a!["coat"] is { } coat && coats.Contains(Py.L(coat)) && Folded(Py.L(a["species"])) == species)
            .SelectMany(a => a!["reserves"] as JsonArray ?? []).Select(r => Py.L(r) + 1)];
        return on.Count > 0 ? on : null;
    }

    /// <summary>{texture id: name} of the kill page.</summary>
    public Dictionary<long, string> Textures => Obj("textures").ToDictionary(kv => long.Parse(kv.Key), kv => (string)kv.Value!);

    /// <summary>{locale key: English text} of the kill page.</summary>
    public JsonObject Labels => (JsonObject)Obj("labels").DeepClone();

    /// <summary>The lodge an item of the store is (`trophy_lodge.lodges`): the layout number (`lodge_engine_id`), the name a new lodge gets and the layout's define; null for any other item.</summary>
    public (long Engine, string Name, string Define)? LodgeOfItem(long item) =>
        (Obj("trophy_lodge")["lodges"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(l => Py.L(l["item"]) == item) is { } l
            ? (Py.L(l["engine"]), (string)l["name"]!, (string)LodgeCatalogue($"lodge/{Py.L(l["engine"])}")!["item_define"]!) : null;

    /// <summary>A reply of `/gameengine/trophylodge/` (`animal`, `skull`, `weapon`, `slot/animal`, `slot/weapon`, `lodge/<layout number>`): the same for everyone; null for any other.</summary>
    public JsonNode? LodgeCatalogue(string key) => (Obj("trophy_lodge")["catalogue"] as JsonObject)?[key];

    /// <summary>The ids of the reserves that have populations.</summary>
    public IEnumerable<int> Reserves => Arr("reserves").Select(r => (int)Py.L(r!["id"]));

    /// <summary>`reserves` of the application catalogue: id and name.</summary>
    public JsonArray ApplicationReserves() =>
        new(Arr("reserves").Select(r => (JsonNode?)new JsonObject { ["id"] = r!["id"]!.DeepClone(), ["name"] = r["name"]!.DeepClone() }).ToArray());

    /// <summary>The world box the reserve's map picture covers (`reserves[].map`: world x and z of its left, top, right and bottom edges), or null when the file has none or an empty one.</summary>
    // A box is square give or take a few units, as the game's map picture is.
    public double[]? Map(long reserve) =>
        Arr("reserves").FirstOrDefault(r => Py.L(r!["id"]) == reserve)?["map"] is JsonArray { Count: 4 } m && m.All(Py.IsNum) && Py.D(m[2]) > Py.D(m[0]) && Py.D(m[3]) > Py.D(m[1])
            ? [.. m.Select(Py.D)] : null;

    /// <summary>`locations` of the application catalogue: the start places with their position.</summary>
    public JsonArray ApplicationLocations() => Places(l => !IsMapOnly(l));

    /// <summary>The `locations` only the launcher's maps draw (power lines, wind turbines), in the shape of <see cref="ApplicationLocations"/>: the game's catalogue has no such type, so that list leaves them out.</summary>
    public JsonArray MapOnlyLocations() => Places(IsMapOnly);

    /// <summary>The map symbol of each location that has one in place of its type's (`locations[].symbol`), by id.</summary>
    public Dictionary<long, string> LocationSymbols() => Arr("locations").Where(l => l!["symbol"] is not null).ToDictionary(l => Py.L(l!["id"]), l => (string)l!["symbol"]!);

    static bool IsMapOnly(JsonNode? l) => (string?)l!["type"] is "POWERLINE" or "WIND_TURBINE";

    JsonArray Places(Func<JsonNode?, bool> of) => new(Arr("locations").Where(of).Select(l => (JsonNode?)new JsonObject
    {
        ["id"] = l!["id"]!.DeepClone(), ["type"] = l["type"]?.DeepClone(), ["reserve"] = l["reserve"]?.DeepClone(),
        ["pos"] = new JsonObject { ["x"] = l["x"]!.DeepClone(), ["y"] = l["y"]!.DeepClone(), ["z"] = l["z"]!.DeepClone() },
    }).ToArray());

    /// <summary>The `populations` and `species_ammo` of a connect reply for this reserve, as the client reads them (the
    /// keys of State's per-reserve data); ammo is the species' entry of `ethical` (the connect's permitted ammo by species
    /// id). Null for a reserve the file does not know.</summary>
    public byte[]? ReserveConnect(int reserve, JsonArray ethical)
    {
        var r = Arr("reserves").FirstOrDefault(r => Py.L(r!["id"]) == reserve);
        if (r is null) return null;
        var populations = new JsonArray();
        foreach (var p in r["populations"]!.AsArray())
            populations.Add(Population(p!.AsObject(), reserve));
        var ammo = new JsonArray();
        foreach (var id in r["species"]!.AsArray())
            ammo.Add(new JsonObject
            {
                ["species_id"] = Py.Str(id), ["ammo"] = Py.L(id) < ethical.Count ? ethical[(int)Py.L(id)]?.DeepClone() : new JsonArray(),
            });
        return Py.DumpBytes(new JsonObject { ["populations"] = populations, ["species_ammo"] = ammo });
    }

    /// <summary>What the event <paramref name="name"/> adds on the game's reserve number <paramref name="reserve"/> (`events.<name>.reserves.<reserve>`): the permitted ammo
    /// every species of the reserve lists in `species_ammo`, and populations as the client reads them (their `reserve` is the web's number, the game's + 1). Null for an event or a reserve
    /// the file has nothing for.</summary>
    // The rows of the Halloween creatures are the original's (index, group sizes, random groups, radius): records, not numbers to tune. Only their time window is the server's own.
    public (long[] Ammo, JsonObject[] Populations)? Event(string name, int reserve)
    {
        if (Obj("events")[name]?["reserves"]?[reserve.ToString(CultureInfo.InvariantCulture)] is not JsonObject content) return null;
        long[] ammo = [.. (content["ammo"] as JsonArray ?? []).Select(Py.L)];
        JsonObject[] populations = [.. (content["populations"] as JsonArray ?? []).Select(p => Population(p!.AsObject(), reserve + 1)).Select(p => { p["key"] = $"event-{name}-{p["index"]}"; return p; })];  // its own key: an event row can share its index with a normal one
        return (ammo, populations);
    }

    /// <summary>The original's Halloween 2022 awards (`trophy_year_fixes.ids`) carry the 2026 name and picture: a `Trophy/list` row of such an id awarded in `year` (`ts`) gets `year` in place of `wrong_year`
    /// in its name and in its picture's file name. The row is changed in place (a parsed copy; the stored one is not).</summary>
    public void FixTrophyYear(JsonNode? row)
    {
        var fix = Obj("trophy_year_fixes");
        if (row is not JsonObject r || !Py.IsNum(r["trophy_id"]) || !Py.IsNum(r["ts"]) || fix["ids"] is not JsonArray ids || !ids.Any(i => Py.L(i) == Py.L(r["trophy_id"])))
            return;
        string year = Py.Str(fix["year"]), wrong = Py.Str(fix["wrong_year"]);
        if (DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(Py.L(r["ts"]), 0, 253402300799)).Year.ToString(CultureInfo.InvariantCulture) != year)
            return;
        if (Py.IsStr(r["name"])) r["name"] = Py.Str(r["name"]).Replace(wrong, year);
        if (Py.IsStr(r["image"]))
        {
            var image = Py.Str(r["image"]);
            var slash = image.LastIndexOf('/') + 1;
            r["image"] = string.Concat(image.AsSpan(0, slash), image[slash..].Replace(wrong, year));
        }
    }

    /// <summary>Where the game web host answers an award's picture (`Replay`'s trophy picture route, from the static host's folder of the mirror).</summary>
    public const string TrophyPicturePath = "/content/trophies/";

    /// <summary>A restored award's picture that is an absolute http(s) address whose path is `/content/trophies/&lt;file&gt;` or `/static/img/trophies/&lt;file&gt;` (the original's two forms; the host is not checked: whatever it was, it is not this server's), without a query,
    /// becomes <paramref name="gameWebOrigin"/> (this server's `scheme://game_web_host`, the one host the player's setup redirects here; the static host is not) + <see cref="TrophyPicturePath"/> + the file,
    /// which the server answers from the mirror. A bare file name and any other address keep their form. The row is changed in place (a parsed copy; the stored one is not).
    /// The game never asks for `Trophy/list` or an award picture, so this can't be seen in the game: it matters to a page that shows the rows, as the original profile page did (#1092).</summary>
    public static void FixTrophyPicture(JsonNode? row, string gameWebOrigin)
    {
        if (row is not JsonObject r || !Py.IsStr(r["image"]) || !Uri.TryCreate(Py.Str(r["image"]), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.Query.Length > 0)
            return;
        foreach (var dir in new[] { TrophyPicturePath, "/static/img/trophies/" })
            if (u.AbsolutePath.StartsWith(dir, StringComparison.Ordinal) && u.AbsolutePath.Length > dir.Length && !u.AbsolutePath.AsSpan(dir.Length).Contains('/'))
                r["image"] = gameWebOrigin + TrophyPicturePath + u.AbsolutePath[dir.Length..];
    }

    /// <summary>The facts of the event <paramref name="name"/> (`events.<name>`): `title`, `missions`, `community`, `items`, `reserves`; null for an event the file lacks.</summary>
    public JsonObject? EventOf(string name) => Obj("events")[name] as JsonObject;

    /// <summary>The presents of an event (`events.<name>.presents`): the collectable types it scatters (`types`: the colour, how many the connect places per reserve `count`, the `gm` and `em` a pickup pays),
    /// the pickups an account needs to share in the community gifts (`qualify`), the gift `tiers` (`min` of the community's paid pickups, the item ids it gives).</summary>
    public sealed record PresentsDef(string Label, Dictionary<long, PresentType> Types, long Qualify, PresentTier[] Tiers, int[]? Reserves = null)
    {
        /// <summary>Whether the connect places the presents on the game's reserve number <paramref name="reserve"/> (`reserves`: a list, or `"all"` = empty; absent = the event's own reserves).</summary>
        public bool On(SeasonalEvent e, int reserve) => Reserves is null ? e.Covers(reserve) : Reserves.Length == 0 || Reserves.Contains(reserve);
    }

    /// <summary>One colour of present: <paramref name="Alias"/> is another word a mission title may use for it (`gold` for `Golden`); null for none.</summary>
    public sealed record PresentType(long Type, string Colour, string? Alias, long Count, long Gm, long Em);

    public sealed record PresentTier(long Level, long Min, long[] Items);

    readonly Dictionary<string, PresentsDef> Presents = [];

    /// <summary>The words `rarity.of` of an event animal may have: the launcher and the website have a text for each (`Events.Rarity.<word>`).</summary>
    static readonly string[] RarityWords = ["female_reindeer", "red_fox", "lynx", "moose", "roe_buck"];

    /// <summary>The presents of the event <paramref name="name"/>; null for an event without.</summary>
    public PresentsDef? PresentsOf(string name) => Presents.GetValueOrDefault(name);

    static PresentsDef ReadPresents(string at, JsonNode node)
    {
        if (node is not JsonObject p || !Py.IsStr(p["label"]) || p["types"] is not JsonObject types || types.Count == 0 || p["tiers"] is not JsonArray tiers)
            throw new InvalidDataException($"{at}: an object with `label`, `types` (an object of collectable ids) and `tiers`");
        static bool Count(JsonNode? n) => n is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number && Py.D(v) is var d && d == Math.Floor(d) && d >= 0 && d < 1e12;
        if (!Count(p["qualify"]))
            throw new InvalidDataException($"{at}: `qualify` is a whole number from 0");
        var read = new Dictionary<long, PresentType>();
        foreach (var (key, def) in types)
        {
            if (!long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var type) || def is not JsonObject d || !Py.IsStr(d["colour"]) || !Count(d["count"]) || !Count(d["gm"]) || !Count(d["em"] ?? 0) || d["alias"] is { } a && !Py.IsStr(a))
                throw new InvalidDataException($"{at}.types.{key}: a collectable id with `colour`, `count`, `gm` and `em` (whole numbers from 0)");
            read[type] = new(type, Py.Str(d["colour"]), d["alias"] is null ? null : Py.Str(d["alias"]), Py.L(d["count"]), Py.L(d["gm"]), d["em"] is null ? 0 : Py.L(d["em"]));
        }
        var read2 = tiers.Select(t => t as JsonObject is { } o && Count(o["level"]) && Count(o["min"]) && o["items"] is JsonArray items && items.Count > 0 && items.All(Count)
            ? new PresentTier(Py.L(o["level"]), Py.L(o["min"]), [.. items.Select(Py.L)]) : throw new InvalidDataException($"{at}.tiers: each tier has a whole `level` and `min` and a list of item ids")).OrderBy(t => t.Level).ToArray();
        int[]? reserves = p["reserves"] switch
        {
            null => null,
            JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String && Py.Str(v) == "all" => [],
            JsonArray a when a.Count > 0 && a.All(n => Count(n) && Py.L(n) < 100) => [.. a.Select(n => (int)Py.L(n))],
            _ => throw new InvalidDataException($"{at}.reserves: \"all\" or a non-empty list of reserve numbers below 100"),
        };
        return new(Py.Str(p["label"]), read, Py.L(p["qualify"]), read2, reserves);
    }

    /// <summary>The names of the events the file has (`events`).</summary>
    public IEnumerable<string> EventNames => Obj("events").Select(e => e.Key);

    /// <summary>The permitted ammo of the event <paramref name="name"/> in a hunt it runs in (`events.<name>.ethical`: the original's list during the event), for the species it lists; null for an event without one.</summary>
    public (JsonArray Ammo, long[] Species)? EventEthical(string name) =>
        Obj("events")[name]?["ethical"] is JsonObject e ? ((JsonArray)(e["ammo"] ?? new JsonArray()).DeepClone(), [.. (e["species"] as JsonArray ?? []).Select(Py.L)]) : null;

    /// <summary>What an animal's species and coat (its sighting's `texture`) prove about a seasonal event: the name of the event when the species is one of its `creatures` or the coat is in the
    /// species' `possessed` list of its `coats`, "" when the coat is in the species' `normal` list there, null when they prove nothing (no entry, a coat in neither list, no coat). A non-typical
    /// species (100 and up) is its typical one. <paramref name="creature"/> is true when the species decided.</summary>
    // Some animals have no proof by coat, on purpose: a coat seen on both normal and possessed animals is in neither list (the snowshoe hare's 73, the arctic fox's 72, all the feral hog's
    // base coats, the axis deer's normal coats, which both sexes share), and the European rabbit keeps its normal coat in the event, so it has no entry. Those kills follow the hunt's event.
    // Don't "complete" the lists: honest kills would be disqualified.
    // The coyote (74, 76) and the blacktail deer (75) are in `possessed` although the game has no event animal file of their own for them: only silver to the heart, the head or both lungs
    // kills them for sure, and the original's list also gave them only silver. Judged as normal (server-1.47.0 until #1201), the silver the event asks for was disqualified.
    public string? Proves(JsonNode? sp, JsonNode? coat, out bool creature)
    {
        creature = false;
        if (!Py.IsNum(sp)) return null;
        var id = Py.L(sp) % 100;
        foreach (var (name, ev) in Obj("events"))
        {
            if ((ev?["creatures"] as JsonArray ?? []).Any(c => Py.L(c) == id))
            {
                creature = true;
                return name;
            }
            if (Py.IsNum(coat) && ev?["coats"]?[id.ToString(CultureInfo.InvariantCulture)] is JsonObject coats)
            {
                if ((coats["possessed"] as JsonArray ?? []).Any(c => Py.Eq(c, coat))) return name;
                if ((coats["normal"] as JsonArray ?? []).Any(c => Py.Eq(c, coat))) return "";
            }
        }
        return null;
    }

    /// <summary>The event (of <paramref name="name"/> alone, or of any) whose `ethical` list names the species: one that has a possessed version there, or a creature; null for none. A non-typical
    /// species is its typical one.</summary>
    public string? Possessing(JsonNode? sp, string? name = null) =>
        Py.IsNum(sp) ? Obj("events").FirstOrDefault(e => (name is null || e.Key == name) && e.Value?["ethical"]?["species"] is JsonArray s && s.Any(x => Py.L(x) == Py.L(sp) % 100)).Key : null;

    /// <summary>Whether <paramref name="ammo"/> is one of the ammunitions an event's `ethical` list permits (the event's silver ones).</summary>
    public bool EventAmmo(JsonNode? ammo) =>
        Obj("events").Any(e => e.Value?["ethical"]?["ammo"] is JsonArray a && a.Any(x => Py.Eq(x, ammo)));

    /// <summary>The `index` and `animal` of every population any event adds on the game's reserve number <paramref name="reserve"/>; the pair, as an event's index
    /// can be a normal creature's (the original's feral hog 3 on reserve 0 is beside the Roosevelt elk 3).</summary>
    public IEnumerable<(long Index, string Animal)> EventRows(int reserve) => Obj("events").SelectMany(e => (e.Value?["reserves"]?[reserve.ToString(CultureInfo.InvariantCulture)]?["populations"] as JsonArray ?? [])
        .Select(p => (Py.L(p!["index"]), (string)p["animal"]!)));

    // the client's population row; fields the file leaves out are the client's defaults (null / -1)
    static JsonObject Population(JsonObject p, int reserve)
    {
        var index = Py.L(p["index"]);
        var groups = new JsonArray();
        foreach (var g in p["groups"]!.AsArray())
            groups.Add(new JsonObject
            {
                ["pos_x"] = g!["x"]!.DeepClone(), ["pos_z"] = g["z"]!.DeepClone(), ["radius"] = g["radius"]!.DeepClone(),
                ["males"] = g["males"]!.DeepClone(), ["females"] = g["females"]!.DeepClone(), ["enabled"] = g["enabled"]?.DeepClone(),
                ["feature"] = -1, ["texture_id"] = -1, ["min_weight"] = null, ["max_weight"] = null, ["health"] = null,
                ["wounded"] = null, ["smell_sense_scale"] = null, ["hearing_sense_scale"] = null, ["vision_sense_scale"] = null,
            });
        JsonNode? random = null;
        if (p["random"] is JsonObject r)
            random = new JsonObject
            {
                ["males"] = r["males"]!.DeepClone(), ["females"] = r["females"]!.DeepClone(),
                ["min_group_size"] = r["min_size"]!.DeepClone(), ["max_group_size"] = r["max_size"]!.DeepClone(),
                ["average_group_size"] = r["avg_size"]!.DeepClone(), ["max_males_in_group"] = r["max_males"]!.DeepClone(),
                ["max_females_in_group"] = r["max_females"]!.DeepClone(), ["radius"] = r["radius"]!.DeepClone(),
                ["single_gender_group"] = r["single_gender"]!.DeepClone(),
            };
        return new JsonObject
        {
            ["key"] = $"facts-{index}", ["index"] = index, ["animal"] = p["animal"]!.DeepClone(),
            // `density` borrows another animal's map: the game ships no werewolf density map for reserve 9 (Whiterime Ridge), so the werewolf and the wendigo there use the snowshoe hare's, as the original's rows do
            // a row with `reserve` -1 stands for the rows every reserve carries, the dogs (indexes 996, 998 and 999): not an error
            ["density_map"] = (p["density"] ?? p["animal"])!.DeepClone(), ["endangered"] = p["endangered"]!.DeepClone(),
            ["spawn_license"] = p["license"]!.DeepClone(), ["active_start"] = null, ["active_end"] = null,
            ["reserve"] = p["reserve"]?.DeepClone() ?? reserve, ["groups"] = groups, ["random_groups"] = random,
        };
    }

    /// <summary>The application catalogue's `items` from the install's item definitions (item.json): the numeric type,
    /// group, category and client type from the file's enum tables, the slots and capacity of the item's type.
    /// ponytail: `extra` holds only `arm_type`; no `fit` lists (empty), and an item is not for sale when it costs 0 (that matches the catalogue for
    /// all but a dozen items); both only matter to the store pages and to the definitions of bought items.</summary>
    public JsonArray ApplicationItems(JsonArray definitions)
    {
        var types = Obj("types");
        var items = new JsonArray();
        var byId = new Dictionary<long, JsonObject>();
        foreach (var d in definitions.OfType<JsonObject>().Where(d => Py.IsNum(d["id"])))
            byId[Py.L(d["id"])] = d;
        foreach (var d in definitions.OfType<JsonObject>())
        {
            // the 7- and 28-day licenses carry no text, only the `translation_id` of the 1-day license of the species: its name and description are theirs, the variant says the length
            // (English only: translations are kept per item id, so these two have none)
            var target = Py.IsNum(d["translation_id"]) ? byId.GetValueOrDefault(Py.L(d["translation_id"])) : null;
            JsonNode? Text(string key) => (d[key] ?? target?[key])?.DeepClone();
            var type = types[(string?)d["type"] ?? ""] as JsonObject;
            var price = d["price"]?.DeepClone();
            var units = d["units"] is { } u && Py.IsNum(u) && Py.D(u) > 0
                ? new JsonObject { ["count"] = u.DeepClone(), ["name"] = d["unit_name"]?.DeepClone() } : null;
            var weight = (d["inventory"] as JsonObject)?["weight"]?.DeepClone() ?? 0;
            var item = new JsonObject
            {
                ["id"] = d["id"]!.DeepClone(), ["define"] = d["define"]?.DeepClone(), ["name"] = Text("name"),
                ["description"] = Text("description"), ["variationname"] = Text("variationname") ?? (target is not null && units is not null && Py.IsStr(units["name"]) ? $"{Py.Str(units["count"])} {(string)units["name"]!}" : null),
                ["shortname"] = d["shortname"]?.DeepClone(), ["image"] = d["image"]?.DeepClone(),
                ["sponsor_image"] = d["sponsor_image"]?.DeepClone(),
                ["type"] = type?["id"]?.DeepClone(),
                ["group"] = Obj("groups")[(string?)d["group"] ?? ""]?.DeepClone(),
                ["cat"] = Obj("categories")[(string?)d["cat"] ?? ""]?.DeepClone(),
                ["client_type"] = (d["client_type"] is { } ct ? Obj("client_types")[(string?)ct ?? ""] : type?["id"])?.DeepClone(),
                ["price"] = price, ["silver_price"] = d["silver_price"]?.DeepClone(),
                ["notbuyable"] = price is not null && Py.D(price) == 0 ? 1 : 0,
                ["units"] = units, ["fit"] = new JsonObject(),
                ["inventory"] = new JsonObject
                {
                    ["weight"] = weight, ["slots"] = type?["slots"]?.DeepClone() ?? new JsonArray(), ["capacity"] = type?["capacity"]?.DeepClone() ?? 0,
                    ["inbackpack"] = true, ["slotUnlock"] = null,
                },
            };
            // an install has no `ownMultiple`: for a client type that follows the catalogue, an item that counts uses (a positive `units`: scents, face paint, a water bottle) is a consumable, several; the others (binoculars, callers) are one
            if (item["client_type"] is { } clientType && Py.IsNum(clientType) && FollowsCatalogue(Py.L(clientType)))
                item["ownMultiple"] = units is not null;
            if (d["extra"]?["arm_type"] is { } arm)
                item["extra"] = new JsonObject { ["arm_type"] = arm.DeepClone() };
            items.Add(item);
        }
        return items;
    }

    /// <summary>Where a start item is worn or held: the first slot of its type above the backpack (0) and the pockets (1) that is not in <paramref name="taken"/>; 0 (the backpack) when there is none.</summary>
    public long StartSlot(string? type, ISet<long> taken) =>
        (Obj("types")[type ?? ""]?["slots"] as JsonArray ?? []).Select(Py.L).FirstOrDefault(s => s > 1 && !taken.Contains(s));

    /// <summary>The item ids and the wallet of a new account.</summary>
    // The items must include a T-shirt, the basic pants and the basic boots: the in-game inventory page fills an empty body, legs or feet slot with that slot's default clothing,
    // looks it up among the account's own items, and fails when it is not there. They look like junk in the list, but removing one breaks the page of every new player.
    public (long[] Items, JsonObject Wallet) Start()
    {
        var start = Obj("start");
        return ([.. (start["items"] as JsonArray ?? []).Select(Py.L)], (JsonObject)(start["wallet"] as JsonObject ?? []).DeepClone());
    }

    /// <summary><c>range</c>: where a range session starts (RangeSession.cs): the catalogue's location of the lodge it is beside and the position in metres; null without one.</summary>
    public JsonObject? Range => root["range"] as JsonObject;

    /// <summary><c>start.version</c> (1 when absent): raised when items are added to the kit, so accounts with an older kit get the new ones once.</summary>
    // What the versions hold: 1 the original's free start; 2 added the original's free Steam extra equipment and further items; 3 the sawed-off shotgun and silver slugs
    // (the ammunition allowed for the werewolf and the wendigo); 4 the Bust Through minigame (item 65); 5 the inventory loadout (item 811), one more of it for every older account (`one_more`).
    public long StartVersion() => Obj("start")["version"] is { } v ? Py.L(v) : 1;

    /// <summary><c>start.one_more</c>: the versions of the kit that give an older account one more copy of each of their items, whether or not it owns one. Such a version adds nothing else to it
    /// (<see cref="State"/>'s start pass); the items are start items too.</summary>
    public Dictionary<long, long[]> StartOneMore() =>
        (Obj("start")["one_more"] as JsonObject ?? []).ToDictionary(v => long.Parse(v.Key, System.Globalization.CultureInfo.InvariantCulture), v => v.Value!.AsArray().Select(Py.L).ToArray());

    /// <summary><c>start.stored</c>: start items given in the inventory (slot 0), never equipped.</summary>
    public long[] StartStored() => [.. (Obj("start")["stored"] as JsonArray ?? []).Select(Py.L)];

    /// <summary>The free ammunition every hunt starts with, <c>start.free_ammo</c>: its item ids and how many full boxes of each the player has at least.</summary>
    public (long[] Items, long Boxes) FreeAmmo()
    {
        var free = Obj("start")["free_ammo"] as JsonObject ?? [];
        return ([.. (free["items"] as JsonArray ?? []).Select(Py.L)], free["boxes"] is { } b ? Py.L(b) : 0);
    }

    /// <summary><c>start.free_items</c>: the items (the water bottle) whose free copy every hunt starts with full, one stack each.</summary>
    public long[] FreeItems() => [.. (Obj("start")["free_items"] as JsonArray ?? []).Select(Py.L)];

    /// <summary>What a taxidermy or a skull mount costs, <c>taxidermy.ems</c> and <c>taxidermy.gms</c> (a price of 0 makes it free; the original's 10 em$ and 2,000 gm$ when the file has none).</summary>
    public (long Ems, long Gms) TaxidermyPrice()
    {
        var price = Obj("taxidermy");
        return (price["ems"] is { } e ? Py.L(e) : 10, price["gms"] is { } g ? Py.L(g) : 2000);
    }

    /// <summary>Whether the species (its define, e.g. <c>MULE_DEER</c>) has a skull to mount: it is on the lodge catalogue's skull page.</summary>
    public bool HasSkull(string? define) =>
        define is not null && (LodgeCatalogue("skull") as JsonArray ?? []).Any(s => (string?)s?["define"] == define);
}
