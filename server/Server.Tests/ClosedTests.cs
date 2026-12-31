using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The closed part's report (`closed` of `POST /auth/species_content`, counted without the account): docs/server.md#closed-part.</summary>
[Trait("Category", "Integration")]
public class ClosedTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    const long ACC = 2_000_000_123;
    static readonly long Day = DateTimeOffset.Parse("2027-01-15T12:00:00Z").ToUnixTimeSeconds();
    double now = Day;
    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Clock = () => now };
        state.CreateAccount(ACC, "player");
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    Task<Reply> Post(string path, string form, string? agent = "HunterResurgence-Launcher/0.90.0", bool signedIn = true) => server.SendAsync("POST", "web.test", path,
        [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"),
         .. signedIn ? new[] { ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ACC, TimeSpan.FromHours(1))}") } : [],
         .. agent is null ? [] : new[] { ("User-Agent", agent) }],
        Encoding.UTF8.GetBytes(form));

    async Task<string> Report(string form, string? agent = "HunterResurgence-Launcher/0.90.0", bool signedIn = true)
    {
        var reply = await Post("/auth/species_content", form, agent, signedIn);
        return $"{reply.Status} {Encoding.UTF8.GetString(reply.Body)}";
    }

    [Fact]
    public async Task EachValueIsCountedPerDayAndLauncherVersionAndNothingElseIsStored()
    {
        foreach (var value in new[] { "ran", "ran", "missing", "failed" })
            Assert.Equal("200 {\"species_content\":false}", (await Report("closed=" + value)).Replace(": ", ":"));
        await Report("closed=ran", "HunterResurgence-Launcher/0.91.0-test.5");
        now += 86400;
        await Report("closed=failed");

        Assert.Equal(
        [
            new ClosedDay("2027-01-16", "0.90.0", 0, 0, 1),
            new ClosedDay("2027-01-15", "0.90.0", 2, 1, 1),
            new ClosedDay("2027-01-15", "0.91.0", 1, 0, 0),
        ], ClosedCounts.Days(state.Store));
        using var con = state.Store.Open();
        Assert.Equal(["day", "launcher", "ran", "missing", "failed"], con.Rows("SELECT name FROM pragma_table_info('closed_days')").Select(r => (string)r[0]!));
    }

    [Theory]
    [InlineData("closed=RAN", "HunterResurgence-Launcher/0.90.0")]
    [InlineData("closed=crashed", "HunterResurgence-Launcher/0.90.0")]
    [InlineData("closed=", "HunterResurgence-Launcher/0.90.0")]
    [InlineData("ok=1", "HunterResurgence-Launcher/0.90.0")]
    [InlineData("closed=ran", null)]
    [InlineData("closed=ran", "Mozilla/5.0")]
    [InlineData("closed=ran", "HunterResurgence-Launcher/0.90")]
    [InlineData("closed=ran", "HunterResurgence-Launcher/x.y.z")]
    public async Task AnUnknownOrMissingValueAndAMissingOrOddVersionAreNotCounted(string form, string? agent)
    {
        Assert.StartsWith("200 ", await Report(form, agent));
        Assert.Empty(ClosedCounts.Days(state.Store));
    }

    [Fact]
    public async Task ASignedOutReportIsNotCounted()
    {
        Assert.StartsWith("401 ", await Report("closed=ran", signedIn: false));
        Assert.Empty(ClosedCounts.Days(state.Store));
    }

    [Fact]
    public async Task TheSpeciesReportAnswersAsWithoutTheField()
    {
        var launch = Store.NewLaunch();
        state.Store.CreateToken(ACC, launch: launch);
        var session = state.Store.CreateToken(ACC, launch: launch);
        Assert.Contains("true", await Report($"session={session}&ok=1&closed=ran"));
        Assert.StartsWith("409 ", await Report($"session={session}&ok=0&closed=nonsense"));
        Assert.Contains("true", await Report($"session={session}&ok=1"));
    }

    // the version is the sender's own word: one account cannot grow the table by counting it up
    [Fact]
    public async Task ADayHasRowsForSoManyLauncherVersionsAndNoMore()
    {
        for (var i = 0; i <= ClosedCounts.MaxLaunchers; i++) await Report("closed=ran", $"HunterResurgence-Launcher/1.0.{i}");
        var rows = ClosedCounts.Days(state.Store);
        Assert.Equal(ClosedCounts.MaxLaunchers, rows.Count);
        Assert.DoesNotContain(rows, r => r.Launcher.EndsWith($"1.0.{ClosedCounts.MaxLaunchers}", StringComparison.Ordinal));

        await Report("closed=failed", "HunterResurgence-Launcher/1.0.0");  // a version that has its row still counts
        Assert.Equal(1, Assert.Single(ClosedCounts.Days(state.Store), r => r.Launcher.EndsWith("1.0.0", StringComparison.Ordinal)).Failed);
        now += 86400;  // another day has rows of its own
        await Report("closed=ran", "HunterResurgence-Launcher/2.0.0");
        Assert.Equal(ClosedCounts.MaxLaunchers + 1, ClosedCounts.Days(state.Store).Count);
    }

    [Fact]
    public async Task DaysPastTheKeptOnesAreDroppedAtAWrite()
    {
        await Report("closed=ran");
        now = Day + (ClosedCounts.KeepDays - 1) * 86400.0;
        await Report("closed=ran");
        Assert.Equal(2, ClosedCounts.Days(state.Store).Count);
        now += 86400;
        await Report("closed=ran");
        Assert.Equal(2, ClosedCounts.Days(state.Store).Count);
        Assert.DoesNotContain(ClosedCounts.Days(state.Store), d => d.Day == "2027-01-15");
    }
}
