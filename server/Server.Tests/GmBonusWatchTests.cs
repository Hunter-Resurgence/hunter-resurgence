using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Editing `harvest_gm_bonus` in settings.json takes effect without a restart, and a wrong edit changes nothing (docs/server.md#harvest-gm-bonus).</summary>
public class GmBonusWatchTests : StateTestBase
{
    const string Weekend = """{"multiplier": 2, "from": "2026-11-27T15:00:00Z", "until": "2026-11-30T07:00:00Z"}""";

    readonly List<string> log = [];
    int edits;

    string SettingsFile => Path.Combine(tmp, "settings.json");

    static long T(string iso) => RewardEvents.ParseTime(iso)!.Value;

    /// <summary>The settings file with this content; each write gets its own time, as the watch tells a change by it.</summary>
    void Write(string json)
    {
        File.WriteAllText(SettingsFile, SettingsJson(json));
        File.SetLastWriteTimeUtc(SettingsFile, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++edits));
    }

    GmBonusWatch Start(double at, string json = "{}", bool offline = true)
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: offline);
        state.Clock = () => at;
        Write(json);
        return new GmBonusWatch(state, SettingsFile, null) { Log = log.Add };
    }

    [Fact]
    public async Task ALaunchReplySaysTheStartMessageIsOffOnlyWhileTheOperatorSwitchedItOff()
    {
        var watch = Start(T("2026-11-27T15:00:00Z"), offline: false);
        state.CreateAccount(1, "player");
        var hosts = new JsonObject(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
        await using var server = await Loopback.StartAsync(new Replay.Game(hosts, state, tmp), tmp);

        async Task<bool?> Told()
        {
            var reply = await server.SendAsync("POST", "web.test", "/auth/launch",
                [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(1, TimeSpan.FromHours(1))}")],
                "reserve=1&lodge=100"u8.ToArray());
            var body = JsonNode.Parse(reply.Body)!.AsObject();
            Assert.NotNull(body["url"]);
            return (bool?)body["start_part_message"];
        }
        async Task<bool?> After(string json)
        {
            Write(json);
            watch.Check();
            return await Told();
        }

        Assert.Null(await Told());
        Assert.False(await After("""{"start_part_message": false}"""));
        Assert.False(await After("""{"start_part_message": "yes"}"""));  // a wrong type: the last good value stays
        Assert.Contains(log, l => l.Contains("start_part_message: true or false"));
        Assert.Null(await After("""{"start_part_message": true}"""));
        Assert.False(await After("""{"start_part_message": false}"""));
        Assert.Null(await After("{}"));
    }

    long Events()
    {
        using var con = state.Store.Open();
        return (long)con.Scalar("SELECT COUNT(*) FROM events_log")!;
    }

    [Fact]
    public void AGoodEditIsAppliedWithoutARestartAndABrokenOneKeepsTheBonusesAndSaysWhy()
    {
        long from = T("2026-11-27T15:00:00Z");
        var watch = Start(from - 3600);
        Assert.Equal(1, state.GmAt(from).Multiplier);

        Write($$"""{"harvest_gm_bonus": [{{Weekend}}]}""");
        watch.Check();
        Assert.Equal([1.0, 2], new[] { from - 1, from }.Select(t => state.GmAt(t).Multiplier));
        Assert.Equal(1, Events());  // written as soon as it is read, before it starts
        Assert.Single(log);

        Write($$"""{"harvest_gm_bonus": [{{Weekend}}, {"multiplier": 3, "from": "2026-11-29T00:00:00Z", "until": "2026-12-01T00:00:00Z"}]}""");
        watch.Check();  // overlaps the weekend
        Write("{ not json");
        watch.Check();
        Write("""{"harvest_gm_bonus": [{"multiplier": 0, "until": "2026-12-01T00:00:00Z"}]}""");
        watch.Check();
        Assert.Equal(2, state.GmAt(from).Multiplier);
        Assert.Equal(1, Events());
        Assert.Equal(4, log.Count);
        Assert.Contains("overlap", log[1]);
        Assert.All(log.Skip(1), line => Assert.StartsWith("settings: not applied, every setting in force stays: ", line));

        Write("""{"harvest_gm_bonus": []}""");  // removing every bonus is a good edit too
        watch.Check();
        Assert.Equal(1, state.GmAt(from).Multiplier);
    }

    [Fact]
    public void AnUnchangedFileOrAnEditOfAnotherSettingIsNotReadAgain()
    {
        var watch = Start(T("2026-11-27T15:00:00Z"), offline: false);
        Write($$"""{"harvest_gm_bonus": [{{Weekend}}]}""");
        watch.Check();
        Assert.Single(log);
        watch.Check();  // same file
        Write($$"""{"max_body_bytes": 5, "harvest_gm_bonus": [{{Weekend}}]}""");
        watch.Check();  // another setting changed
        Assert.Single(log, l => l.StartsWith("harvest_gm_bonus", StringComparison.Ordinal));
    }

    // a file that cannot be read at this look (an editor holds it) is no verdict on its content: it is read again at the next look, where a refused file is not
    [Fact]
    public void AReadThatFailedIsTriedAgainAtTheNextLook()
    {
        var watch = Start(T("2026-11-27T15:00:00Z") - 3600);
        Write($$"""{"harvest_gm_bonus": [{{Weekend}}]}""");
        using (new FileStream(SettingsFile, FileMode.Open, FileAccess.Read, FileShare.None))
            watch.Check();
        Assert.Single(log);
        Assert.Contains("tried again at the next look", log[0]);
        Assert.Equal(1, state.GmAt(T("2026-11-27T15:00:00Z") - 1).Multiplier);
        watch.Check();  // no edit in between: the same file, read now
        Assert.Equal(2, state.GmAt(T("2026-11-27T15:00:00Z")).Multiplier);
        Assert.Equal(1, Events());
    }

    // a failure that persists is logged once, not at every look; a refused file is not read again until it changes
    [Fact]
    public void APersistingFailureIsLoggedOnceAndAFileThatIsNoObjectIsRefused()
    {
        var watch = Start(T("2026-11-27T15:00:00Z") - 3600);
        Write($$"""{"harvest_gm_bonus": [{{Weekend}}]}""");
        using (new FileStream(SettingsFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            watch.Check();
            watch.Check();
            watch.Check();
        }
        Assert.Single(log);
        foreach (var json in new[] { "[]", "2", "null" })
        {
            log.Clear();
            Write(json);
            watch.Check();
            watch.Check();  // refused: not read again, not logged again
            Assert.Single(log);
            Assert.Contains("not a JSON object", log[0]);
            Assert.Contains("in force stay", log[0]);
            Assert.DoesNotContain("tried again", log[0]);
        }
    }

    // a refused file stays on disk and stops the next start: the operator is told at once (Program.cs: the review webhook), once per refused file
    [Fact]
    public void ARefusedFileIsAlertedOnceAndAReadThatFailedIsNot()
    {
        var watch = Start(0);
        var alerts = new List<string>();
        watch.Alert = alerts.Add;
        watch.Check();
        Write("{ not json");
        watch.Check();
        watch.Check();
        Write("""{"rename_cooldown_days": -2}""");
        using (new FileStream(SettingsFile, FileMode.Open, FileAccess.Read, FileShare.None))
            watch.Check();  // not read: no verdict on the file
        Assert.Single(alerts);
        watch.Check();
        Assert.Equal(2, alerts.Count);
        Assert.Contains("Settings file refused", alerts[1]);
        Assert.Contains("why: rename_cooldown_days: ", alerts[1]);
    }

    // an edit made between the start's read of the file and the watch's first look is not missed: the first look reads the file whatever its stamp
    [Fact]
    public void AnEditMadeBeforeTheFirstLookIsApplied()
    {
        var watch = Start(T("2026-11-27T15:00:00Z") - 3600);
        Write($$"""{"harvest_gm_bonus": [{{Weekend}}]}""");
        watch.Check();
        Assert.Equal(2, state.GmAt(T("2026-11-27T15:00:00Z")).Multiplier);
    }

    [Fact]
    public void TheMissionRewardBonusIsReadAgainAndAWrongEditKeepsTheOneInForce()
    {
        long from = T("2026-11-27T15:00:00Z");
        var watch = Start(from - 3600);
        Write("""{"mission_reward_bonus": {"multiplier": 2, "from": "2026-11-27T15:00:00Z", "until": "2026-11-30T07:00:00Z", "community": true}}""");
        watch.Check();
        Assert.Equal([1.0, 2], new[] { from - 1, from }.Select(t => state.MissionAt(t, State.Pays.Community).Multiplier));
        Assert.Equal(1, state.GmAt(from).Multiplier);  // the harvest bonus is a setting of its own
        Write("""{"mission_reward_bonus": [{"multiplier": 3, "until": "2026-12-01T00:00:00Z", "community": "yes"}]}""");
        watch.Check();
        Assert.Equal(2, state.MissionAt(from, State.Pays.Community).Multiplier);
        Assert.StartsWith("settings: not applied, every setting in force stays: mission_reward_bonus: ", log[^1]);
    }

    [Fact]
    public void ADailiesOnlyPeriodIsReadAgainAndMultipliesOnlyTheDailies()
    {
        long from = T("2026-12-20T13:00:00Z");
        var watch = Start(from - 3600);
        Write("""{"mission_reward_bonus": {"multiplier": 2, "from": "2026-12-20T13:00:00Z", "until": "2027-01-10T23:00:00Z", "dailies_only": true}}""");
        watch.Check();
        Assert.Equal([1.0, 2, 1, 1], new[] { state.MissionAt(from).Multiplier, state.MissionAt(from, State.Pays.Daily).Multiplier, state.MissionAt(from, State.Pays.Community).Multiplier, state.MissionAt(from - 1, State.Pays.Daily).Multiplier });
    }

    [Fact]
    public void TodaysSingleObjectStartsWhenItIsReadAndEndsAtItsUntil()
    {
        long at = T("2026-11-27T15:00:00Z"), until = T("2026-11-30T07:00:00Z");
        var watch = Start(at);
        Write("""{"harvest_gm_bonus": {"multiplier": 2, "until": "2026-11-30T07:00:00Z"}}""");
        watch.Check();
        Assert.Equal([2.0, 2, 1], new[] { at, until - 1, until }.Select(t => state.GmAt(t).Multiplier));
    }

    [Fact]
    public void TheDirectModeSwitchIsReadAgainAndAWrongValueKeepsTheOneInForce()
    {
        var watch = Start(0);
        Assert.False(state.GameDirect);
        Write("""{"game_direct_host": "play.site.test", "game_direct": true}""");
        watch.Check();
        Assert.True(state.GameDirect);
        Assert.Equal($"game_direct: direct mode on, read from {SettingsFile}", Assert.Single(log));
        foreach (var wrong in new[] { """{"game_direct": true}""", """{"game_direct_host": "play.site.test", "game_direct": "off"}""" })
        {
            Write(wrong);
            watch.Check();
            Assert.True(state.GameDirect);
        }
        Assert.Equal(3, log.Count);
        Assert.All(log.Skip(1), line => Assert.StartsWith("settings: not applied, every setting in force stays: game_direct: ", line));
        Write("""{"game_direct_host": "play.site.test"}""");  // left out: off
        watch.Check();
        Assert.False(state.GameDirect);
        Assert.Equal($"game_direct: direct mode off, read from {SettingsFile}", log[^1]);
    }

    /// <summary>A setting after `event` fails (#2126): the event was applied, so an edit taken back is applied too.</summary>
    [Fact]
    public void AnEventAppliedBeforeAFailingSettingIsTakenBackByTheNextEdit()
    {
        var watch = Start(T("2026-11-27T14:00:00Z"));
        watch.Check();
        using (var con = state.Store.Open())
            con.Exec("CREATE TRIGGER broken BEFORE INSERT ON events_log BEGIN SELECT RAISE(ABORT, 'broken table'); END");
        Write($$"""{"event": {"name": "halloween_2026", "define": "HALLOWEEN_2026", "reserves": [], "start": "2026-10-22T00:00:00Z", "end": "2026-11-12T00:00:00Z"}, "harvest_gm_bonus": [{{Weekend}}]}""");
        watch.Check();
        Assert.Contains(log, l => l.StartsWith("settings: not applied") && l.Contains("broken table"));
        Assert.Equal("halloween_2026", state.Seasonal?.Name);
        Write("{}");
        watch.Check();
        Assert.Null(state.Seasonal);
    }

    /// <summary>A failure that persists is said once for the file as it is, and again after the next edit.</summary>
    [Fact]
    public void ALastingFailureIsLoggedOnceForEachEdit()
    {
        var watch = Start(T("2026-11-27T14:00:00Z"));
        watch.Check();
        using (var con = state.Store.Open())
            con.Exec("CREATE TRIGGER broken BEFORE INSERT ON events_log BEGIN SELECT RAISE(ABORT, 'broken table'); END");
        int Said() => log.Count(l => l.StartsWith("settings: not applied"));
        Write($$"""{"harvest_gm_bonus": [{{Weekend}}]}""");
        watch.Check();
        watch.Check();
        Assert.Equal(1, Said());
        Write($$"""{"harvest_gm_bonus": [{{Weekend}}], "event_community_divisor": 7}""");
        watch.Check();
        Assert.Equal(2, Said());
    }

    [Fact]
    public void TheGameRulesTheEventAndTheTextsAreReadAgainAndLeftOutTheyAreTheDefaultsAgain()
    {
        var watch = Start(0);
        watch.Check();
        var dir = Path.Combine(tmp, "texts");
        Directory.CreateDirectory(dir);
        var texts = state.Texts;
        Write($$$"""
            {"all_licenses": false, "unlimited_ammo": false, "unlimited_fuel": false, "range_session": true, "default_inventory_capacity": 40000, "event_community_divisor": 7, "avatar_uploads": "https://avatars.test/u",
             "playtime_since": "2026-01-01T00:00:00Z", "mission_texts_dir": {{{JsonValue.Create(dir).ToJsonString()}}},
             "event": {"name": "halloween_2026", "define": "HALLOWEEN_2026", "reserves": [], "start": "2026-10-22T00:00:00Z", "end": "2026-11-12T00:00:00Z"}}
            """);
        watch.Check();
        Assert.Equal((false, false, false, 40000L, 7), (state.AllLicenses, state.UnlimitedAmmo, state.UnlimitedFuel, state.InventoryCapacity, state.CommunityDivisor));
        Assert.True(state.RangeSession);
        Assert.Equal(("https://avatars.test/u", T("2026-01-01T00:00:00Z")), (state.AvatarUploads, state.PlaytimeSince));
        Assert.NotSame(texts, state.Texts);
        Assert.Equal("halloween_2026", state.Seasonal?.Name);
        Assert.Contains($"event: changed, read from {SettingsFile}", log);
        Write("{}");
        watch.Check();
        Assert.Equal((true, true, true, State.DefaultInventoryCapacity, 20), (state.AllLicenses, state.UnlimitedAmmo, state.UnlimitedFuel, state.InventoryCapacity, state.CommunityDivisor));
        Assert.False(state.RangeSession);
        Assert.Equal((null, State.DefaultPlaytimeSince), (state.AvatarUploads, state.PlaytimeSince));
        Assert.Null(state.Seasonal);
    }

    [Fact]
    public void TheAddressFilesOfACommunityServerAreOpenedAgainWhenTheirSettingChanges()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        var watch = new GmBonusWatch(state, SettingsFile) { Log = log.Add };
        Write("{}");
        watch.Check();
        Write("""{"natpt_clients_file": "clients.json", "geoip_file": "missing.mmdb"}""");
        watch.Check();
        Assert.Contains("punch-through addresses: from clients.json", log);
        Assert.Contains(log, l => l.StartsWith("distance dots: off (", StringComparison.Ordinal) && l.EndsWith("missing.mmdb not found)", StringComparison.Ordinal));
        Write("{}");
        watch.Check();
        Assert.Equal(["distance dots: off (no geoip_file)", "punch-through addresses: off (no natpt_clients_file)"], log.Where(l => l.Contains(": off (no ")).Order());
    }

    [Fact]
    public void TheDonateSettingsAreReadAgainAsOneSetAndAWrongAddressKeepsTheOnesInForce()
    {
        var watch = Start(0);
        string old = new('a', 30), now = new('b', 30);
        Write($$"""{"donate_btc": "{{old}}"}""");
        watch.Check();
        Assert.Equal(old, (string?)state.Donation["donate_btc"]);
        Write($$"""{"donate_btc": "{{now}}", "donate_min_hours": 0}""");
        watch.Check();
        Assert.Equal((now, 0L), ((string?)state.Donation["donate_btc"], (long)state.Donation["donate_min_hours"]!));
        Assert.Contains($"donate_btc: \"{old}\" -> \"{now}\"", log[^1]);
        Write($$"""{"donate_btc": "{{now}}", "donate_min_hours": 5, "donate_eth": "short"}""");  // the good threshold beside the wrong address is not applied either
        watch.Check();
        Assert.Equal((now, 0L), ((string?)state.Donation["donate_btc"], (long)state.Donation["donate_min_hours"]!));
        Assert.StartsWith("settings: not applied, every setting in force stays: donate_eth: ", log[^1]);
    }

    [Fact]
    public void TheCompressionSwitchIsReadAgainAndAWrongValueKeepsTheOneInForce()
    {
        var watch = Start(0);
        Assert.True(state.GameCompression);
        Write("""{"game_compression": false}""");
        watch.Check();
        Assert.False(state.GameCompression);
        Assert.Equal($"game_compression: the launcher's decompression patch off, read from {SettingsFile}", Assert.Single(log));
        Write("""{"game_compression": "on"}""");
        watch.Check();
        Assert.False(state.GameCompression);
        Assert.StartsWith("settings: not applied, every setting in force stays: game_compression: ", log[^1]);
        Write("{}");  // left out: on
        watch.Check();
        Assert.True(state.GameCompression);
        Assert.Equal($"game_compression: the launcher's decompression patch on, read from {SettingsFile}", log[^1]);
    }

    [Fact]
    public void TheRenameCooldownIsReadAgainAndAWrongValueKeepsTheOneInForce()
    {
        var watch = Start(0);
        Assert.Equal(30, state.RenameCooldownDays);
        Write("""{"rename_cooldown_days": 7}""");
        watch.Check();
        Assert.Equal(7, state.RenameCooldownDays);
        Assert.Equal($"rename_cooldown_days: 7 days between a player's own renames, read from {SettingsFile}", Assert.Single(log));
        Write("""{"rename_cooldown_days": -2}""");
        watch.Check();
        Assert.Equal(7, state.RenameCooldownDays);
        Assert.StartsWith("settings: not applied, every setting in force stays: rename_cooldown_days: ", log[^1]);
        Write("{}");  // left out: 30
        watch.Check();
        Assert.Equal(30, state.RenameCooldownDays);
    }

    [Fact]
    public void TheWebsitePeersAndTheSessionRulesAreReadAgainAndAWrongEditKeepsTheOnesInForce()
    {
        var watch = Start(0);
        Assert.Empty(state.Guard.WebsitePeers);
        Write("""{"website_peers": ["172.30.10.3", "10.0.0.0/24"], "session_rule_c": "alert"}""");
        watch.Check();
        Assert.Equal(["172.30.10.3/32", "10.0.0.0/24"], state.Guard.WebsitePeers.Select(n => n.ToString()));
        Assert.True(state.Guard.IsWebsite(System.Net.IPAddress.Parse("10.0.0.7")));
        Assert.Equal(RuleMode.Alert, state.Guard.Modes.BrowserChange);
        Assert.Contains(log, l => l.Contains("website_peers: 172.30.10.3/32, 10.0.0.0/24"));
        Write("""{"website_peers": ["not an address"]}""");
        watch.Check();
        Assert.Equal(2, state.Guard.WebsitePeers.Count);  // a wrong edit changes nothing
        Assert.Equal(RuleMode.Alert, state.Guard.Modes.BrowserChange);
        Assert.StartsWith("settings: not applied, every setting in force stays: website_peers: ", log[^1]);
        Write("{}");
        watch.Check();
        Assert.Empty(state.Guard.WebsitePeers);  // left out: the website-session rule is off
        Assert.Equal(RuleMode.Revoke, state.Guard.Modes.BrowserChange);
    }

    [Fact]
    public void ThePeersAndTheRulesArePublishedTogetherAndAPeerListThatIsNoListKeepsBoth()
    {
        var watch = Start(0);
        Write("""{"website_peers": ["10.0.0.1"], "web_cookie_outside": "alert"}""");
        watch.Check();
        var before = state.Guard.Config;
        // the operator corrects the peers and turns the rule on in one edit: one new value with both, never the new rule with the old peers
        Write("""{"website_peers": ["172.30.10.3"], "web_cookie_outside": "revoke"}""");
        watch.Check();
        var after = state.Guard.Config;
        Assert.Equal((RuleMode.Revoke, "172.30.10.3/32"), (after.Modes.WebCookie, after.Peers.Single().ToString()));
        Assert.Equal((RuleMode.Alert, "10.0.0.1/32"), (before.Modes.WebCookie, before.Peers.Single().ToString()));  // the one a request read before stays whole
        Write("""{"website_peers": "172.30.10.9", "web_cookie_outside": "alert"}""");  // not a list: neither change is applied
        watch.Check();
        Assert.Same(after, state.Guard.Config);
        Assert.StartsWith("settings: not applied, every setting in force stays: website_peers: ", log[^1]);
        Assert.Throws<InvalidDataException>(() => Settings.ParseWebsitePeers(new JsonObject { ["website_peers"] = "172.30.10.9" }));
    }

    [Fact]
    public void TheSwitchTurnedOnWithoutTheHostInForceSaysDirectModeStaysOffUntilARestart()
    {
        var watch = Start(0);  // started without game_direct_host
        watch.Check();
        Write("""{"game_direct_host": "play.site.test", "game_direct": true}""");
        watch.Check();
        Assert.Equal(["game_direct_host: changed, needs a restart", $"game_direct: on in {SettingsFile}, but game_direct_host is not in force: direct mode stays off until a restart"], log);
    }

    [Fact]
    public void TheMinimumLauncherOfAHuntIsReadAgainAndAWrongValueKeepsTheOneInForce()
    {
        var watch = Start(0);
        Assert.Null(state.MinLauncher);
        Write("""{"min_launcher": "0.52.0"}""");
        watch.Check();
        Assert.Equal(new Version(0, 52, 0), state.MinLauncher);
        Assert.Null(state.GameDirectMinLauncher);  // a setting of its own
        Assert.Equal($"min_launcher: 0.52.0, read from {SettingsFile}", Assert.Single(log));
        Write("""{"min_launcher": "0.52"}""");
        watch.Check();
        Assert.Equal(new Version(0, 52, 0), state.MinLauncher);
        Assert.StartsWith("settings: not applied, every setting in force stays: min_launcher: ", log[^1]);
        Write("{}");  // left out: no minimum
        watch.Check();
        Assert.Null(state.MinLauncher);
        Assert.Equal($"min_launcher: none, read from {SettingsFile}", log[^1]);
    }

    [Fact]
    public void TheMinimumLauncherOfDirectModeIsReadAgainAndAWrongValueKeepsTheOneInForce()
    {
        var watch = Start(0);
        Assert.Null(state.GameDirectMinLauncher);
        Write("""{"game_direct_min_launcher": "0.48.1"}""");
        watch.Check();
        Assert.Equal(new Version(0, 48, 1), state.GameDirectMinLauncher);
        Assert.Equal($"game_direct_min_launcher: 0.48.1, read from {SettingsFile}", Assert.Single(log));
        Write("""{"game_direct_min_launcher": "0.48"}""");
        watch.Check();
        Assert.Equal(new Version(0, 48, 1), state.GameDirectMinLauncher);
        Assert.StartsWith("settings: not applied, every setting in force stays: game_direct_min_launcher: ", log[^1]);
        Write("{}");  // left out: no minimum
        watch.Check();
        Assert.Null(state.GameDirectMinLauncher);
        Assert.Equal($"game_direct_min_launcher: none, read from {SettingsFile}", log[^1]);
    }

    [Fact]
    public void AMistypedMinimumKeepsTheSwitchAndTheMinimumInForce()
    {
        var watch = Start(0);
        const string Host = "\"game_direct_host\": \"play.site.test\"";
        // switched on in the same edit as a mistyped minimum: nothing changes
        Write($$"""{{{Host}}, "game_direct": true, "game_direct_min_launcher": "0.48"}""");
        watch.Check();
        Assert.False(state.GameDirect);
        Assert.Null(state.GameDirectMinLauncher);
        // the minimum fixed: on, with it
        Write($$"""{{{Host}}, "game_direct": true, "game_direct_min_launcher": "0.48.1"}""");
        watch.Check();
        Assert.True(state.GameDirect);
        Assert.Equal(new Version(0, 48, 1), state.GameDirectMinLauncher);
        // mistyped in the edit that turns it off: the pair in force stays whole
        Write($$"""{{{Host}}, "game_direct": false, "game_direct_min_launcher": "0.49"}""");
        watch.Check();
        Assert.True(state.GameDirect);
        Assert.Equal(new Version(0, 48, 1), state.GameDirectMinLauncher);
        Assert.StartsWith("settings: not applied, every setting in force stays: game_direct_min_launcher: ", log[^1]);
    }

    [Fact]
    public void TheAntiCheatServiceSettingsNeedARestart()
    {
        var watch = Start(0);
        watch.Check();
        Write("""{"attestation": "observe", "attestation_service": "https://service.example", "attestation_service_secret_file": "secret"}""");
        File.WriteAllText(Path.Combine(tmp, "secret"), Convert.ToBase64String(new byte[32]));  // invented
        watch.Check();
        Assert.Equal(["attestation: changed, needs a restart", "attestation_service: changed, needs a restart", "attestation_service_secret_file: changed, needs a restart"], log);
    }
}
