using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The hunt report and the flags of held accounts (#1788, docs/server.md#operator-holds).</summary>
public class HeldHuntReportTests : StateTestBase
{
    const long Suspect = 100, Other = 101;
    const string Steam = "76561190000000100";
    const int Species = 1;
    double now;
    readonly List<string> posted = [];
    Func<string, bool> refuses = _ => false;  // what the channel does not accept

    public HeldHuntReportTests()
    {
        now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 100_000;  // every hunt of a test ends after a hold set in it
        state = Start();
        state.CreateAccount(Suspect, "suspect", Steam);
        state.CreateAccount(Other, "other", "76561190000000101");
    }

    State Start() => new(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Clock = () => now, HuntPost = Post };

    Task<string?> Post(string line)
    {
        if (refuses(line)) return Task.FromResult<string?>("review_webhook: not sent: 429");
        posted.Add(line);
        return Task.FromResult<string?>(null);
    }

    void Sweep() => state.ReportHeldHunts().GetAwaiter().GetResult();

    void Hold() => state.Store.HoldAccount(Steam, "radar suspected");

    /// <summary>A game's hunt of the suspect with one mule deer shot, dead and harvested, its heartbeat now; still open.</summary>
    void Play()
    {
        state.NoteLaunch(Suspect, "start=101&reserve=2&oauth_access_token=x"u8.ToArray());
        var antlers = O("""{"event": 22, "individual": 81, "greatest_spread": 640, "tip_to_tip_spread": 600, "inside_spread_of_main_beams": 560}""");
        antlers["right_antler"] = Antler(750);
        antlers["left_antler"] = Antler(800);
        state.HeartbeatReply(Suspect, Events(
            O("""{"event": 7, "individual": 81, "species": 1, "gender": 0, "weight_grams": 64350, "texture": 0}"""),
            antlers,
            O("""{"event": 1, "individual": 81, "distance_cms": 8250, "organ1": 17, "organ2": 8388610, "weapon_id": 5, "ammunition_id": 10, "scope_id": 2, "pose": 2, "animal_state": 3, "player_x": -7410, "player_z": 6125}"""),
            O("""{"event": 2, "individual": 81, "animal_state": 3}"""),
            O("""{"event": 3, "individual": 81, "extended_species": 1, "antlers_seed": 20817, "base_texture": "b.dds", "fur_texture": "", "scale": 0.9, "antlers_score_percentage": 0.25, "trophy_integrity": 91250, "harvest_value": 70250, "wound_time": 4500}""")));
    }

    static JsonObject Antler(int beam) => new()
    {
        ["circumference_h1"] = 125, ["circumference_h2"] = 125, ["circumference_h3"] = 100, ["circumference_h4"] = 100,
        ["points"] = new JsonArray(new[] { beam, 125, 450, 375, 250 }.Select((length, type) => (JsonNode?)new JsonObject { ["length"] = length, ["type"] = type }).ToArray()),
    };

    void Leave() => state.Disconnect(Suspect, "{}"u8.ToArray());

    [Fact]
    public void AHeldAccountsFinishedHuntPostsOneReport()
    {
        Hold();
        Play();
        Sweep();
        Assert.Empty(posted);  // nothing during the hunt
        now += 600;
        Leave();
        Sweep();
        var line = Assert.Single(posted);
        Assert.StartsWith("\U0001F441 **Held account hunt**\nhandle: `suspect`\naccount: 100\n", line);
        Assert.Contains("\nduration: 10 min\n", line);
        Assert.Matches("\nkills: [^\n]+ 1\nharvests: [^\n]+ 1\ngm\\$: [1-9]\\d*\nbest trophy: \\d", line);
        Assert.DoesNotContain("\u26A0", line);
        Assert.EndsWith("\nrun: `admin hold --report 100`", line);
        Leave();  // closed again
        Sweep();
        state = Start();  // a restart
        Sweep();
        Assert.Single(posted);
    }

    [Fact]
    public void AnAccountThatIsNotHeldPostsNothingAndAHoldReportsNothingThatEndedBeforeIt()
    {
        now -= 200_000;
        Play();
        now += 600;
        Leave();
        Sweep();
        Hold();
        Sweep();
        Assert.Empty(posted);
    }

    /// <summary>A hunt of the suspect with a heartbeat, closed for silence now.</summary>
    void GoSilent()
    {
        state.HeartbeatReply(Suspect, Events());
        now += State.HEARTBEAT_TIMEOUT + 1;
        state.CloseStaleHunts();
    }

    [Fact]
    public void AStaleClosedHuntIsReportedOnceAfterTenMinutesOfSilence()
    {
        Hold();
        state.NoteLaunch(Suspect, "start=101&reserve=2&oauth_access_token=x"u8.ToArray());
        now += State.NoHeartbeatTimeout + 1;
        state.CloseStaleHunts();  // no heartbeat yet: an empty hunt, which may still come alive
        Sweep();
        Assert.Empty(posted);
        GoSilent();
        Sweep();
        Assert.Empty(posted);  // a late heartbeat may still reopen it
        GoSilent();  // it did, and the hunt went silent again: still no line
        Sweep();
        Assert.Empty(posted);
        now += 10 * 60 - State.HEARTBEAT_TIMEOUT;
        Sweep();
        Sweep();
        Assert.DoesNotContain("\ncorrected: ", Assert.Single(posted));
    }

    [Fact]
    public void AHuntReopenedAfterItsLineGetsOneCorrectedLineForItsEnd()
    {
        Hold();
        state.NoteLaunch(Suspect, "start=101&reserve=2&oauth_access_token=x"u8.ToArray());
        GoSilent();
        now += 10 * 60;
        Sweep();
        Assert.Contains("\nduration: 0 min\n", Assert.Single(posted));
        state.HeartbeatReply(Suspect, Events());  // back after all
        Sweep();
        Assert.Single(posted);  // open again
        now += 1800;
        state.HeartbeatReply(Suspect, Events());
        now += 5;
        Leave();
        Sweep();
        Sweep();
        Assert.Equal(2, posted.Count);
        Assert.Contains("\ncorrected: the hunt went on after an earlier end, ", posted[1]);
        Assert.Contains("\nduration: 42 min\n", posted[1]);
    }

    [Fact]
    public void ALineTheChannelRefusesIsTriedAgainAndGivenUpAfterSixtyTriesWithoutHoldingUpTheOthers()
    {
        Hold();
        refuses = line => line.Contains("\nduration: 30 min\n");
        Hunt(Suspect, 30, 200);
        Hunt(Suspect, 40, 100);
        Sweep();
        Assert.Contains("\nduration: 40 min\n", Assert.Single(posted));
        for (var i = 1; i < 59; i++) Sweep();
        refuses = _ => false;
        Sweep();  // the 60th try: accepted
        Assert.Equal(2, posted.Count);

        refuses = _ => true;
        Hunt(Suspect, 50, 50);
        for (var i = 0; i < 60; i++) Sweep();
        refuses = _ => false;
        Sweep();
        Assert.Equal(2, posted.Count);  // given up
    }

    [Fact]
    public void KillsAreNamedFromTheirOwnHuntAndCountALateHeartbeats()
    {
        Hold();
        using (var con = state.Store.Open(Suspect))  // an earlier hunt's animal with the number the next one's kill has
        {
            con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 7, ?, ?)", "{\"event\": 7, \"individual\": 5, \"species\": 2}", now - 90_000);
        }
        Hunt(Suspect, 30, 100);
        using (var con = state.Store.Open(Suspect))  // received after the close
            con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 2, ?, ?)", "{\"event\": 2, \"individual\": 5}", now - 50);
        Sweep();
        Assert.Contains("\nkills: unknown 1\n", Assert.Single(posted));
    }

    [Fact]
    public void ASweepPostsAFewLinesAndTheRestLater()
    {
        Hold();
        for (var i = 0; i < 7; i++) Hunt(Suspect, 1, 100 + 100 * i);
        Sweep();
        Assert.Equal(5, posted.Count);
        Sweep();
        Assert.Equal(7, posted.Count);
    }

    [Fact]
    public void ALineOfAHuntWithHundredsOfInventedSpeciesStaysShort()
    {
        Hold();
        Hunt(Suspect, 30, 100);
        using (var con = state.Store.Open(Suspect))
            for (var i = 0; i < 400; i++)
            {
                con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 7, ?, ?)", $$"""{"event": 7, "individual": {{i}}, "species": {{100_000 + i}}}""", now - 200);
                con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 2, ?, ?)", $$"""{"event": 2, "individual": {{i}}}""", now - 200);
            }
        Sweep();
        var line = Assert.Single(posted);
        Assert.Contains(" and 392 more species\n", line);
        Assert.InRange(line.Length, 1, 1900);
    }

    /// <summary>A hunt as a server without the hunt lines stores it.</summary>
    void OlderHunt(double ago)
    {
        using var con = state.Store.Open(Suspect);
        con.Exec("INSERT INTO expeditions (account_id, reserve, start_ts, end_ts, last_seen, first_event) VALUES ($a, 2, ?1, ?2, ?2, 0)", now - ago - 600, now - ago);
    }

    [Fact]
    public void HuntsFromBeforeTheHuntLinesAndFromAnOlderServerInBetweenAreNeverPosted()
    {
        Hold();
        using (var con = state.Store.Open()) con.Script("ALTER TABLE expeditions DROP COLUMN held_reported");  // the database before the update
        OlderHunt(5000);
        state = Start();
        Sweep();
        Assert.Empty(posted);
        OlderHunt(4000);  // rolled back
        state = Start();  // updated again
        Sweep();
        Assert.Empty(posted);
        state.NoteLaunch(Suspect, "start=101&reserve=2&oauth_access_token=x"u8.ToArray());
        state.HeartbeatReply(Suspect, Events());
        now += 600;
        Leave();
        Sweep();
        Assert.Single(posted);
    }

    [Fact]
    public void AHuntClosedBeforeTheUpdateAndReopenedAfterItIsPosted()
    {
        Hold();
        OlderHunt(60);  // closed for silence
        state = Start();
        state.HeartbeatReply(Suspect, Events());  // it goes on
        now += 600;
        state.HeartbeatReply(Suspect, Events());
        now += 5;
        Leave();
        Sweep();
        Assert.Contains("\nduration: 21 min\n", Assert.Single(posted));
    }

    [Fact]
    public void ALineWhoseMarkCannotBeWrittenIsNotPostedAgainAndHoldsUpNoOther()
    {
        Hold();
        Hunt(Suspect, 30, 200);
        Hunt(Suspect, 40, 100);
        using (var con = state.Store.Open())
            con.Script("CREATE TRIGGER no_mark BEFORE UPDATE OF held_reported ON expeditions WHEN old.end_ts - old.start_ts = 1800 BEGIN SELECT RAISE(ABORT, 'no mark'); END");
        Sweep();
        Sweep();
        Assert.Equal(2, posted.Count);
        using (var con = state.Store.Open()) con.Script("DROP TRIGGER no_mark");
        Sweep();
        Assert.Equal(2, posted.Count);
        using var after = state.Store.Open(Suspect);
        Assert.Equal(2L, after.Scalar("SELECT COUNT(*) FROM expeditions WHERE account_id = $a AND held_reported = end_ts"));
    }

    [Fact]
    public void AHuntThatRunsThroughTheUpdateIsPosted()
    {
        Hold();
        using (var con = state.Store.Open()) con.Script("ALTER TABLE expeditions DROP COLUMN held_reported");
        using (var con = state.Store.Open(Suspect)) con.Exec("INSERT INTO expeditions (account_id, reserve, start_ts, first_event) VALUES ($a, 2, ?, 0)", now);
        state = Start();
        state.HeartbeatReply(Suspect, Events());
        now += 600;
        Leave();
        Sweep();
        Assert.Single(posted);
    }

    static (double Lo, double Hi) Range => (Facts.Default.Variants[Species].Lo, Facts.Default.Variants[Species].Hi);
    static double Ordinary => Range.Lo + 0.3 * (Range.Hi - Range.Lo);
    static double Top => Range.Lo + 0.95 * (Range.Hi - Range.Lo);

    /// <summary>A closed hunt on reserve 2 that lasted `minutes` and ended `ago` seconds before now, with these harvests: the seconds into the hunt and the x of the killing shot, and the score.</summary>
    void Hunt(long account, double minutes, double ago, params (double At, double X, double Score)[] harvests)
    {
        var (end, start) = (now - ago, now - ago - minutes * 60);
        using var con = state.Store.Open(account);
        var hunt = con.Insert("INSERT INTO expeditions (account_id, reserve, start_ts, end_ts, last_seen, first_event, held_reported) VALUES ($a, 2, ?1, ?2, ?3, ?4, 0)", start, end, end - 1, State.LastEvent(con));  // closed by the game's exit
        foreach (var (at, x, score) in harvests)
        {
            var kill = (long)con.Scalar("SELECT COUNT(*) + 1 FROM kills WHERE account_id = $a")!;
            var harvest = $$"""{"event": 3, "individual": {{kill}}, "extended_species": {{Species}}}""";
            con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 1, ?, ?)", $$"""{"event": 1, "individual": {{kill}}, "player_x": {{x}}, "player_z": 0}""", start + at);
            con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 3, ?, ?)", harvest, start + at + 20);
            con.Exec("INSERT INTO kills (account_id, kill_id, individual, species, harvest) VALUES ($a, ?, ?, ?, ?)", kill, kill, Species, harvest);
            con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, ?, ?)", kill,
                     new JsonObject { ["expedition_id"] = hunt, ["score"] = score }.ToJsonString());
        }
    }

    /// <summary>The server's hunts: 25 of 30 minutes with 2 harvests each (4 an hour), one of the 50 a top trophy.</summary>
    void Server()
    {
        for (var i = 0; i < 25; i++)
            Hunt(Other, 30, 90_000 - i * 3600, (100, 0, i == 0 ? Top : Ordinary), (900, 50, Ordinary));
    }

    /// <summary>The flags field of the line of one hunt of the held suspect, null without one.</summary>
    string? Flags(double minutes, params (double At, double X, double Score)[] harvests)
    {
        Server();
        Hold();
        Hunt(Suspect, minutes, 100, harvests);
        Sweep();
        var line = Assert.Single(posted).Split('\n').SingleOrDefault(l => l.StartsWith("\u26A0 flags"));
        return line is null ? null : line[(line.IndexOf(": ", StringComparison.Ordinal) + 2)..];
    }

    [Fact]
    public void AnOrdinaryHuntHasNoFlag() =>
        Assert.Null(Flags(30, (100, 0, Ordinary), (600, 700, Top)));  // the server's own rate, one top trophy, one long walk

    [Fact]
    public void HarvestsPerHourAboveTheServers95thPercentileAreFlagged() =>
        Assert.Equal("harvests per hour 6, above the server's 95th percentile 4", Flags(30, (100, 0, Ordinary), (200, 0, Ordinary), (700, 0, Ordinary)));

    [Fact]
    public void AShareOfTopScoreTrophiesFarAboveTheServersIsFlagged() =>
        Assert.Equal("top-score trophies 3 of 4 harvests, the server's share is 2%",
                     Flags(120, (100, 0, Top), (1000, 0, Top), (3000, 0, Top), (3500, 0, Ordinary)));

    [Fact]
    public void KillsSpacedRegularlyAreFlagged() =>
        Assert.Equal("6 kills spaced regularly: every 600 s, \u00B10 s",
                     Flags(120, [.. Enumerable.Range(0, 6).Select(i => (100.0 + 600 * i, 0.0, Ordinary))]));

    [Fact]
    public void KillsCloseInTimeAndFarApartAreFlagged() =>
        Assert.Equal("2 kills within 120 s of the one before, 600 m or more away and faster than 30 m/s",
                     Flags(60, (100, 0, Ordinary), (160, 3000, Ordinary), (220, 0, Ordinary)));

    [Fact]
    public void KillsWithADriveBetweenThemAreNotFlagged() =>
        Assert.Null(Flags(60, (100, 0, Ordinary), (160, 1500, Ordinary), (220, 0, Ordinary)));  // 1,500 m in a minute

    [Fact]
    public void KillsOfOneHeartbeatAreNotTakenAsSimultaneous() =>
        Assert.Null(Flags(60, (100, 0, Ordinary), (100, 599, Ordinary), (100, 0, Ordinary)));

    [Fact]
    public void TheReportPrintsEachHuntWithTheServersMedians()
    {
        Server();
        Assert.Null(state.HeldHuntReport(Suspect, 30));  // not held
        Hold();
        state.Store.AddHoldNote(Steam, "evidence: message 1");
        Hunt(Suspect, 20, 40 * 86400, (100, 0, Ordinary));  // before the period
        Hunt(Suspect, 60, 3600 * 30, (100, 0, Ordinary), (1000, 0, Ordinary), (2000, 0, Ordinary));
        Hunt(Suspect, 45, 100);
        var report = state.HeldHuntReport(Suspect, 30)!;
        Assert.Contains("radar suspected", report[0]);
        Assert.Contains("evidence: message 1", report[1]);
        var rows = report.Where(l => l.StartsWith("hunt ")).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Contains("\t60 min (30)\t", rows[0]);
        Assert.Contains(" 3 (2), 3/h (4)\t", rows[0]);
        Assert.Contains("\t45 min (30)\tkills none (0)\tharvests none (2), 0/h (4)\t", rows[1]);
        Assert.EndsWith("\t25 hunts\t95th percentile 4 harvests/h\ttop-score trophies 2% of 50 harvests", Assert.Single(report, l => l.StartsWith("server\t")));
    }

    [Fact]
    public void HoldNotesAreAppendedTheNewestListedAndGoWithTheHold()
    {
        Assert.False(state.Store.AddHoldNote(Steam, "not held"));
        Hold();
        Assert.True(state.Store.AddHoldNote(Steam, "first"));
        Assert.True(state.Store.AddHoldNote(Steam, "second\nline\t" + new string('x', Holds.MaxNote)));
        var line = Assert.Single(state.Store.Lines());
        Assert.Matches("\tradar suspected\tnote 20[^\t]+Z: second line x+$", line);
        Assert.Equal(Holds.MaxNote, line[(line.IndexOf("Z: ", line.IndexOf("\tnote ", StringComparison.Ordinal), StringComparison.Ordinal) + 3)..].Length);
        using (var con = state.Store.Open()) Assert.Equal(2L, con.Scalar("SELECT COUNT(*) FROM held_notes WHERE steam_id64 = ?", Steam));
        Hold();  // held again, a new reason: the same hold
        Assert.Contains("\tnote ", Assert.Single(state.Store.Lines()));
        state.Store.DeleteAccount(Suspect);  // the hold record and its notes stay
        Assert.Contains("\tnote ", Assert.Single(state.Store.Lines()));
        state.Store.UnholdAccount(Steam);
        Hold();
        Assert.DoesNotContain("\tnote ", Assert.Single(state.Store.Lines()));
    }

    [Fact]
    public void NotesOfAHoldAnOlderServerLiftedDoNotComeBack()
    {
        Hold();
        state.Store.AddHoldNote(Steam, "of the first hold");
        using (var con = state.Store.Open())
        {
            con.Exec("DELETE FROM held_accounts WHERE steam_id64 = ?", Steam);  // what an older server's unhold and hold do
            con.Exec("INSERT INTO held_accounts (steam_id64, ts, reason) VALUES (?, ?, 'again')", Steam, (long)now);
        }
        Assert.DoesNotContain("\tnote ", Assert.Single(state.Store.Lines()));
        state = Start();
        using var after = state.Store.Open();
        Assert.Equal(0L, after.Scalar("SELECT COUNT(*) FROM held_notes"));
    }
}
