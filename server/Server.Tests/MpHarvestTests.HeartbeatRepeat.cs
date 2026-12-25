using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;

using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A heartbeat whose answer is lost is sent again, its events first and unchanged, before the newer ones (#2375, docs/server.md#a-heartbeat-sent-again): they are stored and counted once,
/// alone and in a hosted game.</summary>
public partial class MpHarvestTests
{
    static JsonNode Miss(int shot) => O($$"""{"event": 21, "shot_id": {{shot}}, "weapon_id": 5, "ammunition_id": 10}""");
    static JsonNode Use(int quantity) => O($$"""{"event": 6, "item": "200", "parent_item": "", "quantity": {{quantity}}}""");
    static JsonNode Death(int individual) => O($$"""{"event": 2, "individual": {{individual}}, "animal_state": 3}""");

    /// <summary>Everything a heartbeat's events change for the account.</summary>
    string Stored(long account)
    {
        using var con = state.Store.Open(account);
        var parts = new List<string>();
        foreach (var sql in new[]
        {
            "SELECT event, body FROM events WHERE account_id = $a ORDER BY id",
            "SELECT kill_id, species FROM kills WHERE account_id = $a ORDER BY kill_id",
            "SELECT COUNT(*) FROM harvests WHERE account_id = $a",
            "SELECT COUNT(*) FROM wallet_log WHERE account_id = $a",
            "SELECT kind, key, xp FROM skills WHERE account_id = $a ORDER BY kind, key",
            "SELECT guid, units FROM items WHERE account_id = $a ORDER BY guid",
            "SELECT id, hash FROM photos WHERE account_id = $a ORDER BY id",
            "SELECT kill_id, checks FROM harvest_flags WHERE account_id = $a",
            "SELECT stats FROM expeditions WHERE account_id = $a ORDER BY id",
            "SELECT COUNT(*) FROM messages WHERE account_id = $a",
        })
            parts.Add(string.Join(";", con.Rows(sql).Select(r => string.Join(",", r))));
        parts.Add($"gm {Gm(account)}");
        return string.Join("\n", parts);
    }

    public static TheoryData<string, string> SentAgainRows()
    {
        var rows = new TheoryData<string, string>();
        foreach (var row in new[] { "hit", "harvest", "kill and harvest", "sighting to harvest", "miss and ammunition", "spot and clue", "photo" })
            foreach (var hunt in new[] { "alone", "host", "guest" })
                rows.Add(row, hunt);
        return rows;
    }

    /// <summary>The rows of the issue's table: what was sent before (stored), and the list whose answer is lost.</summary>
    static (JsonNode[] Before, JsonNode[] Lost) Row(string row) => row switch
    {
        "hit" => ([Spawn(500)], [Hit(500), Death(500)]),
        "harvest" => ([.. Shot(500), Death(500)], Skinned(500, spawn: false)),
        "kill and harvest" => ([Spawn(500)], [Hit(500), Death(500), .. Skinned(500, spawn: false)]),
        "sighting to harvest" => ([], [Spawn(500), Hit(500), Death(500), .. Skinned(500, spawn: false)]),
        "miss and ammunition" => ([], [Miss(1), Use(5)]),
        "spot and clue" => ([Spawn(500)], [O("""{"event": 11, "individual": 500}"""), O("""{"event": 12, "individual": 500, "track_type": 4}""")]),
        _ => ([Spawn(500)], [O("""{"event": 4, "hash": 77, "photo_type": 2, "individual": 500, "shot_id": 1}""")]),
    };

    [Theory]
    [MemberData(nameof(SentAgainRows))]
    public void TheSameEventsSentAgainAreStoredAndCountedOnce(string row, string hunt)
    {
        if (hunt != "alone")
            Game(GUEST);
        var who = hunt == "guest" ? GUEST : HOST;
        var (before, lost) = Row(row);
        if (before.Length > 0)
            Beat(who, before);
        var first = Beat(who, lost);
        var stored = Stored(who);

        var again = Beat(who, lost);

        Assert.Equal(stored, Stored(who));
        if (row == "photo")  // the game holds the picture until it has a link: the same row's again
            Eq(Assert.Single(first, u => Py.Eq(u!["update"], 11))!.ToJsonString(), Assert.Single(again, u => Py.Eq(u!["update"], 11)));
    }

    [Fact]
    public void APhotoRequestWithOnlyItsHashSentAgainMakesNoSecondRow()
    {
        var photo = O("""{"event": 4, "hash": 77, "photo_type": 3}""");
        var first = Beat(HOST, photo);

        var again = Beat(HOST, photo);

        Assert.Equal(1L, Count(HOST, "photos"));
        Eq(Assert.Single(first, u => Py.Eq(u!["update"], 11))!.ToJsonString(), Assert.Single(again, u => Py.Eq(u!["update"], 11)));
    }

    [Fact]
    public void TheScoreOfAHarvestComesAgainHoweverOftenTheAnswerIsLost()
    {
        JsonNode[] kill = [Spawn(504), Hit(504), .. Skinned(504, spawn: false)];
        Beat(HOST, kill);
        var second = Assert.Single(Beat(HOST, kill), u => Py.Eq(u!["update"], 6))!;  // the queued one, once

        var third = Assert.Single(Beat(HOST, kill), u => Py.Eq(u!["update"], 6))!;

        foreach (var key in new[] { "individual", "trophy_shot", "score_text", "score_type", "score", "kill_id" })
            Assert.Equal(second[key]?.ToJsonString(), third[key]?.ToJsonString());
        Assert.Equal(Math.Round(Py.D(second["css"])), Py.D(third["css"]));
    }

    [Fact]
    public void ScoresGivenAgainComeInTheOrderOfTheirHarvests()
    {
        JsonNode[] first = [Spawn(505), Hit(505), .. Skinned(505, spawn: false)], second = [.. first, Spawn(506), Hit(506), .. Skinned(506, spawn: false)];
        Beat(HOST, first);
        Beat(HOST, second);  // the first answer was lost

        var third = Beat(HOST, second);  // and the second

        Assert.Equal([505L, 506L], third.Where(u => Py.Eq(u!["update"], 6)).Select(u => Py.L(u!["individual"])));
    }

    [Fact]
    public void NewEventsBehindTheRepeatedOnesAreStoredAloneHoweverOftenTheAnswerIsLost()
    {
        JsonNode[] first = [Spawn(501), Hit(501)], second = [.. first, Miss(1), Use(2)], third = [.. second, Miss(2), Use(2)];
        Beat(HOST, first);
        Beat(HOST, second);  // the first answer was lost
        Beat(HOST, third);  // and the second

        Assert.Equal((1L, 2L, 2L), (Count(HOST, "events", "event = 1"), Count(HOST, "events", "event = 21"), Count(HOST, "events", "event = 6")));
        Assert.Equal(1L, Count(HOST, "items", "guid = 200 AND units = 6"));
    }

    [Fact]
    public void ASentAgainHarvestPaysOnceAfterARestartOfTheServer()
    {
        JsonNode[] kill = [Spawn(502), Hit(502), .. Skinned(502, spawn: false)];
        Beat(HOST, kill);
        var stored = Stored(HOST);

        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Clock = () => now };
        Beat(HOST, kill);

        Assert.Equal(stored, Stored(HOST));
        Assert.Equal(1L, Count(HOST, "kills"));
    }

    [Fact]
    public void TwoRequestsWithOneListAtTheSameTimeStoreItOnce()
    {
        JsonNode[] kill = [Spawn(503), Hit(503), .. Skinned(503, spawn: false)];
        var bodies = new[] { Events(kill), Events(kill) };

        Parallel.ForEach(bodies, new ParallelOptions { MaxDegreeOfParallelism = 2 }, body => state.HeartbeatReply(HOST, body));

        Assert.Equal((1L, 1L, 1L), (Count(HOST, "kills"), Count(HOST, "events", "event = 1"), Count(HOST, "events", "event = 3")));
    }

    [Fact]
    public void EqualActionsInARowStillCountTwice()
    {
        // a lone use of the stack names no animal and no shot
        Beat(HOST, Use(1));
        Beat(HOST, Use(1));
        Assert.Equal(1L, Count(HOST, "items", "guid = 200 AND units = 8"));

        // an answered list is compared with the next heartbeat only: one without events shows the game holds nothing back
        Beat(HOST, Miss(1), Use(1));
        Beat(HOST);
        Beat(HOST, Miss(1), Use(1));
        Assert.Equal((2L, 1L), (Count(HOST, "events", "event = 21"), Count(HOST, "items", "guid = 200 AND units = 6")));

        // the next shot has a number of its own
        Beat(HOST, Miss(2), Use(1));
        Assert.Equal((3L, 1L), (Count(HOST, "events", "event = 21"), Count(HOST, "items", "guid = 200 AND units = 5")));
    }

    [Fact]
    public void APickupSentAgainIsStillAnswered()
    {
        JsonNode[] events = [Miss(1), O("""{"event": 24, "collectable_id": 1, "type": 2, "x": 1, "y": 2, "z": 3}""")];
        Beat(HOST, events);

        var again = Beat(HOST, events);

        Assert.Single(again, u => Py.Eq(u!["update"], 7));  // the game asks until it has the score
        Assert.Equal(1L, Count(HOST, "events", "event = 21"));
    }

    [Fact]
    public void TheMarkGoesWithADeletedAccount()
    {
        Beat(HOST, Miss(1));
        long Marks()
        {
            using var con = state.Store.Open(HOST);
            return (long)con.Scalar("SELECT COUNT(*) FROM heartbeat_marks WHERE account_id = ?", HOST)!;
        }
        Assert.Equal(1, Marks());

        state.Store.DeleteAccount(HOST);

        Assert.Equal(0, Marks());
    }
}
