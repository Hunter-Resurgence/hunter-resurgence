using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

// The one-time special rewards of the Hard daily missions of one streak (#1518), on the table of the real facts file.
public class SpecialRewardTests : StateTestBase
{
    static readonly DateOnly D0 = new(2031, 3, 10);
    static readonly long[] RewardItems = [1100, 1101, 1102, 1103, 1104];

    // one Hard template; the streak's day 16, 32, ... is Hard, as in the real cycle
    static readonly Facts SpecialFacts = Facts.Parse("""
        {"format": 1,
         "daily_missions": {
          "cycle": [1, 1, 1, 2, 1, 1, 1, 2, 1, 1, 1, 2, 1, 1, 1, 3],
          "difficulties": [
           {"id": 1, "title": "Easy", "alias": "EASY", "cooldown": 30, "color": "green", "reward_id": 130, "reward": 100},
           {"id": 2, "title": "Medium", "alias": "MEDIUM", "cooldown": 20, "color": "blue", "reward_id": 131, "reward": 500},
           {"id": 3, "title": "Hard", "alias": "HARD", "cooldown": 10, "color": "red", "reward_id": 132, "reward": 1000}],
          "templates": [{"id": 14, "difficulty": 3, "title": "Spot a male Test Deer", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["Spot a male Test Deer"]}],
          "special_rewards": #}}
        """.Replace("#", JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")))!["daily_missions"]!["special_rewards"]!.ToJsonString()));

    int individual = 100;

    public SpecialRewardTests()
    {
        state = New();
        On(D0);
    }

    State New(Facts? facts = null, params long[] missing)
    {
        var app = DailyMissionTests.Application();
        foreach (var id in RewardItems.Except(missing))
            app["items"]!.AsArray().Add(O($$$"""{"id": {{{id}}}, "name": "Reward {{{id}}}", "price": 0, "silver_price": 0, "notbuyable": 1, "inventory": {"slots": [], "weight": 0, "capacity": 0}, "fit": {}}"""));
        return new(Path.Combine(tmp, "state.db"), Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: facts ?? SpecialFacts);
    }

    void On(DateOnly date) => state.Clock = () => (date.DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber) * 86400.0 + 43200;

    void Sql(string sql, params object[] values)
    {
        using var con = state.Store.Open(ME);
        con.Exec(sql, values);
    }

    /// <summary>The account's row on the streak's `n`-th Hard day (1 first), undone, on `date`, as if the days before it were played.</summary>
    void HardDay(int n, DateOnly date)
    {
        On(date);
        state.DailyCalendarReply(ME);
        Sql("UPDATE daily_missions SET body = json_set(body, '$.day', ?, '$.date', ?, '$.done', json('false'), '$.objectives', json('[]'), '$.frozen', json('false'), '$.mission', 14) WHERE account_id = $a",
            16 * n - 1, date.ToString("yyyy-MM-dd"));
    }

    JsonArray Spot() => Reply(state.HeartbeatReply(ME, Events(
        O($$"""{"event": 7, "individual": {{++individual}}, "species": 1, "gender": 0, "weight_grams": 50000, "texture": 0}"""),
        O($$"""{"event": 11, "individual": {{individual}}, "milliseconds_viewed": 3000, "percentage": 80}"""))))["updates"]!.AsArray();

    double Em() => state.Wallet(ME)["em"]!.GetValue<double>();

    double Gm() => state.Wallet(ME)["gm"]!.GetValue<double>();

    List<T> Rows<T>(string sql)
    {
        using var con = state.Store.Open(ME);
        return [.. con.Rows(sql).Select(r => (T)r[0]!)];
    }

    long Count() => Rows<long>("SELECT json_extract(body, '$.hard') FROM daily_missions WHERE account_id = $a")[0];

    List<long> Items() => Rows<long>("SELECT item_id FROM items WHERE account_id = $a AND item_id BETWEEN 1100 AND 1104 ORDER BY guid");

    List<string> Trophies() => Rows<string>("SELECT json_extract(node, '$.image') FROM trophies WHERE account_id = $a AND source = '/v1/Trophy/list' ORDER BY CAST(id AS INTEGER)")
        .Select(i => i.Split('/')[^1].Replace(".png", "")).ToList();

    /// <summary>The special reward toasts waiting, taken with the next heartbeat.</summary>
    List<string> Toasts() => [.. Reply(state.HeartbeatReply(ME, Events()))["updates"]!.AsArray().Where(u => (long)u!["update"]! == 3)
        .Select(u => (string)u!["text"]!).Where(t => t.StartsWith("Special reward:", StringComparison.Ordinal))];

    [Fact]
    public void TestTheHardDaysOfOneStreakGiveEachStepOfTheTableOnceInOrder()
    {
        var em = Em();
        var got = new List<string>();
        for (var n = 1; n <= 31; n++)
        {
            HardDay(n, D0.AddDays(n));
            var before = (Em: Em(), Items: Items().Count, Trophies: Trophies().Count);
            Spot();
            var toast = Toasts();
            got.Add(string.Join('+', Items().Skip(before.Items).Select(i => i.ToString())
                .Concat(Trophies().Skip(before.Trophies))
                .Concat(Em() > before.Em ? [$"{Em() - before.Em} em"] : [])));
            Assert.Equal(n <= 30 ? 1 : 0, toast.Count);
        }
        string[] want = Enumerable.Repeat("50 em", 30).Append("").ToArray();
        foreach (var (n, reward) in new (int, string)[]
        {
            (5, "1100"), (6, "dm_special_trophy_3months"), (10, "daily_missions_special_reward_hard_10"), (11, "1101"), (12, "dm_special_trophy_6months"), (15, "1103"),
            (20, "daily_missions_special_reward_hard_20"), (21, "1102"), (23, "dm_special_trophy_12months"), (29, "1104"), (30, "daily_missions_special_reward_hard_30"),
        })
            want[n - 1] = reward;
        Assert.Equal(want, got);
        Assert.Equal(em + 19 * 50, Em());
    }

    [Fact]
    public void TestAStepSendsTheBalanceTheItemAndAToastThatNamesIt()
    {
        HardDay(1, D0);
        var em = Em();
        var balance = Spot().Single(u => (long)u!["update"]! == 15 && (string)u["type"]! == "em")!;
        Assert.Equal(em + 50, (double)balance["amount"]!);
        Assert.Equal(["Special reward: 50 em$."], Toasts());
        for (var n = 2; n <= 5; n++)
        {
            HardDay(n, D0.AddDays(n));
            Spot();
        }
        var next = Reply(state.HeartbeatReply(ME, Events()))["updates"]!.AsArray();
        Assert.Contains(next, u => (long)u!["update"]! == 10 && (long)u["items"]!["items"]![0]!["item_id"]! == 1100);
        Assert.Contains(next, u => (long)u!["update"]! == 3 && (string)u["text"]! == "Special reward: Reward 1100.");
    }

    [Fact]
    public void TestANewStreakCountsAgainAndPaysOnlyAboveTheHighestStepRewarded()
    {
        for (var n = 1; n <= 4; n++)
        {
            HardDay(n, D0.AddDays(n));
            Spot();
        }
        Toasts();
        On(D0.AddDays(10));  // days were skipped: the streak broke
        state.DailyCalendarReply(ME);
        var em = Em();
        for (var n = 1; n <= 4; n++)
        {
            HardDay(n, D0.AddDays(10 + n));
            Spot();
            Assert.Equal(n, Count());
        }
        Assert.Equal(em, Em());
        Assert.Empty(Toasts());
        HardDay(5, D0.AddDays(15));  // the next date: the streak goes on
        Spot();
        Assert.Equal([1100L], Items());
    }

    [Theory]
    [InlineData(false, false, 2)]  // the one Hard day completed here is taken as this streak's
    [InlineData(true, false, 1)]  // the wallet shows it was an earlier streak's
    [InlineData(true, true, 2)]  // unless a Resume Streak card was got here: the streak may be older than its day says
    public void TestARunningStreakStartsFromTheHardDaysItDidAndPaysNoneOfThemAfterwards(bool earlierRow, bool card, long step)
    {
        HardDay(2, D0);  // the streak's day 32, the 16th one was played
        Sql("UPDATE daily_missions SET body = json_set(json_remove(body, '$.hard'), '$.days', json('{\"3\": 1}')) WHERE account_id = $a");
        if (earlierRow)
            Sql("INSERT INTO wallet_log (account_id, ts, currency, amount, after, summary, item_ids, base) VALUES ($a, 1, 'gm', 1000, 1000, 'Reward for Daily Mission', '[]', 1000)");
        if (card)
            Sql("INSERT INTO wallet_log (account_id, ts, currency, amount, after, summary, item_ids, base) VALUES ($a, 1, 'em', -200, 0, 'Payment', '[1051]', -200)");
        var em = Em();
        Spot();
        Assert.Equal(step, Count());
        Assert.Equal(em + 50, Em());  // this day's step only
    }

    [Fact]
    public void TestARestoreThatDropsARewardGivesNoSecondOne()
    {
        HardDay(5, D0);
        Sql("UPDATE daily_missions SET body = json_set(body, '$.hard', 4) WHERE account_id = $a");
        Spot();
        Toasts();
        using (var con = state.Store.Open(ME))
            PlayerRows.ClearModel(con);  // a restore of a backup zip
        HardDay(5, D0.AddDays(1));
        Sql("UPDATE daily_missions SET body = json_set(body, '$.hard', 4) WHERE account_id = $a");
        Spot();
        Assert.Empty(Items());
        Assert.Empty(Toasts());
    }

    /// <summary>The account's row as a server without the special rewards left it, with `days` Hard days completed, then this server's first start on that database.</summary>
    void FirstStartOnARowWith(int days)
    {
        Sql("""UPDATE daily_missions SET body = json_set(json_remove(body, '$.hard', '$.hard_paid'), '$.days."3"', ?) WHERE account_id = $a""", days);
        Sql("DELETE FROM schema_marks WHERE version = 1518");
        state = New();
    }

    long? Paid() => Rows<object>("SELECT json_extract(body, '$.hard_paid') FROM daily_missions WHERE account_id = $a")[0] as long?;

    [Fact]
    public void TestAStreakRunningAtTheFirstStartPaysItsNextStepAsBefore()
    {
        HardDay(1, D0);
        Spot();
        Sql("UPDATE wallet_log SET ts = ? WHERE account_id = $a", (long)state.Clock());  // the wallet's rows carry the real time, not the test's
        FirstStartOnARowWith(1);
        On(D0.AddDays(1));
        state.DailyCalendarReply(ME);  // read while the streak runs
        var em = Em();
        HardDay(2, D0.AddDays(2));
        Spot();
        Assert.Equal(em + 50, Em());
    }

    [Fact]
    public void TestANewStreakDoesNotPayTheStepPaidByHandAgain()
    {
        HardDay(1, D0);
        Spot();
        Toasts();
        FirstStartOnARowWith(1);
        var em = Em();
        HardDay(1, D0.AddDays(17));  // the streak broke: a new one
        Spot();
        Assert.Equal(em, Em());
        Assert.Empty(Toasts());
        HardDay(2, D0.AddDays(18));
        Spot();
        Assert.Equal(em + 50, Em());
    }

    [Fact]
    public void TestALaterStartMarksNothingMore()
    {
        HardDay(1, D0);
        FirstStartOnARowWith(1);
        Sql("""UPDATE daily_missions SET body = json_set(body, '$.days."3"', 3) WHERE account_id = $a""");  // Hard days done since, on an older server
        state = New();
        Assert.Equal(1, Paid());
        Sql("UPDATE daily_missions SET body = json_remove(body, '$.hard_paid') WHERE account_id = $a");
        state = New();
        Assert.Null(Paid());
    }

    [Theory]
    [InlineData(false)]  // a backup zip, an import, their undo
    [InlineData(true)]   // an archive claim
    public void TestARestoreBeforeTheFirstReadKeepsTheDaysPaidByHand(bool claim)
    {
        HardDay(1, D0);
        FirstStartOnARowWith(1);
        using (var con = state.Store.Open(ME))
            PlayerRows.ClearModel(con, claim: claim);
        Toasts();
        HardDay(1, D0.AddDays(1));
        Spot();
        Assert.Empty(Toasts());  // the step is not rewarded again
        Assert.Equal(1, Paid());
    }

    [Fact]
    public void TestAnAccountDeletedAndMadeAgainStartsFromStepOne()
    {
        HardDay(1, D0);
        FirstStartOnARowWith(1);
        state.Store.DeleteAccount(ME);
        state = New();
        var em = Em();
        HardDay(1, D0.AddDays(1));
        Spot();
        Assert.Equal(em + 50, Em());
    }

    [Fact]
    public void TestAnAccountWithoutAnEmWalletStillGetsTheStepItIsMarkedFor()
    {
        HardDay(1, D0);
        Sql("DELETE FROM wallet WHERE account_id = $a AND currency = 'em'");
        Spot();
        Assert.Equal(50, Em());
    }

    [Fact]
    public void TestResumeStreakKeepsTheCountForTheNextHardDay()
    {
        for (var n = 1; n <= 4; n++)
        {
            HardDay(n, D0.AddDays(n));
            Spot();
        }
        On(D0.AddDays(10));
        state.DailyCalendarReply(ME);
        Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 900, 1051, 0, '{}', NULL)");
        Assert.True(state.DailyResume(ME));
        HardDay(5, D0.AddDays(11));
        Spot();
        Assert.Equal([1100L], Items());
    }

    [Fact]
    public void TestACountAnOlderServerLeftBehindDoesNotReachANewStreak()
    {
        HardDay(5, D0);
        Sql("UPDATE daily_missions SET body = json_set(body, '$.hard', 4, '$.day', 15) WHERE account_id = $a");  // a new streak at its first Hard day, with the old one's count
        Spot();
        Assert.Empty(Items());
    }

    [Fact]
    public void TestAnItemOrATrophyTheAccountHasIsNotGivenAgainButStillNamed()
    {
        HardDay(5, D0);
        Sql("UPDATE daily_missions SET body = json_set(body, '$.hard', 4) WHERE account_id = $a");
        Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 900, 1100, 3, '{}', NULL)");  // equipped
        Spot();
        Assert.Equal([1100L], Items());
        Assert.Equal(["Special reward: Reward 1100."], Toasts());

        HardDay(6, D0.AddDays(1));
        Sql("""INSERT INTO trophies (account_id, source, id, node) VALUES ($a, '/v1/Trophy/list', '7', '{"id": 7, "trophy_id": 1342, "name": "A restored one", "image": "x.png"}')""");
        Spot();
        Assert.Single(Trophies());
        Assert.Equal(["Special reward: 3 Months of Daily Missions - Trophy."], Toasts());
    }

