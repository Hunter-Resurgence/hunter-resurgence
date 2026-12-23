using System.Net;
using System.Text.Json.Nodes;

namespace Resurgence.Server.Tests;

[Collection("ProcessState")]
public class SettingsTests : IDisposable
{
    readonly string tmp = Directory.CreateTempSubdirectory("settings").FullName;

    public void Dispose() => Directory.Delete(tmp, true);

    JsonObject Minimal()
    {
        var o = new JsonObject();
        foreach (var k in Replay.HostKeys) o[k] = k[..^"_host".Length] + ".test";
        o["install_dir"] = "game-copy";
        o["listeners"] = new JsonArray(new JsonObject { ["address"] = "127.0.0.1", ["port"] = 80 });
        return o;
    }

    Settings Load(JsonObject o)
    {
        var file = Path.Combine(tmp, "settings.json");
        File.WriteAllText(file, o.ToJsonString());
        return Settings.Load(file);
    }

    [Fact]
    public void TheDeploysDiscordInviteWinsOverTheFilesAndOnlyHttpsCounts()
    {
        var o = Minimal();
        o["link_discord"] = "https://file.test/invite";
        try
        {
            Assert.Equal("https://file.test/invite", (string?)Load(o).Cfg["link_discord"]);
            Environment.SetEnvironmentVariable("LINK_DISCORD", " https://env.test/invite\n");
            Assert.Equal("https://env.test/invite", (string?)Load(o).Cfg["link_discord"]);
            Environment.SetEnvironmentVariable("LINK_DISCORD", "http://env.test/invite");
            Assert.Null(Load(o).Cfg["link_discord"]);
        }
        finally { Environment.SetEnvironmentVariable("LINK_DISCORD", null); }
    }

    [Fact]
    public void TheDiscordApplicationIsItsIdAndItsSecretTogetherAndTheIdIsDigits()
    {
        Assert.Null(Load(Minimal()).Cfg["discord_client_id"]);
        Assert.Null(Load(Minimal()).Cfg["discord_client_secret"]);
        var ok = Minimal();
        ok["discord_client_id"] = "123456789012345678";
        ok["discord_client_secret"] = "a-secret";
        var cfg = Load(ok).Cfg;
        Assert.Equal(("123456789012345678", "a-secret"), ((string?)cfg["discord_client_id"], (string?)cfg["discord_client_secret"]));
        foreach (var (id, secret) in new (string? Id, string? Secret)[] { ("123456789012345678", null), (null, "a-secret"), ("not-digits", "a-secret"), ("12345", "a-secret"), ("1234567890123456a", "a-secret") })
        {
            var o = Minimal();
            if (id is not null) o["discord_client_id"] = id;
            if (secret is not null) o["discord_client_secret"] = secret;
            Assert.Throws<InvalidDataException>(() => Load(o));
        }
    }

    [Fact]
    public void TheSteamLicenceCheckIsTheKeyAndTheAppIdTogetherAndTheAppIdIsDigits()
    {
        Assert.Null(Load(Minimal()).Cfg["steam_web_api_key"]);
        var ok = Minimal();
        (ok["steam_web_api_key"], ok["steam_app_id"]) = ("a-key", "12345");
        var cfg = Load(ok).Cfg;
        Assert.Equal(("a-key", "12345"), ((string?)cfg["steam_web_api_key"], (string?)cfg["steam_app_id"]));
        foreach (var (key, app) in new (string? Key, string? App)[] { ("a-key", null), (null, "12345"), ("a-key", "12a45"), ("a-key", "../1") })
        {
            var o = Minimal();
            if (key is not null) o["steam_web_api_key"] = key;
            if (app is not null) o["steam_app_id"] = app;
            Assert.Throws<InvalidDataException>(() => Load(o));
        }
    }

    [Fact]
    public void TheRoleBotSettingsAreOptionalTheIdsDigitsAndVeteranStartsAt20000()
    {
        var none = Load(Minimal()).Cfg;
        Assert.Equal((null, null, 20000L), ((string?)none["discord_role_bot_token"], (string?)none["discord_guild_id"], (long)none["discord_veteran_at"]!));
        var ok = Minimal();
        (ok["discord_role_bot_token"], ok["discord_guild_id"], ok["discord_role_verified"], ok["discord_role_veteran"], ok["discord_veteran_at"]) = ("a-token", "900000000000000001", "900000000000000002", "900000000000000003", 15000);
        var cfg = Load(ok).Cfg;
        Assert.Equal(("a-token", "900000000000000001", 15000L), ((string?)cfg["discord_role_bot_token"], (string?)cfg["discord_guild_id"], (long)cfg["discord_veteran_at"]!));
        foreach (var (key, value) in new (string, JsonNode)[] { ("discord_guild_id", "not-digits"), ("discord_role_verified", "12345"), ("discord_role_veteran", "1/roles/2"), ("discord_veteran_at", -1), ("discord_veteran_at", 10_000_001) })
        {
            var o = Minimal();
            o[key] = value;
            Assert.Throws<InvalidDataException>(() => Load(o));
        }
    }

