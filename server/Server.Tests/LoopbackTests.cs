using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>What the tests' own server promises them: <see cref="Loopback.SendAsync"/> returns the reply to the request it sent.</summary>
public class LoopbackTests : StateTestBase
{
    const string Web = "game_web.test";
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    [Fact]
    public async Task OfTwoRequestsAtOnceEachGetsItsOwnReply()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        state.CreateAccount(5, "someone");
        var cookie = state.Store.CreateWebSession(5, TimeSpan.FromHours(1));
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        using var send = new ManualResetEventSlim();
        var built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Service<RequestLog>().Replied += (request, _) =>
        {
            if (request.Header("Cookie") is null) return;
            built.SetResult();
            send.Wait(TimeSpan.FromSeconds(30));  // the first reply is built and not sent yet
        };
        var first = server.SendAsync("GET", Web, "/auth/me", [("Cookie", "hr_session=" + cookie)]);
        try
        {
            await built.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.Equal(401, (await server.SendAsync("GET", Web, "/auth/me")).Status);
        }
        finally { send.Set(); }
        Assert.Equal(200, (await first).Status);
    }
}
