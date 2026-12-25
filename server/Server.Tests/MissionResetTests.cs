using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>#1317: buying the store item "Reset All Missions" (221) sends every regular mission of the account back to not started, once, and delivers no item; what is not a regular mission stays.
/// The personal missions of an event of the facts file are not reset. ME has 182 em$; the test item costs 10 em$.</summary>
public class MissionResetTests : StateTestBase
{
    // 11 a harvest (100 gm$); 12 a harvest (50 gm$, needs 11); 13 a harvest, the event's personal mission; 14 two ordered objectives (a harvest, then a spot); group 10 holds 12
    const string Definitions = """
        {"missions": [
          {"id": 11, "title": "Harvest a Test Deer", "dependencies": [], "rewards": [{"text": "100 gm$"}], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]},
          {"id": 12, "title": "Next", "dependencies": [11], "rewards": [{"text": "50 gm$"}], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]},
          {"id": 13, "title": "Other", "dependencies": [], "rewards": [{"text": "20 gm$"}], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]},
          {"id": 14, "title": "In Order", "dependencies": [], "rewards": [{"text": "60 gm$"}],
           "objectives": [{"id": 0, "title": "Harvest a Test Deer"}, {"id": 1, "title": "Then, spot a Test Deer"}]}],
         "mission_groups": [{"id": 10, "missions": [12]}],
         "items": [{"id": 221, "name": "Reset All Missions", "define": "MISSION_RESET", "cat": 10, "type": 23, "price": 10, "silver_price": 170, "hidden": 0, "ownMultiple": true, "inventory": {}, "fit": {}}]}
        """;

    static readonly Facts EventFacts = Facts.Parse("""{"format": 1, "events": {"season": {"title": "Season", "missions": [13], "items": [], "community": []}}}""");

    public MissionResetTests()
    {
        var app = APP;
        foreach (var (key, value) in O(Definitions))
            app[key] = value!.DeepClone();
        state = new State(Path.Combine(tmp, "state.db"), Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: EventFacts,
            seasonal: new SeasonalEvent("season", "SEASON", [], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddYears(200)));  // the event mission 13 is there only while its event runs
    }

    const string Buy = "item_id=221&amount=1&wallet=GOLD";

    static byte[] Q(string form) => Encoding.ASCII.GetBytes(form);

    JsonNode Missions(long account = ME) => Reply(state.MissionsReply(account)!);

    static string Ids(JsonNode? list) => string.Join(",", list!.AsArray().Select(i => (long)i!));

    static JsonNode[] Kill(int individual)
    {
        var events = AccountIsolationTests.Harvest(individual, 72270);
        events[0]["species"] = 1;
        events[0]["gender"] = 0;
        events[^1]["extended_species"] = 1;
        return events;
    }

    double Balance(string currency, long account = ME) => state.Wallet(account)[currency]!.GetValue<double>();

    /// <summary>The rows of the account that a reset leaves alone, as text: the switches and favourites, the daily missions, the challenges and the community counts.</summary>
    string Kept()
    {
        using var con = state.Store.Open(ME);
        return string.Join("|", new[]
        {
            "SELECT body FROM mission_prefs WHERE account_id = $a", "SELECT body FROM daily_missions WHERE account_id = $a",
            "SELECT challenge_id || objectives FROM challenges WHERE account_id = $a", "SELECT event || mission_id || count || paid FROM community_progress WHERE account_id = $a",
        }.Select(sql => string.Join(",", con.Rows(sql).Select(r => (string)r[0]))));
    }

