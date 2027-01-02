// The add-on animals' rules (settings `addons`, Addons.cs): the offer and the player's switches, what a launch reports of its game, the set a hunt's first connect decides and keeps, the guest's, the events that have none, and the lodge.
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

public class AddonTests : StateTestBase
{
    const long Host = 8, Mate = 9;
    const string Elsewhere = "start=100&loctype=LODGE&reserve=1&time=1080&loadout_id=0";
    const string Redfeather = "start=300&loctype=LODGE&reserve=4&time=1080&loadout_id=0";  // the wolverine's row 308
    const string Rougarou = "start=600&loctype=LODGE&reserve=7&time=1080&loadout_id=0";  // the mandarin duck's row 611
    const string Both = "wolverine,mandarin_duck";
    const double Now = 1_900_000_000;
    static readonly JsonObject WebCfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    int launches;

    public AddonTests()
    {
        state = New();
        state.CreateAccount(Host, "ranger");
        state.CreateAccount(Mate, "mate");
    }

    /// <summary>A server over the test's database with both add-ons on offer.</summary>
    State New()
    {
        var s = AddonSpeciesTests.Build(Facts.Default, Db);
        s.Clock = () => Now;
        s.OfferedAddons = ["wolverine", "mandarin_duck"];
        return s;
    }

    /// <summary>The session token of a new launch of the account whose launcher reported this content version and these add-ons; a null version: no report at all.</summary>
    string Session(long who, int? version, string addons = "", bool ok = false)
    {
        var session = state.Store.CreateToken(who, launch: $"launch{++launches}");
        if (version is { } v) Assert.Equal(State.SpeciesReport.Taken, state.SetSpeciesContent(who, session, ok, new(v, addons)));
        return session;
    }

    /// <summary>The connect of the hunt that is open.</summary>
    JsonNode Connect(string session, long who = Host) => Reply(state.ConnectReply(who, session, "203.0.113.1"));

    /// <summary>A new hunt's first connect.</summary>
    JsonNode Hunt(string session, string start, long who = Host)
    {
        state.NoteLaunch(who, Encoding.UTF8.GetBytes(start));
        return Connect(session, who);
    }

    /// <summary>The add-ons' population rows of a connect reply, by their indexes.</summary>
    static string Added(JsonNode reply) => string.Join(",", reply["populations"]!.AsArray().Select(p => (int)Py.L(p!["index"])).Where(i => i is 308 or 611).Order());

