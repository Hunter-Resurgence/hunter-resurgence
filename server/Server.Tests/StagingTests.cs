using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The staging guard (docs/server.md#staging): `SERVER_STAGING=1` makes the settings file prove it is a staging one, a staging file holds no key that reaches the real world, and `serve` refuses an expired copy.</summary>
[Collection("ProcessState")]  // the variable is the process's: nothing else runs while it is set
public class StagingSettingsTests : IDisposable
{
    readonly string tmp = Directory.CreateTempSubdirectory("staging").FullName;
    readonly string? before = Environment.GetEnvironmentVariable(Staging.Variable);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Staging.Variable, before);
        Directory.Delete(tmp, true);
    }

    static void On() => Environment.SetEnvironmentVariable(Staging.Variable, "1");

    static JsonObject Minimal()
    {
        var o = new JsonObject();
        foreach (var k in Replay.HostKeys) o[k] = k[..^"_host".Length] + ".test";
        o["install_dir"] = "game-copy";
        o["listeners"] = new JsonArray(new JsonObject { ["address"] = "127.0.0.1", ["port"] = 80 });
        return o;
    }

    static JsonObject Staged()
    {
        var o = Minimal();
        o["staging"] = true;
        o["offline_mode"] = false;
        return o;
    }

    Settings Load(JsonObject o)
    {
        var file = Path.Combine(tmp, "settings.json");
        File.WriteAllText(file, o.ToJsonString());
        return Settings.Load(file);
    }

    [Fact]
    public void WithTheVariableAFileThatIsNotAStagingOneIsRefusedAndACleanStagingFileLoads()
    {
        On();
        var off = Minimal();
        off["staging"] = false;
        foreach (var plain in new[] { Minimal(), off })
            Assert.Contains("staging", Assert.Throws<InvalidDataException>(() => Load(plain)).Message);
        Assert.False((bool)Load(Staged()).Cfg["offline_mode"]!);
        var bad = Minimal();
        bad["staging"] = "yes";
        Assert.Equal("staging: true or false", Assert.Throws<InvalidDataException>(() => Load(bad)).Message);
    }

    [Theory]
    [InlineData("cloudflare_api_token")]
    [InlineData("cloudflare_zone_id")]
    [InlineData("discord_role_bot_token")]
    [InlineData("discord_client_id")]
    [InlineData("discord_client_secret")]
    [InlineData("review_webhook")]
    [InlineData("news_webhook")]
    [InlineData("signup_webhook")]
    [InlineData("sentry_dsn")]
    [InlineData("steam_web_api_key")]
    [InlineData("steam_app_id")]
    [InlineData("bug_bounty")]
    [InlineData("photo_store")]
    [InlineData("backup_store")]
    public void AStagingFileThatHoldsARefusedKeyIsRefusedByNameWhetherOrNotTheVariableIsSet(string key)
    {
        foreach (var variable in new[] { true, false })
        {
            if (variable) On(); else Environment.SetEnvironmentVariable(Staging.Variable, null);
            var o = Staged();
            o[key] = key is "bug_bounty" or "photo_store" or "backup_store" ? new JsonObject() : "x";
            var message = Assert.Throws<InvalidDataException>(() => Load(o)).Message;
            Assert.Equal($"staging: {key} is set; a staging server never holds it", message);
        }
    }

    [Fact]
    public void AnEmptyTextIsUnsetAndAStagingFileNeedsOfflineModeOff()
    {
        On();
        var o = Staged();
        foreach (var key in new[] { "cloudflare_api_token", "discord_role_bot_token", "sentry_dsn" }) o[key] = "";
        Load(o);
        foreach (var offline in new JsonNode?[] { null, true, "false" })
        {
            o["offline_mode"] = offline;
            Assert.Contains("offline_mode must be false", Assert.Throws<InvalidDataException>(() => Load(o)).Message);
        }
    }

    [Fact]
    public void WithoutTheVariableAProductionFileLoadsAsBefore()
    {
        Environment.SetEnvironmentVariable(Staging.Variable, null);
        var o = Minimal();
        o["cloudflare_api_token"] = "token";
        o["cloudflare_zone_id"] = new string('a', 32);
        o["sentry_dsn"] = "https://key@sentry.test/1";
        Assert.Equal("token", (string?)Load(o).Cfg["cloudflare_api_token"]);
        Environment.SetEnvironmentVariable(Staging.Variable, "");  // empty is unset
        Load(o);
    }

    [Fact]
    public void AStagingFileMayHoldTheLaunchPayload()
    {
        On();
        var staged = Staged();
        staged["launch_payload"] = new JsonObject { ["file"] = "payload.bin", ["version"] = 1 };  // a public file and a number: no secret
        Assert.Equal(1L, (long)Load(staged).Cfg["launch_payload"]!["version"]!);
    }

    [Fact]
    public void AProductionFileWithAPhotoStoreBlockLoadsAndAStagingFileAnEmptyTextOrNoneLoadsToo()
    {
        Environment.SetEnvironmentVariable(Staging.Variable, null);
        var prod = Minimal();
        prod["photo_store"] = new JsonObject { ["endpoint"] = "https://acct.eu.r2.test", ["bucket"] = "bkt", ["access_key_id"] = "k", ["secret_access_key"] = "s" };
        Assert.NotNull(Load(prod).Cfg["photo_store"]);
        On();
        var staged = Staged();
        Load(staged);
        staged["photo_store"] = "";  // an empty text is unset
        Assert.Null(Load(staged).Cfg["photo_store"]);
    }

    [Fact]
    public void AProductionFileWithABackupStoreBlockLoadsAndAStagingFileAnEmptyTextOrNoneLoadsToo()
    {
        Environment.SetEnvironmentVariable(Staging.Variable, null);
        var prod = Minimal();
        prod["backup_store"] = new JsonObject { ["endpoint"] = "https://acct.eu.r2.test", ["bucket"] = "bkt", ["access_key_id"] = "k", ["secret_access_key"] = "s" };
        Assert.NotNull(Load(prod).Cfg["backup_store"]);
        On();
        var staged = Staged();
        Load(staged);
        staged["backup_store"] = "";  // an empty text is unset
        Assert.Null(Load(staged).Cfg["backup_store"]);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("yes")]
    [InlineData("0")]
    [InlineData("TRUE")]
    [InlineData(" 1")]
    public void AnyValueOtherThanOneIsRefusedSoItCannotSkipTheGuardSilently(string value)
    {
        Environment.SetEnvironmentVariable(Staging.Variable, value);
        var message = Assert.Throws<InvalidDataException>(() => Load(Staged())).Message;  // even a file that is a staging one
        Assert.Equal($"staging: SERVER_STAGING must be 1 (or unset), not \"{value}\"", message);
        Assert.Throws<InvalidDataException>(() => Load(Minimal()));
    }

    [Fact]
    public void AStagingServerServesOnlyWhileItsCopyHasNotExpired()
    {
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var stamp = Path.Combine(tmp, Staging.ExpiryFile);
        Assert.Contains("is missing", Assert.Throws<InvalidDataException>(() => Staging.CheckNotExpired(tmp, now)).Message);
        Assert.Contains("is missing", Assert.Throws<InvalidDataException>(() => Staging.CheckNotExpired(Path.Combine(tmp, "none"), now)).Message);
        File.WriteAllText(stamp, "2026-12-20T12:00:01Z\n");
        Staging.CheckNotExpired(tmp, now);
        foreach (var (text, said) in new[] { ("2026-12-20T12:00:00Z", "expired"), ("2026-12-19T00:00:00Z", "expired"), ("tomorrow", "not a UTC time"), ("2026-12-21T12:00:00", "not a UTC time"), ("2026-12-21T12:00:00+01:00", "not a UTC time"), ("", "not a UTC time") })
        {
            File.WriteAllText(stamp, text);
            Assert.Contains(said, Assert.Throws<InvalidDataException>(() => Staging.CheckNotExpired(tmp, now)).Message);
        }
        File.Delete(stamp);
        Directory.CreateDirectory(stamp);  // a folder where the file should be: unreadable
        Assert.Contains("is unreadable", Assert.Throws<InvalidDataException>(() => Staging.CheckNotExpired(tmp, now)).Message);
    }
}

