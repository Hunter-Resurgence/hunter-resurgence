using System.Text.RegularExpressions;
using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

/// <summary>#1150: the game's connect result read from a fake game memory (read-only), and the PC's WinHTTP setup.</summary>
public class GameConnectTests
{
    internal const uint Image = 4194304, Client = 268435456, Connection = 268500000, GameClient = 268600000;

    /// <summary>A game's memory as 4-byte values by address: the pointers from the image base to the game client, its connect status and Windows error. A missing address cannot be read; every read is counted.</summary>
    internal sealed class Fake
    {
        public readonly Dictionary<uint, uint> Values = [];
        public int Reads;
        public Exception? Throws;

        public Fake(int? status = 0, uint error = 0)
        {
            var known = GameConnect.Known;
            (Values[Image + known.Client], Values[Client + known.Connection], Values[Connection + known.GameClient]) = (Client, Connection, GameClient);
            if (status is { } s) (Values[GameClient + known.Status], Values[GameClient + known.Status + 4]) = (unchecked((uint)s), error);
        }

        public byte[]? Read(uint address, int count)
        {
            Reads++;
            if (Throws is { } e) throw e;
            var bytes = new List<byte>();
            for (var at = address; at < address + count; at += 4)
                if (Values.TryGetValue(at, out var v)) bytes.AddRange(BitConverter.GetBytes(v));
                else return null;
            return [.. bytes];
        }

        /// <summary>A game reading this memory, which has exited with <paramref name="code"/> once <paramref name="exited"/> says so (by default at once).</summary>
        public GameProcess Game(Func<bool>? exited = null, uint image = Image, int code = 0) => new(() => true, () => exited is null || exited() ? code : null) { Image = image, Read = Read };
    }

    [Theory]
    [InlineData(0, 12175u, "status 0, Windows error 12175 (secure failure)", "12175 secure failure")]
    [InlineData(0, 12007u, "status 0, Windows error 12007 (name not resolved)", "12007 name not resolved")]
    [InlineData(0, 12029u, "status 0, Windows error 12029 (cannot connect)", "12029 cannot connect")]
    [InlineData(0, 12100u, "status 0, Windows error 12100", "12100")]
    [InlineData(200, 0u, "status 200", null)]
    [InlineData(403, 0u, "status 403", null)]
    public void TheResultIsReadThroughThePointersAndNamed(int status, uint error, string text, string? errorText)
    {
        var read = GameConnect.Known.Read(new Fake(status, error).Game());
        Assert.Equal(new ConnectResult(status, error), read);
        Assert.Equal((text, errorText), (read!.Text, read.ErrorText));
    }

    [Fact]
    public void TheRealOffsetsAreTheGameClientsStatusAndErrorBesideIt()
    {
        // as decimal offsets, like the patches' constants: the client pointer, the connection and the game client, then the request's status (the error follows it)
        Assert.Equal(new GameConnect(KnownExe.Sha256, 16310264, 216, 328, 628), GameConnect.Known);
        // past the game's own connect, send and receive time-outs (30, 30 and 60 s)
        Assert.Equal(TimeSpan.FromSeconds(150), GameConnect.Within);
    }

    // before the connect (both 0), a null or implausible pointer on the way, memory that cannot be read or a reader that throws: nothing, never an exception
    [Theory]
    [InlineData("initial")]
    [InlineData("client null")]
    [InlineData("connection null")]
    [InlineData("game client null")]
    [InlineData("game client low")]
    [InlineData("game client high")]
    [InlineData("status unreadable")]
    [InlineData("client unreadable")]
    [InlineData("throws")]
    public void NoValidChainIsNoResult(string why)
    {
        var known = GameConnect.Known;
        var fake = new Fake(why == "status unreadable" ? null : 0);
        switch (why)
        {
            case "client null": fake.Values[Image + known.Client] = 0; break;
            case "connection null": fake.Values[Client + known.Connection] = 0; break;
            case "game client null": fake.Values[Connection + known.GameClient] = 0; break;
            case "game client low": fake.Values[Connection + known.GameClient] = 65535; break;
            case "game client high": fake.Values[Connection + known.GameClient] = 4294901760u; break;
            case "client unreadable": fake.Values.Remove(Image + known.Client); break;
            case "throws": fake.Throws = new InvalidOperationException("the process is gone"); break;
        }
        if (why != "initial" && why != "status unreadable" && why != "throws") (fake.Values[GameClient + known.Status], fake.Values[GameClient + known.Status + 4]) = (0, 12175);
        Assert.Null(known.Read(fake.Game()));
        Assert.True(fake.Reads > 0);
    }

