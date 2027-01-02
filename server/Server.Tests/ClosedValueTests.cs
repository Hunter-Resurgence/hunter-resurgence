using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The value for the closed part (settings.json `closed_value_file`, `closed` of `POST /auth/launch`): docs/server.md#closed-part. A join without one: ClientSpeciesTests.</summary>
[Trait("Category", "Integration")]
public class ClosedValueTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    const long ACC = 2_000_000_123;
    const string Launcher = "HunterResurgence-Launcher/0.90.0";
    static readonly long Day = DateTimeOffset.Parse("2027-01-15T12:00:00Z").ToUnixTimeSeconds();
    double now = Day;
    int writes;
    Loopback server = null!;
    readonly List<string> log = [], alerts = [];

    string ValueFile => Path.Combine(tmp, "closed.bin");

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Clock = () => now };
        state.CreateAccount(ACC, "player", "76561190000000007");
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    /// <summary>Random bytes in the file, with a time of their own: two writes within one tick of the file system look alike.</summary>
    byte[] Put(int length)
    {
        var bytes = RandomNumberGenerator.GetBytes(length);
        File.WriteAllBytes(ValueFile, bytes);
        File.SetLastWriteTimeUtc(ValueFile, DateTimeOffset.FromUnixTimeSeconds(Day + ++writes).UtcDateTime);
        return bytes;
    }

    void Look() => state.ClosedValue.Look(log.Add, alerts.Add);

    void Set()
    {
        state.ClosedValue.Source = ValueFile;
        Look();
    }

    async Task<(int Status, JsonObject Body)> Launch(string form = "closed_value=1", string? agent = Launcher, bool signedIn = true, string? cookie = null)
    {
        var reply = await server.SendAsync("POST", "web.test", "/auth/launch",
            [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"),
             .. signedIn ? new[] { ("Cookie", $"{SignIn.SessionCookie}={cookie ?? state.Store.CreateWebSession(ACC, TimeSpan.FromHours(1))}") } : [],
             .. agent is null ? [] : new[] { ("User-Agent", agent) }],
            Encoding.UTF8.GetBytes(form));
        return (reply.Status, JsonNode.Parse(reply.Body)!.AsObject());
    }

    async Task<byte[]?> Given()
    {
        var (status, body) = await Launch();
        Assert.Equal(200, status);
        return body["closed"] is { } value ? Convert.FromBase64String((string)value!) : null;
    }

    [Theory]
    [InlineData("")]
    [InlineData("closed_value=1")]
    public async Task WithoutTheSettingTheAnswerHasNothingNewWhateverTheFormSays(string form)
    {
        var (status, body) = await Launch(form);
        Assert.Equal(200, status);
        Assert.Equal(["url"], body.Select(p => p.Key));
        Assert.Empty(ClosedCounts.NoValueDays(state.Store));
    }

    [Theory]
    [InlineData("", Launcher)]
    [InlineData("closed_value=0", Launcher)]
    [InlineData("", "HunterResurgence-Launcher/99.0.0-test.1")]
    [InlineData("", null)]
    [InlineData("range=1", Launcher)]
    [InlineData("tutorial=1", Launcher)]
    [InlineData("mp=join&network_id=1", Launcher)]
    public async Task WithTheSettingALauncherWithoutTheFieldIsTooOld(string form, string? agent)
    {
        Put(1000);
        Set();
        var (status, body) = await Launch(form, agent);
        Assert.Equal((400, """{"error":"launcher_too_old"}"""), (status, body.ToJsonString()));
    }

    [Fact]
    public async Task TheAnswerCarriesTheFileAndFollowsItsReplacement()
    {
        var first = Put(1000);
        Set();
        Assert.Equal(first, await Given());
        var second = Put(1000);
        Assert.Equal(first, await Given());  // not read for a request
        Look();
        Assert.Equal(first, await Given());  // seen once: it may still be written
        var third = Put(1001);
        Look();
        Assert.Equal(first, await Given());  // changed since the look before
        Look();
        Assert.Equal(third, await Given());
        Assert.NotEqual(second, third);
        Assert.Empty(alerts);
    }

    [Fact]
    public async Task ALinkIsNotTaken()
    {
        var target = Path.Combine(tmp, "target.bin");
        File.WriteAllBytes(target, RandomNumberGenerator.GetBytes(1000));
        try { File.CreateSymbolicLink(ValueFile, target); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Assert.Skip($"no symbolic links here: {e.Message}"); }

        Set();

        Assert.Null(await Given());
        Assert.Single(alerts);
        Assert.Contains("a link?", Assert.Single(log));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("larger than 1 MiB")]
    public async Task AFileThatCannotBeTakenLeavesTheValueReadBeforeAndIsLoggedOnce(string fault)
    {
        var first = Put(ClosedValue.MaxBytes);  // the largest that is taken
        Set();
        if (fault == "missing") File.Delete(ValueFile);
        else Put(fault == "empty" ? 0 : ClosedValue.MaxBytes + 1);
        log.Clear();
        Look();
        Look();
        Assert.Equal(first, await Given());
        Assert.Equal($"closed_value_file: {fault}: {ValueFile}, the value read before stays", Assert.Single(log));
        Assert.Empty(alerts);
        Assert.Empty(ClosedCounts.NoValueDays(state.Store));
        var third = Put(1001);
        log.Clear();
        Look();
        Look();
        Assert.Equal(third, await Given());
        Assert.Equal($"closed_value_file: 1001 bytes read from {ValueFile}", Assert.Single(log));
    }

    [Fact]
    public async Task NoValueIsAlertedOnceAndTheStartsAreCountedPerDay()
    {
        Set();
        Look();
        Assert.Contains("admin closed-value", Assert.Single(alerts));
        Assert.Null(await Given());
        now += 86400;
        Assert.Null(await Given());
        Assert.Null(await Given());
        Assert.Equal(400, (await Launch("closed_value=1&tutorial=999")).Status);  // a refused start is not counted
        Assert.Equal([new ClosedValueDay("2027-01-16", 2), new ClosedValueDay("2027-01-15", 1)], ClosedCounts.NoValueDays(state.Store));

        Put(1000);
        Look();
        Look();
        Assert.NotNull(await Given());
        state.ClosedValue.Source = null;
        state.ClosedValue.Source = ValueFile + ".other";  // set anew, to a file that is not there
        Look();
        Assert.Equal(2, alerts.Count);
    }

    [Fact]
    public async Task ARefusedLaunchGetsNoValue()
    {
        Put(1000);
        Set();

        var (status, body) = await Launch(signedIn: false);
        Assert.Equal((401, """{"error":"signed out"}"""), (status, body.ToJsonString()));

        state.MinLauncher = new Version(1, 0, 0);
        (status, body) = await Launch();
        Assert.Equal((400, """{"error":"launcher_too_old"}"""), (status, body.ToJsonString()));
        state.MinLauncher = null;

        var cookie = $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ACC, TimeSpan.FromHours(1))}";
        await state.Ips.BanAsync("203.0.113.7", "");
        var signIn = new SignIn(state, new SteamOpenId(new HttpClient()));
        var banned = await signIn.LaunchAsync(new Req("POST", "web.test", "/auth/launch", "",
            k => k == "Origin" ? "https://web.test" : k == "Cookie" ? cookie : k == "User-Agent" ? Launcher : null, Encoding.UTF8.GetBytes("closed_value=1"), true, "203.0.113.7"), new GameTokens(state.Store, "gameserver.test"));
        Assert.Equal((403, """{"error":"banned"}"""), (banned.Status, JsonNode.Parse(banned.Body)!.ToJsonString()));
    }

    [Fact]
    public async Task ALockedAccountGetsNoValue()
    {
        Put(1000);
        Set();
        Assert.Equal(200, Locks.LockAccount(state, "player", "a dispute").Status);
        const string Cookie = "0123456789abcdef0123456789abcdef";  // a session the lock did not end: the store makes none for a locked account
        using (var con = state.Store.Open())
            con.Exec("INSERT INTO web_sessions (hash, account_id, expires_ts) VALUES (?, ?, 4102444800)", Store.Hash(Cookie), ACC);

        var (status, body) = await Launch(cookie: Cookie);
        Assert.Equal((403, """{"error":"locked"}"""), (status, body.ToJsonString()));
    }

    [Theory]
    [InlineData("\"data/closed.bin\"", "closed_value_file: choose a file outside data_dir")]
    [InlineData("\"data\"", "closed_value_file: choose a file outside data_dir")]
    [InlineData("\"images/closed.bin\"", "closed_value_file: choose a file outside images_dir")]
    [InlineData("\"mirror/a/closed.bin\"", "closed_value_file: choose a file outside mirror_dir")]
    [InlineData("\"avatar-uploads/closed.bin\"", "closed_value_file: choose a file outside avatar_uploads_dir")]
    [InlineData("7", "closed_value_file: a path, or null")]
    [InlineData("false", "closed_value_file: a path, or null")]
    public void AWrongSettingKeepsTheSettingsInForce(string setting, string message)
    {
        var settings = Path.Combine(tmp, "settings.json");
        File.WriteAllText(settings, SettingsJson("""{"closed_value_file": "closed.bin"}"""));
        var watch = new GmBonusWatch(state, settings, null) { Log = log.Add };
        watch.Check();
        Assert.Equal(ValueFile, state.ClosedValue.Source);

        log.Clear();
        File.WriteAllText(settings, SettingsJson($$"""{"closed_value_file": {{setting}}}"""));
        watch.Check();
        Assert.Equal(ValueFile, state.ClosedValue.Source);
        Assert.Contains(message, Assert.Single(log));
    }

    [Fact]
    public async Task TheAdminRouteTellsSizeAndHashOfTheValueHeld()
    {
        async Task<string> Ask() => await server.Http.GetStringAsync("http://localhost/admin/closed-value", TestContext.Current.CancellationToken);
        Assert.Equal("""{"set":false,"bytes":null,"sha256":null,"missing":[]}""", await Ask());
        var held = Put(1000);
        Set();
        Put(1001);  // on disk, not read yet
        var answer = await Ask();
        Assert.Equal($$"""{"set":true,"bytes":1000,"sha256":"{{Convert.ToHexStringLower(SHA256.HashData(held))}}","missing":[]}""", answer);
    }

    [Theory]
    [InlineData("closed-value", "refused (503)")]
    [InlineData("no-such-route", "refused (404): it is older than this command line")]
    public async Task AnErrorAnswerOfTheServerIsSaidAsOne(string route, string said)
    {
        await using var stateless = await Loopback.StartAsync(new Replay.Game(Cfg, null, Path.Combine(tmp, "none")));
        var port = new Uri(stateless.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
        var (output, errors) = (new StringWriter(), new StringWriter());

        Assert.Equal(1, await CommandRelay.ReadAsync([new Listener(IPAddress.Loopback, port, null, null, true)], route, output, errors));

        Assert.Equal("", output.ToString());
        Assert.Contains(said, errors.ToString());
        Assert.DoesNotContain("no answer", errors.ToString());
    }

    [Fact]
    public async Task TheRunningServerTakesTheSettingAndTheFileAsTheyChange()
    {
        var settings = Path.Combine(tmp, "settings.json");
        var first = Put(1000);
        File.WriteAllText(settings, SettingsJson("""{"closed_value_file": "closed.bin"}"""));  // beside the settings file
        var lines = new List<string>();
        var watch = new GmBonusWatch(state, settings, null) { Log = line => { lock (lines) lines.Add(line); } };
        using var stop = new CancellationTokenSource();
        var run = watch.Run(stop.Token, TimeSpan.FromMilliseconds(20));
        async Task Until(Func<bool> done)
        {
            for (var i = 0; i < 250 && !done(); i++)
                await Task.Delay(20, TestContext.Current.CancellationToken);
            Assert.True(done());
        }
        string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

        await Until(() => state.ClosedValue.Current?.Sha256 == Hash(first));
        var second = Put(1000);
        await Until(() => state.ClosedValue.Current?.Sha256 == Hash(second));
        File.WriteAllText(settings, SettingsJson("{}"));
        await Until(() => state.ClosedValue is { Source: null, Current: null });
        await stop.CancelAsync();
        await run;
    }
}

