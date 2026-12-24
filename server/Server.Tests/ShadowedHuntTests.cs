using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>What a stored decision leaves out in `enforce` (docs/server.md#anti-cheat-service): for others only, and back when it is lifted.</summary>
public partial class MpHarvestTests
{
    // a harvest's time is the real clock's, not the test's: the window holds both
    void Cup() => state.LoadCompetitions(JsonNode.Parse(
        """[{"id": 1000001, "name": "Cup", "from": "2000-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "rule": {"species": 1, "metric": "score"}, "prizes": []}]"""));

    /// <summary>Every read that lists harvests, scores or statistics of others, as <paramref name="reader"/> gets it (null: signed out).</summary>
    string Seen(long? reader)
    {
        var season = state.Store.Seasons().Last().No;
        var caller = reader ?? -1;
        return string.Join("\n",
            string.Join("\n", BoardCheck.Lines(state.Boards.All(reader))),
            string.Join(",", state.Store.Board(state.LocalAccount, 0, State.BoardTop, reader)),
            string.Join(",", state.Boards.HallOfFame(season, reader).Select(h => $"{h.Species} {h.Score?.Account} {h.Range?.Account}")),
            state.Store.Rank(HOST, state.LocalAccount, reader),
            state.PublicUser(HOST, reader: reader).ToJsonString(),
            state.StatisticsPage(HOST, true, reader == HOST).ToJsonString(),
            state.PublicRanks(HOST, reader == HOST).ToJsonString(),
            state.PublicBest(HOST, 0, reader == HOST).ToJsonString(),
            Encoding.UTF8.GetString(state.BoardsAllReply(false, "https://web.test", caller)),
            Encoding.UTF8.GetString(state.BoardsAllReply(true, "https://web.test", caller)),
            state.CompetitionsList(caller).ToJsonString(),
            reader is { } searcher ? state.WebFriendSearch(searcher, "host", "https://web.test").ToJsonString() : "",
            Encoding.UTF8.GetString(state.HallOfFameReply(season, "https://web.test", caller)),
            Encoding.UTF8.GetString(state.BoardDetailsReply(false, 1, "https://web.test", caller) ?? []),
            Encoding.UTF8.GetString(state.CurrentPersonalReply(caller, long.Parse(Py.Str(state.Store.AccountJson(HOST)["user_id"])))),
            Encoding.UTF8.GetString(state.UserProfileReply(HOST, reader == HOST)),
            Encoding.UTF8.GetString(state.RanksReply(HOST, reader == HOST)));
    }

    /// <summary>What a decision never changes, of the host: his hunts, hunt pages and score sheets, missions, referrals, wallet, achievements and own account.</summary>
    string Unchanged()
    {
        long kill;
        using (var con = state.Store.Open(HOST))
            kill = (long)con.Scalar("SELECT MAX(kill_id) FROM harvests WHERE account_id = $a")!;
        return Py.Dumps(Reply(state.ExpeditionReply(HOST, "{}"u8.ToArray()))) + state.PublicHunts(HOST, 1).ToJsonString() + state.PublicSheet(HOST, kill)!.ToJsonString()
               + Encoding.UTF8.GetString(state.MissionsReply(HOST) ?? []) + state.ReferralStatus(HOST, "https://web.test").ToJsonString() + state.Wallet(HOST).ToJsonString()
               + Py.Dumps(state.Store.AccountJson(HOST)) + Encoding.UTF8.GetString(state.AchievementReply(HOST, Encoding.UTF8.GetBytes($"user_id={Py.Str(state.Store.AccountJson(HOST)["user_id"])}")) ?? []);
    }

    [Fact]
    public async Task AShadowedHuntIsLeftOutForOthersAndKeptForItsOwnerUntilItIsShown()
    {
        Steams();
        var seam = Service("enforce");
        Cup();
        Game(GUEST);
        Beat(HOST, Shot(470));
        Beat(HOST, Skinned(470, seed: 9));
        var (owner, other, nobody) = (Seen(HOST), Seen(GUEST), Seen(null));
        var unchanged = Unchanged();
        var (host, hunt) = (Refs.Player(HostSteam), HuntOf(HOST));

        await seam.Deliver(service, Decided.Shadow(host, hunt, 1, Next()));
        Assert.Equal(owner, Seen(HOST));
        Assert.Equal(unchanged, Unchanged());
        Assert.NotEqual(other, Seen(GUEST));
        Assert.NotEqual(nobody, Seen(null));
        var real = (long)state.PublicUser(HOST, reader: HOST)["hunterscore"]!;
        Assert.True((long)state.PublicUser(HOST, reader: GUEST)["hunterscore"]! < real);
        Assert.Equal(real, (long)state.PublicUser(HOST, reader: HOST)["hunterscore"]!);
        Assert.DoesNotContain(BoardCheck.Lines(state.Boards.All()), l => l.Contains(" host "));
        Assert.Contains(BoardCheck.Lines(state.Boards.All(HOST)), l => l.Contains(" host "));
        Assert.DoesNotContain("\"rank\":1", state.CompetitionsList(GUEST).ToJsonString());
        foreach (var viewer in (long?[])[null, HOST])
            Assert.Equal(BoardCheck.Lines(BoardCheck.Scan(state.Store, state.LocalAccount, viewer)), BoardCheck.Lines(state.Boards.All(viewer)));
        using (var copy = state.Store.Open())
            Assert.Equal(1L, copy.Scalar("SELECT COUNT(*) FROM competition_entries_own"));

        await seam.Deliver(service, Decided.Shadow(host, hunt, 0, Next()));
        Assert.Equal((owner, other, nobody), (Seen(HOST), Seen(GUEST), Seen(null)));
    }

    [Fact]
    public async Task ABroughtHarvestLeftOutStaysOnlyWithItsShooter()
    {
        Steams();
        var seam = Service("enforce");
        Game(GUEST);
        Bring(460);
        var before = (Seen(GUEST), Seen(HOST));

        await seam.Deliver(service, Decided.Brought(Refs.Player(HostSteam), null, 1, Next() + 2000));
        Assert.DoesNotContain(BoardCheck.Lines(state.Boards.All(HOST)), l => l.Contains(" guest "));
        Assert.Contains(BoardCheck.Lines(state.Boards.All(GUEST)), l => l.Contains(" guest "));
        Assert.Equal(before.Item1, Seen(GUEST));

        await seam.Deliver(service, Decided.Brought(Refs.Player(HostSteam), null, 0, Next() + 4000));
        Assert.Equal(before, (Seen(GUEST), Seen(HOST)));
    }

    [Theory]
    [InlineData("observe", false)]
    [InlineData("enforce", true)]
    public async Task ASoloOnlyPlayerNeitherJoinsNorIsJoinedUntilTheLimitEnds(string mode, bool limited)
    {
        Steams();
        var seam = Service(mode);
        Game();
        var id = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        var join = Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={id}&loadout_id=0");
        foreach (var steam in (string[])[GuestSteam, HostSteam])
        {
            var player = Refs.Player(steam);
            await seam.Deliver(service, Decided.Solo(player, (long)now + 120, Next()));
            var listed = Reply(state.NetworkListReply(GUEST))[0]!;
            Assert.Equal((!limited, limited ? "punch" : null), ((bool)listed["joinable"]!, (string?)listed["why"]));
            Assert.Equal(limited ? "host_not_ready" : null, state.JoinGame(GUEST, join).Error);
            await seam.Deliver(service, Decided.Solo(player, 0, Next()));
            Assert.Null(state.JoinGame(GUEST, join).Error);
        }
        await seam.Deliver(service, Decided.Solo(Refs.Player(GuestSteam), (long)now + 60, Next()));
        now += 61;
        Assert.Null(state.JoinGame(GUEST, join).Error);
    }

    [Fact]
    public async Task AStartPutsARowAnOlderServerLeftAtAnotherAccountIdBack()
    {
        Steams();
        Service("enforce");
        Game(GUEST);
        Bring(460);
        using (var con = state.Store.Open(THIRD))
        {
            // a row left under an id that now is another account's, and one of a hunt id used again: neither names a harvest there
            con.Exec("INSERT INTO brought_harvests (account_id, kill_id, ts, expedition, harvested) VALUES ($a, 900, 1, 1, 'x')");
        }
        string[] Kept()
        {
            using var con = state.Store.Open(GUEST);
            return [.. con.Rows("SELECT kill_id, expedition FROM brought_harvests WHERE account_id = $a").Select(r => $"{r[0]} {r[1]}")];
        }
        var kept = Kept();
        using (var con = state.Store.Open(GUEST))
            con.Exec("UPDATE brought_harvests SET account_id = 999 WHERE account_id = $a");
        using (var con = state.Store.Open())
            Decisions.Repair(con);
        Assert.Equal(kept, Kept());
        using (var con = state.Store.Open(THIRD))
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM brought_harvests WHERE account_id = $a"));
    }

    [Fact]
    public void APlayerWhoSignedUpAgainAndWasDeletedByAnOlderServerIsCountedAsDeletedAgain()
    {
        Steams();
        Service("enforce");
        Game(GUEST);
        Bring(460);
        var host = Refs.Player(HostSteam);
        using (var con = state.Store.Open())
        {
            con.Exec("INSERT INTO decision_deletions (player, deleted_at) VALUES (?, ?)", host, (long)now - 1000);  // the first delete
            con.Exec("UPDATE accounts SET steam_id64 = NULL WHERE id = ?", HOST);  // the second account's delete left no time
        }
        Decisions.Purge(state.Store, (long)now + 5);
        using var after = state.Store.Open();
        Assert.Equal((long)now + 5, after.Scalar("SELECT MAX(deleted_at) FROM decision_deletions WHERE player = ?", host));
    }

    void Restarted(string mode)
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Clock = () => now };
        Cup();
        Decided.Seam(state, service, tmp, mode);
    }

    public static TheoryData<string, string> TransitionsOfTheHuntTables()
    {
        var data = new TheoryData<string, string>();
        foreach (var table in (string[])["bests", "competition_entries", "shown_hunterscore"])
            foreach (var name in TransitionWalk.Names)
                data.Add(table, name);
        return data;
    }

    [Theory]
    [MemberData(nameof(TransitionsOfTheHuntTables))]
    public void APrecomputedTableIsFilledAgainAtEveryChangeOfWhatIsLeftOut(string table, string transition)
    {
        Steams();
        Restarted("off");
        Game(GUEST);
        Beat(HOST, Shot(470));
        Beat(HOST, Skinned(470, seed: 9));
        var (player, hunt) = (Refs.Player(HostSteam), HuntOf(HOST));
        var real = (long)state.PublicUser(HOST, reader: HOST)["hunterscore"]!;
        Assert.True(real > 0);

        bool Listed(long? viewer) => table == "bests"
            ? BoardCheck.Lines(state.Boards.All(viewer)).Any(l => l.Contains(" host "))
            : state.CompetitionDetails(1000001, viewer ?? -1, 1, "")!["rows"]!.AsArray().Any(r => (string)r!["handle"]! == "host");

        TransitionWalk.Run(transition, Restarted, v => Assert.True(Decisions.Shadow(state.Store, Refs, HostSteam, player, hunt, v, Next())),
            () =>
            {
                TransitionWalk.PreviousRelease(state);
                if (table != "shown_hunterscore") Assert.True(Listed(GUEST));  // that release reads the table and leaves nothing out
            }, hidden =>
            {
                if (table == "shown_hunterscore")
                {
                    var seen = (long)state.PublicUser(HOST, reader: GUEST)["hunterscore"]!;
                    if (hidden) Assert.True(seen < real);
                    else Assert.Equal(real, seen);
                    Assert.Equal(real, (long)state.PublicUser(HOST, reader: HOST)["hunterscore"]!);
                    return;
                }
                Assert.Equal(!hidden, Listed(GUEST));
                Assert.True(Listed(HOST));
            });
    }

    [Fact]
    public void AShadowedPlayerIsToldOfEveryCompetitionAsAnyoneElse()
    {
        Steams();
        Service("enforce");
        state.LoadCompetitions(JsonNode.Parse("""
            [{"id": 1000001, "name": "Cup", "from": "2000-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "rule": {"species": 1, "metric": "score"}, "prizes": []},
             {"id": 1000002, "name": "Dup", "from": "2000-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "rule": {"species": 1, "metric": "score"}, "prizes": []}]
            """));
        Game(GUEST);
        Beat(HOST, Shot(470));
        Assert.True(Decisions.Shadow(state.Store, Refs, HostSteam, Refs.Player(HostSteam), HuntOf(HOST), 1, Next()));
        var updates = Beat(HOST, Skinned(470, seed: 9)).Concat(Beat(HOST, []));
        var toasts = updates.Where(u => Py.Eq(u!["update"], 3)).Select(u => (string)u!["text"]!).Where(t => t.Contains("Cup") || t.Contains("Dup")).Order().ToList();
        Assert.Equal(2, toasts.Count);
        Assert.Equal(toasts[0].Replace("Cup", "Dup"), toasts[1]);
        Assert.Contains("place 1", toasts[0]);
    }

    string[] Brought(long account)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT kill_id, expedition FROM brought_harvests WHERE account_id = $a").Select(r => $"{r[0]} {r[1]}")];
    }

    [Fact]
    public void AStartKeepsAMovedRowWhereTheIdItGoesBackToHoldsAnOrphanOfTheSameKill()
    {
        Steams();
        Service("enforce");
        Game(GUEST);
        Bring(460);
        var kept = Brought(GUEST);
        var kill = long.Parse(kept[0].Split(' ')[0]);
        using (var con = state.Store.Open(GUEST))
        {
            con.Exec("UPDATE brought_harvests SET account_id = 999 WHERE account_id = $a");
            con.Exec("INSERT INTO brought_harvests (account_id, kill_id, ts, expedition, harvested) VALUES ($a, ?, 1, 424242, 'x')", kill);
        }
        using (var con = state.Store.Open())
            Decisions.Repair(con);
        Assert.Equal(kept, Brought(GUEST));
    }

    [Fact]
    public void AStartMovesNoRowToAnotherPlayerWhoseHuntTookTheSameId()
    {
        Steams();
        Service("enforce");
        Game(GUEST);
        Bring(460);
        var row = Brought(GUEST)[0].Split(' ');
        using (var con = state.Store.Open(GUEST))
        {
            // the shooter's hunt is deleted and its id used again, by a harvest under the same kill id
            con.Exec("UPDATE expeditions SET account_id = ? WHERE account_id = $a AND id = ?", THIRD, long.Parse(row[1]));
            con.Exec("UPDATE harvests SET account_id = ?, body = json_set(body, '$.timestamp', '2001-01-01T00:00:00Z') WHERE account_id = $a AND kill_id = ?", THIRD, long.Parse(row[0]));
        }
        using (var con = state.Store.Open())
            Decisions.Repair(con);
        Assert.Empty(Brought(THIRD));
    }

    [Fact]
    public void AStartThatMovesARowBackPutsTheHarvestOfTheIdItLeftBackOnTheBoards()
    {
        Steams();
        Service("enforce");
        Game(GUEST);
        Beat(THIRD, Shot(470));
        Beat(THIRD, Skinned(470, seed: 9));
        Bring(460);
        var kill = long.Parse(Brought(GUEST)[0].Split(' ')[0]);
        using (var con = state.Store.Open(THIRD))
            Assert.Equal(kill, con.Scalar("SELECT kill_id FROM harvests WHERE account_id = $a"));
        using (var con = state.Store.Open(GUEST))
            con.Exec("UPDATE brought_harvests SET account_id = ?, hidden = 1 WHERE account_id = $a", THIRD);  // as an older server's restore leaves it
        using (var con = state.Store.Open())
            Aggregates.Rebuild(con, THIRD);
        bool Listed() => BoardCheck.Lines(state.Boards.All()).Any(l => l.Contains(" third "));
        Assert.False(Listed());
        using (var con = state.Store.Open())
            Decisions.Repair(con);
        Assert.True(Listed());
    }

    [Fact]
    public async Task ADecisionOrAStartThatWritesNothingTakesNoWriteLock()
    {
        Steams();
        var seam = Service("enforce");
        Game(GUEST);
        Bring(460);
        var (player, hunt, at) = (Refs.Player(HostSteam), HuntOf(HOST), Next());
        await seam.Deliver(service, Decided.Shadow(player, hunt, 1, at), Decided.Brought(player, null, 1, at), Decided.Solo(player, (long)now + 60, at));
        using var holder = state.Store.Open();
        holder.Begin();  // another writer: what writes nothing must not wait for it
        using (var con = state.Store.Open())
            Decisions.Repair(con);
        Assert.False(Decisions.Shadow(state.Store, Refs, HostSteam, player, hunt, 1, at));
        Assert.False(Decisions.Brought(state.Store, player, null, true, at));
        Assert.False(Decisions.Solo(state.Store, player, (long)now + 60, at));
    }
}