    /// <summary>The host, whose game was started with <paramref name="addons"/>, opens a game on Redfeather and connects to it; its network id.</summary>
    long Open(string addons, string start = Redfeather)
    {
        var session = Session(Host, 20, addons);
        state.HostGame(Host, session, Encoding.UTF8.GetBytes($"{start}&name=Camp&max_players=3"));
        Connect(session);
        state.HeartbeatReply(Host, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        return (long)Reply(state.NetworkListReply())[0]!["id"]!;
    }

    /// <summary>The mate joins: its launcher declares this content version (null: none) and, as after a real start, the join's session gets its launch.</summary>
    (string? Error, string? Session) Join(long network, int? version, string start = Redfeather)
    {
        var join = state.JoinGame(Mate, Encoding.UTF8.GetBytes($"{start}&network_id={network}" + (version is { } v ? $"&content_version={v}" : "")));
        if (join.Session is { } session) state.Store.SetLaunch(session, $"launch{++launches}");
        return join;
    }

    [Theory]
    [InlineData("", "", "")]
    [InlineData("wolverine", "308", "")]
    [InlineData("mandarin_duck", "", "611")]
    [InlineData(Both, "308", "611")]
    public void AHuntHasTheRowsOfTheAddonsItsGameWasStartedWith(string addons, string redfeather, string rougarou)
    {
        var session = Session(Host, 20, addons);
        Assert.Equal(redfeather, Added(Hunt(session, Redfeather)));
        Assert.Equal(rougarou, Added(Hunt(session, Rougarou)));
        var plain = Hunt(Session(Host, null), Elsewhere)["populations"]!.ToJsonString();
        Assert.Equal(plain, Hunt(session, Elsewhere)["populations"]!.ToJsonString());  // no other reserve changes
    }

    [Theory]
    [InlineData(Redfeather, 60, 59)]
    [InlineData(Rougarou, 61, 60)]  // no wolverine there: its place is filled, as not available
    [InlineData(Elsewhere, 59, 0)]
    public void AHuntsListsReachItsAddonAndNoFurther(string start, int places, int added)
    {
        var reply = Hunt(Session(Host, 20, Both), start);
        var lists = new[] { reply["ethical"], reply["spawn_licenses"], reply["global"]!["hearing"], reply["global"]!["smell"], reply["global"]!["vision"], reply["skills"]!["spotting"], reply["skills"]!["tracking"] };
        Assert.All(lists, list => Assert.Equal(places, list!.AsArray().Count));
        var rows = reply["species"]!.AsArray().Select(r => Py.L(r!["variant_id"])).ToList();
        var ammo = reply["species_ammo"]!.AsArray().Select(r => (string)r!["species_id"]!).ToList();
        foreach (var species in new[] { 59, 60 })
        {
            Assert.Equal(species == added, rows.Contains(species));
            Assert.Equal(species == added, ammo.Contains(species.ToString()));
            if (species >= places) continue;
            Eq(species == added ? $"[{string.Join(",", Facts.Default.SpeciesAmmo[species])}]" : "[]", reply["ethical"]![species]);
            Assert.Equal(species == added ? 1 : 2, Py.L(reply["spawn_licenses"]![species]));
            Assert.Equal(100, Py.L(reply["global"]!["hearing"]![species]));
        }
    }

    [Fact]
    public void AHuntPickedUpByAGameStartedWithoutAnAddonIsNotSentIt()
    {
        var session = Session(Host, 20, Both);
        Assert.Equal("611", Added(Hunt(session, Rougarou)));
        Assert.Equal("", Added(Connect(Session(Host, 19, "wolverine"))));  // the duck switched off, the game started again
        Assert.Equal("611", Added(Connect(session)));  // the hunt's set stays
    }

    [Fact]
    public void AnEventThatStartsDuringAHuntLeavesItsAddons()
    {
        var session = Session(Host, 20, Both, ok: true);
        Assert.Equal("308", Added(Hunt(session, Redfeather)));
        var at = DateTimeOffset.FromUnixTimeSeconds((long)Now);
        state.SetSeasonal(new SeasonalEvent("halloween_brr", "HALLOWEEN_BRR", [3, 6], at.AddDays(-1), at.AddDays(1)));
        var reply = Connect(session);
        Assert.Null(reply["ingame_event"]);
        Assert.Equal("308", Added(reply));
    }

    [Fact]
    public void AReportAfterTheFirstConnectChangesNothingOfTheHunt()
    {
        var session = Session(Host, null);
        Assert.Equal("", Added(Hunt(session, Redfeather)));
        Assert.Equal(State.SpeciesReport.Taken, state.SetSpeciesContent(Host, session, false, new(20, Both)));
        Assert.Equal("", Added(Connect(session)));
    }

    [Fact]
    public void ASpawnerEntryOfAnAddonAnimalIsPlacedOnlyForAHuntWithIt()
    {
        state.Spawns.Add(new Spawner.Request(4, "wolverine", 1, 0, null, null, null, null, null, null, null));
        var with = Hunt(Session(Host, 20, Both), Redfeather);
        Assert.Single(state.Spawns.AppliedOf(Host));
        var without = Hunt(Session(Host, 20, ""), Redfeather);
        Assert.Empty(state.Spawns.AppliedOf(Host));
        Assert.DoesNotContain(without["populations"]!.AsArray(), p => (string?)p!["animal"] == "wolverine");
        Assert.Contains(with["populations"]!.AsArray(), p => (string?)p!["animal"] == "wolverine");
    }

    [Fact]
    public void AHostedGameKeepsItsAddonsThroughARestart()
    {
        var file = Path.Combine(tmp, "games.json");
        state.KeepGames(file);
        var game = Open(Both);
        state = New();
        state.KeepGames(file);
        Assert.Equal("""["wolverine"]""", Reply(state.NetworkListReply(Mate, website: true))[0]!["addons"]!.ToJsonString());
        Assert.Equal("content_missing", Join(game, 18).Error);
        Assert.Null(Join(game, 19).Error);
    }

    [Fact]
    public void TheCatalogueHasAnAddonsAmmunitionWhileItIsOnOffer()
    {
        JsonNode? Ammo(int species) => Reply(state.ClientApplicationReply())["species"]!.AsArray().Single(s => Py.L(s!["id"]) == species)!["ethicalAmmo"];
        foreach (var species in new[] { 59, 60 })
            Eq($"[{string.Join(",", Facts.Default.SpeciesAmmo[species])}]", Ammo(species));
        state.OfferedAddons = [];
        Assert.Null(Ammo(59));
    }

    [Theory]
    [InlineData(null, "", "")]
    [InlineData(17, "", "")]
    [InlineData(18, "", "")]
    [InlineData(19, "308", "")]
    [InlineData(20, "308", "611")]
    public void AGameGetsOnlyTheAddonsItsContentCanLoad(int? version, string redfeather, string rougarou)
    {
        var session = Session(Host, version, Both);
        Assert.Equal(redfeather, Added(Hunt(session, Redfeather)));
        Assert.Equal(rougarou, Added(Hunt(session, Rougarou)));
    }

    [Fact]
    public void WithNothingOfferedNoGameHasAnAddon()
    {
        state.OfferedAddons = [];
        var reply = Hunt(Session(Host, 20, Both), Redfeather);
        Assert.Equal("", Added(reply));
        Assert.Equal(59, reply["skills"]!["spotting"]!.AsArray().Count);  // the sample's species
        Assert.Equal("""{"addons":[]}""", state.AddonStatus(Host).ToJsonString());
        var game = Open(Both);
        Assert.Null(Reply(state.NetworkListReply(Mate, website: true))[0]!["addons"]);
        Assert.Null(Join(game, null).Error);
    }

    [Fact]
    public void TheSettingTakesTheFactsAddonsInTheirOrder()
    {
        static string Read(string? json) => Settings.ParseAddons(json is null ? null : JsonNode.Parse(json)).ToJsonString();
        Assert.Equal("[]", Read(null));
        Assert.Equal("[]", Read("[]"));
        Assert.Equal("""["wolverine","mandarin_duck"]""", Read("""["mandarin_duck", "wolverine", "wolverine"]"""));
        foreach (var bad in new[] { """["badger"]""", """[59]""", "\"wolverine\"", "{}" })
            Assert.StartsWith("addons:", Assert.Throws<InvalidDataException>(() => Read(bad)).Message);
    }

    [Theory]
    [InlineData("", "", true, 0, "")]
    [InlineData("15", "wolverine", true, 15, "wolverine")]
    [InlineData("16", "mandarin_duck,badger,wolverine", true, 16, Both)]  // an id the server does not know is left out
    [InlineData("0", "", false, 0, "")]
    [InlineData("-1", "", false, 0, "")]
    [InlineData("15.5", "", false, 0, "")]
    [InlineData("15", "Wolverine", false, 0, "")]
    [InlineData("15", "wolverine,", false, 0, "")]
    public void AReportsContentVersionAndAddonsAreRead(string version, string addons, bool taken, int number, string ids)
    {
        Assert.Equal(taken, state.TryLaunchContent(version, addons, out var content));
        if (taken) Assert.Equal((number, ids), (content.Version, content.Addons));
    }

    [Theory]
    [InlineData(null, "content_missing")]
    [InlineData(17, "content_missing")]
    [InlineData(18, "content_missing")]
    [InlineData(19, null)]
    public void AGuestNeedsTheContentOfTheHostsAddons(int? version, string? refused)
    {
        var game = Open(Both);  // on Redfeather Falls the duck is not asked for
        Session(Mate, version);  // the guest's newest launch, for the list
        var row = Reply(state.NetworkListReply(Mate, website: true))[0]!;
        Assert.Equal("""["wolverine"]""", row["addons"]!.ToJsonString());
        Assert.True((bool)row["joinable"]!);  // the list never says content_missing: the content is synced when the join starts
        var join = Join(game, version);
        Assert.Equal(refused, join.Error);
        if (join.Session is not { } session) return;
        Assert.Equal(State.SpeciesReport.Taken, state.SetSpeciesContent(Mate, session, false, new(version!.Value, "")));  // started with no add-on of its own
        Assert.False(state.RefuseUnreportedJoin(Mate, session));
        Assert.Equal("308", Added(Connect(session, Mate)));  // the host's set
    }

    [Fact]
    public void AGuestWhoseLaunchReportsOlderContentThanItDeclaredIsRefusedAtTheConnect()
    {
        var session = Join(Open("wolverine"), 19).Session!;
        state.SetSpeciesContent(Mate, session, false, new(18, ""));
        Assert.True(state.RefuseUnreportedJoin(Mate, session));
        Assert.Null(state.Store.ResolveToken(session));
    }

    [Theory]
    [InlineData(Elsewhere, null, true)]
    [InlineData(Elsewhere, 17, true)]
    [InlineData(Rougarou, 19, false)]
    [InlineData(Rougarou, 20, true)]
    public void AGuestIsAskedOnlyForTheContentOfTheReservesAnimals(string start, int? version, bool let)
    {
        var game = Open(Both, start);
        Assert.Equal(let ? null : "content_missing", Join(game, version, start).Error);
    }

    [Fact]
    public void AGameWithoutAnAddonRefusesNobodyForItsContent()
    {
        var game = Open("");
        Assert.Null(Reply(state.NetworkListReply(Mate, website: true))[0]!["addons"]);
        Assert.Null(Join(game, null).Error);
    }

    [Fact]
    public void AHuntKeepsItsAddonsThroughChangesReconnectsAndARestart()
    {
        var session = Session(Host, 20, Both);
        Assert.Equal("308", Added(Hunt(session, Redfeather)));
        state.OfferedAddons = [];
        state.Store.SetAddonOn(Host, "wolverine", false);
        Assert.Equal(State.SpeciesReport.Exists, state.SetSpeciesContent(Host, session, false, new(20, "")));  // the launch's first report stands
        Assert.Equal("308", Added(Connect(session)));
        Assert.Equal("", Added(Connect(Session(Host, 18, Both))));  // a game that cannot load it is not sent it
        state = New();  // the server started again
        state.OfferedAddons = [];
        Assert.Equal("308", Added(Connect(session)));
        Assert.Equal("", Added(Hunt(session, Redfeather)));  // the next hunt
    }

    [Theory]
    [InlineData("halloween_brr")]
    [InlineData("whiterime_coming")]
    public void AHuntUnderAnEventWhoseGameCannotShowThemHasNoAddon(string name)
    {
        var at = DateTimeOffset.FromUnixTimeSeconds((long)Now);
        state.SetSeasonal(new SeasonalEvent(name, name.ToUpperInvariant(), [3, 6], at.AddDays(-1), at.AddDays(1)));
        var reply = Hunt(Session(Host, 20, Both, ok: true), Redfeather);
        Assert.NotNull(reply["ingame_event"]);
        Assert.Equal("", Added(reply));
        Assert.Equal(59, reply["skills"]!["spotting"]!.AsArray().Count);
    }

    /// <summary>settings.json `closed_value_file` (ClosedValueTests): with no value a joiner's declared version does not count, so the host's add-ons refuse him, though its game has no event content.</summary>
    [Fact]
    public async Task AJoinWithoutAValueForTheClosedPartIsRefusedByTheHostsAddons()
    {
        var game = Open("wolverine");
        await using var server = await Loopback.StartAsync(new Replay.Game(WebCfg, state, tmp), tmp);
        Task<Reply> PageJoin() => server.SendAsync("POST", "web.test", "/auth/launch",
            [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(Mate, TimeSpan.FromHours(1))}")],
            Encoding.ASCII.GetBytes($"mp=join&network_id={game}&lodge=300&loadout=0&content_version=20&closed_value=1"));

        state.ClosedValue.Source = Path.Combine(tmp, "absent");
        var refused = await PageJoin();
        Assert.Equal((400, "content_missing"), (refused.Status, (string)JsonNode.Parse(refused.Body)!["error"]!));

        state.ClosedValue.Source = null;  // the same form is let in without the setting
        Assert.Equal(200, (await PageJoin()).Status);
    }

    [Fact]
    public async Task ThePlayerReadsAndSwitchesTheAddonsOnTheWebsite()
    {
        await using var server = await Loopback.StartAsync(new Replay.Game(WebCfg, state, tmp), tmp);
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(Host, TimeSpan.FromHours(1))}");
        var form = ("Content-Type", "application/x-www-form-urlencoded");
        var own = ("X-Requested-With", "XMLHttpRequest");
        Task<Reply> Post(string body, params (string, string)[] headers) => server.SendAsync("POST", "web.test", "/account/addons", [form, .. headers], Encoding.ASCII.GetBytes(body));
        async Task<JsonNode?> Read() => JsonNode.Parse((await server.SendAsync("GET", "web.test", "/account/addons", [cookie])).Body);

        Assert.Equal(401, (await server.SendAsync("GET", "web.test", "/account/addons", [])).Status);
        Eq("""{"addons": [{"id": "wolverine", "on": true}, {"id": "mandarin_duck", "on": true}]}""", await Read());
        Assert.Equal(401, (await Post("id=wolverine&on=0", own)).Status);
        Assert.Equal(400, (await Post("id=wolverine&on=0", cookie)).Status);  // not from our page
        foreach (var bad in new[] { "id=badger&on=0", "id=wolverine&on=maybe", "id=wolverine", "on=0" })
            Assert.Equal(400, (await Post(bad, cookie, own)).Status);
        var off = await Post("id=wolverine&on=0", cookie, own);
        Assert.Equal(200, off.Status);
        Eq("""{"addons": [{"id": "wolverine", "on": false}, {"id": "mandarin_duck", "on": true}]}""", JsonNode.Parse(off.Body));
        state.OfferedAddons = ["mandarin_duck"];
        Assert.Equal(400, (await Post("id=wolverine&on=1", cookie, own)).Status);  // not on offer
        Eq("""{"addons": [{"id": "mandarin_duck", "on": true}]}""", await Read());
        state.OfferedAddons = ["wolverine"];
        Eq("""{"addons": [{"id": "wolverine", "on": false}]}""", await Read());  // the switch was kept while it was not on offer
    }

