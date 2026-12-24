using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The harvests one player's game brought to another (`brought_harvests`, docs/server.md#anti-cheat-service): their rows, the decisions that mark them and leave them out, and what moves or
/// removes them. HOST's game brings the harvest, GUEST shot the animal; nothing a board, ranking or game answer says depends on any of it.</summary>
public partial class MpHarvestTests
{
    const string HostSteam = "76561190000003001", GuestSteam = "76561190000003002";  // invented

    readonly FakeService service = new();
    long decisions;

    void Steams()
    {
        using var con = state.Store.Open();
        con.Exec("UPDATE accounts SET steam_id64 = ? WHERE id = ?", HostSteam, HOST);
        con.Exec("UPDATE accounts SET steam_id64 = ? WHERE id = ?", GuestSteam, GUEST);
    }

    Seam Service(string mode = "observe") => Decided.Seam(state, service, tmp, mode);

    /// <summary>A decision's time, each later than the one before.</summary>
    long Next() => (long)(now * 1000) + ++decisions;

    SeamRefs Refs => new(state.Store.JwtKey);

    string HuntOf(long account)
    {
        using var con = state.Store.Open(account);
        var row = con.Rows("SELECT id, start_ts FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1").Single();
        return Refs.Hunt((long)row[0], Convert.ToDouble(row[1]));
    }

    /// <summary>The brought rows: "shooter kill marked hidden" and, when the bringer's hashes are on them, "+".</summary>
    string[] Rows()
    {
        using var con = state.Store.Open();
        return [.. con.Rows("SELECT account_id, kill_id, marked, hidden, player FROM brought_harvests ORDER BY ts, account_id, kill_id").Select(r => $"{r[0]} {r[1]} {r[2]} {r[3]}{(r[4] is string ? " +" : "")}")];
    }

    /// <summary>In HOST's game, GUEST shoots an animal and HOST skins it.</summary>
    void Bring(int individual, int seed = 1)
    {
        Beat(GUEST, Shot(individual));
        Beat(HOST, Skinned(individual, seed));
    }

