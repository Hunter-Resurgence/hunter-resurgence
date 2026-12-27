using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A hunting tower builds and comes down in 4 real hours: longer ends are cut, in the game's reports (event 23) and by the pass of a server start.</summary>
public class TowerTimeTests : StateTestBase
{
    const long NOW = 2_000_000_000, HOUR = 3600;

    public TowerTimeTests()
    {
        state = Open();
        state.Clock = () => NOW;
    }

    State Open() => new(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);

    void Add(long guid, long item, long constructing, long end)
    {
        using var con = state.Store.Open(ME);
        con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, ?, 23, ?, NULL)",
                 guid, item, $$"""{"deployable_timestamp":{{end}},"is_constructing":{{constructing}}}""");
    }

    void Report(long guid, long constructing, long end) =>
        state.HeartbeatReply(ME, Events(O($$$"""{"event": 23, "item": "{{{guid}}}", "metadata": {"deployable_timestamp": {{{end}}}, "is_constructing": {{{constructing}}}}}""")));

    string Stored(long guid)
    {
        using var con = state.Store.Open(ME);
        return (string)con.Scalar("SELECT metadata FROM items WHERE account_id = $a AND guid = ?", guid)!;
    }

    static string Tower(long constructing, long end) => $$"""{"deployable_timestamp":{{end}},"is_constructing":{{constructing}}}""";

    [Theory]
    [InlineData(357, 1, 24, 4)]
    [InlineData(526, -1, 24, 4)]
    [InlineData(357, 1, 4, 4)]
    [InlineData(357, -1, 1, 1)]  // taking down lasts as long as the building had progressed
    [InlineData(357, 0, 24, 24)]  // finished: left as sent
    [InlineData(100, 1, 24, 24)]  // not a tower
    public void TestAReportedEndIsAtMostFourHoursAway(long item, long constructing, long sent, long kept)
    {
        Add(5000, item, 0, 0);
        Report(5000, constructing, NOW + sent * HOUR);
        Assert.Equal(Tower(constructing, NOW + kept * HOUR), Stored(5000));
    }

    [Fact]
    public void TestAReportWithinFourHoursSentAgainLaterStaysAsSent()
    {
        Add(5000, 357, 0, 0);
        Report(5000, 1, NOW + 4 * HOUR);
        state.Clock = () => NOW + 600;
        Report(5000, 1, NOW + 4 * HOUR);
        Assert.Equal(Tower(1, NOW + 4 * HOUR), Stored(5000));
    }

    [Fact]
    public void TestATowerUndoneAndPlacedAgainGetsTheFullTime()
    {
        Add(5000, 357, 0, 0);
        Report(5000, 1, NOW + 24 * HOUR);
        state.Clock = () => NOW + 30;
        state.HeartbeatReply(ME, Events(O("""{"event": 8, "item": "5000", "slot": 1}""")));  // undone: the game reports no new end
        state.Clock = () => NOW + 3 * HOUR;
        state.HeartbeatReply(ME, Events(O("""{"event": 8, "item": "5000", "slot": 23}""")));
        Report(5000, 1, NOW + 27 * HOUR);
        Assert.Equal(Tower(1, NOW + 7 * HOUR), Stored(5000));
    }

    [Fact]
    public void TestAServerStartShortensOnlyRunningTowersThatEndTooLate()
    {
        var real = DateTimeOffset.UtcNow.ToUnixTimeSeconds();  // the start's pass runs on the real clock
        Add(5000, 357, 1, real + 23 * HOUR);
        Add(5001, 526, -1, real + 23 * HOUR);
        Add(5002, 357, 1, real + 3 * HOUR);
        Add(5003, 357, -1, real - HOUR);
        Add(5004, 357, 0, real + 23 * HOUR);
        Add(5005, 100, 1, real + 23 * HOUR);

        state = Open();

        var end = (long)O(Stored(5000))["deployable_timestamp"]!;
        Assert.InRange(end, real + 4 * HOUR, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 4 * HOUR);
        Assert.Equal(Tower(1, end), Stored(5000));
        Assert.Equal(Tower(-1, end), Stored(5001));
        Assert.Equal(Tower(1, real + 3 * HOUR), Stored(5002));
        Assert.Equal(Tower(-1, real - HOUR), Stored(5003));
        Assert.Equal(Tower(0, real + 23 * HOUR), Stored(5004));
        Assert.Equal(Tower(1, real + 23 * HOUR), Stored(5005));

        var before = Enumerable.Range(5000, 6).Select(g => Stored(g)).ToList();
        state = Open();
        Assert.Equal(before, Enumerable.Range(5000, 6).Select(g => Stored(g)));
    }
}
