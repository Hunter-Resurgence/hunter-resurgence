using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The in-game missions page's box "Only this reserve" (#2221), on an invented catalogue: the account's choice and the open hunt's reserve in `Mission/missions`.</summary>
public class ReserveBoxTests : MissionTestBase
{
    // mission 1 lists reserve 2, mission 2 none (it can be done on any)
    const string Missions = """
        {"missions": [
          {"id": 1, "title": "One Reserve", "dependencies": [], "rewards": [], "reserves": [2], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]},
          {"id": 2, "title": "Any Reserve", "dependencies": [], "rewards": [], "reserves": [], "objectives": [{"id": 0, "title": "Harvest a Test Fox"}]}]}
        """;

    (bool Ticked, long? Reserve) Read(long account = ME)
    {
        var reply = JsonNode.Parse(state.MissionsReply(account)!)!;
        return ((bool)reply["only_this_reserve"]!, (long?)reply["hunt_reserve"]);
    }

    bool? Tick(string value, long account = ME) => state.MissionCall(account, "update_only_this_reserve", Encoding.ASCII.GetBytes("only_this_reserve=" + value));

    [Fact]
    public void TestTheReplyNamesTheReserveOfTheOpenHuntAndNoneOutsideOne()
    {
        state = New("box-hunt.db", Missions);
        var now = state.Clock();
        state.Clock = () => now;
        Assert.Equal((false, null), Read());  // off until the player ticks it
        Launch(2);
        Assert.Equal((false, 2L), Read());
        Launch(3);  // the next hunt on another reserve
        Assert.Equal((false, 3L), Read());
        now += 86400;
        state.CloseStaleHunts();
        Assert.Equal((false, null), Read());
        // every mission stays in the reply, the one of no reserve included: the page filters, not the server
        Assert.Equal([1L, 2L], JsonNode.Parse(state.MissionsReply(ME)!)!["available"]!.AsArray().Select(id => (long)id!));
    }

    [Fact]
    public void TestTheChoiceIsKeptForTheAccountAcrossARestartAndTakesOnlyTrueOrFalse()
    {
        state = New("box-kept.db", Missions);
        const long other = ME + 1;
        state.CreateAccount(other, "other");
        Assert.True(Tick("true"));
        foreach (var junk in new[] { "1", "yes", "", "TRUE" })
            Assert.False(Tick(junk));
        state = New("box-kept.db", Missions);  // the server's next start, as after the game's
        Assert.True(Read().Ticked);
        Assert.False(Read(other).Ticked);
        Assert.True(Tick("false"));
        Assert.False(Read().Ticked);
    }

    [Fact]
    public void TestABackupRestoreThatReplacesTheProfileKeepsTheChoice()
    {
        state = New("box-restore.db", Missions);
        var zip = TestZip.Own().Write(tmp, "own.zip");
        var account = Restorer.Import(state, zip, null, tmp).Account;
        Assert.False(Read(account).Ticked);
        Assert.True(Tick("true", account));
        Restorer.Import(state, zip, account, tmp);
        Assert.True(Read(account).Ticked);
    }

    [Fact]
    public void TestDeletingTheAccountDropsTheChoice()
    {
        state = New("box-delete.db", Missions);
        Assert.True(Tick("true"));
        state.Store.DeleteAccount(ME);
        state.CreateAccount(ME, "again");
        Assert.False(Read().Ticked);
    }
}