    [Fact]
    public void TheDonateSettingsStartAt12HoursWithNoWayAndAnOddAddressOrLinkStopsTheStart()
    {
        var none = Load(Minimal()).Cfg;
        Assert.Equal((12L, null, null, null, null, null), ((long)none["donate_min_hours"]!, (string?)none["donate_btc"], (string?)none["donate_eth"], (string?)none["donate_sol"], (string?)none["donate_ltc"], (string?)none["donate_kofi"]));
        var ok = Minimal();
        (ok["donate_min_hours"], ok["donate_ltc"], ok["donate_kofi"]) = (0, new string('l', 34), "https://ko-fi.test/hunter");
        var cfg = Load(ok).Cfg;
        Assert.Equal((0L, new string('l', 34), "https://ko-fi.test/hunter"), ((long)cfg["donate_min_hours"]!, (string?)cfg["donate_ltc"], (string?)cfg["donate_kofi"]));
        foreach (var (key, value) in new (string, JsonNode)[] { ("donate_min_hours", -1), ("donate_min_hours", 100_001), ("donate_btc", "short"), ("donate_eth", new string('e', 19)), ("donate_sol", new string('s', 30) + " "), ("donate_ltc", new string('l', 30) + "<"), ("donate_kofi", "http://ko-fi.test/hunter"), ("donate_kofi", "not a link") })
        {
            var o = Minimal();
            o[key] = value;
            Assert.Throws<InvalidDataException>(() => Load(o));
        }
    }

    [Fact]
    public void TheGameBuildIsOptionalAndAPositiveWholeNumber()
    {
        Assert.Null(Load(Minimal()).Cfg["game_build"]);
        var ok = Minimal();
        ok["game_build"] = 26432499;
        Assert.Equal(26432499L, (long)Load(ok).Cfg["game_build"]!);
        foreach (var bad in new JsonNode[] { 0, -3, 2.5, "7" })
        {
            var o = Minimal();
            o["game_build"] = bad;
            Assert.Throws<InvalidDataException>(() => Load(o));
        }
    }

    [Fact]
    public void TheCommunityDivisorDefaultsToTwentyAndNeedsAWholeNumberOfAtLeastOne()
    {
        Assert.Equal(20, (int)Load(Minimal()).Cfg["event_community_divisor"]!);
        var five = Minimal();
        five["event_community_divisor"] = 5;
        Assert.Equal(5, (int)Load(five).Cfg["event_community_divisor"]!);
        foreach (var bad in new JsonNode[] { 0, -3, 2.5, "20" })
        {
            var o = Minimal();
            o["event_community_divisor"] = bad;
            Assert.Throws<InvalidDataException>(() => Load(o));
        }
    }

    static readonly long Now = new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();  // when the file is read, in the tests that fix it