/// <summary>`serve` reads the file before it answers, and `admin closed-value` asks that process.</summary>
[Trait("Category", "Integration")]
[Collection("ProcessState")]  // ProgramHost swaps the console
public class ClosedValueCommandTests : IDisposable
{
    readonly ProgramHost host = new();

    public void Dispose() => host.Dispose();

    [Fact]
    public async Task TheCommandTellsWhatTheRunningServerHolds()
    {
        var file = Path.Combine(host.Root, "closed.bin");
        var bytes = RandomNumberGenerator.GetBytes(1000);
        File.WriteAllBytes(file, bytes);
        host.Config["closed_value_file"] = "closed.bin";
        host.Open();
        await using var server = await host.ServeAsync();

        File.WriteAllBytes(file, new byte[ClosedValue.MaxBytes + 1]);  // the server keeps the value it read
        var (code, output, errors) = host.Run(["admin", "closed-value"]);

        Assert.Equal((0, ""), (code, errors));
        var answer = JsonNode.Parse(output)!;
        Assert.Equal((1000, Convert.ToHexStringLower(SHA256.HashData(bytes))), ((int)answer["bytes"]!, (string)answer["sha256"]!));

        host.Config["listeners"]![0]!["port"] = 1;  // nothing answers there
        Assert.Contains("no answer from a running server", host.Run(["admin", "closed-value"]).Err);
    }
}