    [Fact]
    public void TestAReplayedHeartbeatAndTwoAtOnceGiveAStepOnce()
    {
        HardDay(1, D0);
        var em = Em();
        var replies = new JsonArray[4];
        Parallel.For(0, 4, i => replies[i] = Spot());
        var all = replies.Append(Spot()).Append(Reply(state.HeartbeatReply(ME, Events()))["updates"]!.AsArray()).SelectMany(u => u);
        Assert.Equal(em + 50, Em());
        Assert.Single(all, u => (long)u!["update"]! == 3 && ((string)u["text"]!).StartsWith("Special reward:", StringComparison.Ordinal));
    }

    [Fact]
    public void TestAFailedWriteLeavesNeitherTheRewardNorItsMarkAndTheReplayGivesItOnce()
    {
        HardDay(5, D0);
        Sql("UPDATE daily_missions SET body = json_set(body, '$.hard', 4) WHERE account_id = $a");
        var (em, gm) = (Em(), Gm());
        Sql("CREATE TRIGGER crash BEFORE UPDATE ON daily_missions WHEN json_extract(NEW.body, '$.done') BEGIN SELECT RAISE(ABORT, 'crash'); END");
        Assert.ThrowsAny<Exception>(() => Spot());
        Assert.Empty(Items());
        Assert.Equal((em, gm), (Em(), Gm()));
        Sql("DROP TRIGGER crash");
        Spot();
        Spot();
        Assert.Equal([1100L], Items());
        Assert.Equal(gm + 1400, Gm());  // the 80th day: 1000 gm$ and 10 % for each of 4 cycles
    }

