using System.Diagnostics;

namespace Resurgence.Tests.LauncherApp;

/// <summary>closed-file.ps1, the launcher release's step for the closed file, in a repository made for the test. It never gets as far as a fetch: the address and the key are not set.</summary>
public sealed class ClosedFileScriptTests : IDisposable
{
    const string Lock = "native/hr_closed.lock.json";
    readonly TempDir tmp = new("closed-file-");
    public void Dispose() => tmp.Dispose();

    string Run(string exe, params string[] arguments)
    {
        var start = new ProcessStartInfo(exe, arguments)
        {
            WorkingDirectory = tmp.Path, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
        };
        start.Environment.Remove("HR_CLOSED_REPO");
        start.Environment.Remove("HR_CLOSED_KEY");
        // a git hook that runs the tests hands on its GIT_DIR: the git here would work on that repository, not on the test's
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToList()) start.Environment.Remove(name);
        using var p = Process.Start(start)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"{exe} {string.Join(' ', arguments)}: exit code {p.ExitCode}");
        return output.Trim();
    }

    string Commit(string file, string text)
    {
        Files.Write(Path.Combine(tmp.Path, file), text);
        Run("git", "add", "-A");
        Run("git", "-c", "user.name=test", "-c", "user.email=test@example.test", "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "test");
        return Run("git", "rev-parse", "HEAD");
    }

    string Script(string arguments = "") => Run("powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command",
        $"try {{ & '{Repo.Path(".github", "scripts", "closed-file.ps1")}' {arguments} 6>&1 }} catch {{ $_.Exception.Message }}");

    [Theory]
    [InlineData("native/hr_core/src/patches/wide_view.rs", true)]
    [InlineData("native/hr_core/src/patches/new_fix.rs", true)]
    [InlineData("native/hr_core/src/game.rs", false)]
    [InlineData("server/Server/Program.cs", false)]
    public void AReleaseStopsWhenTheGamesFixesChangedSinceTheLocksCommit(string changed, bool stops)
    {
        Run("git", "init", "--quiet");
        var built = Commit("native/hr_core/src/patches/wide_view.rs", "one");
        Commit(Lock, $$"""{ "version": "1", "sha256": "{{new string('a', 64)}}", "public_commit": "{{built}}" }""");
        Assert.Contains("are not both set", Script()); // past the check

        Commit(changed, "two");
        var said = Script();
        if (stops)
        {
            Assert.Contains("the game's fixes changed since public_commit " + built, said);
            Assert.Contains(changed, said);
        }
        else Assert.Contains("are not both set", said);
        Assert.Contains("names version 1", Script("-LockOnly")); // ci asks only for the lock's form
    }

    [Fact]
    public void AnEarlierFileIsReleasedAgainOnceItsLockNamesALaterCommit()
    {
        Run("git", "init", "--quiet");
        var built = Commit("native/hr_core/src/patches/wide_view.rs", "one");
        string Locked(string commit) => $$"""{ "version": "1", "sha256": "{{new string('a', 64)}}", "public_commit": "{{commit}}" }""";
        var main = Commit("native/hr_core/src/patches/wide_view.rs", "two");

        Commit(Lock, Locked(built));
        Assert.Contains("Go back for an earlier one", Script());
        Commit(Lock, Locked(main));
        Assert.Contains("are not both set", Script());
    }

    [Fact]
    public void AReleaseStopsWhenTheFolderOfTheFixesIsGone()
    {
        Run("git", "init", "--quiet");
        var built = Commit("native/hr_core/src/fixes/wide_view.rs", "one");
        Commit(Lock, $$"""{ "version": "1", "sha256": "{{new string('a', 64)}}", "public_commit": "{{built}}" }""");
        Assert.Contains("native/hr_core/src/patches is gone", Script());
    }
}
