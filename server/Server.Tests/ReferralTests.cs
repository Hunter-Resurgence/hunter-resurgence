using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Referral codes (docs/server.md#referrals): who may enter a code and until when, the recruit's reward, the qualification (hours and hunterscore since the entry), the tiers, the weekly cap, the Discord milestone,
/// bans, the settings' reload and validation, the operator's commands and the two endpoints. The recruits' hunterscore is set through restored statistics (species 1 is the one rank row: n kills are a hunterscore of n)
/// and their hours through closed hunts; the clock is `at`. The catalogue has items 0, 2 and 3, rewards give those.</summary>
[Collection("ProcessState")]  // one test captures the console
public partial class ReferralTests : StateTestBase
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    static readonly Facts Ranks = Facts.Parse("""{"format": 1, "ranks": {"cap": 1000, "rows": [{"id": 1, "title": "One", "category": "animal", "species": 1}]}}""");

    const string Catalogue = """
        {"species": [], "reserves": [], "locations": [],
         "items": [
           {"id": 0, "name": "Test Rifle", "variationname": "Blue", "subcat": {"id": 4}, "price": 100, "inventory": {}, "fit": {}},
           {"id": 2, "name": "Test Refill", "subcat": {"id": 5}, "price": 5, "units": {"count": 3, "name": "uses"}, "inventory": {}, "fit": {}},
           {"id": 3, "name": "Test Loose", "price": 5, "inventory": {}, "fit": {}},
           {"id": 4, "name": "Test Limited", "price": 5, "ownLimit": 1, "inventory": {}, "fit": {}},
           {"id": 5, "name": "Test Silver", "price": 5, "silver_price": 40, "ownLimit": 1, "inventory": {}, "fit": {}},
           {"id": 6, "name": "Test Unpriced", "ownLimit": 1, "inventory": {}, "fit": {}},
           {"id": 7, "name": "Test Licence", "type": 13, "price": 5, "inventory": {}, "fit": {}},
           {"id": 8, "name": "Test Ammo", "cat": 3, "price": 5, "inventory": {}, "fit": {}},
           {"id": 9, "name": "Test Hidden", "price": 4, "notbuyable": true, "ownLimit": 1, "inventory": {}, "fit": {}},
           {"id": 10, "name": "Test Service", "type": 45, "price": 10, "ownLimit": 1, "inventory": {}, "fit": {}},
           {"id": 11, "name": "Piece A", "price": 273, "ownLimit": 1, "inventory": {}, "fit": {}},
           {"id": 12, "name": "Piece B", "price": 200, "ownLimit": 1, "inventory": {}, "fit": {}},
           {"id": 13, "name": "Piece C", "price": 200, "ownLimit": 1, "inventory": {}, "fit": {}},
           {"id": 14, "name": "Piece D", "price": 150, "ownLimit": 1, "inventory": {}, "fit": {}},
           {"id": 15, "name": "Piece E", "price": 127, "ownLimit": 1, "inventory": {}, "fit": {}},
           {"id": 16, "name": "Test Consumable", "price": 10, "ownLimit": 3, "inventory": {}, "fit": {}},
           {"id": 17, "name": "Test Tool", "price": 30, "ownLimit": 1, "inventory": {}, "fit": {}},
           {"id": 18, "name": "Test Free", "price": 0, "ownLimit": 1, "inventory": {}, "fit": {}}],
         "categories": [{"id": 1, "title": "Weapons", "subcategories": [{"id": 4, "title": "Rifles"}], "default": 4},
                        {"id": 2, "title": "Supplies", "subcategories": [{"id": 5, "title": "Refills"}], "default": 5}],
         "bundles": [{"id": 900, "name": "Test Set", "price": 570, "items": [11, 12, 13, 14, 15]},
                     {"id": 901, "name": "Set with a licence", "price": 10, "items": [7, 3]}, {"id": 902, "name": "Set with ammunition", "price": 10, "items": [8, 3]},
                     {"id": 903, "name": "Set with a service", "price": 10, "items": [10, 3]}, {"id": 904, "name": "Set with a missing item", "price": 10, "items": [3, 777]},
                     {"id": 905, "name": "Second set", "price": 10, "items": [15, 3]},
                     {"id": 906, "name": "Consumables", "price": 50, "items": [16, 16, 17]}, {"id": 907, "name": "Set with a free piece", "price": 10, "items": [18, 3]}]}
        """;

    const long Hour = 3600, Day = 86400;
    const string Site = "https://web.test";

    double at = Math.Floor(Py.Now());  // whole seconds: the playtime counts whole seconds
    const string HuntStats = """{"data": {"animal": {}, "weapon": {}, "collectables": {}}, "duration": 0, "distance": 0}""";
    int edits;
    readonly List<string> log = [];

    public ReferralTests()
    {
        state = Open();
        Sql("UPDATE referral_release SET ts = ?", (long)at - 10 * Day);  // the feature is ten days old: an account made now is a new one
    }

    State Open(bool live = true, bool free = false, JsonObject? catalogue = null, Facts? facts = null) => new(Db, Py.DumpBytes(CONNECT), BASE, ICON, catalogue ?? (JsonObject)JsonNode.Parse(Catalogue)!, LOCALE, TEXTURES, offline: false, facts: facts ?? Ranks,
        sampleInfos: (JsonArray)JsonNode.Parse("""[{"item_id": 20, "units": 10}]""")!)
    { Clock = () => at, PlaytimeSince = 0, LiveReferrals = live, AllLicenses = free, UnlimitedAmmo = free };

    string SettingsFile => Path.Combine(tmp, "settings.json");

    void Sql(string sql, params object?[] args)
    {
        using var con = state.Store.Open();
        con.Exec(sql, args);
    }

    /// <summary>A new account (its Steam id `steam-handle`) made at `created` (default now).</summary>
    long Account(string handle, double? created = null)
    {
        var id = state.Store.NextServerId();
        state.CreateAccount(id, handle, $"steam-{handle}");
        Sql("UPDATE accounts SET created_ts = ? WHERE id = ?", (long)(created ?? at), id);
        return id;
    }

    [Fact]
    public void AnAccountBeingDeletedIsNamedNeitherInItsRecruitsEntryNorInABanList()
    {
        var (a, b) = (Account("alice"), Account("bob"));
        Recruit(b, a);
        state.Store.BanFromGames(b, a);
        Assert.Contains("alice", Status(b).ToJsonString());
        Assert.True(state.Store.OrderDelete(a, (long)at));
        Assert.DoesNotContain("alice", Status(b).ToJsonString());
        Assert.Empty(state.Store.GameBansOf(b));
    }

    void Ban(string handle) => state.Store.Ban($"steam-{handle}", "test", (long)at);

    JsonObject Status(long account) => state.ReferralStatus(account, Site);

    string Code(long account) => (string)Status(account)["code"]!;

    JsonArray Recruits(long account) => Status(account)["recruits"]!.AsArray();

    void Referral(string json) => state.LoadReferral(JsonNode.Parse(json));

    /// <summary>`recruit` enters the code of `recruiter`; the status is asserted `ok`.</summary>
    void Recruit(long recruit, long recruiter) => Assert.Equal("ok", state.EnterReferralCode(recruit, Code(recruiter)).Status);

    /// <summary>The account played `hours` more on this server (a closed hunt).</summary>
    void Play(long account, double hours)
    {
        using var con = state.Store.Open(account);
        con.Exec("INSERT INTO expeditions (account_id, start_ts, end_ts, last_seen, stats) VALUES ($a, ?, ?, ?, ?)", at, at + hours * Hour, at + hours * Hour, HuntStats);
    }

    /// <summary>The account's hunterscore becomes `score` (a restored count of ethical kills of species 1) and is updated, as when a hunt closes.</summary>
    void Score(long account, int score)
    {
        using var con = state.Store.Open(account);
        PlayerRows.SetStatistics(con, O("{\"animal\": {\"1\": {\"ethical_kills\": " + score + "}}}"), 0, 0, null, null);
        state.UpdateHunterscore(con, account);
    }

    /// <summary>A recruit who has just entered gets 2 hours and 10 hunterscore (his score at the entry was 0).</summary>
    void Qualify(long recruit)
    {
        Play(recruit, 2);
        Score(recruit, 10);
    }

    double Gm(long account) => state.Wallet(account)["gm"]!.GetValue<double>();

    double Em(long account) => state.Wallet(account)["em"]!.GetValue<double>();

    int Owned(long account, long item) => state.Inventory(account).Count(i => (long)i!["item_id"]! == item);

    long Paid(long account)
    {
        using var con = state.Store.Open(account);
        return (long)con.Scalar("SELECT COUNT(*) FROM wallet_log WHERE account_id = $a AND summary = ?", State.ReferralSummary)!;
    }

    [Fact]
    public void AnAccountsCodeIsEightCharactersStableAndItsOwn()
    {
        var (a, b) = (Account("alice"), Account("bob"));
        var code = Code(a);
        Assert.Equal(8, code.Length);
        Assert.All(code, c => Assert.True("ABCDEFGHJKLMNPQRSTUVWXYZ23456789".Contains(c)));
        Assert.Equal(code, Code(a));
        Assert.NotEqual(code, Code(b));
        Assert.Equal($"{Site}/join/{code}", (string)Status(a)["link"]!);
        Assert.Equal(State.NormalizeCode(" ab-cd 23 "), "ABCD23");
    }

    [Fact]
    public void ACodeIsEnteredOnceAtSignUpOrWithinSeventyTwoHoursAndLaterIsExpired()
    {
        var (a, b, c) = (Account("alice"), Account("bob"), Account("carol"));
        var code = Code(a);
        var open = Status(b);
        Assert.True((bool)open["canEnter"]!);
        Assert.Equal((long)at + 72 * Hour, (long)open["enterUntil"]!);
        Assert.Null(open["enteredCode"]);

        at += 71 * Hour;
        var typed = code.ToLowerInvariant().Insert(4, "-") + " ";  // case, dashes and spaces do not count
        var (status, recruiter, reward) = state.EnterReferralCode(b, typed);
        Assert.Equal(("ok", "alice"), (status, recruiter));
        Assert.Null(reward);  // no reward is set
        Assert.Equal("already", state.EnterReferralCode(b, code).Status);
        var done = Status(b);
        Assert.False((bool)done["canEnter"]!);
        Assert.Null(done["enterUntil"]);
        Assert.Equal((code, "alice"), ((string)done["enteredCode"]!, (string)done["recruiter"]!));

        at += 2 * Hour;  // 73 hours after c was made
        Assert.Equal("expired", state.EnterReferralCode(c, code).Status);
        Assert.False((bool)Status(c)["canEnter"]!);
    }

    [Fact]
    public void AnAccountMadeBeforeTheFeatureHasThirtyOneDaysFromItsRelease()
    {
        var (a, early, late) = (Account("alice"), Account("early", at - 100 * Day), Account("late", at - 100 * Day));
        Sql("UPDATE referral_release SET ts = ?", (long)at - 10 * Day);
        var code = Code(a);
        var open = Status(early);
        Assert.Equal((long)at + 21 * Day, (long)open["enterUntil"]!);  // 31 days from the release, 10 days ago
        at += 20 * Day;
        Assert.Equal("ok", state.EnterReferralCode(early, code).Status);
        at += 2 * Day;
        Assert.Equal("expired", state.EnterReferralCode(late, code).Status);
    }

    [Fact]
    public void ACodeThatIsUnknownOwnOfABannedPlayerOrASecondOneIsRefused()
    {
        var (a, b, c, d) = (Account("alice"), Account("bob"), Account("carol"), Account("dave"));
        Assert.Equal("own", state.EnterReferralCode(a, Code(a)).Status);
        Assert.Equal("unknown", state.EnterReferralCode(a, "ZZZZ2222").Status);
        Assert.Equal("unknown", state.EnterReferralCode(a, "").Status);
        Assert.Equal("unknown", state.EnterReferralCode(a, null).Status);

        Recruit(b, a);
        Assert.Equal("already", state.EnterReferralCode(b, Code(d)).Status);  // one code per account
        Assert.Equal("ok", state.EnterReferralCode(a, Code(d)).Status);

        var codeOfC = Code(c);
        Ban("carol");
        var e = Account("erin");
        Assert.Equal("banned", state.EnterReferralCode(e, codeOfC).Status);
        Assert.True((bool)Status(e)["canEnter"]!);  // nothing was recorded
    }

    [Fact]
    public async Task TheSixthRefusedCodeInAnHourIs429AndStoresNothingAndTheRightCodeWorksAfterTheHour()
    {
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        List<string> alerts = [];
        state.Guard.Post = alerts.Add;
        var (a, b, c) = (Account("alice"), Account("bob"), Account("carol"));
        var code = Code(a);
        Task<Reply> Enter(long who, string typed) => server.SendAsync("POST", "web.test", "/account/referral/code",
            [("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(who, TimeSpan.FromHours(1))}"), ("X-Requested-With", "XMLHttpRequest"), ("Content-Type", "application/json")],
            Encoding.UTF8.GetBytes($$"""{"code": "{{typed}}"}"""));

        for (var i = 0; i < State.CodeRefusalsPerHour; i++) Assert.Equal(409, (await Enter(b, "ZZZZ2222")).Status);
        var sixth = await Enter(b, code);
        Assert.Equal((429, "rate_limited"), (sixth.Status, (string)JsonNode.Parse(sixth.Body)!["status"]!));
        Assert.Equal("3600", sixth.Headers.Single(h => h.Item1 == "Retry-After").Item2);
        Assert.Null(Status(b)["enteredCode"]);
        Assert.Single(alerts);
        at += 600;
        Assert.Equal("3000", (await Enter(b, code)).Headers.Single(h => h.Item1 == "Retry-After").Item2);
        Assert.Single(alerts);  // once an hour
        Assert.Equal(409, (await Enter(c, "ZZZZ2222")).Status);  // the same address, another account: its own count
        Assert.Equal(200, (await Enter(c, code)).Status);

        at += Hour - 600;
        Assert.Equal(200, (await Enter(b, code)).Status);
        Assert.Equal("alice", (string)Status(b)["recruiter"]!);
    }

    [Fact]
    public void AnAcceptedCodeIsNotCountedAgainstItsAddress()
    {
        var code = Code(Account("alice"));
        for (var i = 0; i <= State.AddressCodeRefusalsPerHour; i++) Assert.Equal("ok", state.EnterReferralCode(Account($"p{i}"), code, address: "203.0.113.9").Status);
    }

    [Fact]
    public void AnAccountIsLimitedFromAnyAddress()
    {
        var (b, c) = (Account("bob"), Account("carol"));
        for (var i = 0; i < State.CodeRefusalsPerHour; i++) Assert.Equal("unknown", state.EnterReferralCode(b, "ZZZZ2222", address: $"203.0.113.{i}").Status);
        Assert.Equal("wait", state.EnterReferralCode(b, "ZZZZ2222", address: "198.51.100.1").Status);
        Assert.Equal("unknown", state.EnterReferralCode(c, "ZZZZ2222", address: "198.51.100.2").Status);
    }

    [Fact]
    public void TheTwentiethRefusalOfAnAddressStopsEveryAccountThereForTheRestOfTheHour()
    {
        List<string> alerts = [], lines = [];
        (state.Guard.Post, state.Guard.Log) = (alerts.Add, lines.Add);
        var code = Code(Account("alice"));
        var first = Account("p0");
        for (var i = 0; i < State.AddressCodeRefusalsPerHour; i++)  // one IPv6 /64, an account each
            Assert.Equal("unknown", state.EnterReferralCode(i == 0 ? first : Account($"p{i}"), "ZZZZ2222", address: $"2001:db8:1:2::{i + 1}").Status);
        var last = Account("late");
        at += 600;
        Assert.Equal("wait", state.EnterReferralCode(last, code, address: "2001:db8:1:2:ffff::1").Status);
        Assert.Equal(3000, state.ReferralCodeRetryAfter(last, "2001:db8:1:2:ffff::1"));
        Assert.Contains("limit: address: 20 refused codes an hour", Assert.Single(alerts));
        Assert.Equal($"referral code limit: account {last}: limited by address: 20 refused codes an hour", Assert.Single(lines));
        Assert.Equal("wait", state.EnterReferralCode(first, code, address: "2001:db8:1:2::1").Status);
        Assert.Equal("unknown", state.EnterReferralCode(last, "ZZZZ2222", address: "2001:db8:1:3::1").Status);

        at += Hour - 600;
        Assert.Equal("ok", state.EnterReferralCode(first, code, address: "2001:db8:1:2::1").Status);
    }

    [Fact]
    public void SeveralTiersReachedWhileHeldAreEachPaidOnceAfterTheUnhold()
    {
        Referral("""{"tiers": [{"recruits": 1, "reward": {"gm": 100}}, {"recruits": 2, "reward": {"gm": 200}}, {"recruits": 3, "reward": {"gm": 400}}]}""");
        var a = Account("alice");
        state.Store.HoldAccount("steam-alice", "review");
        var gm = Gm(a);
        foreach (var name in new[] { "bob", "carol", "dave" })
        {
            var recruit = Account(name);
            Recruit(recruit, a);
            Qualify(recruit);
        }
        Status(a);
        Assert.Equal(gm, Gm(a));

        state.Store.UnholdAccount("steam-alice");
        Status(a);
        Assert.Equal("paid 3", state.PayReferralMilestones(true)[^1]);
        Assert.Equal(gm + 700, Gm(a));
        Assert.Equal(["paid 0"], state.PayReferralMilestones(true));
        Assert.Equal(gm + 700, Gm(a));
    }

    void Device(long account, string key, double? lastUse = null) =>
        Sql("INSERT INTO devices (account_id, key_jkt, key_kind, first_ts, last_ts) VALUES (?, ?, 'tpm', ?, ?)", account, key, (long)(lastUse ?? at), (long)(lastUse ?? at));

    const string PayingTier = """{"tiers": [{"recruits": 1, "reward": {"gm": 100}}]}""";

    [Fact]
    public void ARecruitOnTheRecruitersDeviceQualifiesButIsNotCountedAndOneOnAnotherDeviceIs()
    {
        Referral(PayingTier);
        var (a, b, c, d) = (Account("alice"), Account("bob"), Account("carol"), Account("dave"));
        Device(a, "pc-1");
        Device(b, "pc-1");
        Device(c, "pc-2");
        Device(d, "pc-1", at - (DeviceKeys.DeviceDays + 1) * Day);  // last used before the window: counts
        var gm = Gm(a);
        Recruit(b, a);
        Qualify(b);
        Status(a);
        Assert.Equal(gm, Gm(a));
        Assert.Contains(state.ReferralReport(a), l => l.Contains("bob") && l.Contains("qualified (same device)"));

        Recruit(c, a);
        Qualify(c);
        Status(a);
        Assert.Equal(gm + 100, Gm(a));
        Recruit(d, a);
        Qualify(d);
        Assert.Equal(2, (int)Status(a)["countedCount"]!);
    }

    [Fact]
    public void TwoAccountsOnOneDeviceThatEnteredEachOthersCodeCountNeitherForTheOther()
    {
        Referral(PayingTier);
        var (a, b) = (Account("alice"), Account("bob"));
        Device(a, "pc-1");
        Device(b, "pc-1");
        Recruit(b, a);
        Recruit(a, b);
        var (gmA, gmB) = (Gm(a), Gm(b));
        Qualify(a);
        Qualify(b);
        Assert.Equal((0, 0), ((int)Status(a)["countedCount"]!, (int)Status(b)["countedCount"]!));
        Assert.Equal((gmA, gmB), (Gm(a), Gm(b)));
        Assert.Equal("dry run: 0 to pay; add --apply to pay", state.PayReferralMilestones(false)[^1]);
    }

    [Fact]
    public void ARecruitOnTheSameDeviceAtQualificationNeverCountsAlsoAfterTheDeviceRecordsAreGone()
    {
        Referral(PayingTier);
        var (a, b) = (Account("alice"), Account("bob"));
        Device(a, "pc-1");
        Device(b, "pc-1");
        Recruit(b, a);
        Recruit(a, b);
        var (gmA, gmB) = (Gm(a), Gm(b));
        Qualify(a);
        Qualify(b);
        Sql("DELETE FROM devices");
        state.Store.HoldAccount("steam-bob", "review");
        Status(a);
        state.Store.UnholdAccount("steam-bob");
        Assert.Equal((0, 0), ((int)Status(a)["countedCount"]!, (int)Status(b)["countedCount"]!));
        Assert.Equal(["paid 0"], state.PayReferralMilestones(true));
        Assert.Equal((gmA, gmB), (Gm(a), Gm(b)));
        Assert.Contains(state.ReferralReport(a), l => l.Contains("bob") && l.EndsWith("qualified (same device); welcome reward not paid"));
    }

    [Fact]
    public void ARecruitWhoQualifiedBeforeTheDecisionWasStoredIsDecidedOnce()
    {
        Referral(PayingTier);
        var (a, b, c) = (Account("alice"), Account("bob"), Account("carol"));
        Recruit(b, a);
        Recruit(c, a);
        state.Store.HoldAccount("steam-bob", "review");  // both stay qualified and uncounted
        state.Store.HoldAccount("steam-carol", "review");
        Qualify(b);
        Qualify(c);
        Sql("UPDATE referrals SET same_device = NULL");  // as an older image leaves them after a rollback
        Device(a, "pc-1");
        Device(b, "pc-1");
        Status(a);
        Sql("DELETE FROM devices");
        Device(a, "pc-1");
        Device(c, "pc-1");  // a key shared only after carol's decision changes nothing
        state.Store.UnholdAccount("steam-bob");
        state.Store.UnholdAccount("steam-carol");
        Assert.Equal(1, (int)Status(a)["countedCount"]!);
        var report = state.ReferralReport(a);
        Assert.Contains(report, l => l.Contains("bob") && l.Contains("qualified (same device)"));
        Assert.Contains(report, l => l.Contains("carol") && l.Contains(": paid;"));
    }

    [Fact]
    public void TheStartThatAddsTheColumnJudgesWhoQualifiedBeforeItOnceAndBeforeThePurge()
    {
        Referral(PayingTier);
        var (a, b, c, d) = (Account("alice"), Account("bob"), Account("carol"), Account("dave"));
        Recruit(d, a);
        Qualify(d);  // counted before the column
        state.Store.HoldAccount("steam-bob", "review");  // bob and carol stay qualified and uncounted
        state.Store.HoldAccount("steam-carol", "review");
        Recruit(b, a);
        Recruit(c, a);
        Qualify(b);
        Qualify(c);
        Sql("ALTER TABLE referrals DROP COLUMN same_device");
        Device(a, "pc-1", at - (DeviceKeys.DeviceDays - 1) * Day);
        Device(b, "pc-1", at - (DeviceKeys.DeviceDays - 1) * Day);
        state = Open();
        state.Store.PurgeDevices((long)at + 2 * Day);
        Device(a, "pc-2");
        Device(c, "pc-2");  // shared only after the start: carol qualified without it
        state = Open();
        state.Store.UnholdAccount("steam-bob");
        state.Store.UnholdAccount("steam-carol");
        Status(a);
        using var con = state.Store.Open();
        Assert.Equal([$"{b}:1:False", $"{c}:0:True", $"{d}::True"],
            con.Rows("SELECT recruit_id, same_device, paid_ts FROM referrals ORDER BY recruit_id").Select(r => $"{r[0]}:{r[1]}:{r[2] is not DBNull}"));
    }

    [Fact]
    public void TheSameDeviceColumnIsAddedToADatabaseWithoutItAndOnlyOnce()
    {
        var (a, b) = (Account("alice"), Account("bob"));
        Recruit(b, a);
        Sql("ALTER TABLE referrals DROP COLUMN same_device");
        state = Open();
        state = Open();
        using var con = state.Store.Open();
        Assert.Equal([$"{b}:{a}:"], con.Rows("SELECT recruit_id, recruiter_id, same_device FROM referrals").Select(r => $"{r[0]}:{r[1]}:{r[2]}"));
    }

    [Fact]
    public void AHeldRecruiterIsPaidNothingAndPayQualifiedPaysTheStepOnceAfterTheUnhold()
    {
        Referral(PayingTier);
        var (a, b) = (Account("alice"), Account("bob"));
        Recruit(b, a);
        state.Store.HoldAccount("steam-alice", "review");
        var gm = Gm(a);
        Qualify(b);
        Status(a);
        Assert.Equal(["paid 0"], state.PayReferralMilestones(true));
        Assert.Equal(gm, Gm(a));
        Assert.Contains(state.ReferralReport(a), l => l.Contains("alice") && l.Contains("held: paid nothing"));

        state.Store.UnholdAccount("steam-alice");
        Status(a);  // a later check does not pay it by itself
        Assert.Equal(gm, Gm(a));
        Assert.Equal("paid 1", state.PayReferralMilestones(true)[^1]);
        Assert.Equal(gm + 100, Gm(a));
        Assert.Equal(["paid 0"], state.PayReferralMilestones(true));
        Status(a);
        Assert.Equal(gm + 100, Gm(a));
    }

    [Fact]
    public void AHeldRecruitIsNotCountedUntilTheCheckAfterTheUnhold()
    {
        Referral(PayingTier);
        var (a, b) = (Account("alice"), Account("bob"));
        Recruit(b, a);
        state.Store.HoldAccount("steam-bob", "review");
        var gm = Gm(a);
        Qualify(b);
        Assert.Equal(0, (int)Status(a)["countedCount"]!);
        Assert.Equal(gm, Gm(a));
        Assert.Contains(state.ReferralReport(a), l => l.Contains("bob") && l.Contains("qualified (held)"));

        state.Store.UnholdAccount("steam-bob");
        Assert.Contains(state.ReferralReport(a), l => l.Contains("bob") && l.Contains("qualified (not counted yet)"));
        Assert.Equal(1, (int)Status(a)["countedCount"]!);
        Assert.Equal(gm + 100, Gm(a));
    }

    [Fact]
    public void AWeaponGivenAsAReferralRewardComesWithItsAmmunition()
    {
        var catalogue = (JsonObject)JsonNode.Parse(Catalogue)!;
        var rifle = catalogue["items"]!.AsArray().Single(i => (long)i!["id"]! == 0)!;
        (rifle["cat"], rifle["fit"]) = (1, O("""{"3": [{"id": 20}]}"""));
        catalogue["items"]!.AsArray().Add(O("""{"id": 20, "name": "Test Round", "cat": 3, "inventory": {}, "fit": {}}"""));
        state = Open(free: true, catalogue: catalogue);  // unlimited ammunition on
        var (a, b) = (Account("alice"), Account("bob"));
        Referral("""{"recruit_reward": {"items": [{"id": 0, "count": 1}]}}""");
        Recruit(b, a);
        using var con = state.Store.Open(b);
        Assert.Equal(["0:0:", "20:0:10"], con.Rows("SELECT item_id, slot, units FROM items WHERE account_id = $a AND item_id IN (0, 20) ORDER BY item_id").Select(r => $"{r[0]}:{r[1]}:{r[2]}"));
    }

    [Fact]
    public void APlayerMayEnterTheCodeOfAPlayerHeRecruitedAndBothAreListedAndTheWelcomeRewardIsPaidOnce()
    {
        var (a, b) = (Account("alice"), Account("bob"));
        Referral("""{"recruit_reward": {"gm": 500}}""");
        Recruit(b, a);
        var gm = Gm(a);
        Assert.Equal("ok", state.EnterReferralCode(a, Code(b)).Status);
        Assert.Equal(gm + 500, Gm(a));
        Assert.Equal(1L, Marked(a));
        Assert.Equal(["bob"], Recruits(a).Select(r => (string)r!["handle"]!));
        Assert.Equal(["alice"], Recruits(b).Select(r => (string)r!["handle"]!));
        Assert.Equal("already", state.EnterReferralCode(a, Code(b)).Status);  // still once per account
        Assert.Equal(gm + 500, Gm(a));
    }

    [Fact]
    public void ThePairWhoRecruitedEachOtherQualifyAndArePaidIndependentlyAndARevokeDropsOnlyOneEntry()
    {
        Referral("""{"tiers": [{"recruits": 1, "reward": {"gm": 100}}]}""");
        var (a, b, c, d) = (Account("alice"), Account("bob"), Account("carol"), Account("dave"));
        Recruit(b, a);
        Recruit(a, b);
        Recruit(d, c);
        Recruit(c, d);
        var (gmA, gmB, gmC, gmD) = (Gm(a), Gm(b), Gm(c), Gm(d));

        Qualify(b);  // bob qualifies: alice is paid for him and bob for nobody yet
        Assert.Equal((gmA + 100, gmB), (Gm(a), Gm(b)));
        Assert.Equal((1, 0), ((int)Status(a)["qualifiedCount"]!, (int)Status(b)["qualifiedCount"]!));
        Qualify(a);
        Assert.Equal((gmA + 100, gmB + 100), (Gm(a), Gm(b)));
        Assert.Equal((1, 1), ((int)Status(a)["qualifiedCount"]!, (int)Status(b)["qualifiedCount"]!));

        Assert.True(state.RevokeReferral(d).Done);  // dave's entry (carol recruited him) only
        Assert.Empty(Recruits(c));
        Assert.Equal(["carol"], Recruits(d).Select(r => (string)r!["handle"]!));
        Qualify(c);  // carol qualifies for dave, whose own entry still stands
        Assert.Equal((gmC, gmD + 100), (Gm(c), Gm(d)));
        Qualify(d);  // dave's dropped entry pays carol nothing
        Assert.Equal(gmC, Gm(c));
    }

    [Fact]
    public void TheRecruitRewardIsPaidAtOnceWhenSetAndNothingWhenEmpty()
    {
        var (a, b, c) = (Account("alice"), Account("bob"), Account("carol"));
        Referral("""{"recruit_reward": {"gm": 500, "em": 20, "items": [{"id": 3, "count": 1}]}}""");
        var (gm, em) = (Gm(b), Em(b));
        var (status, _, reward) = state.EnterReferralCode(b, Code(a));
        Assert.Equal("ok", status);
        Assert.Equal((500L, 20L), (reward!.Gm, reward.Em));
        Assert.Equal((gm + 500, em + 20, 1), (Gm(b), Em(b), Owned(b, 3)));
        Assert.Equal(2L, Paid(b));  // a wallet row "Referral reward" per currency
        var shown = Status(b)["recruitReward"]!;
        Assert.Equal(("Test Loose", 1L), ((string)shown["items"]![0]!["name"]!, (long)shown["items"]![0]!["count"]!));

        Referral("{}");  // no reward
        (gm, em) = (Gm(c), Em(c));
        var empty = state.EnterReferralCode(c, Code(a));
        Assert.Equal("ok", empty.Status);
        Assert.Null(empty.Reward);
        Assert.Equal((gm, em, 0L, 0), (Gm(c), Em(c), Paid(c), Owned(c, 3)));
        Assert.Null(Status(c)["recruitReward"]);
    }

    long Marked(long recruit)
    {
        using var con = state.Store.Open();
        return (long)con.Scalar("SELECT COUNT(*) FROM referrals WHERE recruit_id = ? AND welcome_ts IS NOT NULL", recruit)!;
    }

    long Messages(long account)
    {
        using var con = state.Store.Open(account);
        return (long)con.Scalar("SELECT COUNT(*) FROM pending WHERE account_id = $a AND body <> '{}'")!;
    }

    [Fact]
    public void PayWelcomePaysTheRewardSetLaterOnceToTheEntriesThatPaidNothingAndTheDryRunWritesNothing()
    {
        var (a, b, c, d) = (Account("alice"), Account("bob"), Account("carol"), Account("dave"));
        Recruit(b, a);
        Recruit(c, a);
        Assert.Equal(["recruit_reward is not set: nothing to pay"], state.PayWelcomeRewards(apply: true));  // nothing to pay yet

        Referral("""{"recruit_reward": {"gm": 500, "em": 20, "items": [{"id": 3, "count": 1}]}}""");
        Recruit(d, a);  // entered with the reward set: paid and marked at entry
        Assert.Equal((0L, 0L, 1L), (Marked(b), Marked(c), Marked(d)));
        var (gm, em, rows, messages) = (Gm(d), Em(d), Paid(d), Messages(d));

        var (gmB, emB) = (Gm(b), Em(b));
        var dry = state.PayWelcomeRewards(apply: false);
        Assert.Equal(3, dry.Count);
        Assert.Contains("bob: would pay 500 gm$, 20 em$, 1 x item 3", dry[0]);
        Assert.Contains("carol: would pay", dry[1]);
        Assert.Equal("dry run: 2 to pay; add --apply to pay", dry[2]);
        Assert.Equal((gmB, emB, 0L, 0L, 0, 0L), (Gm(b), Em(b), Paid(b), Marked(b), Owned(b, 3), Messages(b)));  // the dry run wrote nothing

        Assert.Equal("paid 2", state.PayWelcomeRewards(apply: true)[^1]);
        Assert.Equal((gmB + 500, emB + 20, 1, 2L, 1L), (Gm(b), Em(b), Owned(b, 3), Paid(b), Marked(b)));  // a wallet row per currency, marked
        Assert.Equal(messages, Messages(b));  // the same wallet updates and notices as the payment at an entry
        Assert.Equal(1, Owned(c, 3));

        Assert.Equal(["paid 0"], state.PayWelcomeRewards(apply: true));  // once
        Assert.Equal((gmB + 500, 2L), (Gm(b), Paid(b)));
        Assert.Equal((gm, em, rows, messages), (Gm(d), Em(d), Paid(d), Messages(d)));  // dave was paid at his entry and not again
        Assert.Contains(state.ReferralReport(null), l => l.Contains("bob") && l.EndsWith("welcome reward paid"));
    }

    string[] Notices(long account)  // the inbox rows from the notice sender, oldest first
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT content FROM messages WHERE account_id = $a AND sender = ? ORDER BY rowid", State.SYSTEM_SENDER).Select(r => (string)r[0])];
    }

    [Fact]
    public void EveryReferralPaymentWritesOneInboxMessageInEnglishInItsTransactionSayingWhatWasReceived()
    {
        var (a, b, c) = (Account("alice"), Account("bob"), Account("carol"));
        Recruit(b, a);  // no reward yet: no message
        Assert.Empty(Notices(b));
        Own(b, 4);
        Own(a, 4);
        Referral("""{"weekly_cap": 100, "recruit_reward": {"gm": 500, "em": 20, "items": [{"id": 3, "count": 1}, {"id": 4, "count": 1}]}, "tiers": [{"recruits": 1, "reward": {"gm": 100}}, {"recruits": 2, "reward": null}]}""");

        Assert.Equal(["dry run: 1 to pay; add --apply to pay"], state.PayWelcomeRewards(apply: false)[^1..]);
        Assert.Empty(Notices(b));  // the dry run writes nothing
        state.PayWelcomeRewards(apply: true);
        Assert.Equal(["Thank you for entering a referral code: you received 500 gm$, 20 em$, 1 x Test Loose and 85 gm$ for the Test Limited, because you already own it."], Notices(b));
        state.PayWelcomeRewards(apply: true);
        Assert.Single(Notices(b));  // a second run pays and writes nothing

        Recruit(c, a);  // paid at the entry: one message
        Assert.Equal("Thank you for entering a referral code: you received 500 gm$, 20 em$, 1 x Test Loose and 1 x Test Limited.", Assert.Single(Notices(c)));  // he owns none of it

        Qualify(b);  // the recruiter reaches level 1: one message
        Assert.Equal(["Referral reward: reward level 1 reached: you received 100 gm$."], Notices(a));
    }

    [Fact]
    public void PayQualifiedWritesOneMessageToTheRecruiterPerPaymentAndNoneInTheDryRun()
    {
        Referral("""{"weekly_cap": 100, "tiers": [{"recruits": 1, "reward": null}, {"recruits": 2, "reward": null}], "extra_recruit_reward": null}""");
        var (a, b, c) = (Account("alice"), Account("bob"), Account("carol"));
        Recruit(b, a);
        Recruit(c, a);
        Qualify(b);
        Qualify(c);
        Referral("""{"weekly_cap": 100, "tiers": [{"recruits": 1, "reward": {"gm": 100}}, {"recruits": 2, "reward": {"em": 5}}]}""");
        state.PayReferralMilestones(apply: false);
        Assert.Empty(Notices(a));
        state.PayReferralMilestones(apply: true);
        Assert.Equal(["Referral reward: reward level 1 reached: you received 100 gm$.", "Referral reward: reward level 2 reached: you received 5 em$."], Notices(a));
    }

    [Fact]
    public void MarkWelcomeMarksOnlyTheEntriesThatWereReallyPaidAndListsEachOne()
    {
        var (a, b, c, d, e, f) = (Account("alice"), Account("bob"), Account("carol"), Account("dave"), Account("erin"), Account("fay"));
        Recruit(b, a);  // the reward is unset: nothing is paid, nothing to mark
        Sql("UPDATE referrals SET entered_ts = entered_ts - 2 * 3600 WHERE recruit_id = ?", b);  // earlier than the time given (the wallet rows are stamped by the real clock, so the test clock stays put)
        var since = (long)at;
        Referral("""{"recruit_reward": {"gm": 5}}""");
        Recruit(c, a);  // what the older server did: the reward paid at the entry, the marker left empty
        Sql("UPDATE referrals SET welcome_ts = NULL WHERE recruit_id = ?", c);
        Recruit(d, a);  // made by this server after the roll-forward: paid and marked
        Recruit(e, a);
        Sql("UPDATE referrals SET welcome_ts = NULL WHERE recruit_id = ?", e);
        using (var con = state.Store.Open(e))
            con.Exec("DELETE FROM wallet_log WHERE account_id = $a AND summary = ?", State.ReferralSummary);  // an entry with no payment on record
        Sql("UPDATE referrals SET entered_ts = entered_ts - 3 * 86400 WHERE recruit_id = ?", e);
        Recruit(f, a);  // after the time given, but with no payment on record (the wallet row is the evidence, not the time): stays unmarked
        Sql("UPDATE referrals SET welcome_ts = NULL WHERE recruit_id = ?", f);
        using (var con = state.Store.Open(f))
            con.Exec("DELETE FROM wallet_log WHERE account_id = $a AND summary = ?", State.ReferralSummary);

        var dry = state.MarkWelcomePaid(since, apply: false);
        Assert.Equal(2, dry.Count);
        Assert.StartsWith($"{c} carol: entered at ", dry[0]);
        Assert.EndsWith(": would mark", dry[0]);
        Assert.Equal("dry run: 1 to mark; add --apply to mark", dry[1]);
        Assert.Equal(0L, Marked(c));  // the dry run writes nothing
        Assert.Equal(["marked 1"], state.MarkWelcomePaid(since, apply: true)[^1..]);
        Assert.Equal((0L, 1L, 1L, 0L, 0L), (Marked(b), Marked(c), Marked(d), Marked(e), Marked(f)));

        var left = state.PayWelcomeRewards(apply: false);  // bob (no payment) and erin (no payment, before the time) are still to pay, the marked ones are not
        Assert.Equal(4, left.Count);
        Assert.Contains("erin: would pay 5 gm$", left[0]);  // in the order of the entries
        Assert.Contains("bob: would pay 5 gm$", left[1]);
        Assert.Contains("fay: would pay 5 gm$", left[2]);
    }

    [Fact]
    public void PayWelcomeSkipsADroppedEntryAndABannedRecruitAndPaysAnItemOverTheOwnLimitInGmInstead()
    {
        var (a, b, c, d) = (Account("alice"), Account("bob"), Account("carol"), Account("dave"));
        var (gmB, gmC, gmD) = (Gm(b), Gm(c), Gm(d));
        foreach (var r in new[] { b, c, d }) Recruit(r, a);
        Referral("""{"recruit_reward": {"gm": 100, "items": [{"id": 3, "count": 1}, {"id": 4, "count": 2}]}}""");  // two copies of an item the player may own one of
        Assert.True(state.RevokeReferral(b).Done);
        Ban("carol");

        var dry = state.PayWelcomeRewards(apply: false);
        Assert.Equal(2, dry.Count);
        Assert.Contains("dave: would pay 185 gm$, 1 x item 3, 1 x item 4; the gm$ include, instead of items the account may not own more of: 1 x item 4 = 85 gm$", dry[0]);  // count 2 with room for 1: one given, one paid
        Assert.Equal("paid 1", state.PayWelcomeRewards(apply: true)[^1]);
        Assert.Equal((gmD + 185, 1, 1), (Gm(d), Owned(d, 3), Owned(d, 4)));
        Assert.Equal((gmB, gmC, 0L, 0L), (Gm(b), Gm(c), Marked(b), Marked(c)));
    }

    [Fact]
    public void AStoreMadeBeforeTheWelcomeMarkerGetsItsColumnAtStartWithEveryEntryUnmarked()
    {
        var (a, b) = (Account("alice"), Account("bob"));
        Referral("""{"recruit_reward": {"gm": 1}}""");
        Recruit(b, a);
        Assert.Equal(1L, Marked(b));
        Sql("ALTER TABLE referrals DROP COLUMN welcome_ts");  // the schema of a server before #1558
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, (JsonObject)JsonNode.Parse(Catalogue)!, LOCALE, TEXTURES, offline: false, facts: Ranks) { Clock = () => at };
        Assert.Equal(0L, Marked(b));
    }

    [Fact]
    public void ARecruitQualifiesWithTheHoursAndTheScoreGainedAfterTheEntryAndNotBefore()
    {
        var (a, b, c) = (Account("alice"), Account("bob"), Account("carol"));
        Play(b, 5);  // a restored profile's old hours and score
        Score(b, 50);
        Recruit(b, a);
        Recruit(c, a);

        Play(b, 3);
        Score(b, 55);  // 3 hours but only 5 gained
        Assert.False((bool)Recruits(a).Single(r => (string)r!["handle"]! == "bob")!["qualified"]!);
        Score(b, 60);  // 10 gained
        var bob = Recruits(a).Single(r => (string)r!["handle"]! == "bob")!;
        Assert.True((bool)bob["qualified"]!);
        Assert.True((bool)bob["paid"]!);
        Assert.Equal(1, (int)Status(a)["qualifiedCount"]!);

        Score(c, 40);  // plenty of score and no hours
        Play(c, 1.9);
        Score(c, 41);
        Assert.False((bool)Recruits(a).Single(r => (string)r!["handle"]! == "carol")!["qualified"]!);
        Play(c, 0.2);
        Score(c, 42);
        Assert.True((bool)Recruits(a).Single(r => (string)r!["handle"]! == "carol")!["qualified"]!);
        Assert.Equal(2, (int)Status(a)["qualifiedCount"]!);
    }

    [Fact]
    public void ATierPaysOnceWhenItsRecruitsQualifyAndAnEmptyRewardPaysNothing()
    {
        Referral("""{"tiers": [{"recruits": 1, "reward": {"gm": 100}}, {"recruits": 2, "reward": null}, {"recruits": 3, "reward": {"items": [{"id": 2, "count": 1}]}}]}""");
        var (a, b, c, d) = (Account("alice"), Account("bob"), Account("carol"), Account("dave"));
        foreach (var r in new[] { b, c, d }) Recruit(r, a);
        var gm = Gm(a);

        Qualify(b);
        Assert.Equal(gm + 100, Gm(a));
        Qualify(c);  // the second tier has no reward
        Assert.Equal((gm + 100, 0), (Gm(a), Owned(a, 2)));
        Qualify(d);
        Assert.Equal((gm + 100, 1), (Gm(a), Owned(a, 2)));
        Score(b, 11);  // the check again: nothing is paid twice
        Assert.Equal(2L, Paid(a));
        Assert.Equal((gm + 100, 1), (Gm(a), Owned(a, 2)));

        var tiers = Status(a)["tiers"]!.AsArray();
        Assert.Equal([true, true, true], tiers.Select(t => (bool)t!["reached"]!));
        Assert.Null(tiers[1]!["reward"]);
        Assert.Equal(100L, (long)tiers[0]!["reward"]!["gm"]!);
    }

    [Fact]
    public void ARewardSetLaterPaysOnlyTheNextQualificationAndPayQualifiedPaysTheReachedOnesOnce()
    {
        Referral("""{"tiers": [{"recruits": 1, "reward": null}, {"recruits": 2, "reward": null}, {"recruits": 3, "reward": null}]}""");
        var (a, b, c, d) = (Account("alice"), Account("bob"), Account("carol"), Account("dave"));
        foreach (var r in new[] { b, c, d }) Recruit(r, a);
        var gm = Gm(a);
        Qualify(b);
        Qualify(c);
        Assert.Equal(gm, Gm(a));

        Referral("""{"tiers": [{"recruits": 1, "reward": {"gm": 100}}, {"recruits": 2, "reward": {"gm": 200}}, {"recruits": 3, "reward": {"gm": 300}}]}""");
        Assert.Equal(gm, Gm(a));  // no back-payment
        Qualify(d);
        Assert.Equal(gm + 300, Gm(a));  // the next qualification pays the tier it reaches

        var dry = state.PayReferralMilestones(apply: false);
        Assert.Equal(3, dry.Count);
        Assert.Contains("tier 1: would pay 100 gm$", dry[0]);
        Assert.Contains("tier 2: would pay 200 gm$", dry[1]);
        Assert.Equal(gm + 300, Gm(a));
        var applied = state.PayReferralMilestones(apply: true);
        Assert.Equal("paid 2", applied[^1]);
        Assert.Equal(gm + 600, Gm(a));
        Assert.Equal(["paid 0"], state.PayReferralMilestones(apply: true));  // once
        Assert.Equal(gm + 600, Gm(a));
    }

    [Fact]
    public void TheWeeklyCapHoldsAndTheRestAreCountedWhenThereIsRoom()
    {
        Referral("""{"weekly_cap": 2, "tiers": [{"recruits": 1, "reward": null}, {"recruits": 2, "reward": null}, {"recruits": 3, "reward": null}]}""");
        var (a, b, c, d) = (Account("alice"), Account("bob"), Account("carol"), Account("dave"));
        foreach (var r in new[] { b, c, d }) Recruit(r, a);
        Qualify(b);
        Qualify(c);
        at += Hour;
        Qualify(d);
        var week = Status(a);
        var dave = week["recruits"]!.AsArray().Single(r => (string)r!["handle"]! == "dave")!;
        Assert.Equal((true, false), ((bool)dave["qualified"]!, (bool)dave["paid"]!));  // qualified, over the cap
        Assert.Equal((3, 2), ((int)week["qualifiedCount"]!, (int)week["countedCount"]!));  // the bars follow the counted ones
        Assert.Equal([true, true, false], week["tiers"]!.AsArray().Select(t => (bool)t!["reached"]!));

        at += 8 * Day;
        var later = Status(a);
        Assert.True((bool)later["recruits"]!.AsArray().Single(r => (string)r!["handle"]! == "dave")!["paid"]!);
        Assert.Equal([true, true, true], later["tiers"]!.AsArray().Select(t => (bool)t!["reached"]!));
    }

    [Fact]
    public void ABannedRecruitDoesNotCountHisUnpaidEntryIsDroppedAndAPaidOneStays()
    {
        var (a, b, c) = (Account("alice"), Account("bob"), Account("carol"));
        Recruit(b, a);
        Recruit(c, a);
        Qualify(c);
        Ban("carol");  // counted already: it stays
        Ban("bob");  // not yet: dropped
        var status = Status(a);
        var recruits = status["recruits"]!.AsArray();
        Assert.Equal(["carol"], recruits.Select(r => (string)r!["handle"]!));
        Assert.Equal(1, (int)status["qualifiedCount"]!);
        Assert.True((bool)status["tiers"]![0]!["reached"]!);

        Qualify(b);  // a banned recruit never qualifies
        Assert.Single(Recruits(a));
        Assert.Equal("already", state.EnterReferralCode(b, Code(a)).Status);  // and cannot enter another code
    }

    [Fact]
    public void TheDiscordMilestoneCountsOnlyTheRecruitsWhoAreCountedAndLinkedDiscord()
    {
        Referral("""{"discord_milestones": [{"recruits": 1, "reward": {"gm": 50}}, {"recruits": 2, "reward": null}]}""");
        var (a, b, c) = (Account("alice"), Account("bob"), Account("carol"));
        Recruit(b, a);
        Recruit(c, a);
        var gm = Gm(a);
        Assert.Equal(0L, (long)Status(a)["discord"]!["linkedCount"]!);

        Sql("INSERT INTO discord_links (account_id, discord_id, linked_ts) VALUES (?, 'd-bob', 1)", b);
        var linkedOnly = Status(a);  // linked, but not qualified: no milestone
        Assert.Equal(0L, (long)linkedOnly["discord"]!["linkedCount"]!);
        Assert.Equal([false, false], linkedOnly["discord"]!["milestones"]!.AsArray().Select(m => (bool)m!["reached"]!));
        Assert.True((bool)linkedOnly["recruits"]!.AsArray().Single(r => (string)r!["handle"]! == "bob")!["discordLinked"]!);
        Assert.Equal(gm, Gm(a));

        Qualify(c);  // qualified, but not linked: no milestone either
        Assert.Equal(0L, (long)Status(a)["discord"]!["linkedCount"]!);
        Qualify(b);
        var one = Status(a);
        Assert.Equal(1L, (long)one["discord"]!["linkedCount"]!);
        Assert.Equal([true, false], one["discord"]!["milestones"]!.AsArray().Select(m => (bool)m!["reached"]!));
        Assert.Equal(gm + 50, Gm(a));

        Sql("INSERT INTO discord_links (account_id, discord_id, linked_ts) VALUES (?, 'd-carol', 1)", c);
        Assert.Equal([true, true], Status(a)["discord"]!["milestones"]!.AsArray().Select(m => (bool)m!["reached"]!));
        Assert.Equal(gm + 50, Gm(a));  // once, and the empty second one pays nothing
        Assert.Equal(1L, Paid(a));
    }

    const string ExtraBlock = """
        {"weekly_cap": 100, "tiers": [{"recruits": 1, "reward": {"gm": 100}}, {"recruits": 2, "reward": {"gm": 200}}], "discord_milestones": [{"recruits": 1, "reward": {"em": 50}}],
         "extra_recruit_reward": {"gm": 7}, "extra_discord_reward": {"em": 3}}
        """;

    int brought;

    /// <summary>`n` new accounts that enter the recruiter's code.</summary>
    long[] Bring(long recruiter, int n)
    {
        var recruits = Enumerable.Range(0, n).Select(_ => Account($"recruit{brought++}")).ToArray();
        foreach (var r in recruits) Recruit(r, recruiter);
        return recruits;
    }

    void Link(long account) => Sql("INSERT INTO discord_links (account_id, discord_id, linked_ts) VALUES (?, ?, 1)", account, $"d-{account}");

    [Fact]
    public void EveryCountedRecruitPastTheLastTierPaysTheExtraRewardOnceAndTheLastTierOnlyItsOwn()
    {
        Referral(ExtraBlock);
        var a = Account("alice");
        var recruits = Bring(a, 4);
        var gm = Gm(a);
        Qualify(recruits[0]);
        Assert.Equal(gm + 100, Gm(a));
        Qualify(recruits[1]);
        Assert.Equal(gm + 300, Gm(a));  // the last tier: its own reward and no extra
        Qualify(recruits[2]);
        Assert.Equal(gm + 307, Gm(a));
        Qualify(recruits[3]);
        Assert.Equal(gm + 314, Gm(a));
        Score(recruits[0], 11);  // the check again: nothing is paid twice
        Assert.Equal((gm + 314, 4L), (Gm(a), Paid(a)));
        var extra = Status(a)["extraRecruit"]!;
        Assert.Equal((7L, 2L), ((long)extra["reward"]!["gm"]!, (long)extra["reached"]!));
    }

    [Fact]
    public void EveryCountedAndLinkedRecruitPastTheLastDiscordMilestoneAloneCountsForTheExtraDiscordReward()
    {
        Referral(ExtraBlock);
        var a = Account("alice");
        var recruits = Bring(a, 4);
        foreach (var r in recruits[..3]) Link(r);
        var em = Em(a);
        Qualify(recruits[3]);  // counted, not linked: no Discord step
        Assert.Equal(em, Em(a));
        Qualify(recruits[0]);  // the first linked one: the milestone
        Assert.Equal(em + 50, Em(a));
        Qualify(recruits[1]);
        Assert.Equal(em + 53, Em(a));
        Qualify(recruits[2]);
        Assert.Equal(em + 56, Em(a));
        var discord = Status(a)["discord"]!;
        Assert.Equal((3L, 2L, 3L), ((long)discord["linkedCount"]!, (long)discord["extra"]!["reached"]!, (long)discord["extra"]!["reward"]!["em"]!));
    }

    [Fact]
    public void TheWeeklyCapStillHoldsForTheExtraRewardAHeldBackRecruitPaysWhenHeIsCounted()
    {
        Referral("""{"weekly_cap": 2, "tiers": [{"recruits": 1, "reward": {"gm": 100}}], "extra_recruit_reward": {"gm": 7}}""");
        var a = Account("alice");
        var gm = Gm(a);
        foreach (var r in Bring(a, 4)) Qualify(r);
        Assert.Equal((gm + 107, 2), (Gm(a), (int)Status(a)["countedCount"]!));
        at += 8 * Day;
        Assert.Equal(4, (int)Status(a)["countedCount"]!);
        Assert.Equal(gm + 121, Gm(a));
    }

    [Fact]
    public void WithoutTheExtraKeysNothingIsPaidPastTheLastStepAndAnUnknownItemRefusesTheBlockAndKeepsTheOneInForce()
    {
        Referral("""{"weekly_cap": 100, "tiers": [{"recruits": 1, "reward": {"gm": 100}}]}""");
        var a = Account("alice");
        var gm = Gm(a);
        foreach (var r in Bring(a, 3)) Qualify(r);
        Assert.Equal((gm + 100, 1L), (Gm(a), Paid(a)));
        var extra = Status(a)["extraRecruit"]!;
        Assert.Null(extra["reward"]);  // reached, nothing to pay
        Assert.Equal(2L, (long)extra["reached"]!);

        Referral(ExtraBlock);
        var bad = Assert.Throws<InvalidDataException>(() => Referral("""{"extra_discord_reward": {"items": [{"id": 99999, "count": 1}]}}"""));
        Assert.Contains("item 99999 is not in the catalogue", bad.Message);
        var b = Account("bob");
        gm = Gm(b);
        foreach (var r in Bring(b, 3)) Qualify(r);
        Assert.Equal(gm + 307, Gm(b));  // the block in force still has the extra
    }

    [Fact]
    public void AnExtraRewardSetAfterTheRecruitsWereCountedIsPaidByPayQualifiedOnceAndTheDryRunWritesNothing()
    {
        const string Tiers = "\"weekly_cap\": 100, \"tiers\": [{\"recruits\": 1, \"reward\": null}]";
        Referral("{" + Tiers + "}");
        var a = Account("alice");
        var recruits = Bring(a, 5);
        foreach (var r in recruits[..4]) Qualify(r);  // the 2nd to the 4th are past the last tier, and no extra reward is set
        var gm = Gm(a);

        Referral("{" + Tiers + ", \"extra_recruit_reward\": {\"gm\": 7}}");
        Assert.Equal(gm, Gm(a));  // no back-payment
        var dry = state.PayReferralMilestones(apply: false);
        Assert.Equal(4, dry.Count);
        Assert.Contains("alice: tier_extra 2: would pay 7 gm$", dry[0]);
        Assert.Equal("dry run: 3 to pay; add --apply to pay", dry[3]);
        Assert.Equal((gm, 0L), (Gm(a), Paid(a)));

        Assert.Equal("paid 3", state.PayReferralMilestones(apply: true)[^1]);
        Assert.Equal(gm + 21, Gm(a));
        Assert.Equal(["paid 0"], state.PayReferralMilestones(apply: true));
        Qualify(recruits[4]);  // a recruit counted after the reward was set pays at once
        Assert.Equal(gm + 28, Gm(a));
        Assert.Contains(state.ReferralReport(null), l => l.Contains("tier_extra 5 reached: reward paid"));
    }

    void Own(long account, long item, int copies = 1)  // the account already owns copies of the item
    {
        using var con = state.Store.Open(account);
        for (var k = 0; k < copies; k++) con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata) VALUES ($a, ?, ?, 0, '{}')", 900000 + item * 10 + k, item);
    }

    [Fact]
    public void AnItemTheRecruitMayNotOwnMoreOfPaysItsStoreValueInGmInTheSameWalletRowAndTheReplySaysSo()
    {
        var (a, b) = (Account("alice"), Account("bob"));
        Own(b, 4);
        Referral("""{"recruit_reward": {"gm": 500, "items": [{"id": 4, "count": 1}]}}""");
        var gm = Gm(b);
        var (status, _, paid) = state.EnterReferralCode(b, Code(a));
        Assert.Equal("ok", status);
        Assert.Equal(gm + 585, Gm(b));  // 500 and 17 x the em$ price of 5
        Assert.Equal(1, Owned(b, 4));  // no item row is added
        Assert.Equal((585L, 1), (paid!.Gm, paid.Instead!.Length));
        using var con = state.Store.Open(b);
        var row = Assert.Single(con.Rows("SELECT amount, base, bonus_event, summary FROM wallet_log WHERE account_id = $a AND summary LIKE 'Referral reward%'"));
        Assert.Equal((585.0, 585.0), (Convert.ToDouble(row[0]), Convert.ToDouble(row[1])));  // the base includes it
        Assert.True(row[2] is DBNull);  // no bonus event
        Assert.Equal("Referral reward (in gm$ instead of 1 x Test Limited)", (string)row[3]);
        var said = state.RewardJson(paid)!["instead"]![0]!;
        Assert.Equal(("Test Limited", 1L, 85L), ((string)said["name"]!, (long)said["count"]!, (long)said["gm"]!));
        Assert.Null(state.RewardJson(new Reward(1, 0, []))!["instead"]);  // nothing instead: the reply is as it was
    }

    [Fact]
    public void PayQualifiedDryRunPlansEachStepAfterTheOnesBeforeItSoItsLinesEqualWhatApplyPays()
    {
        Referral("""{"weekly_cap": 100, "tiers": [{"recruits": 1, "reward": null}, {"recruits": 2, "reward": null}]}""");
        var (a, b, c) = (Account("alice"), Account("bob"), Account("carol"));
        Recruit(b, a);
        Recruit(c, a);
        Qualify(b);
        Qualify(c);
        Referral("""{"weekly_cap": 100, "tiers": [{"recruits": 1, "reward": {"items": [{"id": 4, "count": 1}]}}, {"recruits": 2, "reward": {"items": [{"id": 4, "count": 1}]}}]}""");  // both steps give the item the player may own one of
        var gm = Gm(a);

        var dry = state.PayReferralMilestones(apply: false);
        Assert.Equal(3, dry.Count);
        Assert.Contains("tier 1: would pay 1 x item 4", dry[0]);
        Assert.DoesNotContain("instead", dry[0]);
        Assert.Contains("tier 2: would pay 85 gm$; the gm$ include, instead of items the account may not own more of: 1 x item 4 = 85 gm$", dry[1]);
        Assert.Equal((gm, 0), (Gm(a), Owned(a, 4)));
        Assert.Equal("paid 2", state.PayReferralMilestones(apply: true)[^1]);
        Assert.Equal((gm + 85, 1), (Gm(a), Owned(a, 4)));
    }

    [Fact]
    public void ARewardThatListsTheSameItemTwiceIsRefusedWithTheBlockAndTheOneInForceStays()
    {
        Referral("""{"recruit_reward": {"gm": 7}}""");
        var e = Assert.Throws<InvalidDataException>(() => Referral("""{"recruit_reward": {"items": [{"id": 4, "count": 1}, {"id": 4, "count": 1}]}}"""));
        Assert.Contains("referral.recruit_reward.items: item 4 is listed twice", e.Message);
        Assert.Equal(7L, state.ReferralStatus(Account("alice"), Site)["recruitReward"]!["gm"]!.GetValue<long>());
    }

    [Fact]
    public void LicensesAmmunitionAndFuelThatEveryPlayerHasAreSkippedAndListedNotPaidInGm()
    {
        state = Open(free: true);
        var (a, b) = (Account("alice"), Account("bob"));
        Recruit(b, a);
        Referral("""{"recruit_reward": {"items": [{"id": 7, "count": 1}, {"id": 8, "count": 500}, {"id": 3, "count": 1}]}}""");
        var gm = Gm(b);
        var dry = state.PayWelcomeRewards(apply: false);
        Assert.Contains("bob: would pay 1 x item 3; not given and not paid (every player has it, or no gm$ price): 1 x item 7, 500 x item 8", dry[0]);
        Assert.Equal("paid 1", state.PayWelcomeRewards(apply: true)[^1]);
        Assert.Equal((gm, 1, 0, 0), (Gm(b), Owned(b, 3), Owned(b, 7), Owned(b, 8)));
    }

    [Fact]
    public void AnItemTheStoreDoesNotSellPaysItsPriceWhenSkippedAndAServiceOrAnUnpricedItemPaysNothing()
    {
        var (a, b) = (Account("alice"), Account("bob"));
        Recruit(b, a);
        foreach (var item in new long[] { 9, 10, 6 }) Own(b, item);
        Referral("""{"recruit_reward": {"items": [{"id": 9, "count": 1}, {"id": 10, "count": 1}, {"id": 6, "count": 1}]}}""");
        var gm = Gm(b);
        var dry = state.PayWelcomeRewards(apply: false);
        Assert.Contains("bob: would pay 68 gm$; the gm$ include, instead of items the account may not own more of: 1 x item 9 = 68 gm$; not given and not paid (every player has it, or no gm$ price): 1 x item 10, 1 x item 6", dry[0]);  // 17 x the em$ price of 4
        Assert.Equal("paid 1", state.PayWelcomeRewards(apply: true)[^1]);
        Assert.Equal(gm + 68, Gm(b));
    }

    /// <summary>#2510: what a reward pays for a skipped item follows the regular price `store_items` sets, never a sale price.</summary>
    [Fact]
    public void ASkippedItemPaysTheRegularPriceInForceNeverASalePrice()
    {
        var plain = new Reward(0, 0, [(11, 1)]);
        var bundled = state.ExpandBundles(new Reward(0, 0, [], null, [900]), "t");
        void Items(string block) => state.LoadStoreItems(JsonNode.Parse(block));

        Items("""{"items": {"11": {"em": 200, "gm": 1000}}, "bundles": {"900": {"em": 100}}}""");
        Assert.Equal(1000, state.RewardValue(plain, 11));
        Assert.Equal(388, state.RewardValue(bundled, 11));  // 1,700 gm$ x 200 of the pieces' 877 em$, rounded up
        state.LoadStoreSales(JsonNode.Parse("""[{"name": "Most", "from": "2020-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "percent": 90, "currencies": ["gm"], "items": [11]}]"""));
        Assert.Equal((1000, 388), (state.RewardValue(plain, 11), state.RewardValue(bundled, 11)));
    }

    [Fact]
    public void AnItemOfABundleThatIsSkippedPaysItsShareOfTheBundlesGmListPriceRoundedUp()
    {
        var (a, b, c) = (Account("alice"), Account("bob"), Account("carol"));
        Recruit(b, a);
        Recruit(c, a);
        foreach (var piece in new long[] { 11, 12, 13, 14, 15 }) Own(b, piece);
        Own(c, 11);
        Referral("""{"recruit_reward": {"bundles": [900]}}""");
        // 570 em$ x 17 = 9690 gm$ for pieces worth 273, 200, 200, 150 and 127 of 950: 2784.6, 2040, 2040, 1530 and 1295.4 rounded up per piece
        Assert.Equal(new long[] { 2785, 2040, 2040, 1530, 1296 }, new[] { 11L, 12, 13, 14, 15 }.Select(i => state.RewardValue(state.ExpandBundles(new Reward(0, 0, [], null, [900]), "t"), i)));
        var (gmB, gmC) = (Gm(b), Gm(c));

        var dry = state.PayWelcomeRewards(apply: false);
        Assert.Contains("bob: would pay 9691 gm$; the gm$ include, instead of items the account may not own more of: 1 x item 11 = 2785 gm$, 1 x item 12 = 2040 gm$, 1 x item 13 = 2040 gm$, 1 x item 14 = 1530 gm$, 1 x item 15 = 1296 gm$", dry[0]);
        Assert.Contains("carol: would pay 2785 gm$, 1 x item 12, 1 x item 13, 1 x item 14, 1 x item 15; the gm$ include, instead of items the account may not own more of: 1 x item 11 = 2785 gm$", dry[1]);  // the one piece he owns pays its share, he is given the other four
        Assert.Equal("paid 2", state.PayWelcomeRewards(apply: true)[^1]);
        Assert.Equal((gmB + 9691, gmC + 2785), (Gm(b), Gm(c)));
        Assert.Equal([1, 1, 1, 1, 1], new[] { 11L, 12, 13, 14, 15 }.Select(i => Owned(c, i)));
        Assert.Equal(["Thank you for entering a referral code: you received 1 x Piece B, 1 x Piece C, 1 x Piece D, 1 x Piece E and 2785 gm$ for the Piece A, because you already own it."], Notices(c));
        Assert.Equal(5, state.ReferralStatus(a, Site)["recruitReward"]!["items"]!.AsArray().Count);  // the page sees plain items
    }

    [Fact]
    public void ABlockTheCatalogueRefusesIsNotAppliedAndItsReasonIsKept()
    {
        using var host = new ProgramHost(offline: true);
        foreach (var (block, why) in new[] { ("""{"recruit_reward": {"items": [{"id": 424242, "count": 1}]}}""", "referral: item 424242 is not in the catalogue"), ("""{"recruit_reward": {"bundles": [999]}}""", "referral.bundles: bundle 999 is not in the catalogue") })
        {
            host.Config["referral"] = JsonNode.Parse(block);
            Assert.Equal(why, host.Open().ReferralRefusal);  // logged by the start, kept for `admin referral` to stop with
        }
    }

    [Fact]
    public void ABundleThatListsAConsumableSeveralTimesGivesThatManyCopiesUpToTheLimitAndAPieceWithAZeroSharePaysNothing()
    {
        var (a, b, c) = (Account("alice"), Account("bob"), Account("carol"));
        Recruit(b, a);
        Recruit(c, a);
        Own(b, 16, 2);  // limit 3: room for one of the two copies
        Own(b, 17);
        Referral("""{"recruit_reward": {"bundles": [906]}}""");  // 50 em$ x 17 = 850 gm$ for two consumables at 10 and a tool at 30 of 50 em$: 170 a copy, 510 the tool
        var dry = state.PayWelcomeRewards(apply: false);
        Assert.Contains("bob: would pay 680 gm$, 1 x item 16; the gm$ include, instead of items the account may not own more of: 1 x item 16 = 170 gm$, 1 x item 17 = 510 gm$", dry[0]);
        Assert.Contains("carol: would pay 2 x item 16, 1 x item 17", dry[1]);  // he owns none: every copy is given
        state.PayWelcomeRewards(apply: true);
        Assert.Equal((3, 1), (Owned(b, 16), Owned(b, 17)));

        Referral("{}");
        var e = Account("erin");
        Recruit(e, a);  // no reward at the entry
        Own(e, 18);
        Referral("""{"recruit_reward": {"bundles": [907]}}""");  // a piece whose share is 0 pays nothing and is listed
        var free = state.PayWelcomeRewards(apply: false);
        Assert.Contains("erin: would pay 1 x item 3; not given and not paid (every player has it, or no gm$ price): 1 x item 18", free.Single(l => l.Contains("erin")));
    }

    [Theory]
    [InlineData("""{"recruit_reward": {"bundles": [999]}}""", "referral.bundles: bundle 999 is not in the catalogue")]
    [InlineData("""{"recruit_reward": {"bundles": [901]}}""", "a license, ammunition, fuel or service")]
    [InlineData("""{"recruit_reward": {"bundles": [902]}}""", "a license, ammunition, fuel or service")]
    [InlineData("""{"recruit_reward": {"bundles": [903]}}""", "a license, ammunition, fuel or service")]
    [InlineData("""{"recruit_reward": {"bundles": [904]}}""", "item 777, which is not in the catalogue")]
    [InlineData("""{"recruit_reward": {"items": [{"id": 11, "count": 1}], "bundles": [900]}}""", "item 11 of bundle 900 is also listed in items or in another bundle")]
    [InlineData("""{"recruit_reward": {"bundles": [900, 905]}}""", "item 15 of bundle 905 is also listed in items or in another bundle")]
    [InlineData("""{"recruit_reward": {"bundles": [900, 900]}}""", "item 11 of bundle 900 is also listed in items or in another bundle")]
    [InlineData("""{"recruit_reward": {"bundles": "900"}}""", "referral.recruit_reward.bundles: a list of store bundle ids")]
    public void ABundleThatCannotBePaidIsRefusedWithTheBlockAndTheOneInForceStays(string block, string why)
    {
        Referral("""{"recruit_reward": {"gm": 7}}""");
        var e = Assert.Throws<InvalidDataException>(() => Referral(block));
        Assert.Contains(why, e.Message);
        Assert.Equal(7L, state.ReferralStatus(Account("alice"), Site)["recruitReward"]!["gm"]!.GetValue<long>());
    }

    [Fact]
    public void ThePriceIsTheCatalogueGmPriceElse17TimesTheEmPriceNeverASalePriceAndAnItemWithNoPricePaysNothingAndIsListed()
    {
        var (a, b) = (Account("alice"), Account("bob"));
        Recruit(b, a);
        foreach (var item in new long[] { 4, 5, 6 }) Own(b, item);
        state.LoadStoreSales(JsonNode.Parse("""[{"name": "Test Sale", "from": "2000-01-01T00:00:00Z", "until": "2999-01-01T00:00:00Z", "percent": 50, "currencies": ["em", "gm"], "items": [4, 5]}]"""));
        Referral("""{"recruit_reward": {"items": [{"id": 4, "count": 1}, {"id": 5, "count": 1}, {"id": 6, "count": 1}]}}""");
        var gm = Gm(b);

        var dry = state.PayWelcomeRewards(apply: false);
        Assert.Contains("bob: would pay 125 gm$; the gm$ include, instead of items the account may not own more of: 1 x item 4 = 85 gm$, 1 x item 5 = 40 gm$; not given and not paid (every player has it, or no gm$ price): 1 x item 6", dry[0]);
        Assert.Equal(gm, Gm(b));
        Assert.Equal("paid 1", state.PayWelcomeRewards(apply: true)[^1]);
        Assert.Equal(gm + 125, Gm(b));  // the amount the dry run said, with the items on sale
        Assert.Equal([1, 1, 1], new[] { 4L, 5, 6 }.Select(i => Owned(b, i)));
        Assert.Equal(["paid 0"], state.PayWelcomeRewards(apply: true));
    }

    [Fact]
    public void PayQualifiedListsTheItemsGivenAndThePaidInGmWithTheAmountAndApplyPaysExactlyThatOnce()
    {
        Referral("""{"tiers": [{"recruits": 1, "reward": null}]}""");
        var (a, b) = (Account("alice"), Account("bob"));
        Recruit(b, a);
        Qualify(b);
        Own(a, 4);
        Referral("""{"tiers": [{"recruits": 1, "reward": {"gm": 100, "items": [{"id": 3, "count": 1}, {"id": 4, "count": 2}]}}]}""");  // two copies of an item the player may own one of, and he owns it
        var gm = Gm(a);

        var dry = state.PayReferralMilestones(apply: false);
        Assert.Contains("tier 1: would pay 270 gm$, 1 x item 3; the gm$ include, instead of items the account may not own more of: 2 x item 4 = 170 gm$", dry[0]);
        Assert.Equal((gm, 0, 1), (Gm(a), Owned(a, 3), Owned(a, 4)));
        Assert.Equal("paid 1", state.PayReferralMilestones(apply: true)[^1]);
        Assert.Equal((gm + 270, 1, 1), (Gm(a), Owned(a, 3), Owned(a, 4)));
        Assert.Equal(["paid 0"], state.PayReferralMilestones(apply: true));
    }

    void LinkNow(long recruit)  // a recruit links Discord on the serving server (LinkedRoles.Link)
    {
        Link(recruit);
        using var con = state.Store.Open(recruit);
        con.Begin();
        state.SettleReferralOf(con, recruit, linkedNow: true);
        con.Commit();
    }

    [Fact]
    public void ATierAddedAboveRecruitsAlreadyPaidAsExtrasPaysNothingAtOnceAndPayQualifiedListsNothingForThem()
    {
        const string Extra = ", \"extra_recruit_reward\": {\"gm\": 7}}";
        Referral("{\"weekly_cap\": 100, \"tiers\": [{\"recruits\": 1, \"reward\": {\"gm\": 100}}]" + Extra);
        var a = Account("alice");
        var gm = Gm(a);
        foreach (var r in Bring(a, 3)) Qualify(r);
        Assert.Equal(gm + 114, Gm(a));  // the tier, and recruits 2 and 3 as extras

        Referral("{\"weekly_cap\": 100, \"tiers\": [{\"recruits\": 1, \"reward\": {\"gm\": 100}}, {\"recruits\": 3, \"reward\": {\"gm\": 1000}}]" + Extra);
        Status(a);  // a check
        Assert.Equal(gm + 114, Gm(a));  // the new tier is not paid for recruits already paid
        Assert.Equal(["dry run: 0 to pay; add --apply to pay"], state.PayReferralMilestones(apply: false));  // and a position paid as an extra is not paid again as the tier
        Assert.Equal(["paid 0"], state.PayReferralMilestones(apply: true));
        Assert.Equal(gm + 114, Gm(a));
    }

    [Fact]
    public void AnExtraRewardSetOnAStoreWithNoExtraRowsPaysNothingAtOnceAndPayQualifiedPaysTheRecruitsOnce()
    {
        Referral("""{"weekly_cap": 100, "tiers": [{"recruits": 1, "reward": {"gm": 100}}]}""");
        var a = Account("alice");
        var gm = Gm(a);
        foreach (var r in Bring(a, 3)) Qualify(r);
        Sql("DELETE FROM referral_payouts WHERE kind IN ('tier_extra', 'discord_extra')");  // the store of a server before the extra rewards

        Referral("""{"weekly_cap": 100, "tiers": [{"recruits": 1, "reward": {"gm": 100}}], "extra_recruit_reward": {"gm": 7}}""");
        Status(a);
        Assert.Equal(gm + 100, Gm(a));
        var dry = state.PayReferralMilestones(apply: false);
        Assert.Equal(3, dry.Count);
        Assert.Contains("tier_extra 2: would pay 7 gm$", dry[0]);
        Assert.Equal(gm + 100, Gm(a));
        Assert.Equal("paid 2", state.PayReferralMilestones(apply: true)[^1]);
        Assert.Equal(gm + 114, Gm(a));
        Assert.Equal(["paid 0"], state.PayReferralMilestones(apply: true));
    }

    [Fact]
    public void LoweringTheLastTierPaysTheExtraNothingAtOnceForRecruitsCountedBeforeAndPayQualifiedPaysThemOnce()
    {
        const string Extra = ", \"extra_recruit_reward\": {\"gm\": 7}}";
        Referral("{\"weekly_cap\": 100, \"tiers\": [{\"recruits\": 1, \"reward\": {\"gm\": 100}}, {\"recruits\": 5, \"reward\": {\"gm\": 500}}]" + Extra);
        var a = Account("alice");
        var gm = Gm(a);
        foreach (var r in Bring(a, 3)) Qualify(r);
        Assert.Equal(gm + 100, Gm(a));

        Referral("{\"weekly_cap\": 100, \"tiers\": [{\"recruits\": 1, \"reward\": {\"gm\": 100}}]" + Extra);  // the last tier is now 1
        Status(a);
        Assert.Equal(gm + 100, Gm(a));
        Assert.Equal("paid 2", state.PayReferralMilestones(apply: true)[^1]);
        Assert.Equal(gm + 114, Gm(a));
        Qualify(Bring(a, 1)[0]);  // the next recruit pays its extra at once
        Assert.Equal(gm + 121, Gm(a));
    }

    [Fact]
    public void AnExtraPaidAsATierIsNotPaidAgainWhenTheTierIsRemovedAndTheDiscordStepsFollowTheLinkThatReachesThem()
    {
        Referral("""{"weekly_cap": 100, "tiers": [{"recruits": 1, "reward": {"gm": 100}}, {"recruits": 3, "reward": {"gm": 300}}], "extra_recruit_reward": {"gm": 7}, "discord_milestones": [{"recruits": 1, "reward": {"em": 50}}], "extra_discord_reward": {"em": 3}}""");
        var a = Account("alice");
        var (gm, em) = (Gm(a), Em(a));
        var recruits = Bring(a, 3);
        foreach (var r in recruits) Qualify(r);
        Assert.Equal(gm + 400, Gm(a));
        Referral("""{"weekly_cap": 100, "tiers": [{"recruits": 1, "reward": {"gm": 100}}], "extra_recruit_reward": {"gm": 7}, "discord_milestones": [{"recruits": 1, "reward": {"em": 50}}], "extra_discord_reward": {"em": 3}}""");
        Status(a);
        var dry = state.PayReferralMilestones(apply: false);
        Assert.Equal(2, dry.Count);  // position 2 was never paid; position 3 was paid as the removed tier
        Assert.Contains("tier_extra 2: would pay 7 gm$", dry[0]);

        foreach (var r in recruits) LinkNow(r);  // each new link is the step it reaches, the first the milestone and the others the extra
        Assert.Equal(em + 56, Em(a));
    }

    [Fact]
    public void TheRecruitsAreSortedWithTheClosestToQualifyingFirstThenTheQualifiedLatestFirst()
    {
        var (a, bob, cat, dan, eve, fay) = (Account("alice"), Account("bob"), Account("cat"), Account("dan"), Account("eve"), Account("fay"));
        foreach (var r in new[] { bob, cat, dan, eve, fay }) Recruit(r, a);
        Score(bob, 5);  // 0.5
        Play(cat, 1);
        Score(cat, 8);  // 0.5 + 0.8
        Qualify(eve);
        at += Hour;
        Qualify(fay);
        var list = Recruits(a);
        Assert.Equal(["cat", "bob", "dan", "fay", "eve"], list.Select(r => (string)r!["handle"]!));
        Assert.Equal([1.0, 0.0, 0.0, 2.0, 2.0], list.Select(r => (double)r!["hours"]!));
        Assert.Equal([8L, 5L, 0L, 10L, 10L], list.Select(r => (long)r!["score"]!));
        Assert.Equal(Hour, (long)list[3]!["qualifiedAt"]! - (long)list[4]!["qualifiedAt"]!);
    }

    [Fact]
    public void AnOperatorListsAndRevokesAnUnpaidEntryOnly()
    {
        var (a, b, c) = (Account("alice"), Account("bob"), Account("carol"));
        Recruit(b, a);
        Recruit(c, a);
        Qualify(c);

        var (done, message) = state.RevokeReferral(b);
        Assert.True(done);
        Assert.Contains("dropped", message);
        Assert.Empty(Recruits(a).Where(r => (string)r!["handle"]! == "bob"));
        Assert.Equal("already", state.EnterReferralCode(b, Code(a)).Status);
        Assert.False(state.RevokeReferral(b).Done);  // already dropped
        Assert.Contains("already paid", state.RevokeReferral(c).Message);  // no clawback
        Assert.False(state.RevokeReferral(a).Done);  // alice entered no code

        var report = state.ReferralReport(null);
        Assert.Contains(report, l => l.Contains("alice") && l.Contains("1 counted"));
        Assert.Contains(report, l => l.Contains("bob") && l.Contains(": dropped;"));
        Assert.Contains(report, l => l.Contains("carol") && l.Contains(": paid;") && l.EndsWith("welcome reward not paid"));
        Assert.Contains(state.ReferralReport(b), l => l.Contains("entered the code of"));
        Assert.Equal(["no referral"], state.ReferralReport(Account("dave")));
    }

    [Fact]
    public void TheSettingsAreReadAgainWithoutARestartAndAWrongOneChangesNothing()
    {
        File.WriteAllText(SettingsFile, SettingsJson("{}"));
        var watch = new GmBonusWatch(state, SettingsFile, null) { Log = log.Add };
        var (a, b, c, d) = (Account("alice"), Account("bob"), Account("carol"), Account("dave"));
        void Write(string json)
        {
            File.WriteAllText(SettingsFile, SettingsJson(json));
            File.SetLastWriteTimeUtc(SettingsFile, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++edits));
        }

        Write("""{"referral": {"recruit_reward": {"gm": 10}}}""");
        watch.Check();
        Assert.Contains(log, l => l.StartsWith("referral: 1 read"));
        var gm = Gm(b);
        Recruit(b, a);
        Assert.Equal(gm + 10, Gm(b));

        log.Clear();
        Write("""{"referral": {"recruit_reward": {"gm": 10}, "weekly_cap": 0}}""");
        watch.Check();
        Assert.Single(log);
        Assert.Contains("settings: not applied, every setting in force stays: referral.weekly_cap", log[0]);
        gm = Gm(c);
        Recruit(c, a);
        Assert.Equal(gm + 10, Gm(c));  // the reward in force stays

        log.Clear();
        Write("""{"referral": {"recruit_reward": {"items": [{"id": 99999, "count": 1}]}}}""");
        watch.Check();
        Assert.Contains("item 99999 is not in the catalogue", Assert.Single(log));

        log.Clear();
        Write("""{"max_body_bytes": 5}""");  // the block removed: the defaults, no reward
        watch.Check();
        gm = Gm(d);
        Recruit(d, a);
        Assert.Equal(gm, Gm(d));
    }

    [Theory]
    [InlineData("""{"weekly_cap": 0}""", "referral.weekly_cap")]
    [InlineData("""{"qualify_score": -1}""", "referral.qualify_score")]
    [InlineData("""{"qualify_hours": "2"}""", "referral.qualify_hours")]
    [InlineData("""{"enter_hours": -5}""", "referral.enter_hours")]
    [InlineData("""{"existing_days": 1.5}""", "referral.existing_days")]
    [InlineData("""{"recruit_reward_gm": 5}""", "referral.recruit_reward_gm: unknown")]
    [InlineData("""{"tiers": [{"recruits": 1}, {"recruits": 1}]}""", "listed twice")]
    [InlineData("""{"tiers": [{"recruits": 0}]}""", "referral.tiers")]
    [InlineData("""{"tiers": {"recruits": 1}}""", "referral.tiers")]
    [InlineData("""{"discord_milestones": [{"recruits": 1, "rewards": null}]}""", "referral.discord_milestones")]
    [InlineData("""{"recruit_reward": {"gm": -1}}""", "referral.recruit_reward.gm")]
    [InlineData("""{"recruit_reward": {"coins": 1}}""", "referral.recruit_reward")]
    [InlineData("""{"recruit_reward": {"items": [{"id": 1}]}}""", "referral.recruit_reward.items")]
    [InlineData("""{"tiers": [{"recruits": 2, "reward": {"items": [{"id": 1, "count": 0}]}}]}""", "referral.tiers[2].reward.items")]
    [InlineData("""{"extra_recruit_reward": {"gm": -1}}""", "referral.extra_recruit_reward.gm")]
    [InlineData("""{"extra_discord_reward": {"coins": 1}}""", "referral.extra_discord_reward")]
    [InlineData("""[]""", "referral: an object")]
    public void AWrongReferralBlockIsRefusedWithWhatIsWrong(string block, string why)
    {
        var e = Assert.Throws<InvalidDataException>(() => Settings.ParseReferral(JsonNode.Parse(block)));
        Assert.Contains(why, e.Message);
    }

    [Fact]
    public void TheDefaultsAreTheDocumentedOnesWithNoReward()
    {
        Settings.ParseReferral(null);
        Settings.ParseReferral(JsonNode.Parse("{}"));
        var a = Account("alice");
        var status = Status(a);
        Assert.Equal((2.0, 10L), ((double)status["qualification"]!["hours"]!, (long)status["qualification"]!["score"]!));
        Assert.Equal([1L, 3L, 5L, 10L, 20L], status["tiers"]!.AsArray().Select(t => (long)t!["recruits"]!));
        Assert.All(status["tiers"]!.AsArray(), t => Assert.Null(t!["reward"]));
        Assert.Equal([1L], status["discord"]!["milestones"]!.AsArray().Select(t => (long)t!["recruits"]!));
        Assert.Null(status["recruitReward"]);
        Assert.Null(status["extraRecruit"]!["reward"]);
        Assert.Null(status["discord"]!["extra"]!["reward"]);
        Assert.Equal((0L, 0L), ((long)status["extraRecruit"]!["reached"]!, (long)status["discord"]!["extra"]!["reached"]!));
    }

    [Fact]
    public void TheTablesAreMadeAtEveryStartAndTheReleaseTimeIsWrittenOnce()
    {
        var file = Path.Combine(tmp, "schema.db");
        var first = new Store(file);
        using (var con = first.Open())
        {
            con.Exec("UPDATE referral_release SET ts = 5");
            con.Exec("DROP TABLE referral_payouts");
        }
        var second = new Store(file);
        using var check = second.Open();
        Assert.Equal(5L, check.Scalar("SELECT ts FROM referral_release"));
        Assert.Equal(1L, check.Scalar("SELECT COUNT(*) FROM referral_release"));
        Assert.Equal(0L, check.Scalar("SELECT COUNT(*) FROM referral_payouts"));
        Assert.Equal((long)Store.Version, check.Scalar("PRAGMA user_version"));
    }

    [Fact]
    public async Task ARefusedCodeIsLoggedWithTheReasonTheAccountAndTheCodeAsEntered()
    {
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        var b = Account("bob");
        var headers = new List<(string, string)> { ("Content-Type", "application/json"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(b, TimeSpan.FromHours(1))}") };
        var (old, output) = (Console.Out, new StringWriter());
        Console.SetOut(output);
        Reply reply;
        try { reply = await server.SendAsync("POST", "web.test", "/account/referral/code", headers, Encoding.UTF8.GetBytes($$"""{"code": "ab\n\u0007cd{{new string('z', 40)}}"}""")); }
        finally { Console.SetOut(old); }
        Assert.Equal(409, reply.Status);
        var line = Assert.Single(output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.Contains("referral code refused")));
        Assert.Equal($"referral code refused: account {b}: unknown, entered \"abcd{new string('z', 28)}\"", line.TrimEnd('\r'));
    }

    [Fact]
    public async Task TheEndpointsAnswerTheSignedInPlayerAndRefuseWithTheReason()
    {
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        var (a, b) = (Account("alice"), Account("bob"));
        string Cookie(long id) => $"{SignIn.SessionCookie}={state.Store.CreateWebSession(id, TimeSpan.FromHours(1))}";
        Task<Reply> Post(long? who, string body, bool ownPage = true)
        {
            List<(string, string)> headers = [("Content-Type", "application/json")];
            if (who is { } id) headers.Add(("Cookie", Cookie(id)));
            if (ownPage) headers.Add(("X-Requested-With", "XMLHttpRequest"));
            return server.SendAsync("POST", "web.test", "/account/referral/code", headers, Encoding.UTF8.GetBytes(body));
        }

        Assert.Equal(401, (await server.SendAsync("GET", "web.test", "/account/referral")).Status);
        var mine = await server.SendAsync("GET", "web.test", "/account/referral", [("Cookie", Cookie(a))]);
        Assert.Equal(200, mine.Status);
        var json = JsonNode.Parse(mine.Body)!;
        var code = (string)json["code"]!;
        Assert.Equal($"https://web.test/join/{code}", (string)json["link"]!);
        Assert.True((bool)json["canEnter"]!);
        Assert.Empty(json["recruits"]!.AsArray());
        Assert.Equal(5, json["tiers"]!.AsArray().Count);

        Assert.Equal(401, (await Post(null, $$"""{"code": "{{code}}"}""")).Status);
        Assert.Equal(400, (await Post(b, $$"""{"code": "{{code}}"}""", ownPage: false)).Status);
        Assert.Equal(400, (await Post(b, "not json")).Status);
        Assert.Equal(400, (await Post(b, """{"code": 5}""")).Status);
        var unknown = await Post(b, """{"code": "ZZZZ2222"}""");
        Assert.Equal((409, "unknown"), (unknown.Status, (string)JsonNode.Parse(unknown.Body)!["status"]!));
        var own = await Post(a, $$"""{"code": "{{code}}"}""");
        Assert.Equal((409, "own"), (own.Status, (string)JsonNode.Parse(own.Body)!["status"]!));

        var ok = await Post(b, $$"""{"code": "{{code.ToLowerInvariant()}}"}""");
        Assert.Equal(200, ok.Status);
        var accepted = JsonNode.Parse(ok.Body)!;
        Assert.Equal(("ok", "alice"), ((string)accepted["status"]!, (string)accepted["recruiter"]!));
        Assert.Null(accepted["reward"]);
        var again = await Post(b, $$"""{"code": "{{code}}"}""");
        Assert.Equal((409, "already"), (again.Status, (string)JsonNode.Parse(again.Body)!["status"]!));

        var theirs = JsonNode.Parse((await server.SendAsync("GET", "web.test", "/account/referral", [("Cookie", Cookie(b))])).Body)!;
        Assert.Equal(("alice", code, false), ((string)theirs["recruiter"]!, (string)theirs["enteredCode"]!, (bool)theirs["canEnter"]!));
        var seen = JsonNode.Parse((await server.SendAsync("GET", "web.test", "/account/referral", [("Cookie", Cookie(a))])).Body)!["recruits"]!.AsArray();
        Assert.Equal(["bob"], seen.Select(r => (string)r!["handle"]!));
    }

    /// <summary>Sends a service's requests through the loopback server, whatever host they name.</summary>
    sealed class Via(HttpClient server) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var copy = new HttpRequestMessage(request.Method, request.RequestUri) { Content = request.Content };
            foreach (var h in request.Headers) copy.Headers.TryAddWithoutValidation(h.Key, h.Value);
            return server.SendAsync(copy, ct);
        }
    }

    [Fact]
    public async Task TheWebsitesServiceReadsTheServersOwnReplyIntoItsRecord()
    {
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        Referral("""{"recruit_reward": {"em": 9}, "tiers": [{"recruits": 1, "reward": {"gm": 5, "items": [{"id": 3, "count": 2}]}}, {"recruits": 3, "reward": null}]}""");
        var (a, b, c, d) = (Account("alice"), Account("bob"), Account("carol"), Account("dave"));
        Recruit(b, a);
        Recruit(c, a);
        Qualify(b);
        Play(c, 1.5);  // a fraction of an hour
        Score(c, 7);
        Sql("INSERT INTO discord_links (account_id, discord_id, linked_ts) VALUES (?, 'd-bob', 1)", b);
        var http = new HttpClient(new Via(server.Http)) { BaseAddress = new Uri("http://web.test/") };
        Resurgence.Services.ServerReferralService Service(long who) =>
            new(http, new Resurgence.Services.ServerCookie { Value = state.Store.CreateWebSession(who, TimeSpan.FromHours(1)), Host = "web.test" },
                Microsoft.Extensions.Logging.Abstractions.NullLogger<Resurgence.Services.ServerReferralService>.Instance);

        var page = await Service(a).GetAsync();  // the reply as the server wrote it, read into the client's record: a number of the wrong kind would make it null
        Assert.NotNull(page);
        Assert.Equal((Code(a), $"{Site}/join/{Code(a)}", true, (long?)((long)at + 72 * Hour)), (page.Code, page.Link, page.CanEnter, page.EnterUntil));
        Assert.Equal((2.0, 10), (page.Qualification.Hours, page.Qualification.Score));
        Assert.Equal([("carol", 1.5, 7, false, false), ("bob", 2.0, 10, true, true)], page.Recruits.Select(r => (r.Handle, r.Hours, r.Score, r.Qualified, r.DiscordLinked)));
        Assert.Equal((1, 1), (page.QualifiedCount, page.CountedCount));
        Assert.Equal([1, 3], page.Tiers.Select(t => t.Recruits));
        Assert.Equal([true, false], page.Tiers.Select(t => t.Reached));
        Assert.Equal((5, 0), (page.Tiers[0].Reward!.Gm, page.Tiers[0].Reward!.Em));
        Assert.Equal(("Test Loose", 3, 2), (page.Tiers[0].Reward!.Items![0].Name, page.Tiers[0].Reward!.Items![0].Id, page.Tiers[0].Reward!.Items![0].Count));
        Assert.Null(page.Tiers[1].Reward);
        Assert.Equal((1, 1), (page.Discord.LinkedCount, page.Discord.Milestones.Length));
        Assert.Equal(9, page.RecruitReward!.Em);

        var entered = await Service(d).EnterAsync(Code(a));
        Assert.True(entered.Ok);
        Assert.Equal("alice", entered.Value!.Recruiter);
        Assert.Equal(9, entered.Value.Reward!.Em);
        Assert.Equal("Referral.Error.already", (await Service(d).EnterAsync(Code(a))).Error);
        var mine = await Service(d).GetAsync();
        Assert.Equal(("alice", Code(a), false), (mine!.Recruiter, mine.EnteredCode, mine.CanEnter));
    }

    [Fact]
    public void ASteamIdThatEnteredACodeCannotEnterAnotherAfterDeletingItsAccountAndSigningUpAgain()
    {
        var (a, b) = (Account("alice"), Account("bob"));
        Recruit(b, a);
        state.Store.DeleteAccount(b);
        var again = state.Store.NextServerId();
        state.CreateAccount(again, "bob2", "steam-bob");
        Assert.False((bool)Status(again)["canEnter"]!);
        Assert.Equal("already", state.EnterReferralCode(again, Code(a)).Status);
        Assert.Empty(Recruits(a));

        var other = Account("carol");  // another Steam id is free to enter
        Assert.Equal("ok", state.EnterReferralCode(other, Code(a)).Status);
    }

    [Fact]
    public void ABannedRecruiterIsPaidNothingNotEvenByPayQualified()
    {
        Referral("""{"tiers": [{"recruits": 1, "reward": {"gm": 100}}]}""");
        var (a, b) = (Account("alice"), Account("bob"));
        Recruit(b, a);
        var gm = Gm(a);
        Ban("alice");
        Qualify(b);
        Assert.Equal(gm, Gm(a));
        Assert.True((bool)Status(a)["recruits"]![0]!["qualified"]!);  // his recruit is still brought up to date
        Assert.Equal(["paid 0"], state.PayReferralMilestones(apply: true));
        Assert.Equal(gm, Gm(a));
    }

    [Fact]
    public void ALockedRecruiterIsPaidNothingAndAfterTheUnlockOnlyThePayCommandPaysHim()
    {
        Referral("""{"tiers": [{"recruits": 1, "reward": {"gm": 100}}]}""");
        var (a, b) = (Account("alice"), Account("bob"));
        Recruit(b, a);
        var gm = Gm(a);
        Assert.Equal(200, Locks.LockAccount(state, "alice", null).Status);
        Qualify(b);
        Assert.Equal(gm, Gm(a));
        Assert.Equal(["paid 0"], state.PayReferralMilestones(apply: true));
        Assert.Equal(gm, Gm(a));

        Assert.Equal(200, Locks.UnlockAccount(state, "alice").Status);
        state.PayReferralMilestones(apply: true);
        Assert.Equal(gm + 100, Gm(a));
    }

    [Fact]
    public void AWelcomeRewardSkippedWhileTheRecruitIsLockedIsPaidAfterTheUnlockByPayWelcome()
    {
        var (a, b) = (Account("alice"), Account("bob"));
        Recruit(b, a);  // entered while the reward was unset: no welcome_ts
        Referral("""{"recruit_reward": {"gm": 7}}""");
        var gm = Gm(b);
        Assert.Equal(200, Locks.LockAccount(state, "bob", null).Status);
        Assert.Equal(["dry run: 0 to pay; add --apply to pay"], state.PayWelcomeRewards(apply: false));  // skipped while locked
        Assert.Equal(["paid 0"], state.PayWelcomeRewards(apply: true));
        Assert.Equal(gm, Gm(b));

        Assert.Equal(200, Locks.UnlockAccount(state, "bob").Status);
        Assert.Contains("bob: would pay 7 gm$", state.PayWelcomeRewards(apply: false)[0]);  // the entry is still unpaid and now payable
        Assert.Equal("paid 1", state.PayWelcomeRewards(apply: true)[^1]);
        Assert.Equal(gm + 7, Gm(b));
    }

    [Fact]
    public void TheStartPassAndAnAdminProcessSettleNothingOnlyTheServingServerDoes()
    {
        Referral("""{"tiers": [{"recruits": 1, "reward": null}]}""");
        var (a, b) = (Account("alice"), Account("bob"));
        Recruit(b, a);
        state = Open(live: false);  // the state an admin command (or the constructor's start pass) works with
        Qualify(b);
        long Payouts()
        {
            using var con = state.Store.Open();
            return (long)con.Scalar("SELECT COUNT(*) FROM referral_payouts")! + (long)con.Scalar("SELECT COUNT(*) FROM referrals WHERE qualified_ts IS NOT NULL")!;
        }
        Assert.Equal(0L, Payouts());  // the recruit's hours and score changed, and nothing was written
        Assert.NotEmpty(state.ReferralReport(null));  // listing writes nothing either
        Assert.Equal(0L, Payouts());

        state = Open(live: false);  // another start: its pass over every account's hunterscore settles nothing
        Assert.Equal(0L, Payouts());
        state = Open();  // serving: the next change of the recruit's progress settles
        Score(b, 11);
        Assert.Equal(2L, Payouts());
    }
}