    // what the request object holds before its request finished (its memory's old content, as read live: 16170 with no error), both 0, or a pair no request ends with (status 0 needs a WinHTTP error, 12001 to 12199): no result
    [Theory]
    [InlineData(16170, 0u)]
    [InlineData(0, 0u)]
    [InlineData(200, 12029u)]
    [InlineData(99, 0u)]
    [InlineData(600, 0u)]
    [InlineData(-1, 0u)]
    [InlineData(0, 5u)]
    [InlineData(0, 12000u)]
    [InlineData(0, 12200u)]
    public void AnUnfinishedPairIsNoResult(int status, uint error) => Assert.Null(GameConnect.Known.Read(new Fake(status, error).Game()));

    // a game without a reader (any exe but the known one is started as it is) or whose image base is not known: not one read
    [Fact]
    public void AGameWithoutReaderOrImageIsNeverRead()
    {
        var fake = new Fake(0, 12175);
        Assert.Null(GameConnect.Known.Read(new GameProcess(() => true, () => 0)));
        Assert.Null(GameConnect.Known.Read(fake.Game(image: 0)));
        Assert.Equal(0, fake.Reads);
    }

    /// <summary>
    /// A watch over a game whose memory changes read after read, with an injected clock: each step is what the next read sees (a status and an error), or null: the game has exited and its memory cannot be read any more.
    /// After the last step the game stays as it is. <see cref="Waits"/> are the waits asked for between two reads.
    /// </summary>
    sealed class Run
    {
        readonly Fake fake = new();
        readonly (int Status, uint Error)?[] steps;
        int step;
        bool gone;
        public TimeSpan Now;
        public readonly List<TimeSpan> Waits = [];

        public Run(params (int, uint)?[] steps)
        {
            this.steps = steps;
            Apply();
        }

        void Apply()
        {
            if (steps[Math.Min(step, steps.Length - 1)] is { } s) (fake.Values[GameClient + GameConnect.Known.Status], fake.Values[GameClient + GameConnect.Known.Status + 4]) = (unchecked((uint)s.Status), s.Error);
            else (gone, fake.Throws) = (true, new InvalidOperationException("the process is gone"));
        }

        public Task<ConnectResult?> Watch() => GameConnect.Known.WatchAsync(fake.Game(() => gone), () => Now, wait =>
        {
            Waits.Add(wait);
            Now += wait;
            step++;
            Apply();
            return Task.CompletedTask;
        });
    }

    // the live sequence of a blocked start: the request object just created holds its memory's old content (16170, no error), then the failure; taken once read the same twice
    [Fact]
    public async Task OldContentThenTheFailureIsTheFailure()
    {
        var run = new Run((16170, 0), (0, 12029));
        var read = await run.Watch();
        Assert.Equal("status 0, Windows error 12029 (cannot connect)", read!.Text);
        Assert.Equal(2, run.Waits.Count);
    }

    [Fact]
    public async Task OldContentThenTheExitIsNothing() => Assert.Null(await new Run((16170, 0), null).Watch());

    [Fact]
    public async Task Status200AfterTheOldContentIsTheResult()
    {
        var run = new Run((16170, 0), (200, 0));
        Assert.Equal(new ConnectResult(200, 0), await run.Watch());
        Assert.Equal(2, run.Waits.Count);
    }

    // a finished-looking pair that is there from the first read may be the request object's old content, which never changes: it counts only once another pair was read in between, or when the game has exited
    [Fact]
    public async Task AFinishedPairFromTheFirstReadIsNotTakenUnlessItChangedOrTheGameExited()
    {
        Assert.Null(await new Run((200, 0)).Watch());
        Assert.Equal(new ConnectResult(200, 0), await new Run((200, 0), (16170, 0), (200, 0)).Watch());
        Assert.Equal(new ConnectResult(200, 0), await new Run((200, 0), (200, 0), null).Watch());
    }

