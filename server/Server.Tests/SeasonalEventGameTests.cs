using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A multiplayer game has one seasonal event: its host's (#996). A guest's hunt takes the host's decision, whatever his own setting, keeps it for its whole life, and the games list says what each game runs.
/// The players are invented; the shipped Halloween facts are used, on the game's reserve 1 (the whitetail 0 and the rabbit 17 have possessed versions, the rabbit's normal list is 241 and 14, the event's 962, 963 and 1142).</summary>
public class SeasonalEventGameTests : StateTestBase
{
    const long HOST = 11, GUEST = 12, THIRD = 13;
    const string Camp = "start=100&loctype=LODGE&reserve=2&time=540&loadout_id=0&name=Camp";
    const string Halloween = """{"name": "halloween_2026", "define": "HALLOWEEN_2026", "reserves": [0, 1, 2, 8, 9]}""";

    static readonly DateTimeOffset Opens = new(2031, 3, 10, 0, 0, 0, TimeSpan.Zero);

    // the event ends a minute after the tests start: a step of 90 s past it keeps every player of a session (120 s of silence end one)
    static readonly SeasonalEvent Event = new("halloween_2026", "HALLOWEEN_2026", [0, 1, 2, 8, 9], Opens, Opens.AddSeconds(3600 + 60));

    double at = Opens.ToUnixTimeSeconds() + 3600;
    string guestSession = "";

    State Server(string? db = null, SeasonalEvent? seasonal = null)
    {
        var connect = CONNECT;
        connect["populations"] = new JsonArray(O("""{"index": 100, "animal": "mule_deer", "reserve": 1}"""));
        connect["species_ammo"] = new JsonArray(O("""{"species_id": "17", "ammo": [999]}"""));
        var app = APP;
        app["locations"] = new JsonArray(O("""{"id": 100, "pos": {"y": 150, "x": -6420, "z": 3310}, "type": "LODGE", "reserve": 2}"""));
        var s = new State(db ?? Db, Py.DumpBytes(connect), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: FactsWithLists(connect), seasonal: seasonal ?? Event) { Clock = () => at };
        if (db is null)
            foreach (var (id, handle) in new[] { (HOST, "host"), (GUEST, "guest"), (THIRD, "third") })
                s.CreateAccount(id, handle);
        return s;
    }

