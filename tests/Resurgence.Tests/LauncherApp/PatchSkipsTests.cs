using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

/// <summary><c>skip_patches</c> of launcher.json (docs/launcher.md#skip_patches, #1836).</summary>
public sealed class PatchSkipsTests
{
    static (string[] Ids, LogLines Log) Read(TempDir dir, string json)
    {
        var path = Path.Combine(dir.Path, "launcher.json");
        File.WriteAllText(path, json);
        var log = new LogLines();
        return (PatchSkips.Read(path, log), log);
    }

    [Fact]
    public void EveryPatchIsNamedByItsIdAndByWhatTheLogCallsIt()
    {
        using var dir = new TempDir("patch-skips-");
        foreach (var (id, name) in HrCore.PatchNames)
            foreach (var written in new[] { id, name, name.ToUpperInvariant() })
            {
                var (ids, log) = Read(dir, $$"""{"skip_patches":["{{written}}"]}""");
                Assert.Equal([id], ids);
                Assert.Empty(log.Seen);
            }
        Assert.Contains("log_lock", HrCore.PatchNames.Keys);
        Assert.Equal("log lock", HrCore.PatchNames["log_lock"]);
        Assert.DoesNotContain("host_patch", HrCore.PatchNames.Keys);
        Assert.DoesNotContain("payload", HrCore.PatchNames.Keys);
    }

    [Fact]
    public void AnUnknownNameAndTheHostPatchAreSaidAndIgnored()
    {
        using var dir = new TempDir("patch-skips-");
        var (ids, log) = Read(dir, """{"skip_patches":["host patch","log lock","no such thing","log_lock"]}""");
        Assert.Equal(["log_lock"], ids);
        Assert.Equal(["skip_patches: the host patch cannot be skipped, ignored", "skip_patches: no such thing is not a patch name, ignored"], log.Seen);
    }

    // a hand-typed slip must not turn the whole file into the defaults
    [Theory]
    [InlineData("""{"language":"fr"}""", "")]
    [InlineData("""{"language":"fr","skip_patches":null}""", "")]
    [InlineData("""{"language":"fr","skip_patches":"log lock"}""", "log_lock")]
    [InlineData("""{"language":"fr","skip_patches":[1,"log_lock"]}""", "log_lock")]
    [InlineData("""{"language":"fr","skip_patches":{"log_lock":true}}""", "")]
    public void AnOddValueReadsAsTheNamesItHoldsAndKeepsTheOtherSettings(string json, string ids)
    {
        using var dir = new TempDir("patch-skips-");
        Assert.Equal(ids, string.Join(",", Read(dir, json).Ids));
        Assert.Equal("fr", Prefs.Load(Path.Combine(dir.Path, "launcher.json")).Language);
    }

    // the player edits the file while the launcher runs: the next save must not undo it
    [Fact]
    public void ASaveKeepsTheListTheFileHoldsNow()
    {
        using var dir = new TempDir("patch-skips-");
        var path = Path.Combine(dir.Path, "launcher.json");
        var running = new Prefs { Language = "fr" };
        running.Save(path);
        File.WriteAllText(path, """{"skip_patches":["log lock"]}""");
        running.Save(path);
        var saved = Prefs.Load(path);
        Assert.Equal(("fr", "log lock"), (saved.Language, Assert.Single(saved.SkipPatches)));
        File.WriteAllText(path, """{"skip_patches":[]}""");
        running.Save(path);
        Assert.Empty(Prefs.Load(path).SkipPatches);
    }

    // the name a player copies from launcher.log's line about the redirect ("The game's crash reporter is redirected to ...")
    [Fact]
    public void TheCrashReporterIsNamedAsTheLogNamesIt()
    {
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "launcher.json");
        File.WriteAllText(path, """{"skip_patches":["crash reporter"]}""");
        Assert.Equal(["crash_redirect"], PatchSkips.Read(path, null));
    }
}