    /// <summary>The slots of the first lodge of a lodges reply, as `slot:trophy`.</summary>
    static string Slots(byte[] lodges) => string.Join(" ", Reply(lodges)[0]!["animal_slots"]!.AsArray().Where(s => s!["trophy_id"] is not null)
        .Select(s => $"{Py.L(s!["slot_id"])}:{Py.L(s["trophy_id"])}").Order());

    /// <summary>The host's lodge 7 with a wolverine mounted in slot 1 and a mandarin duck in slot 2.</summary>
    void MountBoth()
    {
        using var con = state.Store.Open(Host);
        PlayerRows.AddLodge(con, "/game/user/lodges", "7", O("""
            {"id": 7, "name": "seven", "weapon_slots": [], "animal_slots": [
                {"slot_id": 1, "trophy_id": 1, "pose_id": 1, "trophy_details": {"id": 1, "species": 59}},
                {"slot_id": 2, "trophy_id": 2, "pose_id": 1, "trophy_details": {"id": 2, "species": 60}}]}
            """));
    }

    [Fact]
    public void AGameWithoutTheContentIsNotSentTheWolverinesMount()
    {
        MountBoth();
        Assert.Equal("2:2", Slots(state.LodgesReply(Host)));  // the owner too
        Assert.Equal("2:2", Slots(state.LodgesReply(Host, shared: true, contentVersion: 18)));
        Assert.Equal("1:1 2:2", Slots(state.LodgesReply(Host, contentVersion: 19)));  // the stored slot stays
    }

