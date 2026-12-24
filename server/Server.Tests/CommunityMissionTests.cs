using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The running event's community missions: one sum over the players who play events, a target divided and rounded up, one payout per contributor, and the panel.</summary>
public class CommunityMissionTests : StateTestBase
{
    const long B = 8;

    // mission 1 is the event's personal one; community 1 needs 41 harvests (3 at the default divisor 20), community 2 needs 40 spots (2), both made-up numbers
    static readonly Facts EventFacts = Facts.Parse("""
        {"format": 1,
         "events": {"season": {"title": "Season", "missions": [1], "items": [10], "community": [
           {"id": 1, "title": "Harvest a Test Deer", "target": 41, "gm": 100, "em": 5},
           {"id": 2, "title": "Spot a Test Deer", "target": 40, "gm": 7, "em": 0}]}}}
        """);

    static readonly DateTimeOffset Start = new(2031, 3, 10, 0, 0, 0, TimeSpan.Zero);

    State New(int divisor = 20, string db = "state.db", bool optOut = true, Facts? facts = null)
    {
        var app = APP;
        app["missions"] = JsonNode.Parse("""[{"id": 1, "title": "Personal", "dependencies": [], "rewards": [{"text": "50 gm$"}, {"text": "Test Scope"}], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}, {"id": 1, "title": "Spot a Test Deer"}]}]""");
        var s = new State(Path.Combine(tmp, db), Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: facts ?? EventFacts,
                          seasonal: new("season", "SEASON", [], Start, Start.AddDays(10), OptOut: optOut))
        { CommunityDivisor = divisor };
        s.Clock = () => Start.ToUnixTimeSeconds() + 3600;
        s.CreateAccount(B, "second");
        return s;
    }

    JsonArray Hb(long account, params JsonNode[] events) => Reply(state.HeartbeatReply(account, Events(events)))["updates"]!.AsArray();

    static JsonNode[] Kill(int individual) => AccountIsolationTests.Harvest(individual, 72270);

    string Counts(long account = ME) => string.Join(",", state.EventPanel(account)!["community"]!.AsArray().Select(c => $"{c!["progress"]}/{c["target"]}"));

    double Gm(long account) => state.Wallet(account)["gm"]!.GetValue<double>();

    [Fact]
    public void TestTheTargetIsDividedAndRoundedUpAndProgressSumsOverPlayers()
    {
        state = New();
        Hb(ME, Kill(1));
        Hb(B, Kill(2));
        Assert.Equal("2/3,0/2", Counts());
        Assert.Equal("2/3,0/2", Counts(B));
        var undivided = New(1, "one.db").EventPanel(ME)!["community"]!;  // divisor 1: the facts' numbers
        Eq("[41, 40]", new JsonArray([.. undivided.AsArray().Select(c => c!["target"]!.DeepClone())]));
    }

    [Theory]
    [InlineData(false, 100)]
    [InlineData(true, 200)]
    public void TestACommunityMissionIsMultipliedByTheMissionBonusOnlyWithItsCommunityFlag(bool community, long gm)
    {
        state = New();
        state.SetMissionBonuses([new(2, state.Clock() - 60, state.Clock() + 3600, Community: community)]);
        Assert.Equal(gm, (long)state.EventPanel(ME)!["community"]![0]!["gm"]!);  // the panel shows what is paid
        Hb(ME, Kill(1));
        Hb(B, Kill(2));
        Hb(ME, Kill(3));
        Assert.Equal([((double)gm, (double?)100, community ? "mission_bonus" : null)], MissionBonusTests.Paid(state, ME, "gm$ community reward"));
    }

    [Fact]
    public void TestEveryContributorIsPaidOnceWhenTheTargetIsReached()
    {
        state = New();
        double ownBefore = Gm(ME), otherBefore = Gm(B);
        Hb(ME, Kill(1));
        Hb(B, Kill(2));
        var third = Hb(ME, Kill(3));  // the third harvest: 3/3
        Assert.Equal("3/3,0/2", Counts());
        Assert.Contains(third, u => (string)u!["type"]! == "gm");
        var own = Gm(ME);
        Assert.True(own >= ownBefore + 100, "the reward is paid to the player whose heartbeat completed it");
        Assert.True(Gm(B) < otherBefore + 100, "the other contributor is paid at their next heartbeat");
        Hb(B);
        Assert.True(Gm(B) >= otherBefore + 100);
        var paid = Gm(B);
        Hb(B);
        Hb(ME, Kill(4));  // past the target: counts nothing, pays nothing more
        Hb(B);
        Assert.Equal("3/3,0/2", Counts());
        Assert.Equal(paid, Gm(B));
        Assert.Equal(1, state.WalletPage(B, "gm", 0).Count(r => (string)r!["summary"]! == "gm$ community reward"));
        Assert.Equal(1, state.WalletPage(ME, "gm", 0).Count(r => (string)r!["summary"]! == "gm$ community reward"));
    }