/// <summary>`serve` and the admin commands of a staging copy, through the real entry point.</summary>
[Collection("ProcessState")]
public class StagingServeTests : IDisposable
{
    readonly ProgramHost host = new();
    readonly string? before = Environment.GetEnvironmentVariable(Staging.Variable);

    public StagingServeTests()
    {
        host.Config["staging"] = true;
        Environment.SetEnvironmentVariable(Staging.Variable, "1");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Staging.Variable, before);
        host.Dispose();
    }

    void Stamp(DateTimeOffset at)
    {
        Directory.CreateDirectory(host.Data);
        File.WriteAllText(Path.Combine(host.Data, Staging.ExpiryFile), at.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) + "\n");
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void ServeRefusesAMissingOrPastStampButAdminStillLoads()
    {
        var (code, output, err) = host.Run(["serve"]);
        Assert.Equal(1, code);
        Assert.Contains("staging", err);
        Assert.Contains(Staging.ExpiryFile, err);
        Assert.DoesNotContain("archives:", output);  // refused before anything started

        Stamp(DateTimeOffset.UtcNow.AddMinutes(-1));
        (code, _, err) = host.Run(["serve"]);
        Assert.Equal(1, code);
        Assert.Contains("expired", err);

        (code, _, err) = host.Run(["admin", "sales"]);  // the stopped copy can still be looked at
        Assert.Equal((0, ""), (code, err.Trim()));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ServeStartsWithAFutureStamp()
    {
        Stamp(DateTimeOffset.UtcNow.AddDays(3));
        await using var server = await host.ServeAsync();
        Assert.Contains($"listening on http://127.0.0.1:{host.Port}", server.Out);
    }
}