    [Fact]
    public void TheGamesTrophyListHasNoWolverineForAGameWithoutTheContent()
    {
        MountBoth();
        Assert.Equal(200, state.SaveLodge(Host, 7, "{\"animal_slots\": [{\"slot_id\": 1, \"trophy_id\": 1, \"pose_id\": 1}, {\"slot_id\": 2, \"trophy_id\": 2, \"pose_id\": 1}]}"u8.ToArray(), 19));
        string Listed(int version) => string.Join(",", Reply(state.TrophiesReply(Host, contentVersion: version)).AsArray().Select(r => Py.L(r!["species"])).Order());
        Assert.Equal("60", Listed(18));
        Assert.Equal("59,60", Listed(19));
    }

    [Theory]
    [InlineData("""{"slot_id": 2, "trophy_id": 2, "pose_id": 1}""", "1:1 2:2")]  // the editor saves what it was sent
    [InlineData("""{"slot_id": 1, "trophy_id": 2, "pose_id": 1}""", "1:2")]  // another trophy takes the slot
    [InlineData("""{"slot_id": 3, "trophy_id": 1, "pose_id": 1}""", "3:1")]  // the mount is placed elsewhere
    public void ASaveOfAGameThatWasNotSentAMountKeepsIt(string sent, string stored)
    {
        MountBoth();
        Assert.Equal(200, state.SaveLodge(Host, 7, Encoding.UTF8.GetBytes($$"""{"animal_slots": [{{sent}}]}"""), 18));
        Assert.Equal(stored, Slots(state.LodgesReply(Host, contentVersion: 19)));
    }

