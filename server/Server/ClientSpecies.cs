// Species only a patched client knows (facts `client_species`, <see cref="Facts.Variant"/>): the launcher's report of the game it started, what the connect adds for a game that has them, and what stays out of every other reply.
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>What <see cref="SetSpeciesContent"/> did: <see cref="Unknown"/> for a token that is not the account's or has no launch, <see cref="Taken"/> for a report written or repeated, <see cref="Exists"/> for another answer than the launch's first.</summary>
    public enum SpeciesReport { Unknown, Taken, Exists }

    /// <summary>The launcher says whether the game it started for the launch of <paramref name="session"/> (a token of <paramref name="account"/> from the launch URL) has the client-side species. It posts once, before the game runs: the
    /// first answer of a launch stands, the same answer again is taken as it is, and another answer is refused, so nothing can revoke what a game's connect already got (the hosted session pins its mode at that connect).
    /// The report is kept in the database (`species_reports`) while its launch has a token, so a restart of the server changes nothing a running game is told. It never outlives its game: a launch is one start of the game, which mounts
    /// its content then, and the next start (after an update or a withdrawal of the content) is another launch that has to report for itself.
    /// <paramref name="game"/> (default: nothing) is what the same report says for the add-ons, kept beside the answer (`addon_reports`) and part of it. <paramref name="part"/> (<see cref="StartPart"/>; null: none) is no part of the answer:
    /// the launch's last one is kept (`start_parts`).</summary>
    public SpeciesReport SetSpeciesContent(long account, string session, bool ok, LaunchContent game = default, string? part = null)
    {
        if (Store.ResolveToken(session) != account || Store.LaunchOf(session) is not { } launch)
            return SpeciesReport.Unknown;
        game = game with { Addons = game.Addons ?? "" };
        using (var con = Store.Open())
        {
            con.Begin();
            if (con.Exec("INSERT OR IGNORE INTO species_reports VALUES (?1, ?2, ?3)", account, launch, ok ? 1 : 0) > 0)
                con.Exec("INSERT OR REPLACE INTO addon_reports VALUES (?1, ?2, ?3, ?4)", account, launch, game.Version, game.Addons);
            if (part is not null)  // `ts` stays the first one: the days count from the start
                con.Exec("INSERT INTO start_parts SELECT ?1, ?2, ?3, ?4 WHERE EXISTS (SELECT 1 FROM accounts WHERE id = ?1) ON CONFLICT (account_id, launch) DO UPDATE SET part = ?3", account, launch, part, Store.Now());
            con.Commit();
        }
        return ReportOf(account, launch) == ok && LaunchReport(account, launch) == game ? SpeciesReport.Taken : SpeciesReport.Exists;
    }

    /// <summary>settings.json `start_part_message`: false, and the launch reply tells the launcher to show no message about an optional part of the start.</summary>
    public bool StartPartMessage { get; set; } = true;

    /// <summary>The `part` of a launcher's report of a start as it is kept (docs/server/lodges.md#start-report): whether an optional part of the start ran, or the word or number that says why not. Null for a missing or any other value, which changes nothing.</summary>
    public static string? StartPart(string value) =>
        value is "started" or "signature" or "expired" or "other_exe" or "no_memory"
        || value is { Length: > 0 and <= 10 } && value[0] != '0' && value.All(char.IsAsciiDigit) && uint.TryParse(value, out var number) && number >= 2
            ? value : null;

    /// <summary>The report of a launch; null when it has none.</summary>
    bool? ReportOf(long account, string launch)
    {
        using var con = Store.Open();
        return con.Scalar("SELECT ok FROM species_reports WHERE account_id = ?1 AND launch = ?2", account, launch) is long ok ? ok != 0 : null;
    }

    /// <summary>Whether the request's <paramref name="launch"/> (<see cref="Store.LaunchOf(Store.Credential?)"/>) is a launch whose game the launcher reported to have the client-side species.</summary>
    public bool HasSpeciesContent(long account, string? launch) => launch is not null && ReportOf(account, launch) == true;

    /// <summary>Whether the launch of <paramref name="session"/> has no report and began before this database kept them (`schema_marks` 2138): its report was lost with a server that kept them in memory, so its game is not judged by one (that
    /// restart must not take the event from a game that has the content).</summary>
    // ponytail: dead 7 days (Lifetimes.Refresh) after the deploy that brought the table, when no such launch can live; remove it and its mark's insert then
    bool LaunchPredatesReports(long account, string? session)
    {
        if (session is null || Store.LaunchOf(session) is not { } launch || Store.LaunchDeadline(account, launch) is not { } end)
            return false;
        using var con = Store.Open();
        return con.Scalar("SELECT 1 FROM schema_marks WHERE version = 2138 AND ts > ?3 AND NOT EXISTS (SELECT 1 FROM species_reports WHERE account_id = ?1 AND launch = ?2)",
            account, launch, end - (long)Lifetimes.Refresh.TotalSeconds) is not null;
    }

    /// <summary>Whether the game of the account's newest launch (the one begun last of those with a token that has not expired) reported the client-side species: what belongs to no launch asks it (the daily mission's pick, a host's event before his game has
    /// connected). An older launch's report never speaks for a later start: a game without the content (withdrawn since, or on another PC) sends no report.</summary>
    public bool AccountHasSpeciesContent(long account)
    {
        using var con = Store.Open();
        return con.Scalar("SELECT r.ok " + NewestReport, account, Store.Now()) is long ok && ok != 0;
    }

    /// <summary>The report `r` of the account ?1's newest launch `n` at the time ?2; no row for an account without a launch or whose newest one has not reported.</summary>
    const string NewestReport = "FROM (SELECT launch FROM tokens WHERE account_id = ?1 AND launch IS NOT NULL AND (expires_ts IS NULL OR expires_ts > ?2) GROUP BY launch ORDER BY MIN(created_ts) DESC, MIN(rowid) DESC LIMIT 1) n"
        + " JOIN species_reports r ON r.account_id = ?1 AND r.launch = n.launch";

    /// <summary>The content packages' folder (`<data_dir>/content`), where <see cref="ContentRecord"/> reads the list the server published; null where the server has none.</summary>
    public ContentFolder? Content { get; set; }

    /// <summary>The key of a harvest page that holds its <see cref="ContentRecord"/>: stored with the page, never sent to a client.</summary>
    internal const string ContentKey = "content";

    /// <summary>What a harvest of a client-side species (<see cref="Facts.RawSpeciesKey"/> of its event 3, else <see cref="ShotSpecies"/>) needs to rebuild the exact animal later, beyond what its page and events keep (coat, seeds, scale, weight, measurements): `species` as the game
    /// sent it, `event` (the seasonal event the species belongs to) and, when the server publishes a content list (<see cref="ContentApi.ListFile"/>), `list_sha256` (of its exact bytes) and `packages` (their `name` and `version`) as the server had them at the kill.
    /// A list that cannot be read or parsed leaves out what failed: the harvest is never lost for it. Null for any other harvest.</summary>
    JsonObject? ContentRecord(Db con, JsonObject e3)
    {
        if ((Py.IsNum(e3[Facts.RawSpeciesKey]) ? Py.L(e3[Facts.RawSpeciesKey]) : ShotSpecies(con, e3)) is not { } raw
            || !facts.ClientSpecies.TryGetValue(raw % 100, out var variant))
            return null;
        var record = new JsonObject { ["species"] = raw, ["event"] = variant.Event };
        if (Content is not { } folder)
            return record;
        byte[] list;
        try { list = File.ReadAllBytes(Path.Combine(folder.Path, ContentApi.ListFile)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return record; }  // none published (a missing file or folder), or it cannot be read now
        record["list_sha256"] = Convert.ToHexStringLower(SHA256.HashData(list));
        try
        {
            if ((JsonNode.Parse(list) as JsonObject)?["packages"] is JsonArray packages)
                record["packages"] = new JsonArray([.. packages.OfType<JsonObject>().Select(p => (JsonNode?)new JsonObject { ["name"] = p["name"]?.DeepClone(), ["version"] = p["version"]?.DeepClone() })]);
        }
        catch (System.Text.Json.JsonException) { }  // a list the launchers cannot read either: its hash alone
        return record;
    }

    /// <summary>The client-side species of a harvest event (3) that names none itself (the moose's and the roe deer's kill carries the base species, only their shots name the variant), as the game sent it: from the latest shot (event 1,
    /// stored with <see cref="Facts.RawSpeciesKey"/> by <see cref="Facts.FoldEvents"/>) of the harvest's animal in the events of <paramref name="con"/>'s account, the account the harvest is stored for (a harvest credited to the member who shot
    /// the animal reads that member's shots, never the harvester's), since the later of the animal's latest spawn and its hunt's first event (<see cref="AnimalFrom"/>), a non-typical rack's hundreds kept from the harvest.
    /// Null without such a shot, and for a shot that is no evidence: a key whose value is not a client-side species, whose stored species is not that species' base, or whose base is not the harvest's own (a row that is malformed or older than the
    /// key's stripping is never believed, and never throws).</summary>
    long? ShotSpecies(Db con, JsonObject e3)
    {
        if (!TryKey(e3["extended_species"], out var harvested) || !Py.IsNum(e3["individual"]) || !facts.ClientSpecies.Values.Any(v => v.Base == harvested % 100))
            return null;
        if (con.Scalar("SELECT MAX(id) FROM events WHERE account_id = $a AND event = 3 AND individual = ? AND body = ?", e3["individual"], Py.Dumps(e3)) is not long at)
            return null;
        var row = con.Rows("SELECT body FROM events WHERE account_id = $a AND event = 1 AND individual = ?1 AND id < ?2 AND id > " + AnimalFrom + " ORDER BY id DESC LIMIT 1", e3["individual"], at).FirstOrDefault();
        if (row is null || Parse(row[0]) is not { } shot || !TryKey(shot[Facts.RawSpeciesKey], out var kin) || !TryKey(shot["species"], out var folded) || !facts.ClientSpecies.TryGetValue(kin % 100, out var variant))
            return null;
        return folded - 1 == variant.Base && harvested % 100 == variant.Base ? harvested - variant.Base + variant.Id : null;
    }

    /// <summary>The base species of a species id (a client-side variant is its base, a non-typical rack's hundreds kept; any other id as it is).</summary>
    public long BaseSpecies(long species) => facts.Folded(species);

    /// <summary>Whether the game joined with <paramref name="session"/> belongs to a host whose game got the event's content (the joiner's launcher says so in `host_content`).</summary>
    public bool GameHasContent(string session) => games.HasContent(Clock(), session);

    /// <summary>The kill screen's organ picture path (`/content/animal_organs/&lt;species&gt;/&lt;file&gt;`) of a client-side species as its base species' path, so the picture of the base is served; any other path as it is.</summary>
    public string FoldOrganPath(string path) =>
        OrganFolder.Match(path) is { Success: true } m && long.Parse(m.Groups[2].Value) is var id && m.Groups[2].Value == id.ToString() && facts.Folded(id) is var folded && folded != id
            ? m.Groups[1].Value + folded + m.Groups[3].Value : path;  // only the variant's own id, written as the game writes it: `018` and `062` are no species folder

    [System.Text.RegularExpressions.GeneratedRegex(@"\A(/content/animal_organs/)(\d{1,4})(/.*)\z")]
    private static partial System.Text.RegularExpressions.Regex OrganFolder { get; }

    /// <summary>Whether the connect of <paramref name="session"/> is refused: its player joined a game whose host's game got the event's content and declared at join that its own game has it (`species_content` 1), but its launcher's
    /// report of that launch is `ok` 0 or has not come (<see cref="HasSpeciesContent"/>). The game would be handed species and coats it cannot load, so the connect is refused as an expired token, the player leaves the game and the session token ends (the launch's other tokens stay: its connect with that session is
    /// refused again). The launcher answers its report before its game runs, so a report is there by the connect. The report is read outside the games' lock, and only the declared member of this account and session is removed (a player who
    /// has joined another game since keeps it). A member whose launch reported a content version below what the game needs (<see cref="Games.Game.NeededVersion"/>) is refused the same way: he declared another at join, or the host's first connect
    /// decided the set after he joined.</summary>
    public bool RefuseUnreportedJoin(long account, string? session)
    {
        if (!Online || session is null || games.Joiner(Clock(), account, session) is not var (declared, neededVersion))
            return false;
        var launch = Store.LaunchOf(session);
        if ((!declared || HasSpeciesContent(account, launch)) && ContentVersionOf(account, launch) >= neededVersion || !games.DropJoiner(Clock(), account, session))
            return false;
        Store.DeleteToken(session);
        return true;
    }

    /// <summary>Whether a connect on the reserve number <paramref name="reserve"/> that sends the event <paramref name="sent"/> (the hunt's, <see cref="EventOf"/>) hands a game of content version <paramref name="version"/> the event's content: the event has content and covers the reserve or draws one of its client species there.</summary>
    bool SendsContent(SeasonalEvent? sent, int reserve, int version) => sent is not null && facts.NeedsContent(sent.Name) && EventReserve(sent, reserve, version);

    /// <summary>The content version a guest's game needs for the event animals of a hunt that sends <paramref name="sent"/> on <paramref name="reserve"/> to a host's game of content version <paramref name="version"/>: the newest of the client species
    /// drawn there, 0 for none. Coats are left out: a game that lacks one draws another and plays on.</summary>
    int EventVersion(SeasonalEvent? sent, int reserve, int version) => !SendsContent(sent, reserve, version) ? 0
        : Drawn(sent!, reserve, version).Select(v => v.MinContentVersion).DefaultIfEmpty().Max();

    /// <summary>The one rule for "an event reserve" where a player is told where the event is or whether a game differs (#2019): the event covers the game's reserve number <paramref name="reserve"/>, or one of its client-side species is drawn there.
    /// What the connect adds (populations, start hours, the content rule) stays on <see cref="SeasonalEvent.Covers"/>.</summary>
    bool EventReserve(SeasonalEvent e, int reserve, int version) => e.Covers(reserve) || Drawn(e, reserve, version).Any();

    /// <summary>The client species of the event <paramref name="e"/> drawn on the game's reserve number <paramref name="reserve"/> (their own list `reserves`, else the event's reserves) in a game of content version <paramref name="version"/>.</summary>
    IEnumerable<Facts.Variant> Drawn(SeasonalEvent e, int reserve, int version) =>
        facts.ClientSpecies.Values.Where(v => v.Event == e.Name && v.MinContentVersion <= version && (v.Reserves is { } own ? own.Contains(reserve) : e.Covers(reserve)));

    /// <summary>What the connect of a game that has the species of the event <paramref name="sent"/> (the event the hunt sent, `EventDecision.Sent`) on the game's reserve number <paramref name="reserve"/> adds: per species of
    /// <see cref="Facts.ClientSpecies"/> of that event drawn on that reserve that its content version <paramref name="version"/> shows (<see cref="Drawn"/>), the entries of its base species in every per-species list (licences, senses, skills, permitted ammunition, the species row), the base species' populations as its own type's,
    /// and the base species' groups of a `spawn` rule (<see cref="AddNamedAnimals"/>) as its own species.
    /// The lists up to its id are filled with the base's entry (the ids between are species the game does not spawn).</summary>
    void AddClientSpecies(JsonObject reply, SeasonalEvent sent, int reserve, int version)
    {
        foreach (var v in Drawn(sent, reserve, version))
        {
            var (slot, source) = ((int)v.Id, (int)v.Base);
            foreach (var list in new[] { reply["ethical"], reply["global"]?["hearing"], reply["global"]?["smell"], reply["global"]?["vision"], reply["skills"]?["spotting"], reply["skills"]?["tracking"] })
                if (list is JsonArray a && source < a.Count)
                {
                    while (a.Count <= slot)
                        a.Add(a[source]!.DeepClone());
                    a[slot] = a[source]!.DeepClone();
                }
            if (reply["spawn_licenses"] is JsonArray licences && source < licences.Count)
            {
                while (licences.Count <= slot)
                    licences.Add(2);  // not available
                licences[slot] = licences[source]!.DeepClone();
            }
            CopyRow(reply["species"], "variant_id", JsonValue.Create(source), JsonValue.Create(slot));
            CopyRow(reply["species_ammo"], "species_id", JsonValue.Create(source.ToString()), JsonValue.Create(slot.ToString()));
            if (reply["populations"] is JsonArray populations && facts.Animals.ElementAtOrDefault(source) is { } baseType)
                foreach (var row in populations.OfType<JsonObject>().Where(p => Py.Str(p["animal"]) == baseType))
                    row["animal"] = v.Type;
            if (reply["spawn"] is JsonArray spawn)
                foreach (var entry in spawn.OfType<JsonObject>().Where(e => spawnGroups.ContainsKey(Py.L(e["population_id"])) && Py.L(e["species"]) == source))
                    entry["species"] = slot;
        }
    }

    /// <summary>The connect's per-species data of the add-ons a hunt has (<paramref name="ids"/>, empty for none), and nothing of the others: their `species_ammo` rows go, and the lists the connect sample ends before (licences,
    /// permitted ammunition, senses, the species rows) are extended to the hunt's last add-on. An id between that the hunt does not have is filled as not available, so no list has a gap.</summary>
    void AddAddonSpecies(JsonObject reply, IReadOnlyCollection<string> ids)
    {
        var rows = reply["species_ammo"] as JsonArray;
        if (rows is not null)
            for (var i = rows.Count - 1; i >= 0; i--)
                if (long.TryParse(Py.Str(rows[i]!["species_id"]), out var sid) && !facts.HasSpecies(sid, ids))
                    rows.RemoveAt(i);
        var added = facts.Addons.Values.Where(a => ids.Contains(a.Id)).Select(a => a.Species).ToHashSet();
        if (added.Count == 0)
            return;
        var end = added.Max() + 1;
        Extend(reply["ethical"], end, _ => new JsonArray());
        if (reply["ethical"] is JsonArray permitted)
            foreach (var species in added)
                permitted[species] = new JsonArray([.. (facts.SpeciesAmmo.GetValueOrDefault(species) ?? []).Select(a => (JsonNode?)a)]);
        foreach (var sense in new[] { reply["global"]?["hearing"], reply["global"]?["smell"], reply["global"]?["vision"] })
            Extend(sense, end, _ => 100);
        Extend(reply["spawn_licenses"], end, i => added.Contains(i) ? 1 : 2);  // 2: not available
        foreach (var species in added.Order())
        {
            if (facts.SpeciesLike.TryGetValue(species, out var like) && reply["species"] is JsonArray known && !known.Any(r => JsonNode.DeepEquals(r?["variant_id"], JsonValue.Create(species))))
                CopyRow(known, "variant_id", JsonValue.Create(like), JsonValue.Create(species));
            if (rows is not null && reply["ethical"] is JsonArray ethical && species < ethical.Count)
                foreach (var row in rows.OfType<JsonObject>().Where(r => Py.Str(r["species_id"]) == species.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                    row["ammo"] = ethical[species]?.DeepClone();
        }
    }

    static void Extend(JsonNode? list, int count, Func<int, JsonNode?> at)
    {
        if (list is JsonArray a)
            while (a.Count < count)
                a.Add(at(a.Count));
    }

    /// <summary>The row of <paramref name="rows"/> whose <paramref name="key"/> is <paramref name="source"/>, copied with <paramref name="slot"/> as its key (a row that has it already is replaced).</summary>
    static void CopyRow(JsonNode? rows, string key, JsonNode source, JsonNode slot)
    {
        if (rows is not JsonArray a)
            return;
        a.RemoveAll(r => JsonNode.DeepEquals(r?[key], slot));
        foreach (var row in a.Where(r => JsonNode.DeepEquals(r?[key], source)).ToList())
        {
            var copy = row!.DeepClone();
            copy[key] = slot.DeepClone();
            a.Add(copy);
        }
    }

    /// <summary>The species of a restored backup or archive turned into base species, in place, so nothing stored carries a client-side species, whatever the file says: its trophies, mounted `trophy_details`, saved personal boards,
    /// saved hunts (kills, shed antlers and their statistics) and the statistics total, whose counts of a variant are added to its base species'. A record of another shape than the game's is left as it is.</summary>
    public void FoldRestored(Resurgence.Restore.PlayerModel model)
    {
        foreach (var t in model.Trophies)
            if (t.Node is JsonObject row) facts.FoldSpecies(row, "species", "texture_id");
        foreach (var slot in model.Lodges.SelectMany(l => (l.Node as JsonObject)?["animal_slots"] as JsonArray ?? []).OfType<JsonObject>())
            if (slot["trophy_details"] is JsonObject details) facts.FoldSpecies(details, "species", "texture_id");
        FoldAnimals(model.Stats?.UserStats["animal"] as JsonObject);
        foreach (var (path, body) in model.Extras)
        {
            if (body is not JsonObject o) continue;
            if (path.StartsWith("Leaderboard_personal_", StringComparison.Ordinal))
                foreach (var row in (o["data"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    facts.FoldSpecies(row, "specie");
                    foreach (var rec in new[] { "score", "distance" })
                        if (row[rec] is JsonObject r) facts.FoldSpecies(r, "species", "texture");
                }
            else if (path.StartsWith("Public_user_expedition", StringComparison.Ordinal))
            {
                foreach (var kill in (o["kills"] as JsonArray ?? []).OfType<JsonObject>())
                    facts.FoldSpecies(kill, "species", "texture");
                foreach (var antler in (o["antler_collectables"] as JsonArray ?? []).OfType<JsonObject>())
                    facts.FoldSpecies(antler, "species");
                FoldAnimals((o["stats"] as JsonObject)?["data"] is JsonObject data ? data["animal"] as JsonObject : null);
            }
        }
    }

    /// <summary>The per-species counters of `animal` (keys are species ids): the entry of a client-side species is added to its base species' entry (numbers summed, objects within), or becomes it.</summary>
    void FoldAnimals(JsonObject? animal)
    {
        if (animal is null) return;
        foreach (var key in animal.Select(kv => kv.Key).ToList())
        {
            if (!long.TryParse(key, out var id)  /* the syntax the rank reader accepts */ || facts.Folded(id) is var folded && folded == id) continue;
            var entry = animal[key];
            animal.Remove(key);
            var baseKey = folded.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (animal[baseKey] is JsonObject into && entry is JsonObject add) AddCounts(into, add);
            else if (animal[baseKey] is null) animal[baseKey] = entry;
        }
    }

    /// <summary>A counter as the rank reader counts it (<see cref="Hunterscore.RankValues"/>): a number from 0 to a billion, nothing for any other value, so no sum overflows or throws.</summary>
    static double? Counter(JsonNode? n) => Py.IsNum(n) ? Math.Clamp(Py.D(n), 0, 1e9) : null;

    static void AddCounts(JsonObject into, JsonObject add)
    {
        foreach (var (k, v) in add.ToList())
            if (into[k] is JsonObject inner && v is JsonObject more) AddCounts(inner, more);
            else if (into[k] is null) into[k] = v?.DeepClone();
            else if (Counter(v) is { } extra)  // a value that is no count leaves the base's as it is
                into[k] = Counter(into[k]) is { } had ? Whole(had + extra) : Whole(extra);
    }

    static JsonNode Whole(double d) => d == Math.Floor(d) ? JsonValue.Create((long)d) : JsonValue.Create(d);
}
