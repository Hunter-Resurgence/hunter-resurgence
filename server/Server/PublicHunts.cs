// What a profile page shows of an account's hunts, in the game (Expedition/list and Public_user/expedition of any user id) and on the website
// (GET /hunters/<handle>/hunts, /hunts/<id> and /score/<kill>): the server hunts and the restored ones, and the score sheet of a server kill.
using System.Text;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    public const int HuntsPageSize = 40;

    /// <summary>The account a hunts read is of: the requester's own (no `user_id`, or its own), else the account of the form's `user_id` when the requester may see it
    /// (<see cref="SeenAccount"/>); null for anyone else.</summary>
    public long? HuntsOf(long account, byte[] formBody)
    {
        if (IsOwn(account, formBody))
            return account;
        return long.TryParse(Form1(Py.ParseQs(Encoding.UTF8.GetString(formBody)), "user_id"), out var id) ? SeenAccount(account, id) : null;
    }

    static long Integer(JsonNode? n) => Py.IsNum(n) && double.IsFinite(Py.D(n)) ? Py.L(n) : 0;  // a restored hunt is the player's: any member can be of another type
    static double Real(JsonNode? n) => Py.IsNum(n) && double.IsFinite(Py.D(n)) ? Py.D(n) : 0;
    static int Count(JsonNode? n) => (int)Math.Clamp(Integer(n), 0, int.MaxValue);

    /// <summary>The name of a reserve; "#id" where the catalogue has none.</summary>
    string ReserveName(JsonNode? id) => TryKey(id, out var r) && reserves.TryGetValue(r, out var name) && name is not null ? name : Py.Truthy(id) ? "#" + Py.Str(id) : "";

    /// <summary>The catalogue's name of a collectable type; "#type" where it has none.</summary>
    string CollectableName(long type) =>
        Arr(G(application, "collectables", null)).OfType<JsonObject>().FirstOrDefault(c => TryKey(c["id"], out var k) && k == type)?["name"] is { } n && Py.IsStr(n) ? (string)n! : "#" + type;

    /// <summary>The catalogue's category of a collectable type in lower case (`mushroom`, `easter_egg`, `skull`...); "" where it has none. It decides how the hunt page writes the type's score.</summary>
    string CollectableCategory(long type) =>
        Arr(G(application, "collectables", null)).OfType<JsonObject>().FirstOrDefault(c => TryKey(c["id"], out var k) && k == type)?["cat"] is { } n && Py.IsStr(n) ? ((string)n!).ToLowerInvariant() : "";

    string ItemName(JsonNode? id) => ItemTexts.ShownName(Lookup(items, id) as JsonObject) ?? "";

    // per texts: a set loaded again (GmBonusWatch) names the lodges anew
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<ItemTexts, Dictionary<long, string>> startNames = [];

    /// <summary>Puts a hunt's start on <paramref name="o"/> as `lodge`, the name of the start as the launcher's map calls it (<see cref="LaunchCatalogue"/>); "" for no start and for a hunt started at a placed tent
    /// (<paramref name="tent"/>: it is recorded at the reserve's first lodge), and "" with `lodgeUnknown` true for a place the catalogue does not list (an older launcher shows the "" as before).</summary>
    void SetStart(JsonObject o, JsonNode? locationId, bool tent)
    {
        var names = startNames.GetValue(ItemTexts, _ => new(LaunchCatalogue()["reserves"]!.AsArray().SelectMany(r => r!["starts"]!.AsArray())
            .Select(s => KeyValuePair.Create((long)s!["id"]!, (string)s["name"]!)).DistinctBy(p => p.Key)));
        var listed = !tent && TryKey(locationId, out var id) && names.TryGetValue(id, out _);
        o["lodge"] = listed ? names[Py.L(locationId)] : "";
        if (!tent && !listed && TryKey(locationId, out _))
            o["lodgeUnknown"] = true;
    }

    /// <summary>The name of an animal's picture on the website (`animal-&lt;define&gt;-&lt;gender&gt;-&lt;texture&gt;`): the catalogue define of a species in lower case, "" for one the catalogue does not list. A species is given by its id or, for a
    /// restored shed antler, by its name; a kill's is the typical species (<paramref name="typical"/>: the original shows a non-typical rack's kill with the typical picture), a shed antler's its own.</summary>
    string PictureDefine(JsonNode? id, bool typical)
    {
        var found = Py.IsStr(id) ? species.Values.FirstOrDefault(s => Py.IsStr(s["name"]) && (string)s["name"]! == Py.Str(id))
            : TryKey(id, out var key) && species.TryGetValue(typical ? Mod100(key) : key, out var s) ? s : null;
        return found?["define"] is { } d && Py.IsStr(d) ? ((string)d!).ToLowerInvariant() : "";
    }

    /// <summary>When a shed antler was picked up, Unix seconds (a restored one may hold milliseconds).</summary>
    static long AntlerTime(JsonObject antler) => Integer(antler["ts"]) is var t && t > 100_000_000_000 ? t / 1000 : t;

    /// <summary>What a profile page's hunt history shows of an account, `GET /hunters/&lt;handle&gt;/hunts?page=n`: `{page, pages, total, rows: [{id, start, seconds, reserve, lodge, collectables, kills}]}`,
    /// <see cref="HuntsPageSize"/> a page, newest first: the hunts made here, then the restored ones (as Expedition/list); `start` is Unix seconds, `seconds` the time since it started for an open hunt, `lodge` the name of the start
    /// (<see cref="SetStart"/>), "" without one, at a tent or at a place the catalogue does not list (then `lodgeUnknown` is true).</summary>
    public JsonObject PublicHunts(long account, int page)
    {
        var all = JsonNode.Parse(ExpeditionListReply(account, "{}"u8.ToArray(), []))!["expeditions"]!.AsArray();
        var pages = Math.Max(1, (all.Count + HuntsPageSize - 1) / HuntsPageSize);
        page = Math.Clamp(page, 1, pages);
        long? openId;
        HashSet<long> tents;
        using (var con = Con(account))
        {
            openId = con.Scalar("SELECT id FROM expeditions WHERE account_id = $a AND end_ts IS NULL ORDER BY id DESC LIMIT 1") as long?;
            tents = [.. con.Rows("SELECT id FROM expeditions WHERE account_id = $a AND (tent IS NOT NULL OR host_tent IS NOT NULL)").Select(r => (long)r[0])];
        }
        JsonNode? Row(JsonNode? e)
        {
            var o = e as JsonObject ?? [];
            long id = Integer(o["id"]), start = Integer(o["start_ts"]), end = Integer(o["end_ts"]);
            var row = new JsonObject
            {
                ["id"] = id, ["start"] = start, ["seconds"] = id == openId ? Math.Max(0, (long)Clock() - start) : end > start ? end - start : 0, ["reserve"] = ReserveName(o["reserve"]),
                ["collectables"] = Count(o["collectables"]), ["kills"] = Count(o["kills"]),
            };
            SetStart(row, o["location_id"], tents.Contains(id));
            return row;
        }
        return new JsonObject
        {
            ["page"] = page, ["pages"] = pages, ["total"] = all.Count,
            ["rows"] = new JsonArray([.. all.Skip((page - 1) * HuntsPageSize).Take(HuntsPageSize).Select(Row)]),
        };
    }

    /// <summary>The public ids of the sheets of restored shed antlers start here: a backup's own antler id plus this, so it never meets the event row id a shed antler made here goes by (that stays far below).</summary>
    const long RestoredAntlerBase = 1L << 40;

    /// <summary>A shed antler of a hunt's reply as the website shows it: `{id, species, define, double, score, ts}`; `id` opens its sheet (<see cref="PublicAntler"/>): the antler's own id for one made here,
    /// a restored one's plus <see cref="RestoredAntlerBase"/>, 0 for a restored one whose backup gave it none.</summary>
    JsonObject ShedAntler(JsonObject a, bool restored) => new()
    {
        ["id"] = !restored ? Integer(a["id"]) : Py.IsNum(a["id"]) && Py.L(a["id"]) is >= 0 and < RestoredAntlerBase ? RestoredAntlerBase + Py.L(a["id"]) : 0,
        ["species"] = Py.IsStr(a["species"]) ? Py.Str(a["species"]) : BoardName(a["species"]), ["define"] = PictureDefine(a["species"], typical: false),
        ["double"] = Py.Str(a["type"]).Equals("double", StringComparison.OrdinalIgnoreCase), ["score"] = Real(a["score"]), ["ts"] = AntlerTime(a),
    };

    /// <summary>The short sheet of a shed antler, `GET /hunters/&lt;handle&gt;/antler/&lt;id&gt;` (the `id` of a hunt's `antlers`): the antler of <see cref="ShedAntler"/> (`ts` Unix seconds) and `expeditionId`, the hunt it was found in; a shed antler keeps no
    /// measured tines, so there is no table. Null for an id that is no shed antler of the account.</summary>
    public JsonObject? PublicAntler(long account, long id)
    {
        var restored = id >= RestoredAntlerBase;
        var own = id - (restored ? RestoredAntlerBase : 0);
        JsonObject? reply;
        using (var con = Con(account))
            // a restored antler is in the saved hunt itself (read by the antler, so a server hunt with the same id cannot stand in for it); one made here in the hunt whose events hold it
            reply = restored ? PlayerRows.RestoredAntlerHunt(con, own)
                : con.Scalar("SELECT id FROM expeditions WHERE account_id = $a AND first_event < ? ORDER BY first_event DESC, id DESC LIMIT 1", id) is long hunt
                    ? JsonNode.Parse(ExpeditionReply(account, "null"u8.ToArray(), Encoding.UTF8.GetBytes($"expedition_id={hunt}"))) as JsonObject : null;
        if (reply?["antler_collectables"] is not JsonArray antlers || reply["expedition"] is not JsonObject e
            || antlers.OfType<JsonObject>().FirstOrDefault(a => Py.IsNum(a["id"]) && Py.L(a["id"]) == own) is not { } antler)
            return null;
        var shed = ShedAntler(antler, restored);
        shed["expeditionId"] = Integer(e["id"]);
        return shed;
    }

    /// <summary>What a profile page's hunt page shows, `GET /hunters/&lt;handle&gt;/hunts/&lt;id&gt;` (`latest` for the newest): `{id, reserve, lodge, start, end, weapons, animals, collectables, achievements, distanceKm, seconds, antlers, kills}`
    /// of Public_user/expedition (a hunt made here, else a restored one). `weapons`, `animals` and `distanceKm` are the statistics tab's rows of the hunt's stats; an open hunt's are those of its events so far, with no distance (the game
    /// reports it when the hunt ends) and `seconds` the time since it started; `end` is null for an open hunt. `collectables` are the hunt's pickups `{name, score, ts}` (name from the catalogue, "#id" without one; a hunt made here only: a restored hunt's backup holds
    /// per-type sums, no pickups), `antlers` its shed antlers `{species, double, score}` (a restored hunt's are its backup's), `achievements` `{title, description, value, icon}` of the thresholds the hunt earned
    /// (the connect definitions' texts): for a hunt made here those whose earn time is its close, so never one a restore or a server start earned; for a restored hunt those its backup lists as earned between its start and its end. `kills` are
    /// `{id, species, speciesId, weapon, ammo, distanceM, score, harvestValue, weightKg, when, shots, organs, weaponsUsed, sheet}`: the weapon, ammo and distance of the last hit, `shots` the number of hits, `weaponsUsed` the distinct weapons of the hits in the order of the first one, `speciesId` the animal's species id (0 is a species; no key where it has none) and `organs` the distinct organ ids (<see cref="ScorePage.OrganIds"/>) of all the hits, ascending, which the card draws over the animal's outline (`/hunters/_organs/<speciesId>/<male|female|organ id>.png`, <see cref="HuntersApi"/>); `sheet` says the kill has a score sheet (`/score/&lt;id&gt;`): a kill made here, or a restored one whose backup saved its page. For the player's own page
    /// (<paramref name="own"/>) a kill made here also has `taxidermy: {end, ems, gms, skull, done}` (<see cref="TaxidermyOffers"/>); a restored kill and anyone else's page have none; `harvestGm`, the gm$ the harvests paid (<see cref="HarvestGm"/>), is likewise the player's own only, for a hunt made here. `photo` is the kill's trophy shot (the game's link of
    /// the original) as the website link of <paramref name="viewer"/> (<see cref="DisplayLink"/>) on any page. Each of `antlers` also has the `id` its sheet opens with (`GET /hunters/&lt;handle&gt;/antler/&lt;id&gt;`, <see cref="PublicAntler"/>). Null for an unknown hunt.</summary>
    public JsonObject? PublicHunt(long account, long? id, bool own = false, long viewer = 0, string site = "")
    {
        if (JsonNode.Parse(ExpeditionReply(account, "null"u8.ToArray(), id is { } i ? Encoding.UTF8.GetBytes($"expedition_id={i}") : null)) is not JsonObject reply || reply["expedition"] is not JsonObject e)
            return null;
        HashSet<long> sheets, carcasses;
        bool tentHunt, madeHere = false;
        long? harvestGm = null;  // the owner's only, of a hunt made here: a restored hunt has no payment rows
        var collectables = new JsonArray();
        var achievements = new JsonArray();
        long start = Integer(e["start_ts"]), end = Integer(e["end_ts"]), open = 0;  // open: the seconds since a hunt made here started, while it is open
        void Earned(long achievement, string threshold)
        {
            if (Arr(G(connect, "achievements", null)).OfType<JsonObject>().FirstOrDefault(d => TryKey(d["id"], out var k) && k == achievement) is { } def)
                achievements.Add(new JsonObject
                {
                    ["title"] = Texted(def["title"], threshold), ["description"] = Texted(def["description"], threshold), ["value"] = long.TryParse(threshold, out var value) ? value : 0,
                    ["icon"] = AchievementIcon(def),
                });
        }
        using (var con = Con(account))
        {
            sheets = [.. con.Rows("SELECT kill_id FROM kills WHERE account_id = $a").Select(r => (long)r[0])];
            var huntId = Integer(e["id"]);
            carcasses = [.. con.Rows($"SELECT kill_id FROM harvests WHERE account_id = $a AND json_extract(body, '$.expedition_id') = ? AND NOT ({Facts.NotCarcass("body")})", huntId)
                .Select(r => (long)r[0])];
            tentHunt = con.Scalar("SELECT 1 FROM expeditions WHERE account_id = $a AND id = ? AND (tent IS NOT NULL OR host_tent IS NOT NULL)", huntId) is not null;
            if (con.Rows("SELECT first_event FROM expeditions WHERE account_id = $a AND id = ?", huntId).FirstOrDefault() is { } made)  // else a restored hunt
            {
                madeHere = true;
                if (own)
                    harvestGm = HarvestGm(con, (reply["kills"] as JsonArray ?? []).Select(k => Integer(k?["id"])));
                var next = con.Scalar("SELECT MIN(first_event) FROM expeditions WHERE account_id = $a AND id > ?", huntId) is long u ? u : long.MaxValue;
                if (!Py.IsNum(e["end_ts"]))
                    open = Math.Max(0, (long)(Clock() - Real(e["start_ts"])));
                foreach (var p in Pickups(con, Py.FromSql(made[0]), next).Where(p => !p.Antler))
                    collectables.Add(new JsonObject { ["name"] = CollectableName(p.Type), ["score"] = Real(p.Body["score"]), ["ts"] = p.Ts });
                if (Py.IsNum(e["end_ts"]))
                    foreach (var r in con.Rows("SELECT id, triggers FROM achievements WHERE account_id = $a ORDER BY id"))
                        foreach (var (threshold, time) in Parse(r[1]))
                            if (Py.IsNum(time) && (long)Py.D(time) == end)
                                Earned(Convert.ToInt64(r[0]), threshold);
            }
            else if (reply["stats"] is JsonObject savedStats && savedStats["data"] is JsonObject savedData && savedData["achievements"] is JsonArray saved)  // only the thresholds earned during the hunt
                foreach (var a in saved.OfType<JsonObject>().Where(a => TryKey(a["id"], out _) && a["triggers"] is JsonObject))
                    foreach (var (threshold, time) in (JsonObject)a["triggers"]!)
                        if (Py.IsNum(time) && Py.D(time) >= start && Py.D(time) <= end)
                            Earned(Py.L(a["id"]), threshold);
        }
        var antlers = new JsonArray([.. (reply["antler_collectables"] as JsonArray ?? []).OfType<JsonObject>().OrderBy(a => AntlerTime(a)).Select(a => (JsonNode?)ShedAntler(a, !madeHere))]);
        var view = reply["stats"] is JsonObject stats && stats["data"] is JsonObject ? StatisticsView(stats, true) : null;
        string ItemOf(JsonObject? hit, string key) => ItemName(hit?[key]);
        var offers = own ? TaxidermyOffers(account) : new();
        var pages = new Lazy<HashSet<string>>(() => SavedPages(account));  // listed only for a kill not made here
        JsonNode? Kill(JsonNode? node)
        {
            var k = node as JsonObject ?? [];
            var hits = (k["hits"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            var hit = hits.LastOrDefault();
            var info = k["kill"] as JsonObject;
            var killId = Integer(k["id"]);
            var kill = new JsonObject
            {
                ["id"] = killId, ["species"] = Py.IsStr(k["speciesName"]) ? Py.Str(k["speciesName"]) : "#" + Py.Str(k["species"]), ["define"] = PictureDefine(k["species"], typical: true),
                ["gender"] = !Py.IsNum(k["gender"]) ? "" : Real(k["gender"]) == 0 ? "male" : "female", ["texture"] = ScorePage.Texture(k["texture"], textures), ["scoreType"] = Py.IsStr(info?["scoreType"]) ? Py.Str(info!["scoreType"]) : "",
                ["weapon"] = ItemOf(hit, "weapon_id"), ["ammo"] = ItemOf(hit, "ammo_id"),
                ["distanceM"] = Real(hit?["distance"]) / 1000, ["score"] = Real(info?["score"]), ["harvestValue"] = Real(info?["harvest_value"]), ["weightKg"] = Real(k["weight"]) / 1000, ["when"] = Integer(info?["confirmTs"]),
                ["shots"] = hits.Count,
                ["organs"] = new JsonArray([.. hits.SelectMany(h => ScorePage.OrganIds(Integer(h["organ"]))).Distinct().Order().Select(o => (JsonNode?)o)]), ["weaponsUsed"] = new JsonArray([.. hits.Select(h => ItemOf(h, "weapon_id")).Where(n => n != "").Distinct().Select(n => (JsonNode?)n)]),
                ["sheet"] = sheets.Contains(killId) || pages.Value.Contains(SavedPageName(killId)), ["photo"] = KillPhotoLink(info?["photo"], account, viewer, site),
            };
            if (TryKey(k["species"], out var speciesId) && speciesId is >= 0 and < 10000)
                kill["speciesId"] = speciesId;  // 0 is a species: a kill without one has no id, not a null an older page cannot read
            if (carcasses.Contains(killId))
                kill["carcass"] = true;  // the page says so: it counts for nothing (#2175)
            if (offers.TryGetValue(killId, out var offer))
                kill["taxidermy"] = offer;
            return kill;
        }
        var hunt = new JsonObject
        {
            ["id"] = Integer(e["id"]), ["reserve"] = ReserveName(e["reserve"]), ["start"] = start,
            ["end"] = Py.IsNum(e["end_ts"]) ? end : null,
            ["weapons"] = C(view?["weapons"]) ?? new JsonArray(), ["animals"] = C(view?["animals"]) ?? new JsonArray(), ["collectables"] = collectables, ["achievements"] = achievements,
            ["distanceKm"] = Real(view?["distanceKm"]), ["seconds"] = Py.IsNum(e["end_ts"]) ? (end > start ? end - start : 0) : open, ["antlers"] = antlers,
            ["kills"] = new JsonArray([.. (reply["kills"] as JsonArray ?? []).Select(Kill)]),
        };
        hunt["collectableTypes"] = C(view?["collectables"]) ?? new JsonArray();
        if (harvestGm is { } gm)
            hunt["harvestGm"] = gm;
        SetStart(hunt, e["location_id"], tentHunt);
        return hunt;
    }

    /// <summary>What a profile page's score sheet shows, `GET /hunters/&lt;handle&gt;/score/&lt;kill&gt;`: the worked sheet of <see cref="Scoring.SheetData"/> (`kind`, `facts`, `rows`, `abnormal`, `sums`) and the facts
    /// the score page prints (species, the last hit's weapon, scope, ammo, distance in metres, animal state, body part and stance, the platform, weight in kilograms, type, wound time, trophy integrity,
    /// the shot location, the number of shots, the harvest time in Unix seconds, the expedition, the score and the harvest value, and `gender`, "male" or "female", "" for a restored kill that saved none; `type` then has no letter). A restored kill whose backup saved its page has the facts of the saved hunt and no
    /// worked sheet (`kind` "antler" without rows: the saved page, which the game shows, holds it as markup); null for any other kill that was not made here. `reserve` is the web's number of the reserve (null without a drawable hit) and `hits`
    /// each hit's `{n, x, y, animalX, animalY}` (`n` the number of the hit among all the kill's hits): the shooter's and the animal's place as percent (two decimals) of that reserve's map picture, as in <see cref="LaunchCatalogue"/>, never world coordinates; a hit with no position, or one off
    /// the picture, or any hit of a reserve without a map, is left out. `photo` is the kill's trophy shot (a restored kill's saved one) as the website link of <paramref name="viewer"/> (<see cref="DisplayLink"/>), null without one.
    /// `shotRows` has one `{n, weapon, scope, ammo, distanceM, state, bodyPart, stance, platform}` per hit (`scope` the scope's name, "" without one) with the keys of its labels for the website to translate (`stateKey`, `partKeys` and `organKeys`, `stanceKey`, `platformKey`:
    /// the game's locale keys, `key:n` for a numbered organ; the English texts stay for a launcher that does not read them), `texture` is the animal's texture name (`type` has it in English), `sponsors` the `{item, name, image}` of each weapon or ammunition of the hits that has a sponsor picture, once per item;
    /// `ethical` is false for a disqualified kill, `hasScore` false for a kill with no score, `integrityExact` the trophy integrity as stored (`integrity` rounded).</summary>
    public JsonObject? PublicSheet(long account, long killId, long viewer = 0, string site = "")
    {
        JsonObject sheet, kill;
        string species, reserve;
        long? reserveId;
        var carcass = false;
        if (LoadKill(account, killId) is { } k)
        {
            carcass = k.Carcass;
            sheet = Scoring.SheetData(k.Features is null ? -1 : (int)Py.L(k.Sp), k.Features, k.Kill["weight"]);
            (kill, species, reserve, reserveId) = (k.Kill, k.SpeciesName, k.ReserveName, k.ReserveId);
        }
        else if (SavedPage(account, killId) is not null && RestoredKill(account, killId) is { } saved)
        {
            sheet = Scoring.SheetData(-1, null);
            (kill, species) = (saved, Py.IsStr(saved["speciesName"]) ? (string)saved["speciesName"]! : "");
            var first = saved["expedition"] is JsonArray { Count: > 0 } e && e[0] is JsonObject f ? f["reserve"] : null;
            (reserve, reserveId) = (ReserveName(first), TryKey(first, out var rid) ? rid : null);
        }
        else
            return null;
        var hits = kill["hits"] as JsonArray ?? [];
        var shot = hits.Count > 0 ? hits[^1] as JsonObject : null;
        var info = kill["kill"] as JsonObject ?? [];
        long L(JsonNode? n) => Integer(n);
        string At(string axis) => info["pos"] is JsonObject pos && pos[axis] is JsonValue ? Py.Str(pos[axis]) : "";
        var texture = ScorePage.Texture(kill["texture"], textures);
        sheet["species"] = species;
        if (carcass)
            sheet["carcass"] = true;  // the sheet says so, as the hunt page does (#2175)
        sheet["weapon"] = ItemName(shot?["weapon_id"]);
        sheet["scope"] = ItemName(shot?["scope_id"]) != "";
        sheet["ammo"] = ItemName(shot?["ammo_id"]);
        sheet["distanceM"] = Real(shot?["distance"]) / 1000;
        sheet["state"] = shot is null ? "" : ScorePage.AnimalState(locale, L(shot["animal_state"]));
        sheet["bodyPart"] = shot is null ? "" : ScorePage.BodyPart(locale, L(shot["bodypart"]), L(shot["organ"])).Trim();
        sheet["stance"] = shot is null ? "" : ScorePage.Pose(locale, L(shot["pose"]));
        sheet["platform"] = "None";
        sheet["weightKg"] = Real(kill["weight"]) / 1000;
        var sex = !Py.IsNum(kill["gender"]) ? "" : Real(kill["gender"]) == 0 ? "male" : "female";  // "" for a restored kill that saved none
        sheet["type"] = ScorePage.Loc(locale, "animal_texture_" + texture, texture) + (sex == "" ? "" : sex == "male" ? " (M)" : " (F)");
        sheet["texture"] = texture;
        sheet["gender"] = sex;
        sheet["woundTime"] = Real(info["wound_time"]);
        sheet["integrity"] = (int)Math.Round(Real(info["trophy_integrity"]));
        sheet["integrityExact"] = Real(info["trophy_integrity"]);
        sheet["shotLocation"] = $"{reserve} ({At("x")}, {At("z")})";
        sheet["shots"] = hits.Count;
        sheet["when"] = L(info["confirmTs"]);
        sheet["expeditionId"] = kill["expedition"] is JsonArray { Count: > 0 } expedition && expedition[0] is JsonObject x ? L(x["id"]) : 0;
        sheet["score"] = Real(info["score"]);
        sheet["harvestValue"] = Real(info["harvest_value"]);
        sheet["hasScore"] = Py.IsNum(info["score"]);
        sheet["ethical"] = info["ethical"] is not JsonValue ethical || !ethical.TryGetValue<bool>(out var isEthical) || isEthical;  // only a false disqualifies
        static JsonArray Keys(string[] keys) => new([.. keys.Select(k => (JsonNode?)k)]);
        sheet["shotRows"] = new JsonArray([.. hits.OfType<JsonObject>().Select((h, i) => (JsonNode?)new JsonObject
        {
            ["n"] = i + 1, ["weapon"] = ItemName(h["weapon_id"]), ["scope"] = ItemName(h["scope_id"]), ["ammo"] = ItemName(h["ammo_id"]), ["distanceM"] = Real(h["distance"]) / 1000,
            ["state"] = ScorePage.AnimalState(locale, L(h["animal_state"])), ["bodyPart"] = ScorePage.BodyPart(locale, L(h["bodypart"]), L(h["organ"])).Trim(),
            ["stance"] = ScorePage.Pose(locale, L(h["pose"])), ["platform"] = "None",
            ["stateKey"] = ScorePage.AnimalStateKey(L(h["animal_state"])), ["partKeys"] = Keys(ScorePage.BodyPartKeys(L(h["bodypart"]))), ["organKeys"] = Keys(ScorePage.OrganKeys(L(h["organ"]))),
            ["stanceKey"] = ScorePage.PoseKey(L(h["pose"])), ["platformKey"] = "score_none",
        })]);
        sheet["sponsors"] = new JsonArray([.. hits.OfType<JsonObject>().SelectMany(h => new[] { h["weapon_id"], h["ammo_id"] })
            .Select(id => (Id: id, Item: Lookup(items, id))).Where(t => t.Item?["sponsor_image"] is JsonValue image && Py.IsStr(image) && (string)image! != "")
            .DistinctBy(t => Py.Str(t.Id)).Select(t => (JsonNode?)new JsonObject { ["item"] = L(t.Id), ["name"] = ItemName(t.Id), ["image"] = (string)t.Item!["sponsor_image"]! })]);
        var drawn = reserveId is { } id ? HitsOnMap(id, hits) : [];
        sheet["reserve"] = drawn.Count > 0 ? reserveId : null;
        sheet["hits"] = drawn;
        sheet["photo"] = KillPhotoLink(info["photo"], account, viewer, site);
        return sheet;
    }

    /// <summary>The hits that can be drawn on the map picture of <paramref name="reserve"/>, `{n, x, y, animalX, animalY}` each (`n` the hit's number, 1 for the first of the kill's hits): percents of the picture (<see cref="MapBox"/>, <see cref="Percent"/>), world x to the right and z down.
    /// Empty for a reserve with no map (no box in the facts and no start to make one from); a hit with no position of the shooter or the animal, or with either off the picture, is skipped.</summary>
    JsonArray HitsOnMap(long reserve, JsonArray hits)
    {
        var starts = StartLocations().GetValueOrDefault(reserve) ?? [];
        var drawn = new JsonArray();
        if (facts.Map(reserve) is null && starts.Count == 0)
            return drawn;
        var (left, top, right, bottom) = MapBox(reserve, starts);
        foreach (var (h, n) in hits.Select((h, i) => (h as JsonObject, i + 1)))
        {
            if (h is null)
                continue;
            if (!Py.IsNum(h["player_x"]) || !Py.IsNum(h["player_z"]) || !Py.IsNum(h["animal_x"]) || !Py.IsNum(h["animal_z"]))
                continue;
            double[] at = [Percent(Py.D(h["player_x"]), left, right), Percent(Py.D(h["player_z"]), top, bottom), Percent(Py.D(h["animal_x"]), left, right), Percent(Py.D(h["animal_z"]), top, bottom)];
            if (at.All(p => p is >= 0 and <= 100))
                drawn.Add(new JsonObject { ["n"] = n, ["x"] = at[0], ["y"] = at[1], ["animalX"] = at[2], ["animalY"] = at[3] });
        }
        return drawn;
    }
}