/// <summary>A backup restored onto a recruit (the zip, the operator's approve that moves the account to the backup's user id, an archive claim) never counts as hunterscore gained since his entry: the baseline moves in the restore's own transaction.</summary>
public class ReferralRestoreTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test")))) { ["upload_min_free_bytes"] = 0L };
    static readonly Facts Ranks = Facts.Parse("""{"format": 1, "ranks": {"cap": 1000, "rows": [{"id": 1, "title": "One", "category": "animal", "species": 1}]}}""");
    const long Hour = 3600;
    const string Steam = "76561190000000000";  // the one TestZip.Own claims
    const string Stats = """{"duration":3600,"distance":12.5,"data":{"collectables":{},"weapon":{},"animal":{"1":{"ethical_kills":500}},"daily_missions":{}}}""";
    Loopback server = null!;
    double at = Math.Floor(Py.Now());

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false, facts: Ranks) { Clock = () => at, PlaytimeSince = 0, LiveReferrals = true };
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    long Account(string handle, string? steam = null)
    {
        var id = state.Store.NextServerId();
        state.CreateAccount(id, handle, steam ?? $"steam-{handle}");
        return id;
    }

    string Code(long account) => (string)state.ReferralStatus(account, "https://web.test")["code"]!;

    void Recruit(long recruiter, long recruit) => Assert.Equal("ok", state.EnterReferralCode(recruit, Code(recruiter)).Status);

    JsonNode Only(long recruiter) => state.ReferralStatus(recruiter, "https://web.test")["recruits"]!.AsArray().Single()!;

    void Play(long account, double hours)
    {
        using var con = state.Store.Open(account);
        con.Exec("INSERT INTO expeditions (account_id, start_ts, end_ts, last_seen, stats) VALUES ($a, ?, ?, ?, ?)", at, at + hours * Hour, at + hours * Hour,
                 """{"data": {"animal": {}, "weapon": {}, "collectables": {}}, "duration": 0, "distance": 0}""");
    }

    void Score(long account, int score)
    {
        using var con = state.Store.Open(account);
        PlayerRows.SetStatistics(con, O("{\"animal\": {\"1\": {\"ethical_kills\": " + score + "}}}"), 0, 0, null, null);
        state.UpdateHunterscore(con, account);
    }

    (double Baseline, double Stored) Scores(long recruit)
    {
        using var con = state.Store.Open();
        return (Convert.ToDouble(con.Scalar("SELECT score_at_entry FROM referrals WHERE recruit_id = ?", recruit)), Convert.ToDouble(con.Scalar("SELECT json_extract(account, '$.hunterscore') FROM accounts WHERE id = ?", recruit)));
    }

    /// <summary>What the restore is not: the recruit's 500 hunterscore from the backup are not gained; 2 more hours and 10 more score after it are.</summary>
    void AssertNotGainedThenGained(long recruiter, long recruit, double hoursBefore)
    {
        var row = Only(recruiter);
        Assert.Equal((false, 0L, hoursBefore), ((bool)row["qualified"]!, (long)row["score"]!, (double)row["hours"]!));
        Assert.Equal((500.0, 500.0), Scores(recruit));  // the baseline moved with the stored score
        Play(recruit, 2);
        Score(recruit, 510);
        Assert.True((bool)Only(recruiter)["qualified"]!);
    }

    [Fact]
    public void ARestoredZipIsNotHunterscoreGainedSinceTheEntry()
    {
        var (a, b) = (Account("alice"), Account("bob"));
        Recruit(a, b);
        Play(b, 3);  // the recruit has the hours and no score yet: the backup's 500 would qualify him if they counted
        Restorer.Import(state, TestZip.Own().Replace("Statistics_total.json", Stats).Write(tmp), b, tmp);
        Assert.Equal("sample", Only(a)["handle"]!.GetValue<string>());
        AssertNotGainedThenGained(a, b, 3);
    }

    [Fact]
    public async Task AnApprovedZipThatMovesTheAccountToTheBackupsUserIdKeepsTheEntryAndNotTheScore()
    {
        var (a, b) = (Account("alice"), Account("bob", Steam));
        Recruit(a, b);
        var cookie = state.Store.CreateWebSession(b, TimeSpan.FromDays(1));
        var zip = File.ReadAllBytes(TestZip.Own().Replace("Statistics_total.json", Stats).Write(tmp, "mine.zip"));
        var sent = await server.SendAsync("POST", "web.test", "/account/restore", [("Content-Type", "application/zip"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", "hr_session=" + cookie)], zip);
        Assert.Equal("review", (string)JsonNode.Parse(sent.Body)!["status"]!);
        long waiting;
        using (var con = state.Store.Open(b)) waiting = (long)con.Scalar("SELECT MAX(id) FROM uploads WHERE account_id = $a")!;

        Assert.Equal("restored", new Uploads(state, tmp).Approve(waiting).Kind);
        Assert.False(state.Store.AccountExists(b));  // the account is 1001 now: the entry and the recruiter's list moved with it
        Assert.Equal("sample", Only(a)["handle"]!.GetValue<string>());
        using (var con = state.Store.Open())
            Assert.Equal(1001L, con.Scalar("SELECT recruit_id FROM referrals WHERE recruiter_id = ?", a));
        AssertNotGainedThenGained(a, 1001, 0);
    }

    [Fact]
    public void AnArchivedRanksBaseCountedByTheStartRecountIsNotHunterscoreGained()
    {
        var (a, b) = (Account("alice"), Account("bob"));
        Recruit(a, b);
        Play(b, 3);
        using (var con = state.Store.Open(b))  // a claim from before the base was counted: the archive held its ranks page and no statistics
            PlayerRows.SetExtra(con, "game_user_3001_ranks.json", JsonNode.Parse("""[{"category_id": 1, "id": 1, "value": 500}]"""));
        state.RecountHunterscores();  // the start pass: the score becomes 500
        Assert.Equal((0L, 3.0), ((long)Only(a)["score"]!, (double)Only(a)["hours"]!));
        Assert.Equal((500.0, 500.0), Scores(b));
        Assert.False((bool)Only(a)["qualified"]!);
        using (var con = state.Store.Open(b))  // 10 kills of its hunts here
        {
            con.Exec("INSERT INTO expeditions (account_id, start_ts, end_ts, last_seen, stats) VALUES ($a, ?, ?, ?, ?)", at, at + 2 * Hour, at + 2 * Hour,
                     """{"data": {"animal": {"1": {"ethical_kills": 10}}, "weapon": {}, "collectables": {}}, "duration": 0, "distance": 0}""");
            state.UpdateHunterscore(con, b);
        }
        Assert.True((bool)Only(a)["qualified"]!);
    }

    [Fact]
    public void AnArchivedRanksBaseIsNotGainedWhicheverRequestCountsItFirst()
    {
        var (a, b) = (Account("alice"), Account("bob"));
        Recruit(a, b);
        Play(b, 3);
        using (var con = state.Store.Open(b))
        {
            PlayerRows.SetExtra(con, "game_user_3001_ranks.json", JsonNode.Parse("""[{"category_id": 1, "id": 1, "value": 500}]"""));
            state.UpdateHunterscore(con, b, closing: false);  // a heartbeat during the start passes counts the base before the recount does
        }
        Assert.Equal((500.0, 500.0), Scores(b));
        Assert.False((bool)Only(a)["qualified"]!);
        state.RecountHunterscores();  // the recount sees no change and moves nothing again
        Assert.Equal((500.0, 500.0), Scores(b));
        Assert.False((bool)Only(a)["qualified"]!);
    }

    [Fact]
    public void AnArchiveClaimIsNotHunterscoreGainedSinceTheEntry()
    {
        var archive = Path.Combine(tmp, "archive.db");
        using (var con = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={archive};Pooling=False"))
        {
            con.Open();
            void Run(string sql, params (string, object)[] ps)
            {
                using var cmd = con.CreateCommand();
                cmd.CommandText = sql;
                foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v);
                cmd.ExecuteNonQuery();
            }
            Run("CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT); INSERT INTO meta VALUES ('format', '1');"
                + "CREATE TABLE player(uid INTEGER PRIMARY KEY, handle TEXT NOT NULL, hostname TEXT NOT NULL, hunterscore INTEGER NOT NULL);"
                + "CREATE UNIQUE INDEX player_hostname ON player(hostname);"
                + "CREATE TABLE reply(uid INTEGER NOT NULL, path TEXT NOT NULL, endpoint TEXT NOT NULL, params TEXT NOT NULL, status INTEGER NOT NULL, body BLOB NOT NULL, PRIMARY KEY(uid, path));"
                + "INSERT INTO player VALUES (3001, 'Alpha', 'alpha', 500);");
            void Reply(string path, string endpoint, string body, params (string K, string V)[] ps) =>
                Run("INSERT INTO reply VALUES (3001, $p, $e, $q, 200, $b)", ("$p", path), ("$e", endpoint),
                    ("$q", new JsonObject([.. ps.Select(p => KeyValuePair.Create(p.K, (JsonNode?)p.V))]).ToJsonString()), ("$b", Encoding.UTF8.GetBytes(body)));
            var user = ("user_id", "3001");
            Reply("Public_user_getByHostname__hostname=Alpha.json", "/v1/Public_user/getByHostname", """{"id":3001,"handle":"Alpha","hostname":"alpha","hunterscore":500}""", ("hostname", "Alpha"));
            Reply("Inventory_dict__user_id=3001.json", "/v1/Inventory/dict", """{"500":[{"id":9001,"slot":1,"units":3,"metadata":{}}]}""", user);
            Reply("Skill_list__user_id=3001.json", "/v1/Skill/list", $$"""{"weapon":{"200":10.2},"tracking":[{{TestZip.Zeros(59, "1.5")}}],"spotting":[{{TestZip.Zeros(59, "2")}}]}""", user);
            Reply("Statistics_total__user_id=3001.json", "/v1/Statistics/total", Stats, user);
            Reply("Achievement_stats__user_id=3001.json", "/v1/Achievement/stats", "[]", user);
            Reply("Trophy_list__user_id=3001__offset=0__limit=100000.json", "/v1/Trophy/list", """{"total":0,"trophies":[]}""", user, ("offset", "0"), ("limit", "100000"));
            Reply("game_user_3001_lodges.json", "/game/user/3001/lodges", "[]");
        }
        var (a, b) = (Account("alice"), Account("bob"));
        Recruit(a, b);
        Play(b, 3);
        var done = new Claims(state, new Archive(archive), tmp).Claim(b, "ALPHA", useOldName: true, confirmOverwrite: true);
        Assert.Equal((200, "restored"), (done.Status, done.Kind));
        AssertNotGainedThenGained(a, b, 3);
    }
}
