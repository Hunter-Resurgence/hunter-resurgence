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
        File.WriteAllText(SettingsFile, json);
        File.SetLastWriteTimeUtc(SettingsFile, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++edits));
    }

    GmBonusWatch Start(double at, string json = "{}")
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);
        state.Clock = () => at;
        Write(json);
        return new GmBonusWatch(state, SettingsFile, null) { Log = log.Add };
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
        Assert.All(log.Skip(1), line => Assert.Contains("not applied, the bonuses ", line));

        Write("""{"harvest_gm_bonus": []}""");  // removing every bonus is a good edit too
        watch.Check();
        Assert.Equal(1, state.GmAt(from).Multiplier);
    }

    [Fact]
    public void AnUnchangedFileOrAnEditOfAnotherSettingIsNotReadAgain()
    {
        var watch = Start(T("2026-11-27T15:00:00Z"));
        Write($$"""{"harvest_gm_bonus": [{{Weekend}}]}""");
        watch.Check();
        Assert.Single(log);
        watch.Check();  // same file
        Write($$"""{"max_body_bytes": 5, "harvest_gm_bonus": [{{Weekend}}]}""");
        watch.Check();  // another setting changed
        Assert.Single(log);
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
        Assert.Equal([1.0, 2], new[] { from - 1, from }.Select(t => state.MissionAt(t, community: true).Multiplier));
        Assert.Equal(1, state.GmAt(from).Multiplier);  // the harvest bonus is a setting of its own
        Write("""{"mission_reward_bonus": [{"multiplier": 3, "until": "2026-12-01T00:00:00Z", "community": "yes"}]}""");
        watch.Check();
        Assert.Equal(2, state.MissionAt(from, community: true).Multiplier);
        Assert.Contains(log, l => l.StartsWith("mission_reward_bonus: not applied"));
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
        watch = new GmBonusWatch(state, SettingsFile, null, directHost: "play.site.test") { Log = log.Add };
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
        Assert.All(log.Skip(1), line => Assert.StartsWith("game_direct: not applied", line));
        Write("""{"game_direct_host": "play.site.test"}""");  // left out: off
        watch.Check();
        Assert.False(state.GameDirect);
        Assert.Equal($"game_direct: direct mode off, read from {SettingsFile}", log[^1]);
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
        Assert.StartsWith("donate_*: not applied", log[^1]);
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
        Assert.StartsWith("game_compression: not applied", log[^1]);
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
        Assert.StartsWith("rename_cooldown_days: not applied", log[^1]);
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
        Assert.StartsWith("session_rules: not applied", log[^1]);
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
        Assert.StartsWith("session_rules: not applied", log[^1]);
        Assert.Throws<InvalidDataException>(() => Settings.ParseWebsitePeers(new JsonObject { ["website_peers"] = "172.30.10.9" }));
    }

    [Fact]
    public void TheSwitchTurnedOnWithoutTheHostInForceSaysDirectModeStaysOffUntilARestart()
    {
        var watch = Start(0);  // started without game_direct_host
        Write("""{"game_direct_host": "play.site.test", "game_direct": true}""");
        watch.Check();
        Assert.Equal($"game_direct: on in {SettingsFile}, but game_direct_host is not in force: direct mode stays off until a restart", Assert.Single(log));
    }

    [Fact]
    public void TheLaunchPayloadIsReadAgainAndAWrongValueKeepsTheOneInForce()
    {
        var watch = Start(0);
        Assert.Null(state.LaunchPayload);
        Write("""{"launch_payload": {"file": "payload.bin", "version": 3}}""");
        watch.Check();
        Assert.Equal(new PayloadFile(Path.Combine(tmp, "payload.bin"), 3), state.LaunchPayload);  // relative to the settings file
        Assert.Equal($"launch_payload: {Path.Combine(tmp, "payload.bin")} version 3, read from {SettingsFile}", Assert.Single(log));
        Write("""{"launch_payload": {"file": "payload.bin"}}""");
        watch.Check();
        Assert.Equal(new PayloadFile(Path.Combine(tmp, "payload.bin"), 3), state.LaunchPayload);
        Assert.StartsWith("launch_payload: not applied", log[^1]);
        Write("{}");
        watch.Check();
        Assert.Null(state.LaunchPayload);
        Assert.Equal($"launch_payload: none, read from {SettingsFile}", log[^1]);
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
        Assert.StartsWith("min_launcher: not applied", log[^1]);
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
        Assert.StartsWith("game_direct_min_launcher: not applied", log[^1]);
        Write("{}");  // left out: no minimum
        watch.Check();
        Assert.Null(state.GameDirectMinLauncher);
        Assert.Equal($"game_direct_min_launcher: none, read from {SettingsFile}", log[^1]);
    }

    [Fact]
    public void WhileTheMinimumLauncherIsRefusedDirectModeIsOff()
    {
        var watch = Start(0);
        watch = new GmBonusWatch(state, SettingsFile, null, directHost: "play.site.test") { Log = log.Add };
        const string Host = "\"game_direct_host\": \"play.site.test\"";
        // switched on in the same edit as a mistyped minimum: stays off, and says why
        Write($$"""{{{Host}}, "game_direct": true, "game_direct_min_launcher": "0.48"}""");
        watch.Check();
        Assert.False(state.GameDirect);
        Assert.Contains($"game_direct: direct mode stays off while game_direct_min_launcher is refused, read from {SettingsFile}", log);
        // the minimum fixed: on, with it
        Write($$"""{{{Host}}, "game_direct": true, "game_direct_min_launcher": "0.48.1"}""");
        watch.Check();
        Assert.True(state.GameDirect);
        Assert.Equal(new Version(0, 48, 1), state.GameDirectMinLauncher);
        // mistyped while on: off, the minimum in force kept
        Write($$"""{{{Host}}, "game_direct": true, "game_direct_min_launcher": "0.49"}""");
        watch.Check();
        Assert.False(state.GameDirect);
        Assert.Equal(new Version(0, 48, 1), state.GameDirectMinLauncher);
        Assert.Equal($"game_direct: direct mode off while game_direct_min_launcher is refused, read from {SettingsFile}", log[^1]);
        // `false` always applies
        Write($$"""{{{Host}}, "game_direct": true, "game_direct_min_launcher": "0.48.1"}""");
        watch.Check();
        Write($$"""{{{Host}}, "game_direct": false, "game_direct_min_launcher": "x"}""");
        watch.Check();
        Assert.False(state.GameDirect);
    }
}
