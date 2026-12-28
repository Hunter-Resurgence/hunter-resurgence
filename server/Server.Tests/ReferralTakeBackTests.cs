using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>`admin referral take-back` (#2678, docs/server.md#referrals). The clock is the real one here: the wallet's rows and the purchases are stamped with it.</summary>
public partial class ReferralTests
{
    const string Steps = """{"tiers": [{"recruits": 1, "reward": {"gm": 100, "items": [{"id": 3, "count": 1}]}}, {"recruits": 2, "reward": {"em": 20, "items": [{"id": 2, "count": 1}]}}, {"recruits": 3, "reward": {"gm": 300, "items": [{"id": 9, "count": 1}]}}]}""";

    void RealClock() => state.Clock = () => Math.Floor(Py.Now());

    void Run(long account, string sql, params object?[] args)
    {
        using var con = state.Store.Open(account);
        con.Exec(sql, args);
    }

    void Money(long account, string currency, int amount) => Run(account, "UPDATE wallet SET amount = ? WHERE account_id = $a AND currency = ?", amount, currency);

    void Buy(long account, long item) => Assert.NotNull(state.WebBuy(account, item, false, 1));

    void Counted(long recruit, long recruiter)
    {
        Recruit(recruit, recruiter);
        Qualify(recruit);
        Status(recruiter);
        Age(recruiter);
    }

    /// <summary>Everything paid, bought and taken so far happened 100 s earlier: two real steps are never written in the same moment.</summary>
    void Age(long account)
    {
        Run(account, "UPDATE wallet_log SET ts = ts - 100 WHERE account_id = $a");
        Run(account, "UPDATE referral_payouts SET paid_ts = paid_ts - 100 WHERE recruiter_id = $a");
        Run(account, "UPDATE purchases SET ts = ts - 100 WHERE account_id = $a");
    }

    /// <summary>`count` new recruits of `recruiter`, each counted, and so each step of <see cref="Steps"/> they reach paid, before the next enters.</summary>
    long[] CountedRecruits(long recruiter, int count)
    {
        var recruits = Enumerable.Range(1, count).Select(i => Account($"recruit{i}")).ToArray();
        foreach (var recruit in recruits) Counted(recruit, recruiter);
        return recruits;
    }

    [Fact]
    public void ATakeBackCancelsTheNamedRecruitsAndTakesOnlyWhatTheOthersDoNotReach()
    {
        RealClock();
        Referral(Steps);
        var a = Account("alice");
        var r = CountedRecruits(a, 3);
        var (gm, em) = (Gm(a), Em(a));
        var (loose, refill, hidden) = (Owned(a, 3), Owned(a, 2), Owned(a, 9));
        var told = Notices(a).Length;

        var (refused, dry) = state.TakeBackReferrals(a, [r[1], r[2]], false);
        Assert.Null(refused);
        Assert.Contains("  tier 1: 100 gm$, 1 x Test Loose: kept", dry);
        Assert.Contains("  tier 2: 20 em$, 1 x Test Refill: goes", dry);
        Assert.Contains("  tier 3: 300 gm$, 1 x Test Hidden: goes", dry);
        Assert.Equal((gm, em, refill, hidden, told), (Gm(a), Em(a), Owned(a, 2), Owned(a, 9), Notices(a).Length));  // a dry run writes nothing
        Assert.Equal(3, (int)Status(a)["countedCount"]!);

        Assert.Null(state.TakeBackReferrals(a, [r[1], r[2]], true).Refused);
        Assert.Equal((gm - 300, em - 20), (Gm(a), Em(a)));
        Assert.Equal((loose, refill - 1, hidden - 1), (Owned(a, 3), Owned(a, 2), Owned(a, 9)));
        Assert.Equal(1, (int)Status(a)["countedCount"]!);
        Assert.Equal("Referrals cancelled: 2. Accounts made only to collect referral rewards do not count as recruits. This is not a ban. "
            + "Taken back from what those referrals earned you: 20 em$, 300 gm$, 1 x Test Refill and 1 x Test Hidden.", Notices(a)[^1]);

        // the cancelled ones: no other code, and their own takes nobody; the other recruit stays as he was
        var late = Account("dave");
        Assert.Equal("closed", state.EnterReferralCode(late, Code(r[1])).Status);
        Assert.Equal("already", state.EnterReferralCode(r[1], Code(late)).Status);
        Assert.Equal((true, false, false), ((bool)Status(r[1])["stopped"]!, (bool)Status(r[0])["stopped"]!, (bool)Status(a)["stopped"]!));

        var (again, second) = state.TakeBackReferrals(a, [r[1], r[2]], true);
        Assert.Null(again);
        Assert.Equal("nothing to do", second[^1]);
        state.PayReferralMilestones(true);
        Status(a);
        Assert.Equal((gm - 300, em - 20, hidden - 1), (Gm(a), Em(a), Owned(a, 9)));

        // enough real recruits reach the steps again, once
        Counted(Account("erin"), a);
        Counted(Account("frank"), a);
        Status(a);
        Assert.Equal((gm, em, refill, hidden), (Gm(a), Em(a), Owned(a, 2), Owned(a, 9)));
    }

    [Fact]
    public void WithTheRewardsLeftToHimTheRecruitsAreCancelledAndTheStepsAreNotPaidAgain()
    {
        RealClock();
        Referral(Steps);
        var a = Account("alice");
        var r = CountedRecruits(a, 3);
        var had = (Gm(a), Em(a), Owned(a, 3), Owned(a, 2), Owned(a, 9));
        var told = Notices(a).Length;
        const string Message = "Referrals cancelled: 2. Accounts made only to collect referral rewards do not count as recruits. This is not a ban. You keep the rewards you already got.";

        var (refused, dry) = state.TakeBackReferrals(a, [r[1], r[2]], false, keepRewards: true);
        Assert.Null(refused);
        Assert.Contains("total: nothing is taken: he keeps what he was paid, and those steps are not paid again", dry);
        Assert.DoesNotContain(dry, l => l.Contains("goes", StringComparison.Ordinal));
        Assert.Contains($"message to him: {Message}", dry);
        Assert.Equal((3, told), ((int)Status(a)["countedCount"]!, Notices(a).Length));

        Assert.Null(state.TakeBackReferrals(a, [r[1], r[2]], true, keepRewards: true).Refused);
        var status = Status(a);
        Assert.Equal(1, (int)status["countedCount"]!);
        Assert.All(status["tiers"]!.AsArray(), t => Assert.True((bool)t!["reached"]!));
        Assert.Equal("closed", state.EnterReferralCode(Account("dave"), Code(r[1])).Status);

        Counted(Account("erin"), a);
        Counted(Account("frank"), a);
        state.PayReferralMilestones(true);
        Assert.Equal(3, (int)Status(a)["countedCount"]!);
        Assert.Equal(had, (Gm(a), Em(a), Owned(a, 3), Owned(a, 2), Owned(a, 9)));
        Assert.Equal(Message, Assert.Single(Notices(a)[told..], n => n.StartsWith("Referrals cancelled", StringComparison.Ordinal)));
    }

    [Fact]
    public void MissingMoneyComesFromWhatWasBoughtSinceAndNeverFromMoneyHeHadAllAlong()
    {
        RealClock();
        Referral(Steps);
        var a = Account("alice");
        var (loose, refill) = (Owned(a, 3), Owned(a, 2));
        Money(a, "em", 100);
        Buy(a, 3);  // before the first payment
        var r = CountedRecruits(a, 3);
        Money(a, "em", 45);
        Buy(a, 3);
        Buy(a, 16);
        Buy(a, 17);  // dearer than what is missing
        var gm = Gm(a);
        Run(a, "UPDATE items SET units = 2 WHERE account_id = $a AND item_id = 2");  // the refill of the reward was used

        var (refused, report) = state.TakeBackReferrals(a, r, true);
        Assert.Null(refused);
        Assert.Equal((gm - 400, 0d), (Gm(a), Em(a)));
        Assert.Equal((loose + 2, refill + 1, 0, 0, 1), (Owned(a, 3), Owned(a, 2), Owned(a, 9), Owned(a, 16), Owned(a, 17)));
        Assert.Contains("  let go: 5 em$", report);
        Assert.Contains(report, l => l.StartsWith("  let go: 1 x Test Loose: he also bought it", StringComparison.Ordinal));
        Assert.Contains(report, l => l.StartsWith("  let go: 1 x Test Refill", StringComparison.Ordinal));
        Assert.EndsWith("400 gm$, 1 x Test Hidden, Test Consumable (bought for 10 em$) and Test Loose (bought for 5 em$).", Notices(a)[^1]);
    }

    /// <summary>He had money before the first reward, spent the reward, and earned nothing: what is left is the money he had all along. A purchase in the same second as the payment counts as before it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MoneyHeHadBeforeStaysAndAPurchaseOfThatSecondIsNotTaken(bool sameSecond)
    {
        RealClock();
        Referral("""{"tiers": [{"recruits": 1, "reward": {"em": 20}}]}""");
        var a = Account("alice");
        Money(a, "em", 100);
        var r = CountedRecruits(a, 1);
        Buy(a, 16);  // 10 em$
        if (sameSecond)
            Run(a, "UPDATE purchases SET ts = (SELECT MIN(ts) FROM wallet_log WHERE account_id = $a AND summary = ?) WHERE account_id = $a", State.ReferralSummary);

        Assert.Null(state.TakeBackReferrals(a, r, true).Refused);
        // the lowest he had since just before the payment is 100: 10 of the 20 are above it
        Assert.Equal((100d, sameSecond ? 1 : 0), (Em(a), Owned(a, 16)));
    }

    /// <summary>One `pay-qualified` run writes both steps in one moment: which row paid which is not on record.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]  // a restore has replaced the wallet since
    public void StepsPaidInOneMomentGoOnlyTogether(int cancelled, bool restored)
    {
        RealClock();
        Referral("{}");
        var a = Account("alice");
        var r = CountedRecruits(a, 2);
        Referral("""{"tiers": [{"recruits": 1, "reward": {"em": 20}}, {"recruits": 2, "reward": {"gm": 100}}]}""");
        state.PayReferralMilestones(true);
        var (gm, em) = (Gm(a), Em(a));
        if (restored)
            Run(a, "INSERT INTO restore_audit (account_id, ts, zip_sha256, mode, report) VALUES ($a, ?, '', 'full', 'account: profile replaced')", (long)Py.Now() + 1);

        var (refused, report) = state.TakeBackReferrals(a, r[..cancelled], true);
        Assert.Null(refused);
        // with one cancelled, tier 1 stays (the highest step on record minus one), so nothing of the pair is taken; with both, everything goes
        var taken = cancelled == 2 && !restored;
        Assert.Equal((taken ? gm - 100 : gm, taken ? em - 20 : em), (Gm(a), Em(a)));
        if (cancelled == 1) Assert.Contains(report, l => l.EndsWith("paid in one go with tier 1, so it cannot be told apart", StringComparison.Ordinal));
        // what was let go stays let go
        if (cancelled == 1)
        {
            Assert.Null(state.TakeBackReferrals(a, r, true).Refused);
            Assert.Equal((gm, em), (Gm(a), Em(a)));
        }
    }

    [Fact]
    public void AStepPaidTogetherWithHisWelcomeRewardIsLetGo()
    {
        RealClock();
        Referral("""{"recruit_reward": {"gm": 7}, "tiers": [{"recruits": 1, "reward": {"gm": 100}}]}""");
        var a = Account("alice");
        Recruit(a, Account("zed"));
        var recruit = Account("recruit1");
        Recruit(recruit, a);
        Qualify(recruit);
        Status(a);
        var gm = Gm(a);

        var (_, report) = state.TakeBackReferrals(a, [recruit], true);
        Assert.Equal(gm, Gm(a));
        Assert.Contains(report, l => l.Contains("paid in one go with his own welcome reward", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("bought", "he also bought it")]
    [InlineData("given", "something else gave it to him too")]
    [InlineData("restored", "a restored backup may have brought it")]
    [InlineData("unrecorded", "he holds more of it than these rewards gave")]
    public void ARewardItemAnythingElseCouldHaveGivenHimStays(string source, string why)
    {
        RealClock();
        Referral("""{"tiers": [{"recruits": 1, "reward": {"items": [{"id": 3, "count": 1}]}}]}""");
        var a = Account("alice");
        var r = CountedRecruits(a, 1);
        if (source == "bought")
        {
            Money(a, "em", 100);
            Buy(a, 3);
        }
        else if (source == "restored")
            Run(a, "INSERT INTO restore_audit (account_id, ts, zip_sha256, mode, report) VALUES ($a, 1, '', 'merge', '')");
        else
        {
            if (source == "given") Assert.True(state.GrantItems(a, 3));
            else Run(a, "INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 9999, 3, 0, '{}', NULL)");
        }
        var held = Owned(a, 3);

        var (_, report) = state.TakeBackReferrals(a, r, true);
        Assert.Equal(held, Owned(a, 3));
        Assert.Contains(report, l => l.Contains($"Test Loose: {why}", StringComparison.Ordinal));
    }

    [Fact]
    public void AnEquippedOrPlacedRewardItemGoesAndTheRackSlotItLeftIsOnRecord()
    {
        RealClock();
        Referral("""{"tiers": [{"recruits": 1, "reward": {"items": [{"id": 9, "count": 1}]}}]}""");
        var a = Account("alice");
        var r = CountedRecruits(a, 1);
        Run(a, "UPDATE items SET slot = 1, metadata = '{\"position\": [1, 2, 3]}' WHERE account_id = $a AND item_id = 9");
        Run(a, "INSERT INTO lodges (account_id, n, source, id, node) VALUES ($a, 900, '/game/user/lodges', '900', '{\"weapon_slots\": [{\"weapon_id\": 9}]}')");

        Assert.Null(state.TakeBackReferrals(a, r, true).Refused);
        Assert.Equal(0, Owned(a, 9));
        using var con = state.Store.Open(a);
        var record = (string)con.Scalar("SELECT record FROM referral_takebacks WHERE account_id = $a")!;
        Assert.Contains("weapon_id", (string)JsonNode.Parse(record)!["lodges"]![0]!["node"]!);
        Assert.NotEmpty(JsonNode.Parse(record)!["takenRows"]!.AsArray());
    }

    /// <summary>Tiers 1, 3 and 5 with five counted recruits, four cancelled: in any commands, with or without their rewards left to him (`k`), never more goes than in one command.</summary>
    [Theory]
    [InlineData("4")]
    [InlineData("2,2")]
    [InlineData("1,3")]
    [InlineData("3,1")]
    [InlineData("1,1,1,1")]
    [InlineData("1,2,1")]
    [InlineData("2k,2")]
    [InlineData("1k,1,2")]
    [InlineData("1,1k,2")]
    [InlineData("2,2k")]
    public void SeveralCommandsNeverTakeMoreThanOne(string commands)
    {
        RealClock();
        Referral("""{"weekly_cap": 100, "tiers": [{"recruits": 1, "reward": {"gm": 10}}, {"recruits": 3, "reward": {"gm": 30}}, {"recruits": 5, "reward": {"gm": 50}}]}""");
        var a = Account("alice");
        var r = CountedRecruits(a, 5);
        var gm = Gm(a);

        var next = 1;
        foreach (var command in commands.Split(','))
        {
            var count = command[0] - '0';
            Assert.Null(state.TakeBackReferrals(a, r[next..(next + count)], true, keepRewards: command.EndsWith('k')).Refused);
            next += count;
        }
        // one command: tiers 3 and 5 go (80 gm$), tier 1 stays
        if (commands.Contains('k')) Assert.InRange(gm - Gm(a), 0, 80);
        else Assert.Equal(80, gm - Gm(a));
        Assert.True((bool)Status(a)["tiers"]![0]!["reached"]!);
    }

    [Fact]
    public void ARevokeHasTakenTheMoneyAlreadySoNoneIsTakenAgain()
    {
        RealClock();
        Referral("""{"tiers": [{"recruits": 1, "reward": {"gm": 100}}]}""");
        var a = Account("alice");
        var r = CountedRecruits(a, 1);
        Run(a, "INSERT INTO restore_repairs (account_id, payment, ts, given) VALUES ($a, 0, ?, 0)", (long)Py.Now());
        var gm = Gm(a);

        Assert.Null(state.TakeBackReferrals(a, r, true).Refused);
        Assert.Equal(gm, Gm(a));
    }

    [Fact]
    public void DiscordAndExtraRewardsGoWithTheStepsNobodyElseReaches()
    {
        RealClock();
        Referral("""
            {"weekly_cap": 100, "tiers": [{"recruits": 1, "reward": {"gm": 10}}], "extra_recruit_reward": {"gm": 7},
             "discord_milestones": [{"recruits": 1, "reward": {"em": 5}}], "extra_discord_reward": {"em": 3}}
            """);
        var a = Account("alice");
        long[] r = [Account("recruit1"), Account("recruit2")];
        foreach (var recruit in r)
        {
            Recruit(recruit, a);
            Link(recruit);
            Qualify(recruit);
            Status(a);
            Age(a);
        }
        var (gm, em) = (Gm(a), Em(a));

        var (_, report) = state.TakeBackReferrals(a, [r[1]], true);
        Assert.Equal((gm - 7, em - 3), (Gm(a), Em(a)));
        Assert.Contains(report, l => l.StartsWith("  tier 1 and discord 1", StringComparison.Ordinal) && l.EndsWith(": kept", StringComparison.Ordinal));
    }

    [Fact]
    public void ACancelledAccountIsPaidNothingAsARecruiter()
    {
        RealClock();
        Referral(Steps);
        var a = Account("alice");
        var r = CountedRecruits(a, 1);
        var theirs = Account("theirs");
        Recruit(theirs, r[0]);
        Assert.Null(state.TakeBackReferrals(a, r, true).Refused);
        var gm = Gm(r[0]);

        Qualify(theirs);
        Status(r[0]);
        state.PayReferralMilestones(true);
        Assert.Equal(gm, Gm(r[0]));
        using var con = state.Store.Open(r[0]);
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM referral_payouts WHERE recruiter_id = $a"));
    }

    [Fact]
    public void ATakeBackWaitsForTheHuntToEndAndOutlivesADeletedAccount()
    {
        RealClock();
        Referral(Steps);
        var a = Account("alice");
        var r = CountedRecruits(a, 1);
        Assert.Contains("did not enter the code", state.TakeBackReferrals(a, [r[0], Account("zed")], true).Refused);
        Run(a, "INSERT INTO expeditions (account_id, start_ts, last_seen, stats) VALUES ($a, ?, ?, ?)", Py.Now(), Py.Now(), HuntStats);
        Assert.Contains("is in a hunt", state.TakeBackReferrals(a, r, true).Refused);
        Assert.False((bool)Status(r[0])["stopped"]!);

        Run(a, "UPDATE expeditions SET end_ts = ? WHERE account_id = $a", Py.Now());
        Run(a, "UPDATE accounts SET launch_language = 'de' WHERE id = $a");
        Assert.Null(state.TakeBackReferrals(a, r, true).Refused);
        Assert.StartsWith("Stornierte Empfehlungen: 1. ", Notices(a)[^1]);

        state.Store.DeleteAccount(r[0]);
        var back = Account("recruit1");  // the same Steam id
        Assert.Equal("already", state.EnterReferralCode(back, Code(a)).Status);
        Assert.Equal("closed", state.EnterReferralCode(Account("late"), Code(back)).Status);
    }

    [Fact]
    public void OfTheLodgesRewardsGaveOnlyAnEmptyOneGoes()
    {
        var catalogue = (JsonObject)JsonNode.Parse(Catalogue)!;
        catalogue["items"]!.AsArray().Add((JsonNode)O("""{"id": 19, "name": "Test Lodge", "price": 5, "inventory": {}, "fit": {}}"""));
        state = Open(catalogue: catalogue, facts: Facts.Parse("""
            {"format": 1, "ranks": {"cap": 1000, "rows": [{"id": 1, "title": "One", "category": "animal", "species": 1}]},
             "trophy_lodge": {"lodges": [{"item": 19, "engine": 1, "name": "Test Lodge"}], "catalogue": {"lodge/1": {"item_define": "TEST_LODGE"}}}}
            """));
        RealClock();
        Referral("""{"tiers": [{"recruits": 1, "reward": {"items": [{"id": 19, "count": 1}]}}, {"recruits": 2, "reward": {"items": [{"id": 19, "count": 1}]}}]}""");
        var a = Account("alice");
        var r = CountedRecruits(a, 2);
        string[] Lodges()
        {
            using var con = state.Store.Open(a);
            return [.. con.Rows("SELECT DISTINCT id FROM lodges WHERE account_id = $a ORDER BY id").Select(row => (string)row[0])];
        }
        var made = Lodges();
        Assert.Equal(2, made.Length);
        Assert.Equal(200, state.SaveLodge(a, long.Parse(made[1]), """{"name": "mine", "animal_slots": [], "weapon_slots": []}"""u8.ToArray()));

        Assert.Null(state.TakeBackReferrals(a, r, true).Refused);
        Assert.Equal([made[1]], Lodges());
        Assert.Equal(1, Owned(a, 19));
    }
}