/// <summary>A staging file edited while the server runs cannot bring a refused key back: the watch refuses it, logs it and keeps what is in force.</summary>
public class StagingWatchTests : StateTestBase
{
    readonly List<string> log = [];

    string SettingsFile => Path.Combine(tmp, "settings.json");

    [Fact]
    public void AnAtomicReplaceThatAddsARefusedKeyAppliesNothingAndLogsTheRefusal()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);
        var edits = 0;
        void Replace(JsonObject o)
        {
            var next = SettingsFile + ".new";
            File.WriteAllText(next, o.ToJsonString());
            File.SetLastWriteTimeUtc(next, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++edits));
            File.Move(next, SettingsFile, overwrite: true);
        }
        var watch = new GmBonusWatch(state, SettingsFile, null) { Log = log.Add };
        Replace(new() { ["staging"] = true, ["offline_mode"] = false, ["rename_cooldown_days"] = 3 });
        watch.Check();
        Assert.Equal(3, state.RenameCooldownDays);

        log.Clear();
        Replace(new() { ["staging"] = true, ["offline_mode"] = false, ["rename_cooldown_days"] = 9, ["cloudflare_api_token"] = "secret-value" });
        watch.Check();
        Assert.Equal(3, state.RenameCooldownDays);
        Assert.Equal("settings: not applied, the bonuses and sales in force stay: staging: cloudflare_api_token is set; a staging server never holds it", Assert.Single(log));

        log.Clear();
        Replace(new() { ["staging"] = true, ["offline_mode"] = false, ["rename_cooldown_days"] = 9, ["bug_bounty"] = new JsonObject() });
        watch.Check();
        Assert.Equal(3, state.RenameCooldownDays);
        Assert.Contains("staging: bug_bounty is set", Assert.Single(log));

        log.Clear();
        Replace(new() { ["staging"] = true, ["offline_mode"] = false, ["rename_cooldown_days"] = 9, ["photo_store"] = new JsonObject { ["bucket"] = "b" } });
        watch.Check();
        Assert.Equal(3, state.RenameCooldownDays);
        Assert.Contains("staging: photo_store is set", Assert.Single(log));

        log.Clear();
        Replace(new() { ["staging"] = true, ["offline_mode"] = false, ["rename_cooldown_days"] = 9, ["backup_store"] = new JsonObject { ["bucket"] = "b" } });
        watch.Check();
        Assert.Equal(3, state.RenameCooldownDays);
        Assert.Contains("staging: backup_store is set", Assert.Single(log));

        log.Clear();
        Replace(new() { ["staging"] = true, ["offline_mode"] = false, ["rename_cooldown_days"] = 9 });  // the key taken out again: applied
        watch.Check();
        Assert.Equal(9, state.RenameCooldownDays);
    }
}