    // a time without a zone is UTC, so "Monday 05:00" is the same instant on every server
    [Fact]
    public void TheHarvestGmBonusIsAListOfPeriodsAndTodaysSingleObjectIsOneThatStartsWhenItIsRead()
    {
        Assert.Null(Load(Minimal()).Cfg["harvest_gm_bonus"]);
        var old = Minimal();
        old["harvest_gm_bonus"] = JsonNode.Parse("""{"multiplier": 2, "until": "2026-11-23T05:00:00"}""");
        var only = Load(old).Cfg["harvest_gm_bonus"]!.AsArray().Single()!;
        Assert.Equal(2.0, (double)only["multiplier"]!);
        Assert.Null(only["from"]);
        Assert.Null(only["name"]);
        Assert.Equal(new DateTimeOffset(2026, 11, 23, 5, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), (long)only["until"]!);

        // listed out of order, the x1.25 running now and the x2 weekend starting where it ends: kept by start, the first with no `from`
        var rows = Settings.ParseHarvestGmBonus(JsonNode.Parse("""
            [{"multiplier": 2, "from": "2026-11-27T15:00:00Z", "until": "2026-11-30T07:00:00", "name": " Harvest gm$ x2 weekend "},
             {"multiplier": 1.25, "until": "2026-11-27T15:00:00Z"}]
            """), Now)!;
        Assert.Equal([1.25, 2], rows.Select(r => (double)r!["multiplier"]!));
        Assert.Null(rows[0]!["from"]);
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 15, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), (long)rows[1]!["from"]!);
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 7, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), (long)rows[1]!["until"]!);
        Assert.Equal("Harvest gm$ x2 weekend", (string?)rows[1]!["name"]);
        var empty = Minimal();
        empty["harvest_gm_bonus"] = new JsonArray();
        Assert.Empty(Load(empty).Cfg["harvest_gm_bonus"]!.AsArray());
    }

    [Fact]
    public void ADailiesOnlyPeriodIsKeptAndRefusedWithCommunityOrANonBoolean()
    {
        var rows = Settings.ParseMissionRewardBonus(JsonNode.Parse("""{"multiplier": 2, "until": "2026-12-01T00:00:00Z", "dailies_only": true}"""), Now)!;
        Assert.True((bool)rows[0]!["dailies_only"]!);
        var both = Assert.Throws<InvalidDataException>(() => Settings.ParseMissionRewardBonus(JsonNode.Parse("""{"multiplier": 2, "until": "2026-12-01T00:00:00Z", "dailies_only": true, "community": true}"""), Now));
        Assert.Contains("cannot both be true", both.Message);
        Assert.Throws<InvalidDataException>(() => Settings.ParseMissionRewardBonus(JsonNode.Parse("""{"multiplier": 2, "until": "2026-12-01T00:00:00Z", "dailies_only": 1}"""), Now));
    }

    [Fact]
    public void TheMissionRewardBonusHasTheHarvestBonusShapeAndAnOptionalCommunityFlag()
    {
        var rows = Settings.ParseMissionRewardBonus(JsonNode.Parse("""
            [{"multiplier": 2, "from": "2026-11-27T15:00:00Z", "until": "2026-11-30T07:00:00Z", "community": true},
             {"multiplier": 1.5, "from": "2026-12-01T00:00:00Z", "until": "2026-12-02T00:00:00Z"}]
            """), Now)!;
        Assert.Equal([true, false], rows.Select(r => (bool)r!["community"]!));
        Assert.Null(Settings.ParseMissionRewardBonus(null, Now));
        var overlap = Assert.Throws<InvalidDataException>(() => Settings.ParseMissionRewardBonus(JsonNode.Parse("""
            [{"multiplier": 2, "from": "2026-11-27T15:00:00Z", "until": "2026-11-30T07:00:00Z"}, {"multiplier": 3, "from": "2026-11-29T00:00:00Z", "until": "2026-12-01T00:00:00Z"}]
            """), Now));
        Assert.StartsWith("mission_reward_bonus: the periods overlap", overlap.Message);
        Assert.Throws<InvalidDataException>(() => Settings.ParseMissionRewardBonus(JsonNode.Parse("""{"multiplier": 2, "until": "2026-12-01T00:00:00Z", "community": "yes"}"""), Now));
        Assert.Null(Settings.ParseHarvestGmBonus(JsonNode.Parse("""{"multiplier": 2, "until": "2026-12-01T00:00:00Z"}"""), Now)!.Single()!["community"]);  // the harvest bonus has no such flag
        Assert.StartsWith("mission_reward_bonus: names:", Assert.Throws<InvalidDataException>(() => Settings.ParseMissionRewardBonus(JsonNode.Parse("""{"multiplier": 2, "until": "2026-12-01T00:00:00Z", "names": {"de": "x2"}}"""), Now)).Message);  // only the harvest bonus has names
        // a period that is over and has its `from` is checked for overlap too: confirmations of what was harvested in it still pay by it
        const string ended = """[{"multiplier": 2, "from": "2026-10-01T00:00:00Z", "until": "2026-10-05T00:00:00Z"}, {"multiplier": 3, "from": "2026-10-04T00:00:00Z", "until": "2026-10-08T00:00:00Z"}]""";
        Assert.Throws<InvalidDataException>(() => Settings.ParseMissionRewardBonus(JsonNode.Parse(ended), Now));
    }

    [Theory]
    [InlineData("""{"multiplier": 0, "until": "2026-11-23T05:00:00Z"}""")]
    [InlineData("""{"multiplier": 2}""")]
    [InlineData("""{"multiplier": 2, "until": "monday"}""")]
    [InlineData("2")]
    [InlineData("""[{"multiplier": 2, "from": "2026-11-23T05:00:00Z", "until": "2026-11-23T05:00:00Z"}]""")]  // empty period
    [InlineData("""[{"multiplier": 2, "from": "2026-11-24T05:00:00Z", "until": "2026-11-23T05:00:00Z"}]""")]  // ends before it starts
    [InlineData("""[{"multiplier": 2, "from": "soon", "until": "2026-11-23T05:00:00Z"}]""")]
    [InlineData("""[{"multiplier": 2, "until": "2026-11-23T05:00:00Z", "name": ""}]""")]
    [InlineData("""[{"multiplier": 2, "from": "2026-11-21T00:00:00Z", "until": "2026-11-23T05:00:00Z"}, {"multiplier": 3, "from": "2026-11-23T04:59:59Z", "until": "2026-11-25T00:00:00Z"}]""")]  // one second of overlap
    [InlineData("""[{"multiplier": 2, "from": "2026-11-21T00:00:00Z", "until": "2026-11-25T00:00:00Z"}, {"multiplier": 3, "from": "2026-11-22T00:00:00Z", "until": "2026-11-23T00:00:00Z"}]""")]  // one inside the other
    [InlineData("""[{"multiplier": 2, "until": "2026-11-23T05:00:00Z"}, {"multiplier": 3, "until": "2026-11-25T00:00:00Z"}]""")]  // both start when read
    public void AWrongHarvestGmBonusIsRefused(string bad) =>
        Assert.Throws<InvalidDataException>(() => Settings.ParseHarvestGmBonus(JsonNode.Parse(bad), Now));

    [Fact]
    public void AnEntryWithoutFromStartsWhenReadSoItIsNotCheckedAgainstPastPeriodsOrAfterItsEnd()
    {
        // read on 2026-11-27 16:00: the x2 weekend ended at 15:00 that day and the x1.25 that has no `from` starts now
        long read = new DateTimeOffset(2026, 11, 27, 16, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var rows = Settings.ParseHarvestGmBonus(JsonNode.Parse("""
            [{"multiplier": 2, "from": "2026-11-21T00:00:00Z", "until": "2026-11-27T15:00:00Z"}, {"multiplier": 1.25, "until": "2026-11-30T07:00:00Z"}]
            """), read)!;
        Assert.Equal([2.0, 1.25], rows.Select(r => (double)r!["multiplier"]!));
        // one that is over already, whatever dated ones surround it
        Assert.Equal(2, Settings.ParseHarvestGmBonus(JsonNode.Parse("""
            [{"multiplier": 2, "from": "2026-11-21T00:00:00Z", "until": "2026-11-30T00:00:00Z"}, {"multiplier": 3, "until": "2026-11-25T00:00:00Z"}]
            """), read)!.Count);
        // but one that runs overlaps a dated one that is still running, and the message names both
        var e = Assert.Throws<InvalidDataException>(() => Settings.ParseHarvestGmBonus(JsonNode.Parse("""
            [{"multiplier": 2, "from": "2026-11-21T00:00:00Z", "until": "2026-11-30T00:00:00Z"}, {"multiplier": 3, "until": "2026-12-01T00:00:00Z"}]
            """), read));
        Assert.Contains("x2 from 2026-11-21T00:00:00Z until 2026-11-30T00:00:00Z and x3 from the time the file is read (no from) until 2026-12-01T00:00:00Z", e.Message);
    }

    [Fact]
    public void PlaytimeSinceDefaultsToTheOpeningDayAndNeedsAnIsoTime()
    {
        Assert.Equal(new DateTimeOffset(2026, 11, 12, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), (long)Load(Minimal()).Cfg["playtime_since"]!);
        var set = Minimal();
        set["playtime_since"] = "2026-12-01T06:00:00";  // no zone: UTC
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 6, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), (long)Load(set).Cfg["playtime_since"]!);
        foreach (var bad in new JsonNode[] { "yesterday", 5 })
        {
            var o = Minimal();
            o["playtime_since"] = bad;
            Assert.Throws<InvalidDataException>(() => Load(o));
        }
    }

    [Fact]
    public void SpawnNamedAnimalsDefaultsToFalseAndNeedsTrueOrFalse()
    {
        Assert.False((bool)Load(Minimal()).Cfg["spawn_named_animals"]!);
        var on = Minimal();
        on["spawn_named_animals"] = true;
        Assert.True((bool)Load(on).Cfg["spawn_named_animals"]!);
        foreach (var bad in new JsonNode[] { 0, "true" })
        {
            var o = Minimal();
            o["spawn_named_animals"] = bad;
            Assert.Throws<InvalidDataException>(() => Load(o));
        }
    }

    [Fact]
    public void AllLicensesDefaultsToTrueAndNeedsTrueOrFalse()
    {
        Assert.True((bool)Load(Minimal()).Cfg["all_licenses"]!);
        var off = Minimal();
        off["all_licenses"] = false;
        Assert.False((bool)Load(off).Cfg["all_licenses"]!);
        foreach (var bad in new JsonNode[] { 0, "true" })
        {
            var o = Minimal();
            o["all_licenses"] = bad;
            Assert.Throws<InvalidDataException>(() => Load(o));
        }
    }

    [Fact]
    public void UnlimitedAmmoDefaultsToTrueAndNeedsTrueOrFalse()
    {
        Assert.True((bool)Load(Minimal()).Cfg["unlimited_ammo"]!);
        var off = Minimal();
        off["unlimited_ammo"] = false;
        Assert.False((bool)Load(off).Cfg["unlimited_ammo"]!);
        foreach (var bad in new JsonNode[] { 0, "true" })
        {
            var o = Minimal();
            o["unlimited_ammo"] = bad;
            Assert.Throws<InvalidDataException>(() => Load(o));
        }
    }

    [Fact]
    public void MinimalFileGetsDefaultsAndPathsRelativeToTheFile()
    {
        var s = Load(Minimal());
        Assert.Equal(Path.Combine(tmp, "data"), s.DataDir);
        Assert.Equal(Path.Combine(tmp, "mirror"), s.MirrorDir);
        Assert.Equal(Path.Combine(tmp, "game-copy"), (string)s.Cfg["install_dir"]!);
        Assert.Equal("gameserver.test", (string)s.Cfg["gameserver_host"]!);
        Assert.Null(s.VariantsFile);
        Assert.True((bool)s.Cfg["offline_mode"]!);  // a local server unless the file says otherwise
        Assert.Equal((IPAddress.Loopback, 80, null), (s.Listeners[0].Address, s.Listeners[0].Port, s.Listeners[0].Cert));
        Assert.Empty(s.TrustedProxies);
        Assert.Equal(("X-Game-Host", Settings.DefaultMaxBodyBytes), (s.HostHeader, s.MaxBodyBytes));
    }

    [Fact]
    public void ThePunchThroughClientsFileIsOptionalAndItsPathIsRelativeToTheFile()
    {
        Assert.Null(Load(Minimal()).Cfg["natpt_clients_file"]);
        var o = Minimal();
        o["natpt_clients_file"] = "natpt/clients";
        Assert.Equal(Path.Combine(tmp, "natpt", "clients"), (string)Load(o).Cfg["natpt_clients_file"]!);
    }

    [Fact]
    public void TheIpDatabaseIsOptionalAndItsPathIsRelativeToTheFile()
    {
        Assert.Null(Load(Minimal()).Cfg["geoip_file"]);
        var o = Minimal();
        o["geoip_file"] = "geoip.mmdb";
        Assert.Equal(Path.Combine(tmp, "geoip.mmdb"), (string)Load(o).Cfg["geoip_file"]!);
    }

    [Fact]
    public void OnlyTheTwoWebHostsAreRequiredAndTheOthersAreNamesNoClientAsks()
    {
        var o = Minimal();
        foreach (var k in Replay.HostKeys.Where(k => k is not ("web_host" or "game_web_host"))) o.Remove(k);
        var s = Load(o);
        Assert.Equal(("web.test", "api.invalid"), ((string)s.Cfg["web_host"]!, (string)s.Cfg["api_host"]!));
        Assert.Equal(Replay.HostKeys.Length, Replay.HostKeys.Select(k => (string)s.Cfg[k]!).Distinct().Count());  // distinct: the server routes by them
    }

    [Fact]
    public void NatHostIsReadFromTheFile()
    {
        var o = Minimal();
        Assert.Null(Load(o).Cfg["nat_host"]);
        o["nat_host"] = "nat.test";
        Assert.Equal("nat.test", (string)Load(o).Cfg["nat_host"]!);
    }

    [Fact]
    public void AllOptionsAreRead()
    {
        var o = Minimal();
        var abs = Path.Combine(tmp, "elsewhere");
        o["data_dir"] = abs;
        o["variants_file"] = "v.json";
        o["listeners"] = new JsonArray(new JsonObject { ["address"] = "::1", ["port"] = 443, ["cert"] = "c.pem", ["key"] = "c.key" });
        o["trusted_proxies"] = new JsonArray("10.0.0.0/8", "192.0.2.7", "fd00::/8");
        o["host_header"] = "X-Orig";
        o["max_body_bytes"] = 1000;
        o["offline_mode"] = false;
        var s = Load(o);
        Assert.Equal(abs, s.DataDir);
        Assert.Equal(Path.Combine(tmp, "v.json"), s.VariantsFile);
        Assert.Equal((IPAddress.IPv6Loopback, Path.Combine(tmp, "c.pem"), Path.Combine(tmp, "c.key")), (s.Listeners[0].Address, s.Listeners[0].Cert, s.Listeners[0].Key));
        Assert.Equal(3, s.TrustedProxies.Count);
        Assert.True(s.TrustedProxies[0].Contains(IPAddress.Parse("10.1.2.3")));
        Assert.True(s.TrustedProxies[1].Contains(IPAddress.Parse("192.0.2.7")));
        Assert.False(s.TrustedProxies[1].Contains(IPAddress.Parse("192.0.2.8")));
        Assert.Equal(("X-Orig", 1000L), (s.HostHeader, s.MaxBodyBytes));
        Assert.False((bool)s.Cfg["offline_mode"]!);
    }

    [Theory]
    [InlineData("web_host", null, "web_host: missing")]
    [InlineData("game_web_host", null, "game_web_host: missing")]
    [InlineData("install_dir", null, "install_dir: missing")]
    [InlineData("listeners", null, "listeners: needs at least one")]
    [InlineData("trusted_proxies", "not an address", "trusted_proxies")]
    [InlineData("max_body_bytes", "-1", "max_body_bytes")]
    [InlineData("offline_mode", "\"maybe\"", "offline_mode")]
    public void BadFilesSayWhatIsWrong(string key, string? value, string message)
    {
        var o = Minimal();
        if (value is null) o.Remove(key);
        else o[key] = key == "trusted_proxies" ? new JsonArray(value) : JsonNode.Parse(value);
        Assert.Contains(message, Assert.Throws<InvalidDataException>(() => Load(o)).Message);
    }

    [Fact]
    public void ListenersAreAdminOnlyWhenMarkedAndLoopback()
    {
        var o = Minimal();
        Assert.False(Load(o).Listeners[0].Admin);
        o["listeners"] = new JsonArray(new JsonObject { ["address"] = "127.0.0.1", ["port"] = 80, ["admin"] = true });
        Assert.True(Load(o).Listeners[0].Admin);
        o["listeners"] = new JsonArray(new JsonObject { ["address"] = "0.0.0.0", ["port"] = 80, ["admin"] = true });
        Assert.Contains("loopback", Assert.Throws<InvalidDataException>(() => Load(o)).Message);
        o["listeners"] = new JsonArray(new JsonObject { ["address"] = "127.0.0.1", ["port"] = 80, ["admin"] = "yes" });
        Assert.Contains("admin is true or false", Assert.Throws<InvalidDataException>(() => Load(o)).Message);
    }

    [Fact]
    public void ListenerCertNeedsItsKey()
    {
        var o = Minimal();
        o["listeners"] = new JsonArray(new JsonObject { ["address"] = "127.0.0.1", ["port"] = 443, ["cert"] = "c.pem" });
        Assert.Contains("cert and key", Assert.Throws<InvalidDataException>(() => Load(o)).Message);
    }

    [Fact]
    public void MissingOrBrokenFileIsReported()
    {
        Assert.Throws<InvalidDataException>(() => Settings.Load(Path.Combine(tmp, "none.json")));
        File.WriteAllText(Path.Combine(tmp, "bad.json"), "{");
        Assert.Throws<InvalidDataException>(() => Settings.Load(Path.Combine(tmp, "bad.json")));
    }

    [Fact]
    public void TheShippedExampleLoads()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir.FullName, "hunter-resurgence.slnx"))) dir = dir.Parent!;
        var file = Path.Combine(dir.FullName, "server", "Server", "settings.example.json");
        var s = Settings.Load(file);
        Assert.Equal(2, s.Listeners.Count);
        Assert.All(s.Listeners, l => Assert.True(l.Admin));
        Assert.Equal((Settings.DefaultMaxBodyBytes, Settings.DefaultHostHeader), (s.MaxBodyBytes, s.HostHeader));
        Assert.True((bool)s.Cfg["offline_mode"]!);
        Assert.NotNull(s.Cfg["install_dir"]);
        Assert.NotNull(s.VariantsFile);
        Assert.NotNull(s.DataDir);
        var keys = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        foreach (var key in new[] { "install_dir", "variants_file", "data_dir", "listeners" })
            Assert.True(keys.ContainsKey(key), key);
    }

    [Fact]
    public void ErrorTrackingIsOffWithoutADsnAndItsSettingsAreChecked()
    {
        var off = Load(Minimal()).Cfg;
        Assert.Equal((null, null), ((string?)off["sentry_dsn"], (string?)off["sentry_environment"]));
        var o = Minimal();
        o["sentry_dsn"] = "https://public@sentry.invalid/1";
        o["sentry_environment"] = "staging";
        var on = Load(o).Cfg;
        Assert.Equal(("https://public@sentry.invalid/1", "staging"), ((string?)on["sentry_dsn"], (string?)on["sentry_environment"]));
        o["sentry_dsn"] = "";
        Assert.Null((string?)Load(o).Cfg["sentry_dsn"]);  // the example's empty value: off
        foreach (var (key, bad) in new (string, JsonNode)[] { ("sentry_dsn", "sentry.invalid"), ("sentry_dsn", "https://sentry.invalid/1"), ("sentry_dsn", "ftp://public@sentry.invalid/1"),
                     ("sentry_dsn", "https://public@sentry.invalid/"), ("sentry_dsn", "http://public@sentry.invalid/1"), ("sentry_dsn", "http://public@10.0.0.5/1") })
        {
            var b = Minimal();
            b[key] = bad;
            var message = Assert.Throws<InvalidDataException>(() => Load(b)).Message;
            Assert.StartsWith(key + ":", message);
            Assert.DoesNotContain("public@", message);  // a DSN is never quoted
        }
    }

    [Fact]
    public void AdminListenersAreTheMarkedOnes()
    {
        var o = Minimal();
        o["listeners"] = new JsonArray(
            new JsonObject { ["address"] = "127.0.0.1", ["port"] = 80, ["admin"] = true },
            new JsonObject { ["address"] = "127.0.0.1", ["port"] = 8080 });
        Assert.Equal([(IPAddress.Loopback, 80)], Load(o).AdminListeners);
        Assert.Empty(Load(Minimal()).AdminListeners);
    }

    [Fact]
    public void AnEventIsCheckedAndKeptForTheState()
    {
        Assert.Null(SeasonalEvent.Parse(Load(Minimal()).Cfg["event"]));
        var o = Minimal();
        o["event"] = new JsonObject
        {
            ["name"] = "season", ["define"] = "SEASON", ["reserves"] = new JsonArray(1, 2), ["start"] = "2031-03-10T00:00:00Z", ["end"] = "2031-03-20T00:00:00Z",
        };
        var e = SeasonalEvent.Parse(Load(o).Cfg["event"])!;
        Assert.Equal(("season", "SEASON"), (e.Name, e.Define));
        Assert.Equal([1, 2], e.Reserves);
        o["event"]!["end"] = "2031-03-01T00:00:00Z";
        Assert.Throws<InvalidDataException>(() => Load(o));
    }

    [Fact]
    public void ThePictureLinkHostsAreHostNamesAndNoneByDefault()
    {
        Assert.Empty((JsonArray)Load(Minimal()).Cfg["picture_link_hosts"]!);
        var o = Minimal();
        o["picture_link_hosts"] = new JsonArray("Photos.Example", "cdn.example");
        Assert.Equal(["photos.example", "cdn.example"], ((JsonArray)Load(o).Cfg["picture_link_hosts"]!).Select(h => (string)h!));
        foreach (var bad in new JsonNode[] { "photos.example", new JsonArray("https://photos.example"), new JsonArray("photos.example:8443"), new JsonArray("photos.example/p"), new JsonArray("127.0.0.1"), new JsonArray(5) })
        {
            o["picture_link_hosts"] = bad;
            Assert.Contains("picture_link_hosts", Assert.Throws<InvalidDataException>(() => Load(o)).Message);
        }
    }

    [Fact]
    public void TheAvatarUploadsBaseIsAnHttpsUrlAndNoneByDefault()
    {
        Assert.Null(Load(Minimal()).Cfg["avatar_uploads"]);
        var o = Minimal();
        o["avatar_uploads"] = "https://avatar.example/";
        Assert.Equal("https://avatar.example", (string)Load(o).Cfg["avatar_uploads"]!);
        foreach (var bad in new[] { "http://avatar.example", "avatar.example", "https://avatar.example/?x=1" })
        {
            o["avatar_uploads"] = bad;
            Assert.Contains("avatar_uploads", Assert.Throws<InvalidDataException>(() => Load(o)).Message);
        }
    }

    [Fact]
    public void TheMinimumLauncherOfAHuntIsAVersionOfThreeNumbers()
    {
        Assert.Null(Load(Minimal()).Cfg["min_launcher"]);
        var o = Minimal();
        o["min_launcher"] = "0.52.0";
        Assert.Equal("0.52.0", (string?)Load(o).Cfg["min_launcher"]);
        foreach (var bad in new JsonNode[] { "0.52", "v0.52.0", "0.52.0-test", 52, true })
        {
            o["min_launcher"] = bad;
            Assert.StartsWith("min_launcher: a launcher version of three numbers", Assert.Throws<InvalidDataException>(() => Load(o)).Message);
        }
    }

    [Fact]
    public void TheDirectModesMinimumLauncherIsAVersionOfThreeNumbers()
    {
        Assert.Null(Load(Minimal()).Cfg["game_direct_min_launcher"]);
        var o = Minimal();
        o["game_direct_min_launcher"] = "0.48.1";
        Assert.Equal("0.48.1", (string?)Load(o).Cfg["game_direct_min_launcher"]);
        foreach (var bad in new JsonNode[] { "0.48", "v0.48.1", "0.48.1-test", "0.48.1.2", "0.x.1", 48, true })
        {
            o["game_direct_min_launcher"] = bad;
            Assert.StartsWith("game_direct_min_launcher: a launcher version of three numbers", Assert.Throws<InvalidDataException>(() => Load(o)).Message);
        }
    }

    [Fact]
    public void TheCompressionSwitchIsTrueOrFalseAndOnWhenLeftOut()
    {
        var o = Minimal();
        Assert.True((bool)Load(o).Cfg["game_compression"]!);
        o["game_compression"] = false;
        Assert.False((bool)Load(o).Cfg["game_compression"]!);
        foreach (var bad in new JsonNode[] { "false", 0, new JsonObject() })
        {
            o["game_compression"] = bad;
            Assert.Equal("game_compression: true or false", Assert.Throws<InvalidDataException>(() => Load(o)).Message);
        }
    }

    [Fact]
    public void TheRenameCooldownIsAWholeNumberOfDaysAndThirtyWhenLeftOut()
    {
        var o = Minimal();
        Assert.Equal(30, (int)Load(o).Cfg["rename_cooldown_days"]!);
        o["rename_cooldown_days"] = 0;
        Assert.Equal(0, (int)Load(o).Cfg["rename_cooldown_days"]!);
        foreach (var bad in new JsonNode[] { -1, 3651, 1.5, "30", true })
        {
            o["rename_cooldown_days"] = bad;
            Assert.Equal("rename_cooldown_days: a whole number of days from 0 to 3650", Assert.Throws<InvalidDataException>(() => Load(o)).Message);
        }
    }

    [Fact]
    public void TheDirectHostIsADnsNameTheGameAcceptsAndNoOtherHost()
    {
        var cfg = Load(Minimal()).Cfg;
        Assert.Equal((null, false), ((string?)cfg["game_direct_host"], (bool)cfg["game_direct"]!));
        var on = Minimal();
        on["game_direct_host"] = "play.site-1.test";
        on["game_direct"] = true;
        cfg = Load(on).Cfg;
        Assert.Equal(("play.site-1.test", true), ((string?)cfg["game_direct_host"], (bool)cfg["game_direct"]!));
        on["nat_host"] = "nat.example";
        on["game_web_host"] = "www.game-web.test";
        const string Shape = "game_direct_host: a lower-case DNS name with a dot, at most 127 letters, digits, dots and hyphens";
        foreach (var (bad, rule) in new[]
        {
            ("Play.site.test", Shape), ("playsite", Shape), (new string('a', 124) + ".test", Shape), ("play_site.test", Shape), ("play.site.test.", Shape), ("1.2.3.4", Shape), ("play site.test", Shape),
            ("dev.site.test", "game_direct_host: must not contain dev or beta"), ("play.beta.test", "game_direct_host: must not contain dev or beta"),
            ("a.map.test.b", "game_direct_host: must not contain map_host"),
            ("web.test", "game_direct_host: must differ from web_host"), ("www.game-web.test", "game_direct_host: must differ from game_web_host"), ("nat.example", "game_direct_host: must differ from nat_host"),
        })
        {
            var o = on.DeepClone().AsObject();
            o["game_direct_host"] = bad;
            Assert.StartsWith(rule, Assert.Throws<InvalidDataException>(() => Load(o)).Message);
        }
        var noHost = Minimal();
        noHost["game_direct"] = true;
        Assert.Contains("game_direct: true needs game_direct_host", Assert.Throws<InvalidDataException>(() => Load(noHost)).Message);
        noHost["game_direct"] = "yes";
        Assert.Contains("game_direct: true or false", Assert.Throws<InvalidDataException>(() => Load(noHost)).Message);
    }

    [Fact]
    public void TheAntiCheatServiceSettingsAreCheckedAtTheStart()
    {
        var secret = Path.Combine(tmp, "secret");
        var line = Convert.ToBase64String(new byte[32]);  // invented
        File.WriteAllText(secret, line);
        var none = Load(Minimal()).Cfg;
        Assert.Equal(("off", null), ((string?)none["attestation"], (string?)none["attestation_service"]));
        JsonObject With(params (string Key, JsonNode? Value)[] changes)
        {
            var o = Minimal();
            foreach (var (key, value) in changes) o[key] = value?.DeepClone();
            return Load(o).Cfg;
        }
        void Refused(string about, params (string Key, JsonNode? Value)[] changes) => Assert.Contains(about, Assert.Throws<InvalidDataException>(() => With(changes)).Message);

        foreach (var mode in new[] { "off", "observe", "enforce" })
            Assert.Equal(mode, (string?)With(("attestation", mode))["attestation"]);
        var on = With(("attestation", "observe"), ("attestation_service", "https://service.example"), ("attestation_service_secret_file", "secret"));
        Assert.Equal(secret, (string?)on["attestation_service_secret_file"]);  // relative to the settings file
        foreach (var address in new[] { "https://service.example:8443/", "http://127.0.0.1:9000", "http://localhost", "http://10.0.0.5", "http://[fd00::1]:80", "http://service:8080" })
            With(("attestation_service", address));
        foreach (var address in new JsonNode?[] { "http://service.example", "http://203.0.113.7", "ftp://service", "service", "https://service.example/v1", "https://service.example/?a=1",
                                                  "https://user@service.example", "https://service.example/#x", "", 5 })
            Refused("attestation_service:", ("attestation_service", address));
        foreach (var mode in new JsonNode?[] { "on", "Observe", true })
            Refused("attestation:", ("attestation", mode));

        // the secret is read only when the service would be called
        With(("attestation_service_secret_file", "missing"));
        With(("attestation", "observe"), ("attestation_service_secret_file", "missing"));
        (string, JsonNode?)[] called = [("attestation", "observe"), ("attestation_service", "https://service.example")];
        Refused("attestation_service_secret_file", called);
        Refused("attestation_service_secret_file", [.. called, ("attestation_service_secret_file", "missing")]);
        foreach (var text in new[] { "", "not base64", Convert.ToBase64String(new byte[31]), $"{line}\n{line}\n{line}" })
        {
            File.WriteAllText(secret, text);
            Refused("attestation_service_secret_file", [.. called, ("attestation_service_secret_file", "secret")]);
        }

        var unlimited = new JsonObject { ["heartbeat"] = new JsonObject { ["minute"] = 0 } };
        Refused("write_limits.heartbeat.minute", ("attestation", "enforce"), ("write_limits", unlimited));
        With(("attestation", "observe"), ("write_limits", unlimited));
    }
}
