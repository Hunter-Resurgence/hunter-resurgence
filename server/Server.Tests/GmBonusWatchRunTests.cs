using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The loop that looks at the settings file: it applies an edit, says a persisting failure once and stops when it is cancelled.</summary>
public class GmBonusWatchRunTests : StateTestBase
{
    static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(20);

    readonly List<string> log = [];

    string SettingsFile => Path.Combine(tmp, "settings.json");

    async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 250 && !done(); i++)
            await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.True(done(), string.Join("\n", log));
    }

    [Fact]
    public async Task AnEditMadeWhileTheLoopRunsIsAppliedAndCancellingEndsTheLoopQuietly()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);
        File.WriteAllText(SettingsFile, SettingsJson("{}"));
        var watch = new GmBonusWatch(state, SettingsFile, null) { Log = line => { lock (log) log.Add(line); } };
        using var stop = new CancellationTokenSource();
        var run = watch.Run(stop.Token, Fast);
        File.WriteAllText(SettingsFile, SettingsJson("""{"rename_cooldown_days": 3}"""));
        File.SetLastWriteTimeUtc(SettingsFile, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
        await Until(() => state.RenameCooldownDays == 3);
        await stop.CancelAsync();
        await run;
        Assert.Contains(log, l => l.StartsWith("rename_cooldown_days: 3 days", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailureThatPersistsAtEveryLookIsSaidOncePerKind()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);
        File.WriteAllText(SettingsFile, SettingsJson("{}"));
        state.Clock = () => throw new InvalidOperationException("clock broken");
        var watch = new GmBonusWatch(state, SettingsFile, null) { Log = line => { lock (log) log.Add(line); } };
        using var stop = new CancellationTokenSource();
        var run = watch.Run(stop.Token, Fast);
        await Until(() => { lock (log) return log.Count >= 2; });
        await Task.Delay(200, TestContext.Current.CancellationToken);  // about ten more looks
        await stop.CancelAsync();
        await run;
        Assert.Equal(1, log.Count(l => l == "store_sales: the picks were not recorded: InvalidOperationException: clock broken"));
        Assert.Equal(1, log.Count(l => l.StartsWith("settings: not applied, every setting in force stays, tried again at the next look: InvalidOperationException", StringComparison.Ordinal)));
    }
}