    // #1395: each contributor's community mission toast is in his own language
    [Fact]
    public void TestTheCommunityMissionToastIsInEachPlayersLanguage()
    {
        state = New();
        state.NoteLanguage(ME, "cs_CZ");
        state.NoteLanguage(B, "ru_RU");
        string Toast(long account) => string.Join("|", Hb(account).Where(u => (long)u!["update"]! == 3).Select(u => (string)u!["text"]!));
        Hb(ME, Kill(1));
        Hb(B, Kill(2));
        Hb(ME, Kill(3));  // 3/3: the heartbeat that completes it pays and queues the toast for the next one
        Assert.Equal(MissionTexts.CommunityDone("cs", "Harvest a Test Deer"), Toast(ME));
        Hb(B);  // the other contributor is paid at their next heartbeat
        Assert.Equal(MissionTexts.CommunityDone("ru", "Harvest a Test Deer"), Toast(B));
    }

    /// <summary>`season` (the player may opt out, mission id 1) and `other` (mission id 2 for counting, or id 1 with another reward).</summary>
    static Facts TwoEvents(long otherId) => Facts.Parse($$$$"""
        {"format": 1, "events": {
          "season": {"title": "Season", "missions": [], "items": [], "community": [{"id": 1, "title": "Harvest a Test Deer", "target": 41, "gm": 100, "em": 5}]},
          "other": {"title": "Other", "missions": [], "items": [], "community": [{"id": {{{{otherId}}}}, "title": "Harvest a Test Deer", "target": 41, "gm": 999, "em": 0}]}}}
        """);

    static MethodInfo Private(string name) => typeof(State).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!;

    void SwitchToTheLockedOtherEvent() => state.SetSeasonal(new("other", "OTHER", [], Start, Start.AddDays(10), OptOut: false));