    // a failed game may exit right after its failure: its last finished read counts once its memory is gone
    [Fact]
    public async Task OneFinishedReadThenTheExitIsTheResult() => Assert.Equal(new ConnectResult(0, 12029), await new Run((16170, 0), (0, 12029), null).Watch());

    // a finished pair that changes on the next read is not taken: the second one, read twice, is
    [Fact]
    public async Task AResultIsTakenOnlyWhenReadTheSameTwice() => Assert.Equal(new ConnectResult(200, 0), await new Run((0, 12029), (200, 0)).Watch());

    // never finished: every 50 ms for the first 15 s, then every 250 ms, and nothing at 150 s
    [Fact]
    public async Task TheReadIsFastFirstAndStopsAtItsTimeLimit()
    {
        var run = new Run((16170, 0));
        Assert.Null(await run.Watch());
        Assert.Equal(TimeSpan.FromSeconds(150), run.Now);
        Assert.Equal([.. Enumerable.Repeat(TimeSpan.FromMilliseconds(50), 300), .. Enumerable.Repeat(TimeSpan.FromMilliseconds(250), 540)], run.Waits);
    }

    // a game object disposed while it runs (the Steam retry's first process, a start the watch never took): the read ends at once, though the exit code it can still be asked for says running
    [Fact]
    public async Task TheReadEndsWhenTheGameIsDisposed()
    {
        var fake = new Fake();
        var game = fake.Game(() => false);
        var waits = 0;
        Assert.Null(await GameConnect.Known.WatchAsync(game, () => TimeSpan.Zero, _ =>
        {
            if (++waits == 3) game.Dispose();
            return Task.CompletedTask;
        }));
        Assert.Equal(3, waits);
        Assert.Null(game.ExitCode());
        Assert.True(game.Gone);
        Assert.True(game.Disposed.IsCancellationRequested);
    }

    /// <summary>A <c>WinHttpSettings</c> value as <c>netsh winhttp</c> writes it: size, counter, flags (1 direct, 3 through a proxy), then the proxy's name and the bypass list, each with its length.</summary>
    static byte[] Settings(uint flags, string proxy = "", string bypass = "") =>
        [.. BitConverter.GetBytes(24u), .. BitConverter.GetBytes(7u), .. BitConverter.GetBytes(flags), .. BitConverter.GetBytes((uint)proxy.Length), .. System.Text.Encoding.ASCII.GetBytes(proxy),
            .. BitConverter.GetBytes((uint)bypass.Length), .. System.Text.Encoding.ASCII.GetBytes(bypass)];

    [Fact]
    public void TheProxyStateIsItsFlagsOnly()
    {
        Assert.Equal("none", WinHttpSetup.Proxy(Settings(1)));
        Assert.Equal("set", WinHttpSetup.Proxy(Settings(3, "proxy.example.test:8080", "<local>")));
        Assert.Equal("not set", WinHttpSetup.Proxy(null));
        Assert.Equal("unknown", WinHttpSetup.Proxy([1, 2, 3]));
    }

    [Theory]
    [InlineData("none", "none", 2720, null, "proxy 64-bit none, 32-bit none; DefaultSecureProtocols 64-bit 2720, 32-bit not set")]
    [InlineData("not set", "set", null, 2048, "proxy 64-bit not set, 32-bit set; DefaultSecureProtocols 64-bit not set, 32-bit 2048")]
    public void TheWinHttpSetupIsTwoProxyStatesAndTwoNumbers(string proxy64, string proxy32, int? protocols64, int? protocols32, string text) =>
        Assert.Equal(text, WinHttpSetup.Text(proxy64, proxy32, protocols64, protocols32));

    // this PC's own settings through the real reads: words and numbers only, never a proxy's name or bypass list
    [Fact]
    public void ThisPcsWinHttpSetupHoldsNoName() =>
        Assert.Matches(new Regex(@"^proxy 64-bit (none|set|not set|unknown), 32-bit (none|set|not set|unknown); DefaultSecureProtocols 64-bit (-?\d+|not set), 32-bit (-?\d+|not set)$"), WinHttpSetup.Describe());
}
