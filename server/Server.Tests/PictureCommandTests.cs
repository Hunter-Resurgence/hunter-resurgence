using System.Diagnostics;
using System.Text.Json.Nodes;
using Resurgence.Server;

namespace Resurgence.Server.Tests;

/// <summary>`server.lock` and the picture commands beside a running server (#1863).</summary>
[Collection("ProcessState")]
public sealed class PictureCommandTests : IDisposable
{
    readonly ProgramHost host = new();

    public void Dispose() => host.Dispose();

    [Fact]
    public async Task TheLockIsSharedByServersAndTakenAloneOnlyWhenNoneHoldsIt()
    {
        Directory.CreateDirectory(host.Data);
        using (var alone = ServerLock.TryAlone(host.Data))
        {
            Assert.NotNull(alone);
            Assert.Null(ServerLock.TryAlone(host.Data));
        }
        var first = await ServerLock.ServeAsync(host.Data, _ => { }, default);
        var second = await ServerLock.ServeAsync(host.Data, _ => { }, default);  // a second server of the folder starts as before
        Assert.Null(ServerLock.TryAlone(host.Data));
        first.Dispose();
        Assert.Null(ServerLock.TryAlone(host.Data));
        second.Dispose();
        var command = ServerLock.TryAlone(host.Data)!;
        var said = new List<string>();
        var starting = ServerLock.ServeAsync(host.Data, said.Add, default);
        Assert.False(starting.IsCompleted);  // a server waits for the command at work
        command.Dispose();
        using var served = await starting.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Single(said);
    }

    [Fact]
    public async Task AKilledServerNoLongerHoldsTheLock()
    {
        host.Open();  // writes the settings and the database
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var word in new[] { typeof(Settings).Assembly.Location, "--settings", host.SettingsFile, "serve" })
            start.ArgumentList.Add(word);
        using var server = Process.Start(start)!;
        server.OutputDataReceived += (_, _) => { };
        server.ErrorDataReceived += (_, _) => { };
        server.BeginOutputReadLine();
        server.BeginErrorReadLine();
        try
        {
            var deadline = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(host.Data, ServerLock.Name)) && !server.HasExited && deadline.Elapsed < TimeSpan.FromSeconds(60))
                await Task.Delay(100);
            await Task.Delay(100);
            Assert.False(server.HasExited);
            Assert.Null(ServerLock.TryAlone(host.Data));
        }
        finally
        {
            server.Kill(entireProcessTree: true);
            await server.WaitForExitAsync();
        }
        using var free = ServerLock.TryAlone(host.Data);
        Assert.NotNull(free);
    }

    [Fact]
    public async Task BesideARunningServerAPictureCommandRunsInsideItAndSaysWhenItCannot()
    {
        var (id, _, _) = host.SignedIn("shooter", ProgramHost.Steam);
        await using var server = await host.ServeAsync();

        var done = host.Run(["admin", "avatar", "reset", "shooter"]);
        Assert.Equal((0, ""), (done.Code, done.Err));
        Assert.StartsWith($"{id} shooter: the default avatar again", done.Out);

        var refused = host.Run(["admin", "avatar", "reset", "nobody"]);
        Assert.Equal((1, "no account nobody"), (refused.Code, refused.Err.Trim()));

        var listeners = (JsonArray)host.Config["listeners"]!;
        listeners[0]!["admin"] = false;  // the file the command reads; the server keeps the one it started with
        var unlisted = host.Run(["admin", "avatar", "reset", "shooter"]);
        Assert.Equal(1, unlisted.Code);
        Assert.Contains("Nothing was changed", unlisted.Err);
        Assert.Contains(CommandRelay.ListenerLine, unlisted.Err);
        var dry = host.Run(["admin", "avatars", "--dry-run"]);  // writes nothing: runs on its own, as before
        Assert.Equal(0, dry.Code);

        listeners[0]!["admin"] = true;
        listeners[0]!["port"] = 1;  // nothing answers there
        var silent = host.Run(["admin", "avatar", "reset", "shooter"]);
        Assert.Equal(1, silent.Code);
        Assert.Contains("does not answer", silent.Err);
        Assert.Contains("Nothing was changed", silent.Err);
    }
}
