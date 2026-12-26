using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The daily links of the Rewards page (#1563, docs/server.md#daily-links): a claim pays the link's reward once per account, link and UTC day, as a wallet row "Daily reward" with no bonus; the setting's checks and reload; the two endpoints.
/// The clock is `at` (the claims' day), as in the daily mission tests. The catalogue has items 0, 2 and 3.</summary>
public class DailyLinksTests : StateTestBase
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    const string Catalogue = """
        {"species": [], "reserves": [], "locations": [],
         "items": [
           {"id": 0, "name": "Test Rifle", "variationname": "Blue", "subcat": {"id": 4}, "price": 100, "inventory": {}, "fit": {}},
           {"id": 2, "name": "Test Refill", "subcat": {"id": 5}, "price": 5, "units": {"count": 3, "name": "uses"}, "inventory": {}, "fit": {}},
           {"id": 3, "name": "Test Limited", "subcat": {"id": 4}, "price": 5, "ownLimit": 1, "inventory": {}, "fit": {}}],
         "categories": [{"id": 1, "title": "Weapons", "subcategories": [{"id": 4, "title": "Rifles"}], "default": 4},
                        {"id": 2, "title": "Supplies", "subcategories": [{"id": 5, "title": "Refills"}], "default": 5}],
         "bundles": [{"id": 900, "name": "Test Set", "price": 8, "items": [3]}]}
        """;

    const string Two = """
        [{"key": "profile", "url": "https://example.com/profile", "label": "My profile", "reward": {"gm": 50}},
         {"key": "site", "url": "https://example.com/", "label": "My site", "reward": {"gm": 30, "em": 5, "items": [{"id": 2, "count": 1}]}}]
        """;

    double at = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
    readonly List<string> log = [];

    public DailyLinksTests() => state = Open();

    State Open() => new(Db, Py.DumpBytes(CONNECT), BASE, ICON, (JsonObject)JsonNode.Parse(Catalogue)!, LOCALE, TEXTURES, offline: false) { Clock = () => at };

    string SettingsFile => Path.Combine(tmp, "settings.json");

    long Account(string handle)
    {
        var id = state.Store.NextServerId();
        state.CreateAccount(id, handle, $"steam-{handle}");
        return id;
    }

    void Links(string json) => state.LoadDailyLinks(JsonNode.Parse(json));

    double Gm(long account) => state.Wallet(account)["gm"]!.GetValue<double>();

    double Em(long account) => state.Wallet(account)["em"]!.GetValue<double>();

    long Rows(long account)
    {
        using var con = state.Store.Open(account);
        return (long)con.Scalar("SELECT COUNT(*) FROM wallet_log WHERE account_id = $a AND summary = ?", State.DailyLinkSummary)!;
    }

    JsonArray Status(long account) => state.DailyLinksStatus(account)["links"]!.AsArray();

    [Fact]
    public void AClaimPaysTheRewardOnceADayAndAgainAfterMidnightUtc()
    {
        Links(Two);
        var a = Account("alice");
        var start = Gm(a);
        Assert.Equal("https://example.com/profile", state.ClaimDailyLink(a, "profile"));
        Assert.Equal(start + 50, Gm(a));

        Assert.Equal("https://example.com/profile", state.ClaimDailyLink(a, "profile"));  // the address is answered all the same
        Assert.Equal((start + 50, 1L), (Gm(a), Rows(a)));

        var midnight = (Math.Floor(at / 86400) + 1) * 86400;
        at = midnight - 1;
        state.ClaimDailyLink(a, "profile");
        Assert.Equal(start + 50, Gm(a));
        Assert.Equal(midnight, (double)(long)state.DailyLinksStatus(a)["resetAt"]!);
        at = midnight;
        Assert.True(Status(a).All(l => !(bool)l!["claimed"]!));
        state.ClaimDailyLink(a, "profile");
        Assert.Equal((start + 100, 2L), (Gm(a), Rows(a)));
    }

    [Fact]
    public async Task TwoLinksAreClaimedIndependentlyAndTwoClaimsOfOneAtOnceCreditOnce()
    {
        Links(Two);
        var (a, b) = (Account("alice"), Account("bob"));
        var (gm, em) = (Gm(a), Em(a));
        state.ClaimDailyLink(a, "profile");
        Assert.Equal([true, false], Status(a).Select(l => (bool)l!["claimed"]!));
        state.ClaimDailyLink(a, "site");
        Assert.Equal((gm + 80, em + 5), (Gm(a), Em(a)));
        Assert.Equal(1, state.Inventory(a).Count(i => (long)i!["item_id"]! == 2));
        Assert.Equal([false, false], Status(b).Select(l => (bool)l!["claimed"]!));  // another account's claims are its own

        var gmB = Gm(b);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => state.ClaimDailyLink(b, "profile"), TestContext.Current.CancellationToken)));
        Assert.Equal((gmB + 50, 1L), (Gm(b), Rows(b)));
    }

    [Fact]
    public void AnItemTheAccountOwnsUpToItsLimitPaysItsGmPriceInTheSameDailyRewardRow()
    {
        Links("""
            [{"key": "item", "url": "https://example.com/item", "label": "Item", "reward": {"gm": 10, "items": [{"id": 3, "count": 1}]}},
             {"key": "set", "url": "https://example.com/set", "label": "Set", "reward": {"bundles": [900]}}]
            """);
        var (a, b) = (Account("alice"), Account("bob"));
        foreach (var who in new[] { a, b })
        {
            using var own = state.Store.Open(who);
            own.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata) VALUES ($a, 990003, 3, 0, '{}')");
        }
        var (gmA, gmB) = (Gm(a), Gm(b));
        state.ClaimDailyLink(a, "item");
        state.ClaimDailyLink(b, "set");

        Assert.Equal((gmA + 10 + 85, gmB + 136), (Gm(a), Gm(b)));  // 5 em$ x 17 and the bundle's 8 em$ x 17 as gm$
        Assert.Equal((1L, 1L), (Rows(a), Rows(b)));  // one row each, still called "Daily reward"
        using var con = state.Store.Open(a);
        Assert.Equal(1L, (long)con.Scalar("SELECT COUNT(*) FROM items WHERE account_id = $a AND item_id = 3")!);
    }

    [Fact]
    public void TheWalletRowIsDailyRewardAtItsBaseWithNoBonusEvenInAHarvestBonusAndTheHuntingStatisticsIgnoreIt()
    {
        Links("""[{"key": "profile", "url": "https://example.com/profile", "label": "My profile", "reward": {"gm": 50}}]""");
        state.LoadHarvestGmBonuses(Settings.ParseHarvestGmBonus(JsonNode.Parse("""{"multiplier": 2, "from": "2026-12-01T00:00:00Z", "until": "2026-12-31T00:00:00Z"}"""), (long)at));
        var a = Account("alice");
        var start = Gm(a);
        state.ClaimDailyLink(a, "profile");

        Assert.Equal(start + 50, Gm(a));  // not doubled
        using var con = state.Store.Open(a);
        var row = Assert.Single(con.Rows("SELECT summary, amount, base, bonus_event, currency FROM wallet_log WHERE account_id = $a AND summary = 'Daily reward'"));
        Assert.Equal(("Daily reward", 50.0, 50.0, DBNull.Value, "gm"), (row[0], Convert.ToDouble(row[1]), Convert.ToDouble(row[2]), row[3], row[4]));
        var update = con.Rows("SELECT body FROM pending WHERE account_id = $a").Select(r => JsonNode.Parse((string)r[0])!).Single(b => (int?)b["update"] == 15);
        Assert.Equal(("gm", start + 50), ((string)update["type"]!, update["amount"]!.GetValue<double>()));  // a running game is told

        Assert.Empty(state.HuntingAdmin()["players"]!.AsArray());  // no hunt and no listed reward: the player is not in the figures
    }

    [Fact]
    public void ACaseChangeOfAKeyInTheSettingIsNotANewLink()
    {
        Links("""[{"key": "Profile", "url": "https://example.com/profile", "label": "My profile", "reward": {"gm": 50}}]""");
        var a = Account("alice");
        var start = Gm(a);
        state.ClaimDailyLink(a, "Profile");

        Links("""[{"key": "profile", "url": "https://example.com/profile", "label": "My profile", "reward": {"gm": 50}}]""");
        Assert.True((bool)Status(a)[0]!["claimed"]!);
        state.ClaimDailyLink(a, "profile");
        Assert.Equal((start + 50, 1L), (Gm(a), Rows(a)));
    }

    [Fact]
    public void AnUnknownKeyOrOneInAnotherCaseIsNothing()
    {
        Links(Two);
        var a = Account("alice");
        Assert.Null(state.ClaimDailyLink(a, "other"));
        Assert.Null(state.ClaimDailyLink(a, "PROFILE"));  // the key is as it is in the setting
        Assert.Equal(0L, Rows(a));
    }

    [Theory]
    [InlineData("""[{"key": "a", "url": "http://example.com/", "label": "A", "reward": {"gm": 1}}]""", "daily_links[0].url")]
    [InlineData("""[{"key": "a", "url": "https://user@example.com/", "label": "A", "reward": {"gm": 1}}]""", "without a user name or password")]
    [InlineData("""[{"key": "a", "url": "https://user:pw@example.com/", "label": "A", "reward": {"gm": 1}}]""", "without a user name or password")]
    [InlineData("""[{"key": "a", "url": "ftp://example.com/", "label": "A", "reward": {"gm": 1}}]""", "daily_links[0].url")]
    [InlineData("""[{"key": "a", "url": "https://example.com/ x", "label": "A", "reward": {"gm": 1}}]""", "daily_links[0].url")]
    [InlineData("""[{"key": "a", "url": "https://example.com/", "label": "A", "reward": {"gm": 1}}, {"key": "A", "url": "https://example.com/2", "label": "B", "reward": {"gm": 1}}]""", "listed twice")]
    [InlineData("""[{"key": "a b", "url": "https://example.com/", "label": "A", "reward": {"gm": 1}}]""", "daily_links[0].key")]
    [InlineData("""[{"key": "a", "url": "https://example.com/", "label": "", "reward": {"gm": 1}}]""", "daily_links[0].label")]
    [InlineData("""[{"key": "a", "url": "https://example.com/", "label": "A"}]""", "daily_links[0].reward")]
    [InlineData("""[{"key": "a", "url": "https://example.com/", "label": "A", "reward": {"gm": 0}}]""", "daily_links[0].reward")]
    [InlineData("""[{"key": "a", "url": "https://example.com/", "label": "A", "reward": {"gm": -1}}]""", "daily_links[0].reward.gm")]
    [InlineData("""[{"key": "a", "url": "https://example.com/", "label": "A", "reward": {"gm": 1}, "extra": 1}]""", "a list of at most 10")]
    [InlineData("""{"key": "a"}""", "a list of at most 10")]
    public void AWrongListIsRefusedWholeWithWhatIsWrong(string list, string why)
    {
        var e = Assert.Throws<InvalidDataException>(() => Settings.ParseDailyLinks(JsonNode.Parse(list)));
        Assert.Contains(why, e.Message);
    }

    [Fact]
    public void MoreThanTenLinksAreRefusedAndNoneOrAnEmptyListIsNoSection()
    {
        var eleven = new JsonArray([.. Enumerable.Range(0, 11).Select(n => (JsonNode?)JsonNode.Parse($$$"""{"key": "k{{{n}}}", "url": "https://example.com/{{{n}}}", "label": "L", "reward": {"gm": 1}}"""))]);
        Assert.Contains("at most 10", Assert.Throws<InvalidDataException>(() => Settings.ParseDailyLinks(eleven)).Message);
        Settings.ParseDailyLinks(new JsonArray([.. eleven.Take(10).Select(n => n!.DeepClone())]));
        var a = Account("alice");
        Links("[]");
        Assert.Empty(Status(a));
        Links(Two);
        state.LoadDailyLinks(null);
        Assert.Empty(Status(a));
        Assert.Null(state.ClaimDailyLink(a, "profile"));  // nothing is paid with no setting
    }

    [Fact]
    public void AnItemTheCatalogueLacksRefusesTheWholeListAndTheOneInForceStays()
    {
        Links(Two);
        var bad = """[{"key": "x", "url": "https://example.com/x", "label": "X", "reward": {"items": [{"id": 777, "count": 1}]}}]""";
        Assert.Contains("item 777", Assert.Throws<InvalidDataException>(() => Links(bad)).Message);
        var a = Account("alice");
        Assert.Equal(["profile", "site"], Status(a).Select(l => (string)l!["key"]!));
    }

    [Fact]
    public void RemovingALinkHidesItAndChangingItsAddressAllowsNoSecondClaimTheSameDay()
    {
        Links(Two);
        var a = Account("alice");
        var start = Gm(a);
        state.ClaimDailyLink(a, "profile");

        Links("""[{"key": "profile", "url": "https://example.com/moved", "label": "My profile", "reward": {"gm": 50}}]""");
        Assert.Equal(["profile"], Status(a).Select(l => (string)l!["key"]!));  // "site" is gone
        Assert.True((bool)Status(a)[0]!["claimed"]!);
        Assert.Equal("https://example.com/moved", state.ClaimDailyLink(a, "profile"));
        Assert.Null(state.ClaimDailyLink(a, "site"));
        Assert.Equal((start + 50, 1L), (Gm(a), Rows(a)));
    }

    [Fact]
    public void TheFileIsReadAgainWithinTheLookAndAWrongEditKeepsTheLinksInForce()
    {
        var a = Account("alice");
        var watch = new GmBonusWatch(state, SettingsFile, null) { Log = log.Add };
        File.WriteAllText(SettingsFile, SettingsJson($$"""{"daily_links": {{Two}}}"""));
        watch.Check();
        Assert.Equal(["profile", "site"], Status(a).Select(l => (string)l!["key"]!));

        File.WriteAllText(SettingsFile, SettingsJson("""{"daily_links": [{"key": "a", "url": "http://example.com/", "label": "A", "reward": {"gm": 1}}]}"""));
        File.SetLastWriteTimeUtc(SettingsFile, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
        watch.Check();
        Assert.Equal(["profile", "site"], Status(a).Select(l => (string)l!["key"]!));
        Assert.Contains(log, l => l.StartsWith("settings: not applied, every setting in force stays: daily_links[0].url", StringComparison.Ordinal));

        File.WriteAllText(SettingsFile, SettingsJson("{}"));
        File.SetLastWriteTimeUtc(SettingsFile, new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc));
        watch.Check();
        Assert.Empty(Status(a));
    }

    [Fact]
    public void DeletingTheAccountRemovesItsClaimsAndTheStartDeletesTheOldOnesOnly()
    {
        Links(Two);
        var (a, b) = (Account("alice"), Account("bob"));
        state.ClaimDailyLink(a, "profile");
        state.ClaimDailyLink(b, "profile");
        using (var con = state.Store.Open())
        {
            con.Exec("INSERT INTO daily_link_claims (account_id, link, day, ts) VALUES (?, 'profile', '2020-01-01', 0)", b);
            Assert.Equal(3L, con.Scalar("SELECT COUNT(*) FROM daily_link_claims"));
        }
        state = Open();  // a start
        using (var con = state.Store.Open())
            Assert.Equal(2L, con.Scalar("SELECT COUNT(*) FROM daily_link_claims"));

        state.Store.DeleteAccount(a);
        using (var con = state.Store.Open())
            Assert.Equal(new[] { b }, con.Rows("SELECT account_id FROM daily_link_claims").Select(r => (long)r[0]));
    }

    [Fact]
    public void AnAccountThatAdoptsAnotherUserIdKeepsItsClaims()
    {
        Links(Two);
        var a = Account("alice");
        state.ClaimDailyLink(a, "profile");
        using (var con = state.Store.Open(a))
        {
            con.Begin();
            Restorer.Adopt(con, a, 99);
            con.Commit();
        }
        Assert.True((bool)Status(99)[0]!["claimed"]!);
    }

    [Fact]
    public void AdoptingAnIdThatHoldsClaimsAlreadyKeepsTheirsAndMovesTheRest()
    {
        Links(Two);
        var a = Account("alice");
        state.ClaimDailyLink(a, "profile");
        state.ClaimDailyLink(a, "site");
        using (var con = state.Store.Open())
        {
            // rows already under the target id (no account of it: there is no foreign key), one the same link and day as a claim of alice
            con.Exec("INSERT INTO daily_link_claims (account_id, link, day, ts) VALUES (99, 'profile', ?, 7)", DateTime.UnixEpoch.AddSeconds(at).ToString("yyyy-MM-dd"));
            con.Exec("INSERT INTO daily_link_claims (account_id, link, day, ts) VALUES (99, 'profile', '2020-01-01', 8)");
        }
        using (var con = state.Store.Open(a))
        {
            con.Begin();
            Restorer.Adopt(con, a, 99);
            con.Commit();
        }
        using var check = state.Store.Open();
        Assert.Equal(0L, check.Scalar("SELECT COUNT(*) FROM daily_link_claims WHERE account_id = ?", a));
        var rows = check.Rows("SELECT link, day, ts FROM daily_link_claims WHERE account_id = 99 ORDER BY link, day").Select(r => ((string)r[0], (long)r[2])).ToList();
        Assert.Equal([("profile", 8L), ("profile", 7L), ("site", (long)at)], rows);  // the old id's duplicate is dropped, the others moved
    }

    [Fact]
    public async Task TheEndpointsAnswerTheSignedInPlayerOnly()
    {
        Links(Two);
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        var a = Account("alice");
        var cookie = $"{SignIn.SessionCookie}={state.Store.CreateWebSession(a, TimeSpan.FromHours(1))}";
        Task<Reply> Claim(string? session, string body, bool ownPage = true)
        {
            List<(string, string)> headers = [("Content-Type", "application/json")];
            if (session is not null) headers.Add(("Cookie", session));
            if (ownPage) headers.Add(("X-Requested-With", "XMLHttpRequest"));
            return server.SendAsync("POST", "web.test", "/account/daily-links/claim", headers, Encoding.UTF8.GetBytes(body));
        }

        Assert.Equal(401, (await server.SendAsync("GET", "web.test", "/account/daily-links")).Status);
        Assert.Equal(401, (await Claim(null, """{"key": "profile"}""")).Status);
        Assert.Equal(400, (await Claim(cookie, """{"key": "profile"}""", ownPage: false)).Status);
        Assert.Equal(400, (await Claim(cookie, "not json")).Status);
        Assert.Equal(400, (await Claim(cookie, """{"key": 5}""")).Status);
        Assert.Equal(404, (await Claim(cookie, """{"key": "nothing"}""")).Status);
        Assert.Equal(0L, Rows(a));

        var list = JsonNode.Parse((await server.SendAsync("GET", "web.test", "/account/daily-links", [("Cookie", cookie)])).Body)!;
        Assert.Equal(["profile", "site"], list["links"]!.AsArray().Select(l => (string)l!["key"]!));
        Assert.Equal(("My profile", "https://example.com/profile", 50L, false), ((string)list["links"]![0]!["label"]!, (string)list["links"]![0]!["url"]!, (long)list["links"]![0]!["reward"]!["gm"]!, (bool)list["links"]![0]!["claimed"]!));
        Assert.Equal("Test Refill", (string)list["links"]![1]!["reward"]!["items"]![0]!["name"]!);

        var start = Gm(a);
        for (var n = 0; n < 2; n++)
        {
            var claimed = await Claim(cookie, """{"key": "profile"}""");
            Assert.Equal((200, "https://example.com/profile"), (claimed.Status, (string)JsonNode.Parse(claimed.Body)!["url"]!));
        }
        Assert.Equal(start + 50, Gm(a));
        var after = JsonNode.Parse((await server.SendAsync("GET", "web.test", "/account/daily-links", [("Cookie", cookie)])).Body)!;
        Assert.Equal([true, false], after["links"]!.AsArray().Select(l => (bool)l!["claimed"]!));
    }
}