    [Theory]
    [InlineData("observe", true)]
    [InlineData("enforce", true)]
    [InlineData("off", false)]
    public void AHarvestCreditedToItsShooterGetsARowWhileDecisionsAreStored(string mode, bool stored)
    {
        Steams();
        Service(mode);
        Game(GUEST);
        Bring(460);
        Assert.Equal(1L, Count(GUEST, "kills"));
        using var con = state.Store.Open();
        var rows = con.Rows("SELECT account_id, kill_id, ts, player, hunt, marked, hidden, decided_at FROM brought_harvests");
        if (!stored) { Assert.Empty(rows); return; }
        Assert.Equal([GUEST, 1L, (long)now, Refs.Player(HostSteam), HuntOf(HOST), 0L, 0L, DBNull.Value], Assert.Single(rows));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AHarvestTheOperatorMovesGetsARowWhileDecisionsAreStored(bool stored)
    {
        Past();
        Steams();
        if (stored) Service();
        Bring(460);
        Assert.Empty(Rows());  // HOST's own harvest until it is moved
        Assert.Contains(state.MoveMpHarvests(apply: true), l => l.StartsWith("moved 1 harvests"));
        Assert.Equal(stored ? [$"{GUEST} 1 0 0 +"] : [], Rows());
    }

    [Fact]
    public async Task ShadowingAHuntLeavesOutWhatItBroughtAndWhatArrivesLaterAlsoWithoutTheBringer()
    {
        Steams();
        var seam = Service();
        Game(GUEST);
        Bring(460);
        var (host, hunt) = (Refs.Player(HostSteam), HuntOf(HOST));
        Assert.False(await seam.Deliver(service, Decided.Shadow(host, hunt, 1, Next())));
        Assert.Equal([$"{GUEST} 1 1 1 +"], Rows());
        now += 60;
        Bring(461, seed: 2);  // into the hunt that is already shadowed
        Assert.Equal([$"{GUEST} 1 1 1 +", $"{GUEST} 2 1 1 +"], Rows());
        await seam.Deliver(service, Decided.Shadow(host, hunt, 0, Next()));
        Assert.Equal([$"{GUEST} 1 0 0 +", $"{GUEST} 2 0 0 +"], Rows());
        await seam.Deliver(service, Decided.Shadow(host, hunt, 1, Next()));
        await seam.Deliver(service, Decided.Shadow(host, hunt, 2, Next()));  // held: they stay on the boards
        Assert.Equal([$"{GUEST} 1 0 0 +", $"{GUEST} 2 0 0 +"], Rows());
        await seam.Deliver(service, Decided.Shadow(host, hunt, 1, Next()));
        var last = Next();
        state.Store.DeleteAccount(HOST);
        Assert.Equal([$"{GUEST} 1 1 1 +", $"{GUEST} 2 1 1 +"], Rows());
        Assert.True(await seam.Deliver(service, Decided.Shadow(host, hunt, 0, last - 2)));  // older than what the rows hold
        Assert.False(await seam.Deliver(service, Decided.Shadow(host, hunt, 0, last)));
        Assert.Equal([$"{GUEST} 1 0 0 +", $"{GUEST} 2 0 0 +"], Rows());
    }

    [Fact]
    public async Task ABroughtChangeHidesOrShowsTheRowsOlderThanItOfOneHuntOrAll()
    {
        Steams();
        var seam = Service();
        Game(GUEST);
        Bring(460);
        now += 60;
        Bring(461, seed: 2);
        var (host, hunt, second) = (Refs.Player(HostSteam), HuntOf(HOST), (long)now * 1000);
        // no row of either: the decisions are kept for harvests that get theirs later
        Assert.False(await seam.Deliver(service, Decided.Brought(host, new string('b', 32), 1, Next()), Decided.Brought(Refs.Player(GuestSteam), null, 1, Next())));
        Assert.False(await seam.Deliver(service, Decided.Brought(host, null, 1, second)));  // not the row of that very second or later
        Assert.Equal([$"{GUEST} 1 0 1 +", $"{GUEST} 2 0 0 +"], Rows());
        await seam.Deliver(service, Decided.Brought(host, hunt, 1, Next()));
        Assert.Equal([$"{GUEST} 1 0 1 +", $"{GUEST} 2 0 1 +"], Rows());
        using (var con = state.Store.Open())
            con.Exec("DELETE FROM accounts WHERE id = ?", HOST);  // by the hashes alone
        await seam.Deliver(service, Decided.Brought(host, null, 0, Next()));
        Assert.Equal([$"{GUEST} 1 0 0 +", $"{GUEST} 2 0 0 +"], Rows());
    }

    [Fact]
    public void TheRowsFollowTheShootersKillToAnotherUserIdAndGoWithHisAccount()
    {
        Steams();
        Service();
        Game(GUEST);
        Bring(460);
        using (var con = state.Store.Open(GUEST))
        {
            con.Begin();
            Restorer.Adopt(con, GUEST, 99);
            con.Commit();
        }
        Assert.Equal(["99 1 0 0 +"], Rows());
        state.Store.DeleteAccount(99);
        Assert.Empty(Rows());
    }

    [Fact]
    public void ADeletedBringersHashesStayOnlyOnYoungMarkedOrLeftOutRows()
    {
        Steams();
        Service();
        Game(GUEST);
        for (var i = 0; i < 4; i++) Bring(460 + i, seed: 1 + i);
        const long Day = 86400;
        using (var con = state.Store.Open())
        {
            con.Exec("UPDATE brought_harvests SET ts = ts - ? WHERE kill_id <> 2", 8 * Day);
            con.Exec("UPDATE brought_harvests SET marked = 1 WHERE kill_id = 3");
            con.Exec("UPDATE brought_harvests SET hidden = 1 WHERE kill_id = 4");
        }
        string[] Kept()
        {
            using var con = state.Store.Open();
            return [.. con.Rows("SELECT kill_id FROM brought_harvests WHERE player IS NOT NULL AND hunt IS NOT NULL ORDER BY kill_id").Select(r => $"{r[0]}")];
        }
        Decisions.Purge(state.Store, (long)now);
        Assert.Equal(["1", "2", "3", "4"], Kept());  // the bringer's account is there: nothing to clear
        state.Store.DeleteAccount(HOST, (long)now);
        Assert.Equal(["2", "3", "4"], Kept());
        Decisions.Purge(state.Store, (long)now + 6 * Day);
        Assert.Equal(["2", "3", "4"], Kept());
        Decisions.Purge(state.Store, (long)now + 7 * Day);
        Assert.Equal(["3", "4"], Kept());
        Assert.Equal(4, Rows().Length);
    }

    [Fact]
    public async Task ADeletedBringerWhoSignsInAgainKeepsNothingPastItsTimes()
    {
        Steams();
        var seam = Service();
        Game(GUEST);
        for (var i = 0; i < 3; i++) Bring(460 + i, seed: 1 + i);
        const long Day = 86400;
        var (host, t) = (Refs.Player(HostSteam), (long)now);
        await seam.Deliver(service, Decided.Solo(host, t + 90 * Day, Next()));
        using (var con = state.Store.Open())
            con.Exec("UPDATE brought_harvests SET marked = 1, hidden = 1 WHERE kill_id = 2");
        state.Store.DeleteAccount(HOST, t);
        state.CreateAccount(5001, "back_again", HostSteam);
        using (var con = state.Store.Open())
            con.Exec("UPDATE brought_harvests SET ts = ?, marked = 1 WHERE kill_id = 3", t + Day);  // brought by the new account
        long[] Named()
        {
            using var con = state.Store.Open();
            return [.. con.Rows("SELECT kill_id FROM brought_harvests WHERE player IS NOT NULL ORDER BY kill_id").Select(r => (long)r[0])];
        }
        long Solos() { using var con = state.Store.Open(); return (long)con.Scalar("SELECT COUNT(*) FROM solo_players")!; }
        Decisions.Purge(state.Store, t + 7 * Day);
        Assert.Equal([2, 3], Named());
        Decisions.Purge(state.Store, t + 179 * Day);
        Assert.Equal([2, 3], Named());
        Assert.Equal(1, Solos());  // decided before the delete, its end not 90 days old: the delete's time takes it
        Decisions.Purge(state.Store, t + 180 * Day);
        Assert.Equal([3], Named());
        Assert.Equal(0, Solos());
        using (var con = state.Store.Open())
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM decision_deletions"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHarvestThatGetsItsRowLaterTakesAnEarlierBroughtDecision(bool movedByTheOperator)
    {
        if (movedByTheOperator) Past();
        Steams();
        var seam = Service();
        if (!movedByTheOperator) Game(GUEST);
        var host = Refs.Player(HostSteam);
        if (movedByTheOperator) Bring(460);
        // `Past` runs on the machine's clock
        await seam.Deliver(service, Decided.Brought(host, null, 1, movedByTheOperator ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 2000 : Next()));
        if (movedByTheOperator) Assert.Contains(state.MoveMpHarvests(apply: true), l => l.StartsWith("moved 1 harvests"));
        else Bring(460);
        Assert.Equal([$"{GUEST} 1 0 1 +"], Rows());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(200_000)]  // a decision a little ahead of the server's clock
    public async Task ARestoreBeforeAnyRowOverridesTheStoredDecision(long ahead)
    {
        Steams();
        var seam = Service();
        Game(GUEST);
        var host = Refs.Player(HostSteam);
        var at = (long)(now * 1000) + ahead + 1;
        await seam.Deliver(service, Decided.Brought(host, null, 1, at));
        Assert.Empty(Decisions.Restore(state.Store, host, (long)(now * 1000)));
        Bring(460);
        Assert.Equal([$"{GUEST} 1 0 0 +"], Rows());
    }

    [Fact]
    public void AStartPutsRightWhatAnOlderServerMovedAndKeepsNoRowWithoutItsHarvest()
    {
        Steams();
        Service();
        Game(GUEST);
        Bring(460);
        Bring(461, seed: 2);
        using (var con = state.Store.Open(GUEST))
        {
            con.Begin();
            Restorer.Adopt(con, GUEST, 99);
            con.Commit();
        }
        using (var con = state.Store.Open())
        {
            // as an older server leaves them: the first row under the id its restore left, the second naming a kill its `mp-harvests` moved on
            con.Exec("UPDATE brought_harvests SET account_id = ? WHERE kill_id = 1", GUEST);
            con.Exec("UPDATE brought_harvests SET kill_id = 77 WHERE kill_id = 2");
        }
        _ = new Store(Db);
        Assert.Equal(["99 1 0 0 +"], Rows());
    }

    [Theory]
    [InlineData("off")]
    [InlineData("observe")]
    [InlineData("enforce")]
    public async Task NoBoardRankingOrMultiplayerAnswerDependsOnTheStoredDecisions(string mode)
    {
        Steams();
        var seam = Service(mode);
        Game(GUEST);
        Bring(460);
        Beat(HOST, Shot(470));
        Beat(HOST, Skinned(470, seed: 9));  // a harvest of his own, so both are on the boards
        string Answers() => string.Join("\n", BoardCheck.Lines(state.Boards.All()))
                            + Py.Dumps(Reply(state.ExpeditionReply(HOST, "{}"u8.ToArray()))) + Py.Dumps(Reply(state.ExpeditionReply(GUEST, "{}"u8.ToArray())))
                            + Py.Dumps(Reply(state.NetworkListReply())) + Py.Dumps(state.Store.AccountJson(HOST)) + Py.Dumps(state.Store.AccountJson(GUEST));
        var before = Answers();
        var (host, guest) = (Refs.Player(HostSteam), Refs.Player(GuestSteam));
        var (hostHunt, guestHunt) = (HuntOf(HOST), HuntOf(GUEST));
        var until = (long)now + 3600;
        if (mode == "off")
        {
            // off takes no `sync`: what an earlier mode stored stays in the database
            Decisions.Shadow(state.Store, Refs, HostSteam, host, hostHunt, 1, Next());
            Decisions.Shadow(state.Store, Refs, GuestSteam, guest, guestHunt, 1, Next());
            Decisions.Solo(state.Store, guest, until, Next());
            Decisions.Brought(state.Store, host, null, true, Next() + 2000);
        }
        else
            await seam.Deliver(service, Decided.Shadow(host, hostHunt, 1, Next()), Decided.Shadow(guest, guestHunt, 1, Next()), Decided.Solo(guest, until, Next()));
        using (var con = state.Store.Open(HOST))
            Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM expeditions WHERE account_id = $a AND shadowed = 1"));
        Assert.Equal(before, Answers());
        Game(GUEST);  // a solo-only player still joins (the join asserts it)
    }
}
