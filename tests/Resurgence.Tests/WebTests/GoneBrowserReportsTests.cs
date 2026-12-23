using System.Reflection;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Microsoft.JSInterop.Infrastructure;
using Resurgence.Ui;
using Sentry;
using Sentry.Extensibility;
using Sentry.Protocol.Envelopes;

namespace Resurgence.Tests.WebTests;

/// <summary>A visitor who left is not a report (#2235). The exceptions here are the framework's own, made by its real circuit runtime; the SDK and its options are the real ones,
/// the transport a fake.</summary>
public class GoneBrowserReportsTests
{
    const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    static readonly Type Runtime = typeof(CircuitOptions).Assembly.GetType("Microsoft.AspNetCore.Components.Server.Circuits.RemoteJSRuntime", true)!;

    /// <summary>The JS runtime of a circuit that was thrown away.</summary>
    static JSRuntime Gone()
    {
        var services = new ServiceCollection().AddOptions().AddLogging().BuildServiceProvider();
        var runtime = (JSRuntime)ActivatorUtilities.CreateInstance(services, Runtime);
        Runtime.GetMethod("MarkPermanentlyDisconnected", Hidden)!.Invoke(runtime, null);
        return runtime;
    }

    /// <summary>A script module released after its circuit, as the framework's upload stream releases its own, unawaited.</summary>
    static async Task<Exception> Release()
    {
        var type = typeof(JSRuntime).Assembly.GetType("Microsoft.JSInterop.Implementation.JSObjectReference", true)!;
        var module = (IJSObjectReference)Activator.CreateInstance(type, Hidden, null, [Gone(), 1L], null)!;
        return await Assert.ThrowsAsync<JSDisconnectedException>(() => module.DisposeAsync().AsTask());
    }

    /// <summary>The answer to an async script-to-.NET call that ended after its circuit.</summary>
    static Exception LateAnswer() => Assert.Throws<NullReferenceException>(() => Runtime.GetMethod("EndInvokeDotNet", Hidden)!.Invoke(Gone(), BindingFlags.DoNotWrapExceptions, null,
        [new DotNetInvocationInfo(null, "PageShown", 1, "1"), default(DotNetInvocationResult)], null));

    /// <summary>A file upload over the circuit that got nothing for the time allowed: the browser stopped sending, or the website stopped reading.</summary>
    static async Task<Exception> Stalled()
    {
        var type = Runtime.Assembly.GetType("Microsoft.AspNetCore.Components.Server.Circuits.RemoteJSDataStream", true)!;
        using var stream = (Stream)Activator.CreateInstance(type, Hidden, null, [Gone(), 1L, 10L, 10, TimeSpan.FromMilliseconds(100), CancellationToken.None], null)!;
        type.GetField("_lastDataReceivedTime", Hidden)!.SetValue(stream, DateTimeOffset.MinValue);  // the timer may fire early by the clock the stream reads
        return await Assert.ThrowsAsync<TimeoutException>(() => stream.ReadAsync(new byte[10], Xunit.TestContext.Current.CancellationToken).AsTask());
    }

    sealed class Sent : ITransport
    {
        public List<string> Envelopes { get; } = [];

        public async Task SendEnvelopeAsync(Envelope envelope, CancellationToken cancellationToken = default)
        {
            using var bytes = new MemoryStream();
            await envelope.SerializeAsync(bytes, null, cancellationToken);
            lock (Envelopes) Envelopes.Add(System.Text.Encoding.UTF8.GetString(bytes.ToArray()));
        }
    }

    /// <summary>What goes out for these, with the website's options. A client of its own: <c>SentrySdk</c> is process-wide.</summary>
    static async Task<List<string>> Report(params Exception[] failures)
    {
        var sent = new Sent();
        var options = new Sentry.AspNetCore.SentryAspNetCoreOptions { Transport = sent };
        ErrorReports.Configure(options, "https://public@sentry.invalid/1", null);
        using var client = new SentryClient(options);
        foreach (var failure in failures) client.CaptureException(failure);
        await client.FlushAsync(TimeSpan.FromSeconds(5));
        return sent.Envelopes;
    }

    [Fact]
    public async Task WhatTheFrameworkThrowsForAGoneBrowserIsNotReported()
    {
        // as an unobserved task delivers them: inside an AggregateException
        Assert.Empty(await Report(new AggregateException(await Release()), new AggregateException(LateAnswer())));
    }

    sealed class Broken : ComponentBase
    {
        [Parameter] public Action Fault { get; set; } = () => { };

        protected override void OnAfterRender(bool firstRender) => Fault();
    }

    [Fact]
    public async Task AFaultThatCanBeOursIsStillReported()
    {
        using var page = new BunitContext();
        var invalid = Assert.Throws<InvalidOperationException>(() => page.Render<Broken>(p => p.Add(b => b.Fault, () => Enumerable.Empty<int>().First())));
        var missing = Assert.Throws<NullReferenceException>(() => page.Render<Broken>(p => p.Add(b => b.Fault, () => ((string)null!).Trim())));

        var sent = await Report(new AggregateException(invalid), new AggregateException(missing), await Stalled(), new AggregateException(await Release(), new InvalidOperationException()));

        Assert.Equal(4, sent.Count);
        Assert.Contains("System.InvalidOperationException", sent[0]);
        Assert.Contains("System.NullReferenceException", sent[1]);
        Assert.Contains("System.TimeoutException", sent[2]);
    }

    sealed class Closing(Exception thrown) : IJSRuntime, IJSObjectReference
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => identifier == "import" ? new((T)(object)this) : new(default(T)!);
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) => InvokeAsync<T>(identifier, args);
        public ValueTask DisposeAsync() => ValueTask.FromException(thrown);
    }

    [Fact]
    public async Task APageThatClosedBeforeItsScriptIsReleasedIsNoError()
    {
        await new Closing(new JSDisconnectedException("gone")).ShellAsync(shell => shell.InvokeVoidAsync("copy", "x"));
        await Assert.ThrowsAsync<JSException>(() => new Closing(new JSException("broken")).ShellAsync(shell => shell.InvokeVoidAsync("copy", "x")));
    }
}