    /// <summary>HOST hosts a game and GUEST joins it, each with his own setting; with <paramref name="hostConnects"/> the host's game connected before the guest joined (as the game does: its port comes after its connect).
    /// Without it the host's hunt has no decision when the guest connects.</summary>
    JsonNode Game(State s, bool hostPlays, bool guestPlays, bool hostConnects = true)
    {
        s.Store.SetPlaysEvents(HOST, hostPlays);
        s.Store.SetPlaysEvents(GUEST, guestPlays);
        s.HostGame(HOST, "host-session", Encoding.UTF8.GetBytes(Camp));
        var hostReply = hostConnects ? Reply(s.ConnectReply(HOST, "host-session", "203.0.113.1")) : new JsonObject();
        s.HeartbeatReply(HOST, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        var id = (long)Reply(s.NetworkListReply())[0]!["id"]!;
        var (error, session) = s.JoinGame(GUEST, Encoding.UTF8.GetBytes($"start=100&loctype=LODGE&network_id={id}&loadout_id=0"));
        Assert.Null(error);
        guestSession = session!;
        return hostReply;
    }

    JsonNode GuestConnects(State s) => Reply(s.ConnectReply(GUEST, guestSession, "203.0.113.2"));

    static string Indexes(JsonNode reply) => string.Join(",", reply["populations"]!.AsArray().Select(p => (long)p!["index"]!));

    /// <summary>The event the account's latest hunt recorded at its first connect: its name, '' for none, null when it has no decision yet.</summary>
    static string? Recorded(State s, long account)
    {
        using var con = s.Store.Open(account);
        return con.Scalar("SELECT event FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1") as string;
    }

    /// <summary>A rabbit (17) without a coat, so only its hunt's event decides what it is, hit with each ammunition in turn and harvested: the updates of the heartbeat after it.</summary>
    static JsonArray Rabbit(State s, long who, int individual, params int[] ammo)
    {
        JsonNode[] events =
        [
            O($$"""{"event": 7, "individual": {{individual}}, "species": 17, "gender": 0, "weight_grams": 1100, "feature": 1100250}"""),
            .. ammo.Select(a => (JsonNode)O($$"""{"event": 1, "individual": {{individual}}, "ammunition_id": {{a}}, "weapon_id": 391}""")),
            O($$"""{"event": 3, "individual": {{individual}}, "extended_species": 17}"""),
        ];
        s.HeartbeatReply(who, Events(events));
        return Reply(s.HeartbeatReply(who, Events()))["updates"]!.AsArray();
    }

    static bool Disqualified(JsonArray updates) => (string)updates.Single(u => Py.Eq(u!["update"], 6))!["score_text"]! == "Disqualified ";

    /// <summary>The kills of an animal that the event decides, by the guest's hunt: true when a normal round is judged right and silver wrong (no event), the opposite with the event.</summary>
    void AssertJudgedByEvent(State s, bool event_, int firstIndividual)
    {
        Assert.Equal(event_, Disqualified(Rabbit(s, GUEST, firstIndividual, 14)));
        Assert.Equal(!event_, Disqualified(Rabbit(s, GUEST, firstIndividual + 1, 962)));
    }

    [Fact]
    public void TestAGuestWithTheEventOffGetsTheEventOfAHostWhoPlaysIt()
    {
        var s = Server();
        var host = Game(s, hostPlays: true, guestPlays: false);
        var reply = GuestConnects(s);
        Eq(Halloween, reply["ingame_event"]);
        Assert.Equal(host["ingame_event"]!.ToJsonString(), reply["ingame_event"]!.ToJsonString());
        Assert.NotEqual("100", Indexes(reply));  // the event's creatures
        Assert.Equal(Indexes(host), Indexes(reply));
        Assert.Equal(host["species_ammo"]!.ToJsonString(), reply["species_ammo"]!.ToJsonString());
        Eq("[962, 963, 1142]", reply["ethical"]![17]);
        Assert.Equal(host["ethical"]!.ToJsonString(), reply["ethical"]!.ToJsonString());
        Assert.Equal("halloween_2026", Recorded(s, GUEST));
        AssertJudgedByEvent(s, true, 401);  // a normal round is wrong on a possessed rabbit, silver right
    }

    [Fact]
    public void TestAGuestsHuntRecordsTheHostsDecisionAsItsSourceAndTheHostsOwnAConnect()
    {
        var s = Server();
        Game(s, hostPlays: true, guestPlays: false);
        var hostAt = at;
        at += 30;  // the guest connects later: his adoption time is his own
        GuestConnects(s);
        var (host, guest) = (Decision(s, HOST), Decision(s, GUEST));
        Assert.Equal(new State.HuntDecision("halloween_2026", "halloween_2026", null, "connect", hostAt), host);
        Assert.Equal(new State.HuntDecision("halloween_2026", "halloween_2026", null, "host", hostAt + 30), guest);
    }

    static State.HuntDecision Decision(State s, long account)
    {
        using var con = s.Store.Open(account);
        return State.HuntDecisionOf(con, (long)con.Scalar("SELECT MAX(id) FROM expeditions WHERE account_id = $a")!)!.Value;
    }

    [Fact]
    public void TestAGuestWithTheEventOnGetsNoEventFromAHostWhoDoesNotPlayIt()
    {
        var s = Server();
        var host = Game(s, hostPlays: false, guestPlays: true);
        Assert.Null(host["ingame_event"]);
        var reply = GuestConnects(s);
        Assert.Null(reply["ingame_event"]);
        Assert.Equal("100", Indexes(reply));
        Eq("[241, 14]", reply["ethical"]![17]);
        Eq("[241, 14]", reply["species_ammo"]![0]!["ammo"]);
        Assert.Equal("", Recorded(s, GUEST));
        AssertJudgedByEvent(s, false, 401);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    public void TestAGuestWhoConnectsBeforeTheHostGetsTheEventTheHostsSettingDecides(bool hostPlays, bool guestPlays, bool event_)
    {
        var s = Server();
        Game(s, hostPlays, guestPlays, hostConnects: false);
        Assert.Null(Recorded(s, HOST));  // the host's hunt has no decision yet
        var reply = GuestConnects(s);
        Assert.Equal(event_, reply["ingame_event"] is not null);
        Assert.Equal(event_ ? "halloween_2026" : "", Recorded(s, GUEST));
        Eq(event_ ? "[962, 963, 1142]" : "[241, 14]", reply["ethical"]![17]);
        AssertJudgedByEvent(s, event_, 401);
        // the host's own connect, later, decides the same by his setting
        Assert.Equal(event_, Reply(s.ConnectReply(HOST, "host-session", "203.0.113.1"))["ingame_event"] is not null);
        Assert.Equal(Recorded(s, GUEST), Recorded(s, HOST));
    }

    [Theory]
    [InlineData(true)]   // the guest connected before the event ended and connects again
    [InlineData(false)]  // the guest's first connect is after it ended, the host's hunt having decided before
    public void TestAGuestsHuntKeepsTheHostsDecisionWhenTheEventEndsAndTheSettingsChange(bool connectedBefore)
    {
        var s = Server();
        Game(s, hostPlays: true, guestPlays: false);
        if (connectedBefore)
            GuestConnects(s);
        at += 90;  // the event's window is over
        Assert.Null(s.EventStatus(GUEST)["event"]);
        s.Store.SetPlaysEvents(HOST, false);  // the host changes his setting, the guest his
        s.Store.SetPlaysEvents(GUEST, true);
        s.HeartbeatReply(HOST, Events());
        var reply = GuestConnects(s);  // his first connect, or the game started again inside the session
        Eq(Halloween, reply["ingame_event"]);
        Assert.NotEqual("100", Indexes(reply));
        Eq("[962, 963, 1142]", reply["ethical"]![17]);
        Assert.Equal("halloween_2026", Recorded(s, GUEST));
        AssertJudgedByEvent(s, true, 401);
    }

    [Fact]
    public void TestAGuestWhoDecidedBeforeTheHostKeepsHisOwnDecisionWhenTheHostDecidesOtherwiseLater()
    {
        var s = Server();
        Game(s, hostPlays: true, guestPlays: false, hostConnects: false);
        Eq(Halloween, GuestConnects(s)["ingame_event"]);  // the host has not connected: his setting decides for the guest's hunt
        s.Store.SetPlaysEvents(HOST, false);  // the host's own first connect decides otherwise
        Assert.Null(Reply(s.ConnectReply(HOST, "host-session", "203.0.113.1"))["ingame_event"]);
        Assert.Equal(("", "halloween_2026"), (Recorded(s, HOST), Recorded(s, GUEST)));
        var again = GuestConnects(s);  // the game started again: his hunt's decision, not the host's record, decides
        Eq(Halloween, again["ingame_event"]);
        Eq("[962, 963, 1142]", again["ethical"]![17]);
        Assert.Equal("halloween_2026", Recorded(s, GUEST));
        AssertJudgedByEvent(s, true, 401);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TestOnlyTheHostsOpenHuntDecidesNotAnOlderClosedOne(bool hostConnects)
    {
        var s = Server();
        s.Store.SetPlaysEvents(HOST, true);
        s.NoteLaunch(HOST, "start=100&reserve=2"u8.ToArray());  // an older hunt of the host's, with the event
        s.ConnectReply(HOST);  // a single-player connect: the hunt records the event
        Assert.Equal("halloween_2026", Recorded(s, HOST));
        Game(s, hostPlays: false, guestPlays: true, hostConnects);  // its game: closes that hunt, the host has no event now
        var reply = GuestConnects(s);
        Assert.Null(reply["ingame_event"]);
        Eq("[241, 14]", reply["ethical"]![17]);
        Assert.Equal("", Recorded(s, GUEST));
        Assert.Null(Reply(s.NetworkListReply(THIRD, website: true))[0]!["event"]);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void TestAGuestWhoThenHostsAGameFollowsHisOwnSettingAndHisGuestsFollowIt(bool hostPlays, bool guestPlays)
    {
        var s = Server();
        Game(s, hostPlays, guestPlays);
        Assert.Equal(hostPlays, GuestConnects(s)["ingame_event"] is not null);  // a guest of the first game
        s.Store.SetPlaysEvents(THIRD, hostPlays);  // the other setting than his own
        s.HostGame(GUEST, "guest-host-session", Encoding.UTF8.GetBytes(Camp + "2"));
        var own = Reply(s.ConnectReply(GUEST, "guest-host-session", "203.0.113.2"));
        Assert.Equal(guestPlays, own["ingame_event"] is not null);  // his own game: his own setting
        Assert.Equal(guestPlays ? "halloween_2026" : "", Recorded(s, GUEST));
        s.HeartbeatReply(GUEST, Events(O("""{"event": 29, "port": 32304, "guid": "9007199254740994", "color": "c73378"}""")));
        var id = (long)Reply(s.NetworkListReply()).AsArray().Single(g => (long)g!["host"]! == GUEST)!["id"]!;
        var (error, session) = s.JoinGame(THIRD, Encoding.UTF8.GetBytes($"start=100&loctype=LODGE&network_id={id}&loadout_id=0"));
        Assert.Null(error);
        var third = Reply(s.ConnectReply(THIRD, session, "203.0.113.3"));
        Assert.Equal(guestPlays, third["ingame_event"] is not null);  // his guest follows him, not his own setting
        Eq(guestPlays ? "[962, 963, 1142]" : "[241, 14]", third["ethical"]![17]);
        Assert.Equal(guestPlays ? "halloween_2026" : "", Recorded(s, THIRD));
        Assert.Equal(guestPlays, Disqualified(Rabbit(s, THIRD, 601, 14)));
    }

    [Fact]
    public void TestAGuestsHuntKeepsTheHostsDecisionAcrossAServerRestartAndWithoutAnEvent()
    {
        var s = Server();
        Game(s, hostPlays: true, guestPlays: false);
        GuestConnects(s);
        var restarted = Server(Db);  // the session is gone: the guest's game connects as a single-player one
        restarted.Store.SetPlaysEvents(GUEST, false);
        at += 90;
        Eq("[962, 963, 1142]", Reply(restarted.ConnectReply(GUEST))["ethical"]![17]);  // the hunt's recorded event
        Assert.Equal("halloween_2026", Recorded(restarted, GUEST));
        AssertJudgedByEvent(restarted, true, 401);

        // the other way round: a hunt that took none keeps none when the guest's setting is on and the event runs
        var off = Server(Path.Combine(tmp, "off.db"));
        foreach (var (id, handle) in new[] { (HOST, "host"), (GUEST, "guest") })
            off.CreateAccount(id, handle);
        at = Opens.ToUnixTimeSeconds() + 3600;
        Game(off, hostPlays: false, guestPlays: true);
        GuestConnects(off);
        var again = Server(Path.Combine(tmp, "off.db"));
        Eq("[241, 14]", Reply(again.ConnectReply(GUEST))["ethical"]![17]);
        Assert.Equal("", Recorded(again, GUEST));
        AssertJudgedByEvent(again, false, 401);
    }

    /// <summary>settings.json's `event` changed while a game runs (<see cref="State.SetSeasonal"/>): the hunts that decided keep the block they decided under, a guest who joins later takes his host's, a new hunt the new one.</summary>
    [Fact]
    public void TestAHuntInProgressKeepsTheEventBlockItDecidedUnderAndTheNextHuntTakesTheNewOne()
    {
        var s = Server();
        var host = Game(s, hostPlays: true, guestPlays: true);
        Eq(Halloween, host["ingame_event"]);
        at += 30;
        s.SetSeasonal(Event with { Reserves = [8], End = Opens.AddDays(1) });  // no longer on this game's reserve
        Eq(Halloween, GuestConnects(s)["ingame_event"]);  // a guest who joins after the edit takes the host's block
        at += 30;
        Eq(Halloween, GuestConnects(s)["ingame_event"]);  // and keeps it at every connect of his hunt
        Eq(Halloween, Reply(s.ConnectReply(HOST, "host-session", "203.0.113.1"))["ingame_event"]);  // the host's game connects again
        AssertJudgedByEvent(s, true, 401);
        s.NoteLaunch(GUEST, "start=100&reserve=2"u8.ToArray());
        var next = Reply(s.ConnectReply(GUEST));
        Eq("""{"name": "halloween_2026", "define": "HALLOWEEN_2026", "reserves": [8]}""", next["ingame_event"]);
        Eq("[241, 14]", next["ethical"]![17]);
        AssertJudgedByEvent(s, false, 501);
    }

    /// <summary>A hunt that runs through a restart takes the block in force at its first connect since the restart and keeps it through a later edit.</summary>
    [Fact]
    public void TestAHuntThatRunsThroughARestartKeepsTheBlockOfItsFirstConnectSinceTheRestart()
    {
        var s = Server();
        Game(s, hostPlays: true, guestPlays: true);
        var restarted = Server(Db);
        at += 30;
        Eq(Halloween, Reply(restarted.ConnectReply(HOST))["ingame_event"]);
        restarted.SetSeasonal(Event with { Reserves = [8], End = Opens.AddDays(1) });
        at += 30;
        Eq(Halloween, Reply(restarted.ConnectReply(HOST))["ingame_event"]);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void TestAGuestsNextSinglePlayerHuntFollowsHisOwnSettingAgain(bool hostPlays, bool guestPlays)
    {
        var s = Server();
        Game(s, hostPlays, guestPlays);
        GuestConnects(s);
        Assert.Equal(hostPlays ? "halloween_2026" : "", Recorded(s, GUEST));
        s.NoteLaunch(GUEST, "start=100&reserve=2"u8.ToArray());  // a hunt of his own ends his session and decides again
        var reply = Reply(s.ConnectReply(GUEST));
        Assert.Equal(guestPlays, reply["ingame_event"] is not null);
        Assert.Equal(guestPlays ? "halloween_2026" : "", Recorded(s, GUEST));
        Eq(guestPlays ? "[962, 963, 1142]" : "[241, 14]", reply["ethical"]![17]);
        AssertJudgedByEvent(s, guestPlays, 501);
    }

    [Theory]
    [InlineData(true, true, "halloween_2026", false)]   // a caller with the same setting as the host
    [InlineData(true, false, "halloween_2026", true)]   // another setting
    [InlineData(false, true, null, true)]
    [InlineData(false, false, null, false)]
    public void TestTheGamesListSaysWhatEventAGameRunsAndWhetherItDiffersFromTheCallersOwn(bool hostPlays, bool callerPlays, string? expected, bool differs)
    {
        var s = Server();
        Game(s, hostPlays, guestPlays: !hostPlays);
        s.Store.SetPlaysEvents(THIRD, callerPlays);
        var listed = Reply(s.NetworkListReply(THIRD, website: true))[0]!;
        Assert.Equal((expected, differs), ((string?)listed["event"], (bool)listed["event_differs"]!));
        var anonymous = Reply(s.NetworkListReply(website: true))[0]!;
        Assert.Equal((expected, false), ((string?)anonymous["event"], (bool)anonymous["event_differs"]!));  // no caller: nothing to differ from
    }

    static SeasonalEvent LockedEvent => Event with { OptOut = false };

    [Fact]
    public void TestALockedEventIsInTheGameOfAHostWhoOptedOutAndInTheGamesList()
    {
        var s = Server(seasonal: LockedEvent);
        Game(s, hostPlays: false, guestPlays: false, hostConnects: false);
        Eq(Halloween, GuestConnects(s)["ingame_event"]);  // the host has not connected: the server decides for him, and a locked event is played by all
        s.Store.SetPlaysEvents(THIRD, false);
        var listed = Reply(s.NetworkListReply(THIRD, website: true))[0]!;
        Assert.Equal(("halloween_2026", false), ((string?)listed["event"], (bool)listed["event_differs"]!));
        Assert.False(s.Store.PlaysEvents(HOST));  // the stored choice is kept
    }

    [Fact]
    public void TestTheGamesListKeepsTheGamesEventAfterTheWindowAndBeforeTheHostConnects()
    {
        var s = Server();
        Game(s, hostPlays: true, guestPlays: true, hostConnects: false);
        s.Store.SetPlaysEvents(THIRD, true);
        var undecided = Reply(s.NetworkListReply(THIRD, website: true))[0]!;  // the host's hunt has no decision yet: the host's setting decides
        Assert.Equal(("halloween_2026", false), ((string?)undecided["event"], (bool)undecided["event_differs"]!));
        Reply(s.ConnectReply(HOST, "host-session", "203.0.113.1"));
        s.Store.SetPlaysEvents(HOST, false);
        at += 90;
        s.HeartbeatReply(HOST, Events());
        var listed = Reply(s.NetworkListReply(THIRD, website: true))[0]!;
        Assert.Equal(("halloween_2026", true), ((string?)listed["event"], (bool)listed["event_differs"]!));  // the host's hunt's decision stays; the caller's own event is over
    }

    /// <summary>What a connect sends of the event: the event itself, its animal groups, the ammunition of the species and the permitted lists.</summary>
    static string Content(JsonNode reply) => string.Join("|", new[] { "ingame_event", "populations", "species_ammo", "ethical" }.Select(k => reply[k]?.ToJsonString()));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TestAHostsReconnectInsideHisHuntSendsTheContentOfHisFirstConnectAfterTheWindowAndTheSettingChange(bool hostPlays)
    {
        var s = Server();
        var first = Game(s, hostPlays, guestPlays: !hostPlays);
        Assert.Equal(hostPlays, first["ingame_event"] is not null);
        at += 90;  // the event's window is over
        s.Store.SetPlaysEvents(HOST, !hostPlays);
        s.HeartbeatReply(HOST, Events());
        Assert.Equal(Content(first), Content(Reply(s.ConnectReply(HOST, "host-session", "203.0.113.1"))));
        Assert.Equal(hostPlays ? "halloween_2026" : "", Recorded(s, HOST));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TestASinglePlayerReconnectInsideTheHuntSendsTheContentOfTheFirstConnect(bool plays)
    {
        var s = Server();
        s.Store.SetPlaysEvents(HOST, plays);
        s.NoteLaunch(HOST, "start=100&reserve=2"u8.ToArray());
        var first = Reply(s.ConnectReply(HOST));
        Assert.Equal(plays, first["ingame_event"] is not null);
        at += 90;
        s.Store.SetPlaysEvents(HOST, !plays);
        Assert.Equal(Content(first), Content(Reply(s.ConnectReply(HOST))));
        Assert.Equal(Content(first), Content(Reply(Server(Db).ConnectReply(HOST))));  // also after a restart
    }

    [Theory]
    [InlineData(true, false)]  // after the session ended
    [InlineData(true, true)]   // after a server restart
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void TestAGuestsReconnectAfterTheSessionEndedOrTheServerRestartedSendsTheContentOfHisFirstConnect(bool hostPlays, bool restart)
    {
        var s = Server();
        Game(s, hostPlays, guestPlays: !hostPlays);
        var first = GuestConnects(s);
        Assert.Equal(hostPlays, first["ingame_event"] is not null);
        at += 130;  // the window is over and 120 s of silence end the session
        var later = restart ? Server(Db) : s;
        later.Store.SetPlaysEvents(GUEST, hostPlays);  // the other setting than at his first connect
        later.Store.SetPlaysEvents(HOST, !hostPlays);
        Assert.Empty(Reply(later.NetworkListReply()).AsArray());  // no game is left
        Assert.Equal(Content(first), Content(Reply(later.ConnectReply(GUEST, guestSession, "203.0.113.2"))));
        Assert.Equal(hostPlays ? "halloween_2026" : "", Recorded(later, GUEST));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void TestAGameOnAReserveTheEventDoesNotCoverShowsNoEventAndNoDifference(bool hostPlays, bool callerPlays)
    {
        var elsewhere = new SeasonalEvent("halloween_2026", "HALLOWEEN_2026", [5], Opens, Opens.AddSeconds(3600 + 60));  // the game is on reserve 1
        var s = Server(seasonal: elsewhere);
        Game(s, hostPlays, guestPlays: !hostPlays);
        s.Store.SetPlaysEvents(THIRD, callerPlays);
        var listed = Reply(s.NetworkListReply(THIRD, website: true))[0]!;
        Assert.Equal((null, false), ((string?)listed["event"], (bool)listed["event_differs"]!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TestAReserveWithoutEventContentGivesTheHostAndHisGuestsTheSameAnswerOnEveryConnect(bool hostPlays)
    {
        // the event runs on every reserve but the facts have no content for it: the answer is the event itself, no animal groups, no silver
        var future = new SeasonalEvent("future_2031", "FUTURE_2031", [], Opens, Opens.AddSeconds(3600 + 60));
        var s = Server(seasonal: future);
        var host = Game(s, hostPlays, guestPlays: !hostPlays);
        var guest = GuestConnects(s);
        Assert.Equal(hostPlays, host["ingame_event"] is not null);
        Assert.Equal("100", Indexes(host));
        Assert.Equal(Content(host), Content(guest));
        Eq("[241, 14]", guest["ethical"]![17]);
        Assert.Equal(("", ""), (Recorded(s, HOST), Recorded(s, GUEST)));  // no content was sent
        at += 90;
        s.Store.SetPlaysEvents(HOST, !hostPlays);
        s.Store.SetPlaysEvents(GUEST, hostPlays);
        s.HeartbeatReply(HOST, Events());
        Assert.Equal(Content(host), Content(Reply(s.ConnectReply(HOST, "host-session", "203.0.113.1"))));
        Assert.Equal(Content(host), Content(GuestConnects(s)));
        var restarted = Server(Db, future);
        Assert.Equal(Content(host), Content(Reply(restarted.ConnectReply(GUEST))));
        var listed = Reply(s.NetworkListReply(THIRD, website: true))[0]!;  // the list says what the guests get: the event itself
        Assert.Equal(hostPlays ? "future_2031" : null, (string?)listed["event"]);
    }
}