    [Theory]
    [InlineData("5")]
    [InlineData("\"x\"")]
    [InlineData("[]")]
    public void ASaveKeepsAMountWhoseStoredDetailsAreNoObject(string details)
    {
        using (var con = state.Store.Open(Host))
        {
            PlayerRows.AddLodge(con, "/game/user/lodges", "7", O($$"""
                {"id": 7, "name": "seven", "weapon_slots": [], "animal_slots": [{"slot_id": 1, "trophy_id": 1, "pose_id": 1, "trophy_details": {{details}}}]}
                """));
            PlayerRows.AddTrophy(con, "/game/user/trophies", "1", O("""{"id": 1, "species": 59}"""));
        }
        Assert.Equal(200, state.SaveLodge(Host, 7, """{"animal_slots": [{"slot_id": 2}]}"""u8.ToArray(), 18));
        Assert.Equal("1:1", Slots(state.LodgesReply(Host, contentVersion: 19)));
    }

    [Fact]
    public void ASaveWithNoRoomForTheKeptMountIsRefusedAndChangesNothing()
    {
        MountBoth();
        var full = string.Join(',', Enumerable.Range(3, 200).Select(i => $$"""{"slot_id": {{i}}}"""));
        Assert.Equal(400, state.SaveLodge(Host, 7, Encoding.UTF8.GetBytes($$"""{"animal_slots": [{{full}}]}"""), 18));
        Assert.Equal("1:1 2:2", Slots(state.LodgesReply(Host, contentVersion: 19)));
    }

