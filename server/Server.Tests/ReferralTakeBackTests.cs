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
        var had = (Gm(a), Em(a), Owned(a, 3), Owned(a, 2), Owned(a, 9), Notices(a).Length);

        var (refused, dry) = state.TakeBackReferrals(a, [r[1], r[2]], false, keepRewards: true);
        Assert.Null(refused);
        Assert.Contains("total: nothing is taken: he keeps what he was paid, and those steps are not paid again", dry);
        Assert.DoesNotContain(dry, l => l.Contains("goes", StringComparison.Ordinal));
        Assert.Equal(3, (int)Status(a)["countedCount"]!);

        Assert.Null(state.TakeBackReferrals(a, [r[1], r[2]], true, keepRewards: true).Refused);
        var status = Status(a);
        Assert.Equal(1, (int)status["countedCount"]!);
        Assert.All(status["tiers"]!.AsArray(), t => Assert.True((bool)t!["reached"]!));
        Assert.Equal("closed", state.EnterReferralCode(Account("dave"), Code(r[1])).Status);

        Counted(Account("erin"), a);
        Counted(Account("frank"), a);
        state.PayReferralMilestones(true);
        Assert.Equal(3, (int)Status(a)["countedCount"]!);
        Assert.Equal(had, (Gm(a), Em(a), Owned(a, 3), Owned(a, 2), Owned(a, 9), Notices(a).Length));
    }

    [Fact]
    public void MissingMoneyComesFromWhatWasBoughtSinceNewestFirstAndNothingFromBefore()
    {
        RealClock();
        Referral(Steps);
        var a = Account("alice");
        var (loose, refill) = (Owned(a, 3), Owned(a, 2));
        Money(a, "em", 100);
        Buy(a, 3);  // before the first payment
        Run(a, "UPDATE purchases SET ts = ts - 100 WHERE account_id = $a");
        var r = CountedRecruits(a, 3);
        Money(a, "em", 45);
        Buy(a, 3);
        Buy(a, 16);
        Buy(a, 17);  // dearer than what is missing
        Money(a, "gm", 50);
        Run(a, "UPDATE items SET units = 2 WHERE account_id = $a AND item_id = 2");  // the refill of the reward was used

        var (refused, report) = state.TakeBackReferrals(a, r, true);
        Assert.Null(refused);
        Assert.Equal((0, 0), (Gm(a), Em(a)));
        Assert.Equal((loose + 1, refill + 1, 0, 0, 1), (Owned(a, 3), Owned(a, 2), Owned(a, 9), Owned(a, 16), Owned(a, 17)));
        Assert.Contains("  let go: 5 em$", report);
        Assert.Contains("  let go: 350 gm$", report);
        Assert.Contains(report, l => l.StartsWith("  let go: 1 x Test Refill", StringComparison.Ordinal));
        Assert.EndsWith(": 50 gm$, 1 x Test Loose, 1 x Test Hidden, Test Consumable (bought for 10 em$) and Test Loose (bought for 5 em$).", Notices(a)[^1]);
    }

    /// <summary>One `pay-qualified` run writes the em$ of one step right before the gm$ of the next, like one payment of both.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]  // a restore has replaced the wallet since
    public void StepsPaidInOneRunAreToldApart(bool restored)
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

        var (refused, report) = state.TakeBackReferrals(a, [r[1]], true);
        Assert.Null(refused);
        Assert.Contains("  tier 1: 20 em$: kept", report);
        Assert.Contains("  tier 2: 100 gm$: goes", report);
        Assert.Equal((restored ? gm : gm - 100, em), (Gm(a), Em(a)));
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
