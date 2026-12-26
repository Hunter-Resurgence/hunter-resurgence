// The leaderboards by season (docs/server.md#leaderboards-and-seasons): every hunter's best harvests, sorted per species by score and by range, for one season or for all time (season 0).
// A harvest counts in the season its kill time falls in (the `seasons` table). Season 1 holds the restored harvests (the saved personal bests with their original time, else the restored trophies of a claimed account), Season 2 and
// later this server's own harvests (`harvests`); hidden harvests, refused ones (score 0) and banned accounts are left out. One row per hunter and species on each board.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The first season that holds this server's harvests; an earlier time (a harvest made before the first day) belongs here too, since Season 1 is the restored ones only.</summary>
    public const long FirstServerSeason = 2;

    /// <summary>A kill that may rank: `Rec` is its personal-best record (`{distance` in mm, `confirm_ts`, `weapon_id`, `animal_id`, `gender`, `texture`, `score`, `species}`), `Kill` its id here (0: restored),
    /// `Unsure` a restored rack that stays on the typical board though it may be a non-typical one (<see cref="RestoredBoard"/>).</summary>
    internal sealed record Cand(long Species, double Score, double Mm, JsonObject Rec, long Ts, long Season, long Kill, bool Unsure = false);

    /// <summary>One place on a board.</summary>
    public sealed record BoardRow(long Rank, long Account, string Handle, double Value, JsonNode? Weapon, long Ts, long Kill, long Animal);

    /// <summary>The kills of an account that may rank, with their seasons: the restored personal bests (the saved reply of season 0: each species' best score and best range, as the game saved them; the original kept
    /// the non-typical racks out of that reply, so it has typical rows only and they stay as saved), else (an archive claim has none) its restored trophies, listed and mounted, by score alone, each on the board of
    /// <see cref="RestoredBoard"/>; and this server's harvests that are not hidden and have a score (they carry their variant).
    /// Their source is the table `bests` (<see cref="BestsTable"/>), made again from this whenever they could have changed.</summary>
    // Known limit: the saved replies of the original's own seasons are not read, so Season 1 holds only the saved all-time personal bests and the restored trophies, no old season places.
    // A saved best that cannot be proved typical stays on the typical board because in the season 0 replies of the live database (22 accounts) and of 546 archived players no whitetail,
    // mule deer or blacktail best was above its species' typical `max_score` (215, 246, 200).
    internal static List<Cand> Candidates(Db con, IReadOnlyList<Store.Season> seasons, bool own = false)
    {
        var found = new List<Cand>();
        var saved = con.Rows("SELECT path, body FROM extras WHERE account_id = $a AND path LIKE 'Leaderboard!_personal!_!_%' ESCAPE '!'")
            .Where(r => System.Text.RegularExpressions.Regex.Match((string)r[0], @"__season_no=0\.json$").Success)
            .Select(r => JsonNode.Parse((string)r[1])).FirstOrDefault();
        foreach (var row in ((saved as JsonObject)?["data"] as JsonArray ?? []).OfType<JsonObject>())
            foreach (var key in (string[])["score", "distance"])
                if (row[key] is JsonObject rec && Py.IsNum(row["specie"]))
                {
                    var ts = (long)Num(rec["confirm_ts"]);
                    found.Add(new(Py.L(row["specie"]), Num(rec["score"]), Num(rec["distance"]), (JsonObject)rec.DeepClone(), ts, 1, 0));  // a restored kill is Season 1 whatever time its backup says
                }
        if (found.Count == 0)  // no saved bests (an archive claim): the restored trophy list and the animals mounted in the restored lodges, one row per trophy id, score only
            foreach (var row in Restored(con, "trophies", "/game/user/trophies").Concat(MountedRows(con)).OfType<JsonObject>().DistinctBy(r => Py.Str(r["id"])).Where(NotHidden))
                if (Py.IsNum(row["species"]) && Num(row["score"]) is > 0 and var score)
                {
                    var ts = Py.IsStr(row["timestamp"]) && DateTimeOffset.TryParse((string)row["timestamp"]!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at.ToUnixTimeSeconds() : (long)Num(row["timestamp"]);
                    var (board, unsure) = RestoredBoard(Py.L(row["species"]), score);
                    var rec = new JsonObject  // no distance (it stays off the range boards) and no weapon
                    {
                        ["distance"] = 0, ["confirm_ts"] = ts, ["weapon_id"] = null, ["animal_id"] = C(row["id"]), ["gender"] = C(row["gender"]), ["texture"] = C(row["texture_id"]),
                        ["score"] = Py.Fixed(score, 4), ["species"] = board,
                    };
                    found.Add(new(board, score, 0, rec, ts, 1, 0, unsure));
                }
        foreach (var r in con.Rows("SELECT k.individual, k.harvest, h.body, k.kill_id FROM kills k JOIN harvests h ON h.account_id = $a AND h.kill_id = k.kill_id"
                                   + $" WHERE k.account_id = $a AND h.hidden = 0 AND {Counted(con, own)} ORDER BY k.kill_id"))
            if (ServerCand(con, seasons, r) is { } c)
                found.Add(c);
        return found;
    }

    /// <summary>The kill of one harvest of the account that may rank (<see cref="BestsTable"/> adds it as it is stored); null when it is hidden, refused or has no score.</summary>
    internal static Cand? HarvestCand(Db con, IReadOnlyList<Store.Season> seasons, long kill) =>
        con.Rows("SELECT k.individual, k.harvest, h.body, k.kill_id FROM kills k JOIN harvests h ON h.account_id = $a AND h.kill_id = k.kill_id"
                 + $" WHERE k.account_id = $a AND k.kill_id = ? AND h.hidden = 0 AND {Counted(con, own: false)}", kill).FirstOrDefault() is { } r ? ServerCand(con, seasons, r) : null;

    /// <summary>The kill of a row (`kills.individual`, `kills.harvest`, the harvest's page, the kill id); null when it has no score.</summary>
    static Cand? ServerCand(Db con, IReadOnlyList<Store.Season> seasons, object[] r)
    {
        try
        {
            var page = Parse(r[2]);
            if (Num(page["score"]) <= 0 || !Py.IsNum(page["species"])) return null;
            var last = KillHits(con, Py.FromSql(r[0]), (string)r[1]) is { Count: > 0 } hits ? hits[^1] : null;
            var ts = new DateTimeOffset(DateTime.ParseExact((string)page["timestamp"]!, "yyyy-MM-dd'T'HH:mm:ss'Z'", null,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)).ToUnixTimeSeconds();
            var rec = new JsonObject
            {
                ["distance"] = Times10(G(last ?? new JsonObject(), "distance_cms", 0)), ["confirm_ts"] = ts,
                ["weapon_id"] = C(last?["weapon_id"]), ["animal_id"] = (long)r[3], ["gender"] = C(page["gender"]), ["texture"] = C(page["texture_id"]),
                ["score"] = Py.Fixed(Num(page["score"]), 4), ["species"] = C(page["species"]),
            };
            return new(Py.L(page["species"]), Num(page["score"]), Num(rec["distance"]), rec, ts, Math.Max(FirstServerSeason, Store.SeasonAt(seasons, ts)), (long)r[3]);
        }
        catch (Exception ex) when (ex is not Microsoft.Data.Sqlite.SqliteException)  // a value a player sent, of any kind: the kill is not counted
        {
            Console.WriteLine($"leaderboards: a kill is not counted: {ex.Message}");
            return null;
        }
    }

    /// <summary>The board species of a restored trophy row and whether that is a guess. The original's trophy rows give a non-typical rack as its typical species with nothing else to tell it by; a typical rack is rated
    /// up to the species' `max_score` (<see cref="Scoring.Variants"/>), the top of its trophy-rating range, not a hard cap: the rule takes a score above it as the species' non-typical variant (the species + 100, where it has a row)
    /// because it rests on the check against labelled racks of the original, where no typical rack was routed wrongly. At or above that variant's `min_score` a rack
    /// could be either: it stays typical and is unsure (counted, <see cref="BoardQueries.UnsureRestored"/>); below it, it is typical for sure. A species with no variant is its own board.</summary>
    static (long Board, bool Unsure) RestoredBoard(long species, double score) =>
        RackBounds(Scoring.Variants, species) is { } rack
            ? score > rack.TypicalMax ? (species + 100, false) : (species, score >= rack.NonTypicalMin)
            : (species, false);

    /// <summary>All that <see cref="RestoredBoard"/> takes from a variant table for a species: the two bounds that route its restored rack, null where every rack of it stays on its own board.
    /// The bounds reach the boards through this alone (no harvest of this server is judged by them again), which is why <see cref="BestsTable"/> recounts only the holders of a rack where they changed.</summary>
    internal static (double TypicalMax, double NonTypicalMin)? RackBounds(IReadOnlyDictionary<int, (double Lo, double Hi, double Mult)> variants, long species) =>
        species is >= 0 and < 100 && variants.TryGetValue((int)species, out var typical) && variants.TryGetValue((int)species + 100, out var nonTypical)
            ? (typical.Hi, nonTypical.Lo)
            : null;

    /// <summary>Each species' best score and best range among the kills of a season (0: all of them); the earlier kill wins a tie.</summary>
    internal static IEnumerable<(long Species, Cand Score, Cand Range)> Bests(IEnumerable<Cand> kills, long season) =>
        kills.Where(c => season == 0 || c.Season == season).OrderBy(c => c.Ts).GroupBy(c => c.Species)
            .Select(g => (g.Key, g.MaxBy(c => c.Score)!, g.MaxBy(c => c.Mm)!));

    /// <summary>`Leaderboard/personal` of an account for a season (0: all time): `{status: "done", data: [{specie, score, distance}]}`, one row per species with a kill in the season,
    /// `score` and `distance` the record kills (`{distance` in mm, `confirm_ts`, `weapon_id`, `animal_id`, `gender`, `texture`, `score` as text, `species}`).</summary>
    JsonObject PersonalBest(Db con, long season, bool own)
    {
        var data = new JsonArray();
        foreach (var (species, score, range) in Bests(Candidates(con, Store.Seasons(), own), season).OrderBy(b => b.Species))
            data.Add(new JsonObject { ["distance"] = range.Rec.DeepClone(), ["score"] = score.Rec.DeepClone(), ["specie"] = species });
        return new JsonObject { ["status"] = "done", ["data"] = data };
    }

    /// <summary>The queries over `bests` (<see cref="BestsTable"/>) behind every board: a board is read from the table when it is asked for, so a harvest, a hidden one, a ban or a rescore shows at once and no board is kept.</summary>
    public BoardQueries Boards { get; }

    /// <summary>How many restored trophies could be non-typical racks (<see cref="RestoredBoard"/>) and rank on the typical boards (those that are a hunter's best in Season 1). The operator finds it in the log at the start.</summary>
    public int UnsureRestored => Boards.UnsureRestored();

    /// <summary>The Hall of Fame of an ended season: per species the best score and the best range; empty for season 0 and the current season.</summary>
    public List<(long Species, BoardRow? Score, BoardRow? Range)> HallOfFame(long season, long? viewer = null) =>
        season == 0 || Store.Seasons().Last().No == season ? [] : Boards.HallOfFame(season, viewer);

    /// <summary>The name of a species by id, the catalogue's own, for every list and item (boards, statistics, hunts, gallery, harvests): a deer has a typical and a non-typical name ("Mule Deer (Typical)", "Mule Deer (Non-Typical)"), "#id" if unknown. Sentences use <see cref="SpeciesName"/>, the plain one.</summary>
    public string BoardName(JsonNode? species) => Lookup(this.species, species)?["name"] is { } n && Py.IsStr(n) && (string)n! is { Length: > 0 } s ? s : "#" + Py.Str(species);

    /// <summary>The name of a weapon item ("" when unknown).</summary>
    public string WeaponName(JsonNode? weapon) => Lookup(items, weapon)?["name"] is { } w && Py.IsStr(w) ? (string)w! : "";

    // ---- the calls of the original's pages (Page_content/leaderboards_all, leaderboard_details, leaderboards_hall_of_fame, Leaderboard/current_personal), answered from the same boards

    /// <summary>A row of the original's boards: `{id, animal_id, rank, scoretype, score, scoreType, user: {id, handle, avatar}}`; `score` the score or the range in metres (the Hall of Fame's score a text); `scoretype` 1 score, 2 range, null in the Hall of Fame.</summary>
    JsonObject PageRow(BoardRow r, bool range, bool hall, string site) => new()
    {
        ["id"] = r.Animal, ["animal_id"] = r.Animal, ["rank"] = r.Rank, ["scoretype"] = hall ? null : range ? 2 : 1,
        ["score"] = !range && hall ? r.Value.ToString(CultureInfo.InvariantCulture) : r.Value, ["scoreType"] = null,
        ["user"] = new JsonObject { ["id"] = r.Account, ["handle"] = r.Handle, ["avatar"] = AvatarUrl(r.Account, site, game: true) },
    };

    // No reply may tell how many players a board has (ADR 0010, 0011): `total` is probably a constant for that reason, not a count.
    JsonObject PageBoard(long species, List<BoardRow> rows, bool range, int top, string site) => new()
    {
        ["id"] = species, ["define"] = Py.Str(Lookup(this.species, (JsonNode)species)?["define"]).ToLowerInvariant(), ["name"] = BoardName(species),
        ["scoretype"] = range ? 2 : 1, ["total"] = 1000, ["records"] = new JsonArray([.. rows.Take(top).Select(r => (JsonNode?)PageRow(r, range, false, site))]),
    };

    /// <summary>`Page_content/leaderboards_all` (`type` 1 score, 2 range): a block per species with a ranked hunter in the current season, its best 5.</summary>
    public byte[] BoardsAllReply(bool range, string site, long caller) =>
        Py.DumpBytes(new JsonArray([.. Boards.Tops(range, Store.Seasons().Last().No, 5, caller).Select(b => (JsonNode?)PageBoard(b.Key, b.Value, range, 5, site))]));

    /// <summary>`Page_content/leaderboard_details` (`type`, `species`): the species' best 100 of the current season, then the rows of <paramref name="caller"/>'s window past them (<see cref="Window"/>); null for a species the catalogue lacks.</summary>
    public byte[]? BoardDetailsReply(bool range, long species, string site, long caller)
    {
        species = facts.Folded(species);  // a client-side species has the board of its base species
        if (Lookup(this.species, (JsonNode)species) is null) return null;
        var season = Store.Seasons().Last().No;
        var rows = Boards.Rows(range, season, species, 0, BoardTop, caller);
        var board = PageBoard(species, rows, range, BoardTop, site);
        var (from, count) = Window(Boards.Place(range, season, species, caller, caller)?.Rank ?? 0);
        foreach (var r in Boards.Rows(range, season, species, from, count, caller)) ((JsonArray)board["records"]!).Add(PageRow(r, range, false, site));
        board["position"] = null;  // the page asks Leaderboard/current_personal for the player's own place
        return Py.DumpBytes(board);
    }

    /// <summary>`Page_content/leaderboards_hall_of_fame` (`season_no`, default the season before the current one): `[{speciesId, score, range}]` of an ended season, a species with no winner left out; `[]` for the current season, all time and a season that does not exist.</summary>
    public byte[] HallOfFameReply(long? season, string site, long caller)
    {
        var seasons = Store.Seasons();
        var wanted = season ?? (seasons.Count > 1 ? seasons[^2].No : 0);
        var rows = seasons.Any(s => s.No == wanted) ? HallOfFame(wanted, caller) : [];
        return Py.DumpBytes(new JsonArray([.. rows.Select(h => (JsonNode?)new JsonObject
        {
            ["speciesId"] = h.Species, ["score"] = h.Score is { } s ? PageRow(s, false, true, site) : null, ["range"] = h.Range is { } r ? PageRow(r, true, true, site) : null,
        })]));
    }

    /// <summary>`Leaderboard/current_personal` (`user_id`): the account's places on the boards of the current season, `[{species_id, score: {total, rank, animal_id, score}, distance_min: {…}}]`
    /// (`total` and `rank` the place); `[]` for a user id that is none or that <paramref name="caller"/> cannot see (<see cref="CanSee"/>).</summary>
    public byte[] CurrentPersonalReply(long caller, long userId)
    {
        if (PublicAccount(userId) is not { } account || !CanSee(caller, account)) return "[]"u8.ToArray();
        var places = Boards.PlacesOf(account, Store.Seasons().Last().No, caller);
        return Py.DumpBytes(new JsonArray([.. places.GroupBy(p => p.Species).OrderBy(g => g.Key).Select(g =>
        {
            var row = new JsonObject { ["species_id"] = g.Key };
            foreach (var p in g.OrderBy(p => p.Range))  // the score first, then the range
                row[p.Range ? "distance_min" : "score"] = new JsonObject { ["total"] = p.Row.Rank, ["rank"] = p.Row.Rank, ["animal_id"] = p.Row.Animal, ["score"] = p.Row.Value };
            return (JsonNode?)row;
        })]));
    }

    /// <summary>An application reply with `season` the current season (a community server); anything that is no object stays as it is.</summary>
    public byte[] WithSeason(byte[] body)
    {
        try
        {
            if (JsonNode.Parse(body) is JsonObject reply)
            {
                reply["season"] = Store.Seasons().Last().No;
                return Py.DumpBytes(reply);
            }
        }
        catch (System.Text.Json.JsonException) { }  // a body that is no JSON object stays as it is
        return body;
    }
}
