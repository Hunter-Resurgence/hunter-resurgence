using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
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

    [Fact]
    public async Task ImportsApprovalsAndDeletesRunInsideTheServerAndTellTheOperatorWhatItDid()
    {
        var (id, cookie, _) = host.SignedIn("shooter", ProgramHost.Steam);
        var zip = TestZip.Own().Hunts().Write(host.Root);
        await using var server = await host.ServeAsync();

        var imported = host.Run(["import", "backup", zip, "--account", id.ToString()]);
        Assert.True(imported.Code == 0, imported.Err + imported.Out);

        (string, string)[] headers = [("Content-Type", "application/zip"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", "hr_session=" + cookie)];
        var second = TestZip.Own().Hunts().Reply("extra.json", "/v1/Extra", "{}").Write(host.Root, "second.zip");
        var sent = await server.SendAsync("POST", "web.test", "/account/restore", headers, File.ReadAllBytes(second));
        Assert.True(sent.Status == 200, sent.Body);
        var kept = System.Text.RegularExpressions.Regex.Match(host.Run(["review", "list"]).Out, @"^\d+", System.Text.RegularExpressions.RegexOptions.Multiline).Value;
        var approved = host.Run(["review", "approve", kept]);
        Assert.True(approved.Code == 0, approved.Err + approved.Out);
        Assert.Contains($"approved {kept}", approved.Out);

        var state = host.Open();
        const long now = 1001;  // an account that has not hunted takes the user id of the backup
        Assert.True(state.Store.AccountExists(now));
        state.Store.HoldAccount(ProgramHost.Steam, "watched");
        var deleted = host.Run(["admin", "revoke", now.ToString(), "--delete", "--force", "--apply"]);
        Assert.True(deleted.Code == 0, deleted.Err + deleted.Out);
        Assert.Contains($"evidence kept: account {now}", deleted.Out);  // the archive's name reaches the operator, not only the server's log
        Assert.False(state.Store.AccountExists(now));
    }

    [Fact]
    public async Task ACallerThatGoesAwayDoesNotStopTheCommand()
    {
        var (id, _, _) = host.SignedIn("shooter", ProgramHost.Steam);
        var state = host.Open();
        using var busy = new Holder(state.PhotoLock(id));
        var reply = Execute(state, new Gone(), default);
        await Assert.ThrowsAnyAsync<IOException>(() => reply.WaitAsync(TimeSpan.FromSeconds(30)));
        busy.Release();
        await CommandRelay.FinishAsync(TimeSpan.FromSeconds(30));
        Assert.NotEmpty(state.Photos.List(id));  // the reset's marker: the command went on
    }

    [Fact]
    public async Task AStoppingServerEndsTheReplyOfACommandThatIsStillAtWork()
    {
        var (id, _, _) = host.SignedIn("shooter", ProgramHost.Steam);
        var state = host.Open();
        using var busy = new Holder(state.PhotoLock(id));
        using var stopping = new CancellationTokenSource();
        var body = new MemoryStream();
        var reply = Execute(state, body, stopping.Token);
        stopping.Cancel();
        await reply.WaitAsync(TimeSpan.FromSeconds(20));  // while the command still waits
        var said = System.Text.Encoding.UTF8.GetString(body.ToArray());
        Assert.Contains("the server is stopping", said);
        Assert.EndsWith("{\"x\":1}\n", said);
        busy.Release();
        await CommandRelay.FinishAsync(TimeSpan.FromSeconds(30));
    }

    Task Execute(State state, Stream body, CancellationToken stopping)
    {
        var context = new PictureCommand.Context(state, () => new Uploads(state, host.Data), () => null!, new JsonObject(), host.Data, TextWriter.Null, TextWriter.Null);
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        http.Response.Body = body;
        return CommandRelay.Serve(new(["admin", "avatar", "reset", "shooter"], host.Data), context, stopping).ExecuteAsync(http);
    }

    /// <summary>A connection that is gone: nothing can be written to it.</summary>
    sealed class Gone : MemoryStream
    {
        public override Task FlushAsync(CancellationToken cancellationToken) => throw new IOException("the connection is gone");
    }

    /// <summary>Holds a lock on a thread of its own until released, as a writer at work would.</summary>
    sealed class Holder : IDisposable
    {
        readonly ManualResetEventSlim release = new();
        readonly Thread thread;

        public Holder(object held)
        {
            using var taken = new ManualResetEventSlim();
            thread = new Thread(() =>
            {
                lock (held)
                {
                    taken.Set();
                    release.Wait();
                }
            });
            thread.Start();
            taken.Wait();
        }

        public void Release()
        {
            release.Set();
            thread.Join();
        }

        public void Dispose() => Release();
    }
}
