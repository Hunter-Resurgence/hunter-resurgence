using Microsoft.Extensions.Logging;
using Resurgence.Web;

namespace Resurgence.Tests.WebTests;

/// <summary>A circuit whose browser reports a failed render gets its user agent and its page's route pattern in the journal, once (#450, #2399).</summary>
public class ClientAgentsTests
{
    const string CircuitHost = "Microsoft.AspNetCore.Components.Server.Circuits.CircuitHost";

    sealed class Lines : ILogger
    {
        public List<string> Written { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Written.Add($"{logLevel}: {formatter(state, exception)}");
    }

    /// <summary>The framework's CircuitId is a struct that prints as the circuit's id, not a string.</summary>
    readonly record struct FrameworkCircuitId(string Id)
    {
        public override string ToString() => Id;
    }

    /// <summary>The state of the framework's "Unhandled exception in circuit" entry: its template's values.</summary>
    static IReadOnlyList<KeyValuePair<string, object?>> State(string circuit) => [new("CircuitId", new FrameworkCircuitId(circuit)), new("{OriginalFormat}", "Unhandled exception in circuit '{CircuitId}'.")];

    static AggregateException BrowserFailure(string message = "TypeError: Cannot read properties of null (reading 'insertBefore')") => new(new InvalidOperationException(message));

    static (ClientAgents Agents, ILogger Watch, Lines Out) Make(string circuit, string? agent)
    {
        var agents = new ClientAgents { Out = new Lines() };
        agents.Add(circuit, new ClientAgents.Client { Agent = agent });
        return (agents, agents.CreateLogger(CircuitHost), (Lines)agents.Out!);
    }

    static void Entry(ILogger watch, string circuit, Exception? e, int id = 111) => watch.Log(LogLevel.Error, id, State(circuit), e, (_, _) => "");

    [Fact]
    public void AFailedRenderNamesTheBrowserOnceForItsCircuit()
    {
        var agents = new ClientAgents { Out = new Lines() };
        agents.Add("c1", new ClientAgents.Client { Agent = "Mozilla/5.0 (X11) Firefox/120.0", Route = "/profile/{Handle}" });
        var (watch, output) = (agents.CreateLogger(CircuitHost), (Lines)agents.Out!);

        Entry(watch, "c1", BrowserFailure());
        Entry(watch, "c1", BrowserFailure("Error: No element is currently associated with component 1"));  // the follow-up of the same page

        var line = Assert.Single(output.Written);
        Assert.Equal("Warning: The browser of circuit 'c1' reported a failed render on page /profile/{Handle} (TypeError: Cannot read properties of null (reading 'insertBefore')); its user agent: Mozilla/5.0 (X11) Firefox/120.0", line);
    }

    [Fact]
    public void AnotherCircuitIsNamedOnItsOwn()
    {
        var (agents, watch, output) = Make("c1", "A");
        agents.Add("c2", new ClientAgents.Client { Agent = "B" });

        Entry(watch, "c1", BrowserFailure());
        Entry(watch, "c2", BrowserFailure());

        Assert.Equal(2, output.Written.Count);
        Assert.EndsWith("user agent: B", output.Written[1]);
    }

    [Fact]
    public void TheBrowsersMessageIsOneCleanLine()
    {
        var (_, watch, output) = Make("c1", "A");

        Entry(watch, "c1", BrowserFailure("TypeError: bad\r\u001b[31m thing\nsecond line"));

        Assert.Contains("(TypeError: bad[31m thing)", Assert.Single(output.Written));
    }

    [Fact]
    public void ALevelBelowErrorIsIgnored()
    {
        var (_, watch, output) = Make("c1", "A");

        watch.Log(LogLevel.Warning, 111, State("c1"), BrowserFailure(), (_, _) => "");

        Assert.Empty(output.Written);
    }

    [Fact]
    public void ACircuitWithoutAnAgentSaysSo()
    {
        var (_, watch, output) = Make("c1", null);

        Entry(watch, "c1", BrowserFailure());

        Assert.EndsWith("user agent: unknown", Assert.Single(output.Written));
    }

    [Fact]
    public void OnlyABrowsersRenderFailureIsNamed()
    {
        var (agents, watch, output) = Make("c1", "A");

        Entry(watch, "c1", new TaskCanceledException("A task was canceled."));                // a page-load call the closing page cut off
        Entry(watch, "c1", new TimeoutException("Did not receive any data in the allotted time."));
        Entry(watch, "c1", BrowserFailure(), id: 4);                                          // another entry of the same logger
        Entry(watch, "gone", BrowserFailure());                                               // a circuit that is not known (closed)
        agents.Remove("c1");
        Entry(watch, "c1", BrowserFailure());

        Assert.Empty(output.Written);
    }

    [Fact]
    public void TheExceptionOfEveryErrorEntryOfACircuitIsReportedWithoutItsBrowserOrTheEntrysText()
    {
        var (agents, watch, output) = Make("c1", "Mozilla/5.0\n(X11)");
        var reported = new List<Exception>();
        agents.Report = reported.Add;
        var render = BrowserFailure();
        var cancelled = new TaskCanceledException("A task was canceled.");
        var unknown = BrowserFailure();
        var location = new InvalidOperationException("an application's LocationChanged handler failed");

        Entry(watch, "c1", render);
        Entry(watch, "c1", cancelled);                                       // not a render failure: reported all the same
        Entry(watch, "gone", unknown);                                       // a circuit that is not known: reported all the same
        LocationChangeFailed(watch, location);                                           // a failed location change: its own event id, the page's address in the entry's text
        watch.Log(LogLevel.Warning, 111, State("c1"), BrowserFailure(), (_, _) => "");
        watch.Log(LogLevel.Error, 111, State("c1"), null, (_, _) => "an error entry without an exception");

        Assert.Equal([render, cancelled, unknown, location], reported);
        Assert.Single(output.Written);                                       // the journal line of the render failure, once for the circuit: another entry names no browser
    }

    static void LocationChangeFailed(ILogger watch, Exception e) => watch.Log(LogLevel.Error, 219, new KeyValuePair<string, object?>[] { new("Uri", "https://web.test/profile/bob_x") }, e, (_, _) => "Location change to 'https://web.test/profile/bob_x' failed.");

    [Fact]
    public void OnlyTheCircuitHostIsWatched()
    {
        var (agents, _, _) = Make("c1", "A");

        Assert.False(agents.CreateLogger("Microsoft.AspNetCore.Components.Server.Circuits.RemoteRenderer").IsEnabled(LogLevel.Error));
    }

    [Fact]
    public void TheAgentIsCutAndFreeOfControlCharacters()
    {
        Assert.Null(ClientAgents.Clean(null));
        Assert.Null(ClientAgents.Clean("  "));
        Assert.Equal("Agent/1.0", ClientAgents.Clean("Agent/\n1.0\r"));
        Assert.Equal(300, ClientAgents.Clean(new string('a', 1000))!.Length);
    }
}
