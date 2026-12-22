using System.Diagnostics;
using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

/// <summary>#1725: the game's netlogs move from the exe folder's root into <c>logs\</c>, the newest 50 stay; the readers look at both places.</summary>
public sealed class NetLogTests : IDisposable
{
    readonly TempDir tmp = new("netlog-");
    string Root => tmp.Path;
    string Logs => Path.Combine(Root, "logs");

    public void Dispose() => tmp.Dispose();

    string Make(string folder, string name, TimeSpan age, string text = "x")
    {
        var path = Path.Combine(folder, name);
        Files.Write(path, text);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        return path;
    }

    const string Reply = "V1 <- 200: https://example.invalid/v1/heartbeat | body: ";
    const string Message = Reply + "{\"updates\": [{\"text\": \"done\", \"update\": 3, \"timer\": -1}], \"err\": 0}\n";

    [Fact]
    public void AServerMessageInTheRunningGamesNetlogIsSeenOnce()
    {
        File.SetCreationTimeUtc(Make(Root, "before.netlog", TimeSpan.Zero, Message), DateTime.UtcNow.AddHours(-1));  // an earlier run's
        var run = new GameLog.Messages(Root, DateTimeOffset.UtcNow);
        Assert.False(run.Arrived());

        var path = Path.Combine(Root, "now.netlog");
        using var game = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read)) { AutoFlush = true };  // held open, as the game holds it
        game.Write(Reply + "{\"updates\": [], \"err\": 0}\n" + Message[..80]);
        Assert.False(run.Arrived());  // the game is still writing the line
        game.Write(Message[80..]);
        Assert.True(run.Arrived());
        Assert.False(run.Arrived());
        game.Write(Reply + "{\"updates\": [{\"amount\": 5, \"update\": 15}]}\n");
        Assert.False(run.Arrived());
    }

    [Fact]
    public void AReplyTheGameCutCountsAsAMessageAtMostOnceInTheGap()
    {
        var time = new Seconds();
        var run = new GameLog.Messages(Root, DateTimeOffset.UtcNow, time);
        var path = Make(Root, "now.netlog", TimeSpan.Zero, "");
        var cut = Reply + new string('x', GameLog.Messages.LoggedBody) + "\r\n";

        File.AppendAllText(path, Reply + new string('x', GameLog.Messages.LoggedBody - 1) + "\r\n");
        Assert.False(run.Arrived());  // a whole reply without a message
        File.AppendAllText(path, cut);
        Assert.True(run.Arrived());
        File.AppendAllText(path, cut);
        time.Now += 9;
        Assert.False(run.Arrived());
        time.Now += 1;
        Assert.True(run.Arrived());  // held back, not dropped
        time.Now += 60;
        Assert.False(run.Arrived());
    }

    sealed class Seconds : TimeProvider
    {
        public long Now = 1;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Now;
    }

    [Fact]
    public void SettledNetlogsMoveAndOnlyNetlogsAreTouched()
    {
        var old = Make(Root, "a_20261201_1200.netlog", TimeSpan.FromHours(2));
        var other = new[] { "debug.log", "console.log", "cef.log", "a.netlog.bak" }.Select(n => Make(Root, n, TimeSpan.FromDays(9))).ToArray();

        GameLog.Tidy(Root);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(Path.Combine(Logs, "a_20261201_1200.netlog")));
        Assert.All(other, f => Assert.True(File.Exists(f), f));
    }

    [Fact]
    public void AnOpenOrFreshNetlogStaysForTheNextPass()
    {
        var open = Make(Root, "open.netlog", TimeSpan.FromHours(1));
        var fresh = Make(Root, "fresh.netlog", TimeSpan.FromSeconds(10));
        using (new FileStream(open, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            GameLog.Tidy(Root);
        Assert.True(File.Exists(open));
        Assert.True(File.Exists(fresh));
        Assert.False(Directory.Exists(Logs));

        Assert.True(GameLog.Tidy(Root)); // closed now: the next pass takes it; the fresh one is still fresh, so the root is not clear
        Assert.True(File.Exists(Path.Combine(Logs, "open.netlog")));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void OnlyTheNewest50AreKeptInLogsAndNothingElseIsDeleted()
    {
        Directory.CreateDirectory(Logs);
        for (var i = 0; i < 53; i++) Make(Logs, $"{i}.netlog", TimeSpan.FromHours(100 - i)); // 0 is the oldest
        var keep = Make(Logs, "notes.txt", TimeSpan.FromDays(365));
        Make(Root, "new.netlog", TimeSpan.FromHours(1)); // 54 in all: the 4 oldest go

        GameLog.Tidy(Root);

        var left = Directory.GetFiles(Logs, "*.netlog").Select(Path.GetFileName).ToList();
        Assert.Equal(GameLog.Keep, left.Count);
        Assert.Contains("new.netlog", left);
        Assert.DoesNotContain("0.netlog", left);
        Assert.DoesNotContain("3.netlog", left);
        Assert.Contains("4.netlog", left);
        Assert.True(File.Exists(keep));
    }

    [Fact]
    public void TidyWithNoFolderOrNoNetlogsDoesNothing()
    {
        GameLog.Tidy(Path.Combine(Root, "gone"));
        GameLog.Tidy(Root);
        Assert.False(Directory.Exists(Logs));
    }

    [Fact]
    public void TidyReportsWhetherTheRootIsClear()
    {
        Make(Root, "a.netlog", TimeSpan.FromHours(1));
        Assert.False(GameLog.Tidy(Root));
        Make(Root, "b.netlog", TimeSpan.FromSeconds(5));
        Assert.True(GameLog.Tidy(Root));
    }

    // a junction named logs leads out of the game folder: nothing is moved into it, pruned in it or read from it, by the tidy, GameLog or the report
    [Fact]
    public void ALogsJunctionIsNeverFollowed()
    {
        var elsewhere = Path.Combine(Root, "elsewhere");
        var game = Path.Combine(Root, "game");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateDirectory(game);
        var others = Enumerable.Range(0, 55).Select(i => Make(elsewhere, $"o{i}.netlog", TimeSpan.FromHours(100 + i))).ToList();
        var link = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(game, "logs")}\" \"{elsewhere}\"") { CreateNoWindow = true, UseShellExecute = false })!;
        link.WaitForExit();
        Assert.Equal(0, link.ExitCode);
        var mine = Make(game, "mine.netlog", TimeSpan.FromHours(1));

        Assert.False(GameLog.Tidy(game));
        Assert.True(File.Exists(mine));
        Assert.All(others, f => Assert.True(File.Exists(f), f));

        // a newer netlog behind the junction is not read, and the other-place lookup of a root file does not lead into it
        Make(elsewhere, "newer.netlog", TimeSpan.Zero, "Log initialized\nV1 -> POST https://host/api/connect\nV1 <- 200: https://host/api/connect | body: {}\n");
        Assert.Null(GameLog.Alternate(game, new FileInfo(mine)));
        Assert.Equal(["mine.netlog"], GameLog.NetLogs(game).Select(f => f.Name));
        Assert.Null(GameLog.Connect(game, DateTimeOffset.UtcNow.AddMinutes(-30)));
    }

    // a tidy pass (or a second launcher) holds a file for a moment: the exit reader waits that out instead of reporting an unknown run
    [Fact]
    public void TheReaderWaitsOutABriefSharingViolation()
    {
        var path = Make(Root, "run.netlog", TimeSpan.FromSeconds(1), "Log initialized\nV1 -> POST https://host/api/connect\nV1 <- 200: https://host/api/connect | body: {}\n");
        using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);
        // its own thread, not the pool's: the parallel tests block the pool's threads in readers like this one, and a queued release then comes after the reader has given up (#1751)
        new Thread(() => { Thread.Sleep(250); held.Dispose(); }).Start();
        Assert.Equal((true, 200), GameLog.Connect(Root, DateTimeOffset.UtcNow.AddMinutes(-5)));
    }

    // the root file exists but stays locked: unknown, never the older archived file of the same name
    [Fact]
    public void ALockedRootNetlogIsNotReplacedByAnOlderArchivedOneOfTheSameName()
    {
        var ok = "Log initialized\nV1 -> POST https://host/api/connect\nV1 <- 200: https://host/api/connect | body: {}\n";
        Make(Logs, "run.netlog", TimeSpan.FromHours(2), ok);
        var path = Make(Root, "run.netlog", TimeSpan.FromSeconds(1), ok);
        var since = DateTimeOffset.UtcNow.AddHours(-3);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete))
            Assert.Null(GameLog.Connect(Root, since));
        Assert.Equal((true, 200), GameLog.Connect(Root, since)); // released: read
        File.Delete(path); // gone: the archived file is the one
        Assert.Equal((true, 200), GameLog.Connect(Root, since));
    }

    [Fact]
    public void TheNewestNetlogIsReadFromTheRootOrFromLogs()
    {
        var session = "Log initialized at local time\nCGameStateInit::OnEnter()\n";
        var connect = "V1 -> POST https://host/api/connect\nV1 <- 200: https://host/api/connect | body: {}\n";
        var since = DateTimeOffset.UtcNow.AddMinutes(-30);
        // the newest is in logs\: the root has an older one
        Make(Root, "old.netlog", TimeSpan.FromMinutes(20), session);
        Make(Logs, "new.netlog", TimeSpan.FromMinutes(5), session + connect);
        Assert.Equal((true, 200), GameLog.Connect(Root, since));
        // the newest is in the root (the current run's): the one in logs\ is older
        Make(Root, "now.netlog", TimeSpan.FromMinutes(1), session + "CGameStateRun::OnEnter()\nWM_CLOSE\n");
        Assert.Equal((false, (int?)null), GameLog.Connect(Root, since));
        Assert.True(GameLog.QuitCleanly(Root, since));
        Assert.Equal(["now.netlog", "new.netlog", "old.netlog"], GameLog.NetLogs(Root).Select(f => f.Name));
    }

    // a listed file the tidy has moved since is found at the other place; one name counts once, the newer file
    [Fact]
    public void AMovedNetlogIsFoundAtItsOtherPlaceAndANameCountsOnce()
    {
        Directory.CreateDirectory(Logs);
        var inRoot = new FileInfo(Path.Combine(Root, "a.netlog"));
        Assert.Equal(Path.Combine(Root, "logs", "a.netlog"), GameLog.Alternate(Root, inRoot));
        Assert.Equal(Path.Combine(Root, "a.netlog"), GameLog.Alternate(Root, new FileInfo(Path.Combine(Root, "logs", "a.netlog"))));

        Make(Logs, "same.netlog", TimeSpan.FromHours(3), "archived");
        Make(Root, "same.netlog", TimeSpan.FromHours(1), "root");
        var one = Assert.Single(GameLog.NetLogs(Root));
        Assert.Equal(Root, one.DirectoryName);
    }
}
