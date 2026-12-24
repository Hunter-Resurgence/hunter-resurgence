// The two add-on animals as species (facts `addons`): a kill of each is scored, paid, named, earns skill XP and can be mounted; older accounts get their skill rows; and with no add-on on offer a game is answered as by a server that never heard of them.
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

[Collection("ProcessState")]  // the kill's pay reads the process-wide variant table, which other tests replace with a small one
public class AddonSpeciesTests : StateTestBase
{
    const long Hunter = 8;
    const string Redfeather = "start=300&loctype=LODGE&reserve=4&time=1080&loadout_id=0";
    const string Rougarou = "start=600&loctype=LODGE&reserve=7&time=1080&loadout_id=0";

    /// <summary>The server over a sample as the game's: per-species lists for the species 0 to 58 only.</summary>
    internal static State Build(Facts facts, string db)
    {
        var connect = CONNECT;
        JsonArray Per(Func<int, JsonNode> f) => new(Enumerable.Range(0, 59).Select(i => (JsonNode?)f(i)).ToArray());
        connect["species"] = Per(i => new JsonObject { ["scale_factor"] = 1.0, ["variant_id"] = i });
        connect["ethical"] = Per(i => new JsonArray(1000 + i));
        connect["global"] = new JsonObject { ["hearing"] = Per(_ => 100), ["smell"] = Per(_ => 100), ["vision"] = Per(_ => 100) };
        connect["spawn_licenses"] = Per(_ => 1);
        connect["skills"] = new JsonObject { ["spotting"] = Per(_ => 1), ["tracking"] = Per(_ => 1) };
        var app = APP;
        var species = app["species"]!.AsArray();
        foreach (var row in species.Where(s => (long)s!["id"]! is 59 or 60).ToList()) species.Remove(row);
        species.Add(O("""{"id": 59, "name": "Wolverine", "define": "WOLVERINE"}"""));
        species.Add(O("""{"id": 60, "name": "Mandarin Duck", "define": "MANDARIN_DUCK"}"""));
        app["locations"] = new JsonArray(O("""{"id": 100, "pos": {"y": 150, "x": -6420, "z": 3310}, "type": "LODGE", "reserve": 1}"""),
                                         O("""{"id": 300, "pos": {"y": 150, "x": 7411, "z": -5368}, "type": "LODGE", "reserve": 4}"""),
                                         O("""{"id": 600, "pos": {"y": 150, "x": 7411, "z": -5368}, "type": "LODGE", "reserve": 7}"""));
        var reserves = facts.Reserves.ToDictionary(r => r, r => facts.ReserveConnect(r, connect["ethical"]!.AsArray())!);
        return new State(db, Py.DumpBytes(connect), BASE, ICON, app, LOCALE, TEXTURES, reserveConnects: reserves, offline: false, facts: facts);
    }

    /// <summary>The shipped facts as they were before the two animals.</summary>
    static Facts Without()
    {
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")))!.AsObject();
        root.Remove("addons");
        var animals = root["animals"]!.AsArray();
        while (animals.Count > 59) animals.RemoveAt(animals.Count - 1);
        static void Drop(JsonNode? list, Func<JsonNode?, bool> gone)
        {
            var a = list!.AsArray();
            for (var i = a.Count - 1; i >= 0; i--)
                if (gone(a[i])) a.RemoveAt(i);
        }
        static bool Added(JsonNode? n) => Py.L(n) is 59 or 60;
        foreach (var (_, ids) in root["families"]!.AsObject()) Drop(ids, Added);
        foreach (var table in new[] { "species_rules", "variants", "rare_coats" })
            foreach (var id in new[] { "59", "60" })
                root[table]!.AsObject().Remove(id);
        foreach (var reserve in root["reserves"]!.AsArray())
        {
            Drop(reserve!["species"], Added);
            Drop(reserve["populations"], p => Py.L(p!["index"]) is 308 or 611);
        }
        Drop(root["ranks"]!["rows"], r => Py.L(r!["id"]) is 120 or 121);
        static bool Name(JsonNode? n) => Py.Str(n) is "WOLVERINE" or "MANDARIN_DUCK";
        var lodge = root["trophy_lodge"]!["catalogue"]!;
        Drop(lodge["animal"], a => Name(a!["define"]));
        Drop(lodge["skull"], a => Name(a!["define"]));
        foreach (var slot in lodge["slot/animal"]!.AsArray())
            foreach (var key in new[] { "animals", "skulls" })
                if (slot![key] is { } names) Drop(names, Name);
        return Facts.Parse(root.ToJsonString());
    }

    static JsonObject Connect(State s, string start)
    {
        s.NoteLaunch(Hunter, Encoding.UTF8.GetBytes(start));
        return Reply(s.ConnectReply(Hunter, s.Store.CreateToken(Hunter, launch: start), "203.0.113.1")).AsObject();
    }

    static List<(string Kind, long Key, double Xp)> Skill(State s, long account = Hunter)
    {
        using var con = s.Store.Open(account);
        return [.. con.Rows("SELECT kind, key, xp FROM skills WHERE account_id = $a ORDER BY kind, key").Select(r => ((string)r[0], Convert.ToInt64(r[1]), Convert.ToDouble(r[2])))];
    }

    [Fact]
    public void TheShippedAddonsNameTheirPopulationRows()
    {
        Assert.Equal([("wolverine", 59, 15, "308"), ("mandarin_duck", 60, 16, "611")],
                     Facts.Default.Addons.Values.Select(a => (a.Id, a.Species, a.MinContentVersion, string.Join(",", a.Rows))));
    }

