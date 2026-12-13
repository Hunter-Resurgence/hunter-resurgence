using System.Collections.Concurrent;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.Extensions.Logging.Abstractions;

namespace Resurgence.Web;

/// <summary>Which browser is behind a circuit whose render failed (#450). The browser tells the server when a render batch does not fit its page
/// (<c>Cannot read properties of null (reading 'insertBefore')</c>); the framework logs that as an unhandled error of the circuit and says nothing of the browser.
/// This remembers each circuit's user agent and, on such an error, logs it once per circuit. No address, no account. With error tracking on, it also reports the exception of every error entry of a circuit
/// (<see cref="Report"/>: an unhandled exception, a failed location change, ...), without the user agent.</summary>
public sealed class ClientAgents : ILoggerProvider
{
    /// <summary>What the page request said about the browser; the circuit's own scope holds one, <c>Routes</c> fills it.</summary>
    public sealed class Client
    {
        public string? Agent { get; set; }
        internal bool Reported;
    }

    const string CircuitHost = "Microsoft.AspNetCore.Components.Server.Circuits.CircuitHost";
    const int UnhandledExceptionInCircuit = 111;
    const int MaxAgent = 300;

    readonly ConcurrentDictionary<string, Client> clients = new();

    /// <summary>Where the line goes: the host's logger, set once the host is built.</summary>
    public ILogger? Out { get; set; }

    /// <summary>Error tracking for the exception of every error entry of a circuit's host (the framework logs them under different event ids: 111 for an unhandled exception, another for a failed location change);
    /// set by Program.cs when it is on. Only the exception goes: the framework's own log entry, which names the page's address, is no event (no log entry is, <c>ErrorReports.Configure</c>).</summary>
    public Action<Exception>? Report { get; set; }

    /// <summary>Text the browser sent, cut and free of control characters: it goes into one journal line.</summary>
    public static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : new string(text.Take(MaxAgent).Where(c => !char.IsControl(c)).ToArray());

    public void Add(string circuit, Client client) => clients[circuit] = client;

    public void Remove(string circuit) => clients.TryRemove(circuit, out _);

    public ILogger CreateLogger(string category) => category == CircuitHost ? new Watch(this) : NullLogger.Instance;

    public void Dispose() { }

    sealed class Watch(ClientAgents owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Error;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel) || exception is null) return;
            owner.Report?.Invoke(exception);
            if (eventId.Id != UnhandledExceptionInCircuit) return;
            // the browser's report reaches the circuit as an AggregateException of an InvalidOperationException carrying its message; a cancelled call, a timeout or a closed script runtime is another type
            if (exception is not AggregateException { InnerException: InvalidOperationException reason }) return;
            if (state is not IEnumerable<KeyValuePair<string, object?>> values || values.FirstOrDefault(v => v.Key == "CircuitId").Value?.ToString() is not { } circuit) return; // the framework's CircuitId prints as the id the circuit is known by
            if (!owner.clients.TryGetValue(circuit, out var client) || client.Reported) return;
            client.Reported = true;
            owner.Out?.LogWarning("The browser of circuit '{CircuitId}' reported a failed render ({Reason}); its user agent: {Agent}", circuit, Clean(reason.Message.Split('\n')[0]), client.Agent ?? "unknown");
        }
    }
}

/// <summary>Tells <see cref="ClientAgents"/> which circuit a browser's <see cref="ClientAgents.Client"/> belongs to while it lives.</summary>
public sealed class ClientAgentHandler(ClientAgents agents, ClientAgents.Client client) : CircuitHandler
{
    public override Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        agents.Add(circuit.Id, client);
        return Task.CompletedTask;
    }

    public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        agents.Remove(circuit.Id);
        return Task.CompletedTask;
    }
}