    /// <summary>The event changes after the payment read it, before it takes the write lock (the wait for that lock lies there): the event it read is paid. Changed before the read, nothing is paid, and the reward waits for its event.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TestAPaymentPaysTheEventItReadWhenTheSettingsChange(bool changedBeforeTheRead)
    {
        state = New(facts: TwoEvents(1));
        var season = state.Seasonal!;
        Hb(B, Kill(1));
        Hb(ME, Kill(2));
        Hb(ME, Kill(3));  // done: B is not paid yet
        long Gm() => (long)Py.D(state.Wallet(B)["gm"]);
        var before = Gm();
        using var con = state.Store.Open(B);
        void Pay() => Private("CommunityPay").Invoke(state, [con, new JsonArray()]);
        // SQLite asks the authorizer as it prepares the payment's BEGIN: the event is read by then, the lock not yet taken
        var sqlite = ((SqliteConnection)typeof(Db).GetField("con", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(con)!).Handle;
        var changed = changedBeforeTheRead;
        if (changed) SwitchToTheLockedOtherEvent();
        raw.sqlite3_set_authorizer(sqlite, (strdelegate_authorizer)((_, action, _, _, _, _) =>
        {
            if (action == raw.SQLITE_TRANSACTION && !changed)
            {
                changed = true;
                SwitchToTheLockedOtherEvent();
            }
            return raw.SQLITE_OK;
        }), null);
        try { Pay(); }
        finally { raw.sqlite3_set_authorizer(sqlite, (strdelegate_authorizer)null!, null); }  // the connection goes back to the pool

        Assert.Equal("other", state.Seasonal!.Name);
        Assert.Equal(changedBeforeTheRead ? before : before + 100, Gm());
        state.SetSeasonal(season);
        Pay();
        Assert.Equal(before + 100, Gm());  // once, and not lost
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TestAHuntsEventCountsByOneEventWhenTheSettingsChangeMeanwhile(bool optedOut)
    {
        state = New(facts: TwoEvents(2));
        state.Store.SetPlaysEvents(B, !optedOut);
        var count = Private("CommunityCount");
        var (kind, rule) = (count.GetParameters()[1].ParameterType, count.GetParameters()[2].ParameterType);
        var meets = Expression.Lambda(rule, Expression.Constant(true), Expression.Parameter(rule.GetGenericArguments()[0])).Compile();
        var clock = state.Clock;
        var switched = false;
        state.Clock = () =>  // asked whether the event runs, after the count read it
        {
            if (!switched)
            {
                switched = true;
                SwitchToTheLockedOtherEvent();
            }
            return clock();
        };

        using var con = state.Store.Open(B);
        count.Invoke(state, [con, Enum.Parse(kind, "Harvest"), meets, 0L]);

        Assert.True(switched);
        var rows = con.Rows("SELECT event || ' ' || mission_id FROM community_progress").Select(r => (string)r[0]);
        Assert.Equal(optedOut ? [] : ["season 1"], rows);
    }

    [Fact]
    public void TestThePanelShowsOneEventWhenTheSettingsChangeMeanwhile()
    {
        state = New(facts: TwoEvents(2));
        Action<string> lap = part => { if (part == "open") SwitchToTheLockedOtherEvent(); };

        var panel = (JsonObject)Private("EventPanelOf").Invoke(state, [B, null, "", null, lap])!;

        Assert.Equal("season", (string?)panel["name"]);
        Assert.Equal(1L, (long)Assert.Single(panel["community"]!.AsArray())!["id"]!);
    }

    [Fact]
    public void TestAPlayerWhoDoesNotPlayEventsCountsNothingAndSeesNoPanel()
    {
        state = New();
        state.Store.SetPlaysEvents(B, false);
        Hb(B, Kill(2));
        Assert.Equal("0/3,0/2", Counts());
        Assert.Null(state.EventPanel(B));
        Hb(B);
        Assert.DoesNotContain(state.WalletPage(B, "gm", 0), r => (string)r!["summary"]! == "gm$ community reward");
    }

    [Fact]
    public void TestALockedEventCountsAndShowsThePanelForAPlayerWhoOptedOut()
    {
        state = New(optOut: false);
        state.Store.SetPlaysEvents(B, false);
        Hb(B, Kill(2));
        Assert.Equal("1/3,0/2", Counts());
        Assert.NotNull(state.EventPanel(B));
        Assert.False(state.Store.PlaysEvents(B));  // his choice is kept
    }

    [Fact]
    public void TestABannedPlayerIsNotListedAmongTheContributors()
    {
        state = New();
        Hb(ME, Kill(1));
        Hb(B, Kill(2));
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE id = ?", B);
        Assert.Equal(["hunter"], state.EventPanel(ME)!["contributors"]!.AsArray().Select(c => (string)c!["handle"]!));
    }

    [Fact]
    public void TestTheSchemaOfVersion18GetsTheCommunityTable()
    {
        var file = Path.Combine(tmp, "v18.db");
        var store = new Store(file);
        using (var con = store.Open())
        {
            con.Exec("DROP TABLE community_progress");
            con.Exec("PRAGMA user_version = 18");
        }
        using var check = new Store(file).Open();
        Assert.Equal(0L, check.Scalar("SELECT COUNT(*) FROM community_progress"));
        Assert.Equal((long)Store.Version, check.Scalar("PRAGMA user_version"));
    }

    [Fact]
    public void TestNothingCountsOutsideTheEventsWindow()
    {
        state = New();
        state.Clock = () => Start.AddDays(11).ToUnixTimeSeconds();
        Hb(ME, Kill(1));
        Assert.Null(state.EventPanel(ME));
        state.Clock = () => Start.ToUnixTimeSeconds() + 3600;
        Assert.Equal("0/3,0/2", Counts());
    }

    [Fact]
    public void TestThePanelListsThePersonalMissionTheTopContributorsAndTheStoreItems()
    {
        state = New();
        Hb(ME, Kill(1));
        Hb(ME, Kill(2));
        Hb(B, Kill(3));
        var panel = state.EventPanel(ME)!;
        Eq($$"""["season", "Season", {{Start.ToUnixTimeSeconds()}}]""", T(panel["name"], panel["title"], panel["start"]));
        Eq("""[["hunter", 2], ["second", 1]]""", JsonNode.Parse(Py.Dumps(new JsonArray([.. panel["contributors"]!.AsArray().Select(c => (JsonNode?)new JsonArray(c!["handle"]!.DeepClone(), c["count"]!.DeepClone()))]))));
        var mission = panel["missions"]![0]!;
        Eq("""[1, "Personal", "available", [{"kind": "gm", "amount": 50, "item_id": null, "name": "50 gm$", "slot": null, "count": 1}, {"kind": "item", "amount": null, "item_id": 2, "name": "Test Scope", "slot": "item-2", "count": 1}]]""",
           T(mission["id"], mission["title"], mission["state"], mission["rewards"]));
        Eq("[false, false]", new JsonArray([.. mission["objectives"]!.AsArray().Select(o => o!["done"]!.DeepClone())]));
    }

    [Fact]
    public void TestThePanelDoesNotWaitForAWriterAndAFirstVisitMakesTheMissionRows()
    {
        state = New();
        using (var con = state.Store.Open(B))
            Assert.Null(con.Scalar("SELECT 1 FROM mission_prefs WHERE account_id = $a"));
        var first = state.EventPanel(B)!.ToJsonString();  // a first visit writes the mission rows
        using (var con = state.Store.Open(B))
            Assert.NotNull(con.Scalar("SELECT 1 FROM mission_prefs WHERE account_id = $a"));
        using var writer = state.Store.Open();
        writer.Begin();  // a heartbeat or a harvest holds the write lock for a while
        try
        {
            var read = Task.Run(() => state.EventPanel(B)!.ToJsonString());
            Assert.True(read.Wait(2000), "the panel waited for the write lock");
            Assert.Equal(first, read.Result);
        }
        finally
        {
            writer.Rollback();
        }
    }

    [Fact]
    public void TestBeforeTheEventsStartThereIsNoPanel()
    {
        state = New();
        state.Clock = () => Start.ToUnixTimeSeconds() - 1;
        Assert.Null(state.EventPanel(ME));
        Assert.Equal(20, state.CommunityDivisor);  // the default
    }

    long Counted(long account)
    {
        using var con = state.Store.Open();
        return (long)con.Scalar("SELECT COALESCE(SUM(count), 0) FROM community_progress WHERE account_id = ?", account)!;
    }

    [Fact]
    public void TestAKillCountsAsTheHuntsRecordedEventSaysWhateverThePlayersSettingIsNow()
    {
        state = New();
        foreach (var (who, plays) in new[] { (ME, true), (B, false) })
        {
            state.Store.SetPlaysEvents(who, plays);
            state.NoteLaunch(who, "start=100&reserve=2"u8.ToArray());
            state.ConnectReply(who);  // the hunt records whether the event ran for it
        }
        state.Store.SetPlaysEvents(ME, false);  // each changes his setting inside the hunt
        state.Store.SetPlaysEvents(B, true);
        Hb(ME, Kill(1));
        Hb(B, Kill(2));
        Assert.Equal((1L, 0L), (Counted(ME), Counted(B)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TestAGuestsKillsCountAsTheHostsHuntRecordedNotAsTheGuestsSetting(bool hostPlays)
    {
        state = New();
        state.Store.SetPlaysEvents(ME, hostPlays);
        state.Store.SetPlaysEvents(B, !hostPlays);
        state.HostGame(ME, "host-session", "start=100&loctype=LODGE&reserve=2&time=540&loadout_id=0&name=Camp"u8.ToArray());
        state.ConnectReply(ME, "host-session", "203.0.113.1");
        state.HeartbeatReply(ME, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        var id = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        var (error, session) = state.JoinGame(B, System.Text.Encoding.UTF8.GetBytes($"start=100&loctype=LODGE&network_id={id}&loadout_id=0"));
        Assert.Null(error);
        state.ConnectReply(B, session, "203.0.113.2");
        Hb(B, Kill(2));
        Assert.Equal(hostPlays ? 1L : 0L, Counted(B));
    }

    [Theory]
    [InlineData(true)]   // the hunt recorded the event
    [InlineData(false)]  // the hunt recorded none and the player turns events on before the tutorial
    public void TestAKillInATutorialAfterTheHuntCountsNothingWhateverTheHuntRecorded(bool recorded)
    {
        state = New();
        state.Store.SetPlaysEvents(ME, recorded);
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
        state.ConnectReply(ME);
        state.Store.SetPlaysEvents(ME, true);
        Hb(ME, Kill(1));
        Assert.Equal(recorded ? 1L : 0L, Counted(ME));  // the hunt's own kill follows its record
        state.NoteTutorial(ME, "tutorial-session", 1);
        Hb(ME, Kill(2));
        Assert.Equal(recorded ? 1L : 0L, Counted(ME));  // the tutorial's: none, as the kills' judging reads the hunt's event
    }
}