    [Fact]
    public void TestBuyingTheResetSendsEveryMissionBackAndPaysTheRewardsAgain()
    {
        state.MissionCall(ME, "update_automatic_activation", Q("auto_mission_activate=true"));
        state.MissionCall(ME, "update_favourite", Q("group_id=10&is_favourite=true"));
        state.MissionCall(ME, "activate", Q("mission_id=11"));
        state.MissionCall(ME, "activate", Q("mission_id=14"));
        state.MissionCall(ME, "activate", Q("mission_id=13"));
        state.HeartbeatReply(ME, Events(Kill(71)));  // 11 and the event's 13 complete, 11 activates 12; 14 has its first objective
        var reply = Missions();
        Assert.Equal(("12,14", "11,13"), (Ids(reply["active"]), Ids(reply["completed"])));
        Assert.Equal("0", Ids(reply["states"]!["14"]!["objectives"]));
        var paid = Balance("gm");
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            con.Exec("INSERT INTO daily_missions (account_id, body) VALUES ($a, '{\"day\": 4}') ON CONFLICT (account_id) DO UPDATE SET body = excluded.body");
            con.Exec("INSERT INTO challenges (account_id, challenge_id, objectives, objectives_hash) VALUES ($a, 7, '[]', 'h')");
            con.Exec("INSERT INTO community_progress (event, mission_id, account_id, count, paid) VALUES ('test', 1, $a, 3, 1)");
            con.Commit();
        }
        var kept = Kept();

        Eq("""{"price": 10.0, "success": true}""", Reply(state.BuyReply(ME, Q(Buy))));

        Eq(172.0, Balance("em"));
        Eq(paid, Balance("gm"));  // the rewards paid before stay
        Assert.Empty(state.Inventory(ME).Where(i => (long)i!["item_id"]! == 221));  // nothing is delivered
        reply = Missions();
        Assert.Equal(("", "13", "11,14"), (Ids(reply["active"]), Ids(reply["completed"]), Ids(reply["available"])));  // 12 waits for 11 again; the event's 13 keeps its completion
        Assert.Equal(kept, Kept());
        Eq("[1, [10]]", T(reply["auto_mission_activate"], reply["favourites"]));

        state.MissionCall(ME, "activate", Q("mission_id=11"));
        state.HeartbeatReply(ME, Events(Kill(72)));
        Assert.Equal("11,13", Ids(Missions()["completed"]));
        Assert.Equal(3, state.WalletPage(ME, "gm", 0).Count(r => (string)r!["summary"]! == "gm$ reward"));  // 11 and 13 were paid, and the reward of 11 is paid a second time (13 was not reset)
    }

    [Fact]
    public void TestOnlyOneResetIsSoldAtATimeAndWebAndGameBuyTheSame()
    {
        state.MissionCall(ME, "activate", Q("mission_id=11"));
        state.HeartbeatReply(ME, Events(Kill(71)));
        Eq("""{"success": false}""", Reply(state.BuyReply(ME, Q("item_id=221&amount=2&wallet=GOLD"))));
        Assert.Null(state.WebBuy(ME, 221, false, 2));
        Eq(182.0, Balance("em"));
        Assert.Equal("11", Ids(Missions()["completed"]));
        Eq(172.0, state.WebBuy(ME, 221, false, 1));  // the website's store: the same reset
        Assert.Equal("", Ids(Missions()["completed"]));
    }

    [Fact]
    public void TestAResetAlsoClearsWhatARestoreSavedAndHasNotBeenReadYet()
    {
        state.MissionCall(ME, "activate", Q("mission_id=11"));
        state.HeartbeatReply(ME, Events(Kill(71)));
        state.CreateAccount(8, "second");
        using (var con = state.Store.Open(8))
        {
            con.Begin();
            PlayerRows.SetExtra(con, "Mission_missions.json", O("""{"active": [], "completed": [11], "available": [], "states": {}, "favourites": []}"""));
            con.Commit();
        }
        Assert.NotNull(state.Give(8, "em", 20));
        Eq("""{"price": 10.0, "success": true}""", Reply(state.BuyReply(8, Q(Buy))));
        Assert.Equal("", Ids(Missions(8)["completed"]));  // the page's first read does not bring the saved states back
        Assert.Equal("11", Ids(Missions()["completed"]));  // the delete touched the buyer's rows only
    }
}
