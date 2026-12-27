using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Server;

namespace Resurgence.Server.Tests;

/// <summary>`one-server.lock` (#2621), `server.lock` and the picture commands beside a running server (#1863).</summary>
[Collection("ProcessState")]
public sealed class PictureCommandTests : IDisposable
{
    readonly ProgramHost host = new();

    public void Dispose() => host.Dispose();

    [Fact]
    public async Task OneServerHoldsTheFolderAndACommandWorksAloneOnlyWhenNoneDoes()
    {
        Directory.CreateDirectory(host.Data);
        using (var alone = ServerLock.TryAlone(host.Data))
        {
            Assert.NotNull(alone);
            Assert.Null(ServerLock.TryAlone(host.Data));
        }
        using (var one = ServerLock.TryOneServer(host.Data))
        {
            Assert.NotNull(one);
            Assert.Null(ServerLock.TryOneServer(host.Data));  // a second server of the folder is refused
        }
        var serving = await ServerLock.ServeAsync(host.Data, _ => { }, default);
        Assert.Null(ServerLock.TryAlone(host.Data));
        serving.Dispose();
        var command = ServerLock.TryAlone(host.Data)!;
        var said = new List<string>();
        var starting = ServerLock.ServeAsync(host.Data, said.Add, default);
        Assert.False(starting.IsCompleted);  // a server waits for the command at work
        command.Dispose();
        using var served = await starting.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Single(said);
    }

    [Fact]
    public async Task ASecondServerEndsWithoutChangingAFileOfTheFolder()
    {
        host.Open();  // writes the settings and the database, not yet what a server's start writes
        SqliteConnection.ClearAllPools();
        using var one = ServerLock.TryOneServer(host.Data);
        using var serving = await ServerLock.ServeAsync(host.Data, _ => { }, default);
        var before = Files();
        using var second = new ServerProcess(host);  // without a command
        await RefusedAsync(second);
        Assert.Equal(before, Files());

        // the held one-server.lock cannot be opened to be read
        Dictionary<string, string> Files() => Directory.EnumerateFiles(host.Data, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(host.Data, f), f => Path.GetFileName(f) == ServerLock.OneServerName ? "" : Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));
    }

    [Fact]
    public async Task AKilledServerNoLongerHoldsTheFolderAndTheNextStartsAtOnce()
    {
        host.Open();
        using (var server = new ServerProcess(host, "serve"))
        {
            await server.ListeningAsync();
            Assert.Null(ServerLock.TryAlone(host.Data));
            using var second = new ServerProcess(host, "serve");
            await RefusedAsync(second);
        }  // killed
        using (var free = ServerLock.TryAlone(host.Data))
            Assert.NotNull(free);
        using var next = new ServerProcess(host, "serve");
        await next.ListeningAsync();
    }

    [Fact]
    public async Task OfTwoServersStartedAtTheSameMomentOneServes()
    {
        host.Open();
        using var one = new ServerProcess(host, "serve");
        using var other = new ServerProcess(host);
        var first = await Task.WhenAny(one.Exited, other.Exited).WaitAsync(TimeSpan.FromSeconds(60));
        var (refused, winner) = first == one.Exited ? (one, other) : (other, one);
        await RefusedAsync(refused);
        await winner.ListeningAsync();
    }

    static async Task RefusedAsync(ServerProcess server)
    {
        await server.Exited.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(1, server.ExitCode);
        var line = Assert.Single(server.Err.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("a server is already running on this folder; commands: serve | admin | ", line);
        Assert.Equal("", server.Out);
    }

    /// <summary>A server in a process of its own, started with the host's settings; disposing it kills it.</summary>
    sealed class ServerProcess : IDisposable
    {
        readonly Process process;
        readonly ProgramHost.Lines output = new(), errors = new();
        readonly int port;

        public ServerProcess(ProgramHost host, params string[] command)
        {
            port = host.Port;
            var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var word in (string[])[typeof(Settings).Assembly.Location, "--settings", host.SettingsFile, .. command])
                start.ArgumentList.Add(word);
            process = Process.Start(start)!;
            process.OutputDataReceived += (_, e) => { if (e.Data != null) output.WriteLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) errors.WriteLine(e.Data); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            Exited = process.WaitForExitAsync();  // done when both outputs are read to their end too
        }

        public Task Exited { get; }
        public int ExitCode => process.ExitCode;
        public string Out => output.ToString();
        public string Err => errors.ToString();

        public async Task ListeningAsync()
        {
            for (var waited = Stopwatch.StartNew(); !Out.Contains($"listening on http://127.0.0.1:{port}", StringComparison.Ordinal); await Task.Delay(50))
                if (process.HasExited || waited.Elapsed > TimeSpan.FromSeconds(60)) Assert.Fail($"the server does not listen: {Out}{Err}");
        }

        public void Dispose()
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            process.Dispose();
        }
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