    [Fact]
    public void TheGamesOwnSaveKeepsAMountItWasNotSent()
    {
        MountBoth();
        Assert.Equal(200, state.SaveLodgeOfGame(Host, 7, """{"animal_slots": [{"slot_id": 1, "pose_id": 0}, {"slot_id": 2, "trophy_id": 2, "pose_id": 1}]}"""u8.ToArray(), 18));
        Assert.Equal("1:1 2:2", Slots(state.LodgesReply(Host, contentVersion: 19)));
    }

    [Fact]
    public void AnOlderDatabaseGetsTheStorageAndItsHuntsHaveNoAddon()
    {
        Assert.Equal("308", Added(Hunt(Session(Host, 20, Both), Redfeather)));
        using (var con = state.Store.Open())
        {
            con.Exec("DROP TABLE addon_reports");
            con.Exec("ALTER TABLE accounts DROP COLUMN addons_off");
            con.Exec("ALTER TABLE expeditions DROP COLUMN addons");
        }
        state = New();
        Assert.Equal("", Added(Connect(Session(Host, 20, Both))));  // the open hunt has no record of them: it stays without
        Assert.Empty(state.Store.AddonsOff(Host));
        state.Store.SetAddonOn(Host, "mandarin_duck", false);
        Assert.Equal(["mandarin_duck"], state.Store.AddonsOff(Host));
        Assert.Equal("308", Added(Hunt(Session(Host, 19, "wolverine"), Redfeather)));
    }

    [Fact]
    public void ADeletedAccountLeavesNoReport()
    {
        Session(Host, 20, Both);
        state.Store.SetAddonOn(Host, "wolverine", false);
        state.Store.DeleteAccount(Host);
        using var con = state.Store.Open();
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM addon_reports"));
        Assert.Empty(state.Store.AddonsOff(Host));
    }
}
