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
        Run(account, "UPDATE referrals SET paid_ts = paid_ts - 100 WHERE recruiter_id = $a");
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
        Assert.Contains("  tier 1: 100 gm$, 1 x Test Loose: kept (no recruit cancelled now had counted when it was paid)", dry);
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

    [Theory]
    [InlineData(0)]
    [InlineData(4)]  // the mark is a few seconds off the payment's row
    public void AStepPaidTogetherWithHisWelcomeRewardIsLetGo(int off)
    {
        RealClock();
        Referral("""{"recruit_reward": {"gm": 7}, "tiers": [{"recruits": 1, "reward": {"gm": 100}}]}""");
        var a = Account("alice");
        Recruit(a, Account("zed"));
        var recruit = Account("recruit1");
        Recruit(recruit, a);
        Qualify(recruit);
        Status(a);
        Run(a, "UPDATE referrals SET welcome_ts = welcome_ts - ? WHERE recruit_id = $a", off);
        var gm = Gm(a);

        var (_, report) = state.TakeBackReferrals(a, [recruit], true);
        Assert.Equal(gm, Gm(a));
        Assert.Contains(report, l => l.Contains("paid in one go with what may be his own welcome reward", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("bought", "he also bought it")]
    [InlineData("given", "something else gave it to him too")]
    [InlineData("restored", "a restored backup brought him one")]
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
        {
            Run(a, "INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 9999, 3, 0, '{}', NULL)");
            Run(a, "INSERT INTO purchases (account_id, guid, item_id, currency, paid, ts, restored) VALUES ($a, 9999, 3, 'gm', 0, 1, 1)");
        }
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

    /// <summary>Tiers 1, 3 and 5 (10, 30, 50 gm$) with five counted recruits, all but the first cancelled, in one command or several, with or without their rewards left to him (`k`). Several never take more than one.
    /// Split up, a step can stay that one command takes (the recruits there are still reached it when the first of its supporters was cancelled).</summary>
    [Theory]
    [InlineData("4", 80)]
    [InlineData("3,1", 80)]
    [InlineData("1,3", 80)]
    [InlineData("1,2,1", 80)]
    [InlineData("2,2", 50)]
    [InlineData("1,1,1,1", 50)]
    [InlineData("2k,2", 0)]
    [InlineData("1k,1,2", 0)]
    [InlineData("1,1k,2", 50)]
    [InlineData("2,2k", 50)]
    [InlineData("4k,1", 0)]  // the first recruit too: what he was told he keeps stays
    public void SeveralCommandsNeverTakeMoreThanOne(string commands, int taken)
    {
        RealClock();
        Referral("""{"weekly_cap": 100, "tiers": [{"recruits": 1, "reward": {"gm": 10}}, {"recruits": 3, "reward": {"gm": 30}}, {"recruits": 5, "reward": {"gm": 50}}]}""");
        var a = Account("alice");
        var r = CountedRecruits(a, 5);
        long[] order = [.. r[1..], r[0]];
        var gm = Gm(a);

        var next = 0;
        foreach (var command in commands.Split(','))
        {
            var count = command[0] - '0';
            Assert.Null(state.TakeBackReferrals(a, order[next..(next + count)], true, keepRewards: command.EndsWith('k')).Refused);
            next += count;
        }
        Assert.Equal(taken, gm - Gm(a));
    }

    [Fact]
    public void RecruitsCountedAfterAStepWasPaidDoNotCountAgainstIt()
    {
        RealClock();
        Referral(Steps);
        var a = Account("alice");
        var real = CountedRecruits(a, 3);
        state.Store.DeleteAccount(real[0]);
        state.Store.DeleteAccount(real[1]);
        long[] later = [Account("late1"), Account("late2")];
        foreach (var recruit in later) Counted(recruit, a);
        var gm = Gm(a);

        var (_, report) = state.TakeBackReferrals(a, later, true);
        Assert.Equal(gm, Gm(a));
        Assert.Contains(report, l => l.StartsWith("  tier 3: ", StringComparison.Ordinal) && l.EndsWith(": kept (no recruit cancelled now had counted when it was paid)", StringComparison.Ordinal));
    }

    [Fact]
    public void DiscordMilestonesAreJudgedByTheLinkedRecruitsAlone()
    {
        RealClock();
        Referral("""
            {"weekly_cap": 100, "tiers": [{"recruits": 1, "reward": {"gm": 10}}, {"recruits": 3, "reward": {"gm": 30}}],
             "discord_milestones": [{"recruits": 1, "reward": {"em": 5}}, {"recruits": 2, "reward": {"em": 20}}]}
            """);
        var a = Account("alice");
        long[] r = [Account("recruit1"), Account("recruit2"), Account("recruit3")];
        foreach (var recruit in r)
        {
            Recruit(recruit, a);
            if (recruit != r[0]) Link(recruit);
            Qualify(recruit);
            Status(a);
            Age(a);
        }
        var (gm, em) = (Gm(a), Em(a));

        Assert.Null(state.TakeBackReferrals(a, [r[2]], true).Refused);
        Assert.Equal((gm - 30, em - 20), (Gm(a), Em(a)));
    }

    [Fact]
    public void AKeptDiscordMilestoneStaysReachedAndTheRecordsGoWithTheAccount()
    {
        RealClock();
        Referral("""{"discord_milestones": [{"recruits": 1, "reward": {"em": 5}}]}""");
        var a = Account("alice");
        var r = Account("recruit1");
        Recruit(r, a);
        Link(r);
        Qualify(r);
        Status(a);

        Assert.Null(state.TakeBackReferrals(a, [r], true, keepRewards: true).Refused);
        Assert.True((bool)Status(a)["discord"]!["milestones"]![0]!["reached"]!);

        state.Store.DeleteAccount(a);
        using var con = state.Store.Open(r);
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM referral_takebacks"));
    }

    [Fact]
    public void WithKeptRewardsAStepThatPaidNothingLeavesTheRecord()
    {
        RealClock();
        Referral("""{"tiers": [{"recruits": 1, "reward": null}, {"recruits": 2, "reward": null}]}""");
        var a = Account("alice");
        var r = CountedRecruits(a, 2);

        Assert.Null(state.TakeBackReferrals(a, [r[1]], true, keepRewards: true).Refused);
        using var con = state.Store.Open(a);
        Assert.Equal((1L, 1L), (con.Scalar("SELECT COUNT(*) FROM referral_payouts WHERE recruiter_id = $a"), con.Scalar("SELECT MAX(recruits) FROM referral_payouts WHERE recruiter_id = $a")));
    }

    [Fact]
    public void AStepPaidLateIsMarkedAndCanBeSpared()
    {
        RealClock();
        Referral("{}");
        var a = Account("alice");
        var r = CountedRecruits(a, 3);
        Referral("""{"tiers": [{"recruits": 2, "reward": {"gm": 100}}]}""");
        state.PayReferralMilestones(true);
        var gm = Gm(a);

        Assert.Contains(state.TakeBackReferrals(a, r[1..], false).Lines, l => l.StartsWith("  tier 2: paid late: ", StringComparison.Ordinal));
        Assert.Contains("no step at 7 recruits", state.TakeBackReferrals(a, r[1..], true, keepSteps: new HashSet<long> { 7 }).Refused);
        Assert.Null(state.TakeBackReferrals(a, [r[1]], true, keepSteps: new HashSet<long> { 2 }).Refused);
        Assert.Null(state.TakeBackReferrals(a, [r[2]], true).Refused);  // spared for good
        Assert.Equal(gm, Gm(a));
    }

    [Fact]
    public void AStepPaidAsItsRecruitCountedIsNotMarked()
    {
        RealClock();
        Referral(Steps);
        var a = Account("alice");
        var r = CountedRecruits(a, 1);

        Assert.DoesNotContain(state.TakeBackReferrals(a, r, false).Lines, l => l.Contains("paid late", StringComparison.Ordinal));
    }

    /// <summary>One counted recruit, paid 100 gm$ and item 9, and a backup of that, made `age` s before the take-back that follows.</summary>
    (long Account, long[] Recruits, string Zip) BackedUp(int? age = 100, bool huntList = true, bool keepRewards = false)
    (int Code, string Output) Command(Uploads uploads, params string[] words)
    {
        var (said, refused) = (new StringWriter(), new StringWriter());
        var code = PictureCommand.Parse(words)!.RunAsync(new(state, () => uploads, () => new Claims(state, new Archive(Path.Combine(tmp, "no-archive")), tmp), [], tmp, said, refused)).GetAwaiter().GetResult();
        return (code, said.ToString() + refused);
    }

    /// <summary>A recruiter paid 100 gm$ and item 9 with a waiting backup of that, and his row's id. The rewards are then taken back, unless `taken` is off.</summary>
    async Task<(Uploads Uploads, long Account, long Row, string Zip)> Waiting(bool taken = true)
    {
        RealClock();
        Referral("""{"tiers": [{"recruits": 1, "reward": {"gm": 100, "items": [{"id": 9, "count": 1}]}}]}""");
        var a = Account("alice");
        Run(a, "INSERT INTO expeditions (account_id, reserve, location_id, start_ts, end_ts) VALUES ($a, 1, 101, 1800000000.5, 1800000600)");
        Run(a, "INSERT INTO expeditions (account_id, reserve, location_id, start_ts, end_ts) VALUES ($a, 1, 101, 1800000000.5, 1800000600)");  // he has played: an approve keeps his id
        var r = CountedRecruits(a, 1);
        var zip = Backup(a, age, huntList);
        Assert.Null(state.TakeBackReferrals(a, r, true, keepRewards).Refused);
        return (a, r, zip);
    }

    string Backup(long account, int? age, bool huntList = true, string name = "backup.zip")
    {
        var zip = TestZip.Here(state, account);
        zip.Made = age is { } s ? DateTime.UtcNow.AddSeconds(-s) : null;
        if (!huntList) zip.Without("Expedition_list.json");
        return zip.Write(tmp, name);
    }

    string Restore(long account, string zip) => Restorer.Import(state, zip, account, tmp).Report;

    /// <summary>Whatever the backup says about itself (made before, no time, a time still to come) and with or without its hunt list, what was taken stays taken, however often it is restored.</summary>
    [Theory]
    [InlineData(100, true, "the backup was made before the take-back")]
    [InlineData(100, false, "the backup was made before the take-back")]
    [InlineData(null, false, "the backup does not say when it was made")]
    [InlineData(-3600, true, "the backup's time is still to come")]
    public void ARestoreDoesNotBringBackWhatWasTaken(int? age, bool huntList, string why)
    {
        var (a, _, zip) = BackedUp(age, huntList);
        var (gm, held) = (Gm(a), Owned(a, 9));

        for (var i = 0; i < 2; i++)
        {
            var report = Restore(a, zip);
            Assert.Contains($"referral take-back: 100 gm$ taken off the backup's wallet, of 100 taken back before: {why}", report);
            Assert.Contains("referral take-back: left out: Test Hidden", report);
            Status(a);  // the step that was taken off is not paid again on top
            Assert.Equal((gm, held), (Gm(a), Owned(a, 9)));
        }
    }

    [Fact]
    public void ABackupMadeAfterTheTakeBackKeepsItsWalletAndItsNewCopies()
    {
        var (a, _, _) = BackedUp();
        Run(a, "UPDATE referral_takebacks SET ts = ts - 100");
        // bought again since, under the number the taken copy had
        using (var con = state.Store.Open(a))
        {
            var taken = (long)con.Scalar("SELECT json_extract(record, '$.items[0].guid') FROM referral_takebacks")!;
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, 9, 0, '{}', NULL)", taken);
        }
        var zip = Backup(a, 0, name: "after.zip");
        var gm = Gm(a);

        var report = Restore(a, zip);
        Assert.DoesNotContain("referral take-back", report);
        Assert.Equal((gm, 1), (Gm(a), Owned(a, 9)));
        var zip = TestZip.Here(state, a).Write(tmp, "backup.zip");
        var uploads = new Uploads(state, tmp) { MinFreeBytes = 0 };
        var id = uploads.Start(a)!;
        await uploads.Part(a, id, 0, new MemoryStream(File.ReadAllBytes(zip)));
        Assert.Equal("review", (await uploads.Finish(a, id)).Kind);
        if (taken) Assert.Null(state.TakeBackReferrals(a, r, true).Refused);
        using var con = state.Store.Open(a);
        return (uploads, a, (long)con.Scalar("SELECT id FROM uploads WHERE account_id = $a")!, zip);
    }

    /// <summary>A time edited to look new does not help while the backup still holds a copy that was taken.</summary>
    [Fact]
    public void ABackupWithACopyTakenThenLosesItsMoneyWhateverItsTimeSays()
    public async Task ARestoreAfterATakeBackWaitsForTheOperatorToHaveLooked()
    {
        var (a, _, zip) = BackedUp();
        Run(a, "UPDATE referral_takebacks SET ts = ts - 1000");
        var (uploads, a, row, zip) = await Waiting();
        var gm = Gm(a);

        Assert.Contains("the backup brings an item taken then", Restore(a, zip));
        var listed = Command(uploads, "review", "list").Output;
        Assert.Contains($"  take-back: referral rewards were taken back from account {a}", listed);
        Assert.Contains("0 em$, 100 gm$, Test Hidden (item 9, copy", listed);
        Assert.Contains("of the items taken it holds Test Hidden (item 9, copy", listed);
        foreach (var words in new string[][] { ["review", "approve", $"{row}"], ["import", "backup", zip, "--account", $"{a}"] })
        {
            var (code, output) = Command(uploads, words);
            Assert.Equal(1, code);
            Assert.Contains("run the command again with --take-back-seen", output);
        }
        Assert.Equal((gm, 0), (Gm(a), Owned(a, 9)));
    }

    /// <summary>A revoke gives the start state back (here by hand, with its mark): a later restore still applies the take-back.</summary>
    [Fact]
    public void AfterARevokeARestoreStillLeavesOutWhatWasTaken()
    {
        var (a, _, zip) = BackedUp();
        Restore(a, zip);
        var gm = Gm(a);
        Run(a, "INSERT INTO restore_repairs (account_id, payment, ts, given) VALUES ($a, 0, ?, 0)", (long)Py.Now());
        Money(a, "gm", 0);

        Restore(a, zip);
        Assert.Equal((gm, 0), (Gm(a), Owned(a, 9)));
        Assert.Equal(0, Command(uploads, "review", "approve", $"{row}", "--take-back-seen").Code);
        Assert.Equal((gm + 100, 1), (Gm(a), Owned(a, 9)));  // a restore is the zip's, whatever was taken: the operator decided
        Assert.Equal(0, Command(uploads, "import", "backup", zip, "--account", $"{a}", "--take-back-seen").Code);
    }

    [Fact]
    public void ARestoreLeavesKeptRewardsAlone()
    public async Task WithoutATakeBackNothingIsNotedOrRefused()
    {
        var (a, _, zip) = BackedUp(keepRewards: true);
        var (gm, held) = (Gm(a), Owned(a, 9));
        var (uploads, _, row, _) = await Waiting(taken: false);

        Assert.DoesNotContain("referral take-back", Restore(a, zip));
        Assert.Equal((gm, held), (Gm(a), Owned(a, 9)));
        Assert.DoesNotContain("take-back", Command(uploads, "review", "list").Output);
        Assert.Equal(0, Command(uploads, "review", "approve", $"{row}").Code);
    }

    /// <summary>A purchase made after the first gm$ payment and before the first em$ one is older than every em$ reward.</summary>
    [Fact]
    public void EachCurrencyCountsPurchasesFromItsOwnFirstPayment()
    {
        RealClock();
        Referral("""{"tiers": [{"recruits": 1, "reward": {"gm": 100}}, {"recruits": 2, "reward": {"em": 20}}]}""");
        var a = Account("alice");
        Money(a, "em", 10);
        var r = CountedRecruits(a, 1);
        Buy(a, 16);  // 10 em$ of his own
        Age(a);
        var second = Account("second");
        Counted(second, a);
        Money(a, "em", 0);

        Assert.Null(state.TakeBackReferrals(a, [r[0], second], true).Refused);
        Assert.Equal(1, Owned(a, 16));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ALockedRecruiterIsLeftAlone(bool keepRewards, bool beingDeleted)
    {
        RealClock();
        Referral(Steps);
        var a = Account("alice");
        var r = CountedRecruits(a, 1);
        if (beingDeleted) Assert.True(state.Store.OrderDelete(a, (long)Py.Now()));
        else Assert.Equal(200, Locks.LockAccount(state, "alice", "a dispute").Status);
        var told = Notices(a).Length;

        Assert.Contains("  he is locked or being deleted: --apply is refused", state.TakeBackReferrals(a, r, false, keepRewards).Lines);
        Assert.Contains("is locked or being deleted", state.TakeBackReferrals(a, r, true, keepRewards).Refused);
        Assert.Equal((told, false), (Notices(a).Length, (bool)Status(r[0])["stopped"]!));
    }

    /// <summary>A timed licence, the loadout item and an item the start kit gives too stay.</summary>
    [Theory]
    [InlineData(9, "used up, in use, or not found")]
    [InlineData(811, "used up, in use, or not found")]
    [InlineData(512, "the start kit gives it too")]
    public void SomeRewardItemsStay(int item, string why)
    {
        var catalogue = (JsonObject)JsonNode.Parse(Catalogue)!;
        catalogue["items"]!.AsArray().Add((JsonNode)O("""{"id": 811, "name": "Test Loadout", "price": 5, "inventory": {}, "fit": {}}"""));
        state = Open(catalogue: catalogue);
        RealClock();
        Referral("""{"tiers": [{"recruits": 1, "reward": {"items": [{"id": ITEM, "count": 1}]}}]}""".Replace("ITEM", item.ToString()));
        var a = Account("alice");
        var r = CountedRecruits(a, 1);
        if (item == 9) Run(a, "UPDATE items SET metadata = '{\"expires\": 2000000000}' WHERE account_id = $a AND item_id = 9");
        var held = Owned(a, item);

        var (_, report) = state.TakeBackReferrals(a, r, true);
        Assert.Equal(held, Owned(a, item));
        Assert.Contains(report, l => l.Contains(why, StringComparison.Ordinal));
    }

    /// <summary>A restore that kept the wallet leaves the reward money in it, and a restore alone (its copies are marked in `purchases`) protects no item.</summary>
    [Fact]
    public void ARestoreThatBroughtNothingOfTheRewardProtectsNothing()
    {
        RealClock();
        Referral("""{"tiers": [{"recruits": 1, "reward": {"gm": 100, "items": [{"id": 9, "count": 1}]}}]}""");
        var a = Account("alice");
        var r = CountedRecruits(a, 1);
        Run(a, "INSERT INTO restore_audit (account_id, ts, zip_sha256, mode, report) VALUES ($a, 1, '', 'merge', '')");
        Run(a, "INSERT INTO restore_audit (account_id, ts, zip_sha256, mode, report) VALUES ($a, ?, '', 'full', 'account: profile replaced\nnot in the zip: wallet\nitems won or given here, put back: 1')", (long)Py.Now() + 1);
        var gm = Gm(a);

        Assert.Null(state.TakeBackReferrals(a, r, true).Refused);
        Assert.Equal((gm - 100, 0), (Gm(a), Owned(a, 9)));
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
        Assert.Contains(report, l => l.StartsWith("  tier 1 and discord 1", StringComparison.Ordinal) && l.Contains(": kept (", StringComparison.Ordinal));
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
