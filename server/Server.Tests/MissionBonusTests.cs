using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The mission reward bonus (docs/server.md#mission-reward-bonus): a mission pays and shows the bonus running when its objective was met, with its base and event on the wallet row.</summary>
public class MissionBonusTests : MissionTestBase
{
    internal const double T0 = 1_900_000_000;

    // a mission of 750 gm$ and 5 em$
    const string Big = """{"missions": [{"id": 1, "title": "Harvest a Test Deer", "dependencies": [], "rewards": [{"text": "750 gm$"}, {"text": "5 em$"}], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]}]}""";

    /// <summary>The payments of an account under this label, as (amount, base, the kind of its bonus event or null).</summary>
    internal static List<(double Amount, double? Base, string? Event)> Paid(State s, long account, string summary)
    {
        using var con = s.Store.Open(account);
        return [.. con.Rows("SELECT w.amount, w.base, e.kind FROM wallet_log w LEFT JOIN events_log e ON e.id = w.bonus_event WHERE w.account_id = $a AND w.summary = ? ORDER BY w.n", summary)
            .Select(r => (Convert.ToDouble(r[0]), r[1] is double b ? b : (double?)null, r[2] as string))];
    }

    State Hunted(string file, double clock, params State.GmBonus[] bonuses)
    {
        state = New(file, Big);
        state.Clock = () => clock;
        state.SetMissionBonuses(bonuses);
        ActivateAll();
        Launch();
        Hb(Shot(1));
        Assert.Equal("1", Completed());
        return state;
    }

    // the period is T0 until T0 + 100: from is included, until is not
    [Theory]
    [InlineData(-1, 750, 5)]
    [InlineData(0, 1500, 10)]
    [InlineData(99, 1500, 10)]
    [InlineData(100, 750, 5)]
    public void AMissionPaysItsGmAndEmTimesTheMultiplierInTheWindowOnly(int offset, double gm, double em)
    {
        Hunted($"bonus{offset}.db", T0 + offset, new State.GmBonus(2, T0, T0 + 100));
        var inside = gm != 750;
        Assert.Equal([(gm, (double?)750, inside ? "mission_bonus" : null)], Paid(state, ME, "gm$ reward"));
        Assert.Equal([(em, (double?)5, inside ? "mission_bonus" : null)], Paid(state, ME, "em$ reward"));
        using var con = state.Store.Open();
        var events = con.Rows("SELECT kind, applies_to, multiplier FROM events_log").Select(r => ((string)r[0], (string)r[1], Convert.ToDouble(r[2]))).ToList();
        Assert.Equal([("mission_bonus", "mission_reward", 2.0)], events);  // written whether the period runs now or not
    }

    [Fact]
    public void ThePagesShowTheBoostedAmountWithItsMarkOnlyWhileThePeriodRuns()
    {
        var fresh = New("pages.db", Big);  // a mission not completed yet: what it will pay
        fresh.Clock = () => T0;
        fresh.SetMissionBonuses([new(2, T0 - 10, T0 + 100)]);
        string Web(State s) => (string)s.WebMissions(ME)!["missions"]![0]!["reward"]!;
        string Game(State s) => string.Join(", ", Reply(s.ClientApplicationReply())["missions"]![0]!["rewards"]!.AsArray().Select(r => (string)r!["text"]!));
        Assert.Equal(("1500 gm$ (×2), 10 em$ (×2)", "1500 gm$ (×2), 10 em$ (×2)"), (Web(fresh), Game(fresh)));
        fresh.Clock = () => T0 + 100;  // the period is over
        Assert.Equal(("750 gm$, 5 em$", "750 gm$, 5 em$"), (Web(fresh), Game(fresh)));
    }

    [Fact]
    public void ADailiesOnlyPeriodLeavesACatalogueMissionAndItsPageAlone()
    {
        var fresh = New("dailies.db", Big);
        fresh.Clock = () => T0;
        fresh.SetMissionBonuses([new(2, T0 - 10, T0 + 100, DailiesOnly: true)]);
        Assert.Equal("750 gm$, 5 em$", (string)fresh.WebMissions(ME)!["missions"]![0]!["reward"]!);
        Assert.Equal([1.0, 2], new[] { fresh.MissionAt(T0).Multiplier, fresh.MissionAt(T0, State.Pays.Daily).Multiplier });
    }

    [Fact]
    public void ACompletedMissionShowsWhatItsCatalogueSaysWhileThePeriodRuns()
    {
        Hunted("done.db", T0, new State.GmBonus(2, T0, T0 + 100));
        Assert.Equal("750 gm$, 5 em$", (string)state.WebMissions(ME)!["missions"]![0]!["reward"]!);
    }

    [Fact]
    public void AnEndedPeriodWithNoFromHasNoKnownStartAndIsNotWritten()
    {
        state = New("ended.db", Big);
        state.Clock = () => T0;
        state.LoadMissionBonuses(Settings.ParseMissionRewardBonus(JsonNode.Parse("""[{"multiplier": 2, "until": "1970-01-01T00:00:01Z"}]"""), (long)T0));  // no `from`: it starts when it is read, after its end
        using var con = state.Store.Open();
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM events_log"));
        state.LoadMissionBonuses(Settings.ParseMissionRewardBonus(JsonNode.Parse("""[{"multiplier": 2, "from": "1970-01-01T00:00:00Z", "until": "1970-01-01T00:00:01Z"}]"""), (long)T0));  // with its `from` it is written, as a late confirmation needs it
        Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM events_log"));
    }

    [Fact]
    public void ABonusOfOnePointFiveRoundsTheShownAndThePaidAmountTheSame()
    {
        state = New("fraction.db", Big.Replace("750 gm$", "7 gm$"));
        state.Clock = () => T0;
        state.SetMissionBonuses([new(1.5, T0 - 10, T0 + 100)]);
        Assert.Equal("10 gm$ (×1.5), 8 em$ (×1.5)", (string)state.WebMissions(ME)!["missions"]![0]!["reward"]!);
        ActivateAll();
        Launch();
        Hb(Shot(1));
        Assert.Equal([(10.0, (double?)7, "mission_bonus")], Paid(state, ME, "gm$ reward"));  // 10.5 rounds to the even 10, as the harvest's gm$ do
        Assert.Equal([(8.0, (double?)5, "mission_bonus")], Paid(state, ME, "em$ reward"));  // 7.5 rounds to the even 8
    }
}