    [Theory]
    [InlineData("""{"format": 1, "animals": ["deer"], "addons": {"x": {"species": 1, "min_content_version": 1}}}""")]
    [InlineData("""{"format": 1, "animals": ["deer"], "addons": {"x": {"species": 0, "min_content_version": 1}}, "reserves": [{"id": 1, "populations": [{"index": 1, "animal": "moose"}]}]}""")]
    public void AnAddonOfAnUnknownSpeciesOrWithoutARowDoesNotLoad(string facts) => Assert.Throws<InvalidDataException>(() => Facts.Parse(facts));

    [Theory]
    [InlineData(59, "WOLVERINE", 21400, 12, "wolverine_tset2_dif.dds", 2, 47.1789, "", 84)]
    [InlineData(60, "MANDARIN_DUCK", 632, 128, "mandarin_duck_male_tset16_dif.dds", 16, 632, "G", 30)]
    public void AKillOfAnAddonAnimalIsScoredPaidNamedSkilledAndMounted(int species, string define, int grams, int ammo, string texture, int coat, double score, string type, int gm)
    {
        Scoring.Variants = new(Facts.Default.Variants);
        state = Build(Facts.Default, Db);
        state.CreateAccount(Hunter, "ranger");
        var before = Py.D(state.Wallet(Hunter)["gm"]);

        state.HeartbeatReply(Hunter, Events(
            O($$"""{"event": 7, "individual": 1, "species": {{species}}, "gender": 0, "weight_grams": {{grams}}, "texture": 0}"""),
            O("""{"event": 11, "individual": 1}"""),
            O("""{"event": 12, "individual": 1, "track_type": 1}"""),
            O($$"""{"event": 1, "individual": 1, "species": {{species + 1}}, "weapon_id": 5, "ammunition_id": {{ammo}}, "distance_cms": 5000, "organ1": 17, "organ2": 1, "animal_state": 3}"""),
            O($$"""{"event": 3, "individual": 1, "extended_species": {{species}}, "scale": 1.0, "trophy_integrity": 100000, "antlers_seed": 1, "base_texture": "{{texture}}", "fur_texture": "f"}""")));

        var page = Reply(state.HarvestReply(Hunter, 1)!);
        Assert.Equal(score, Py.D(page["score"]), 3);
        Assert.Equal((type, define, (long)coat), ((string?)page["score_type"] ?? "", (string?)page["species_define"], Py.L(page["texture_id"])));
        Assert.Equal(gm, Py.D(state.Wallet(Hunter)["gm"]) - before);
        var earned = Skill(state).Where(r => r.Key == species).ToDictionary(r => r.Kind, r => r.Xp);
        Assert.True(earned["spotting"] > Skills.FRESH_XP && earned["tracking"] > Skills.FRESH_XP);

        using (var con = state.Store.Open(Hunter))
            con.Exec("UPDATE wallet SET amount = 5000 WHERE account_id = $a AND currency = 'gm'");
        Assert.Equal((200, null), state.Taxidermize(Hunter, 1, State.TAXIDERMY, "gm"));
    }

    [Fact]
    public void AnOlderAccountGetsTheAddonSkillRowsAtStartAndNothingElseChanges()
    {
        state = Build(Without(), Db);
        state.CreateAccount(Hunter, "ranger");
        using (var con = state.Store.Open(Hunter))
            con.Exec("UPDATE skills SET xp = key + 3 WHERE account_id = $a");
        var old = Skill(state);

        state = Build(Facts.Default, Db);
        var now = Skill(state);
        Assert.Equal(old, now.Where(r => r.Kind == "weapon" || r.Key < 59));
        Assert.Equal([("spotting", 59L, Skills.FRESH_XP), ("spotting", 60L, Skills.FRESH_XP), ("tracking", 59L, Skills.FRESH_XP), ("tracking", 60L, Skills.FRESH_XP)],
                     now.Where(r => r.Kind != "weapon" && r.Key >= 59));
        Assert.Equal(now, Skill(state = Build(Facts.Default, Db)));  // a second start adds nothing
    }

    [Fact]
    public void ANewAccountHasASkillListWithoutAGap()
    {
        state = Build(Facts.Default, Db);
        state.CreateAccount(Hunter, "ranger");
        foreach (var kind in new[] { "spotting", "tracking" })
            Assert.Equal(Enumerable.Range(0, 61).Select(i => (long)i), Skill(state).Where(r => r.Kind == kind).Select(r => r.Key));
    }

    [Theory]
    [InlineData(Redfeather)]
    [InlineData(Rougarou)]
    public void WithNoAddonOnOfferAGameIsAnsweredAsWithoutTheAnimals(string start)
    {
        var old = Build(Without(), Db + ".old");
        old.CreateAccount(Hunter, "ranger");
        state = Build(Facts.Default, Db);
        state.CreateAccount(Hunter, "ranger");
        old.Clock = state.Clock = () => 1_900_000_000;

        Assert.Equal(Connect(old, start).ToJsonString(), Connect(state, start).ToJsonString());
        foreach (var key in new[] { "animal", "skull", "slot/animal" })
            Assert.Equal(Encoding.UTF8.GetString(old.LodgeCatalogueReply(key)!), Encoding.UTF8.GetString(state.LodgeCatalogueReply(key)!));
        Assert.Equal(Encoding.UTF8.GetString(old.RanksReply(Hunter)), Encoding.UTF8.GetString(state.RanksReply(Hunter)));
    }
}