    [Fact]
    public void TestADayJudgedAfterTheDateChangedGivesTheStepOnce()
    {
        HardDay(1, D0);
        Sql("UPDATE daily_missions SET body = json_set(body, '$.done', json('true')) WHERE account_id = $a");
        Spot();  // stored, not counted
        Sql("UPDATE daily_missions SET body = json_set(body, '$.done', json('false'), '$.since', 0, '$.from', 0) WHERE account_id = $a");
        var em = Em();
        On(D0.AddDays(1));
        state.DailyCalendarReply(ME);
        state.DailyCalendarReply(ME);
        Assert.Equal(em + 50, Em());
    }

    [Fact]
    public void TestAResumeKeepsTheCountPaysNoStepAgainAndPaysAStepTheTwoStreaksReachTogether()
    {
        // every day Hard: the new streak has Hard days within the 14 dates the broken one is resumable
        state = New(facts: Facts.Parse("""
            {"format": 1,
             "daily_missions": {"cycle": [3], "difficulties": [{"id": 3, "title": "Hard", "alias": "HARD", "cooldown": 10, "color": "red", "reward_id": 132, "reward": 1000}],
              "templates": [{"id": 14, "difficulty": 3, "title": "Spot a male Test Deer", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["Spot a male Test Deer"]}],
              "special_rewards": #}}
            """.Replace("#", JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")))!["daily_missions"]!["special_rewards"]!.ToJsonString())));
        var (em, gm) = (Em(), Gm());
        for (var day = 0; day < 3; day++)
        {
            On(D0.AddDays(day));
            Spot();
        }
        for (var day = 5; day < 7; day++)  // broken; a new streak of 2 Hard days, which repeat steps 1 and 2
        {
            On(D0.AddDays(day));
            Spot();
        }
        Assert.Equal((em + 150, gm + 5400, 2L), (Em(), Gm(), Count()));  // every day of this cycle pays 10 % more: 1000, 1100, 1200, then 1000, 1100
        Assert.Empty(Items());
        Assert.True(state.GrantItems(ME, 1051, 1));
        Assert.True(state.DailyResume(ME));
        // 5 Hard days in one streak now: step 4 (50 em$) and step 5 (the cap) are due, no earlier one
        Assert.Equal((em + 200, gm + 5400, 5L), (Em(), Gm(), Count()));
        Assert.Equal([1100L], Items());
        On(D0.AddDays(7));
        Spot();
        Assert.Equal(6L, Count());
        Assert.Equal(gm + 5400 + 1500, Gm());  // the 6th day of the one streak
        Assert.Equal([1100L], Items());
    }

    [Fact]
    public void TestAnItemTheCatalogueLacksLeavesTheDaysRewardPaid()
    {
        state = New(missing: 1100);
        HardDay(5, D0);
        Sql("UPDATE daily_missions SET body = json_set(body, '$.hard', 4) WHERE account_id = $a");
        var gm = Gm();
        Spot();
        Assert.Equal(gm + 1400, Gm());  // the 80th day: 1000 gm$ and 10 % for each of 4 cycles
        Assert.Empty(Items());
        Assert.Empty(Toasts());
    }

    [Fact]
    public void TestTheWebsiteShowsTheNextStepThatPaysAndTheHardMissionsLeft()
    {
        List<string> Rewards() => [.. state.WebDaily(ME)!["missions"]!.AsArray().SelectMany(m => m!["rewards"]!.AsArray()).Select(r => (string)r!)];
        HardDay(1, D0);
        Assert.Contains("Next special reward: 50 em$. Hard missions to go: 1.", Rewards());
        Sql("UPDATE daily_missions SET body = json_set(body, '$.hard_paid', 4) WHERE account_id = $a");  // an earlier streak got 4
        Assert.Contains("Next special reward: Reward 1100. Hard missions to go: 5.", Rewards());
        Spot();
        Assert.Contains("Next special reward: Reward 1100. Hard missions to go: 4.", Rewards());
    }
}
