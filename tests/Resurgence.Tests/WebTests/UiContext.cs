using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Ui;
using Resurgence.Ui.Modals;

namespace Resurgence.Tests.WebTests;

/// <summary>A bUnit context with the services the pages need, backed by the mocks. A test replaces one registration before its first Render.</summary>
public abstract class UiContext : BunitContext
{
    protected UiContext()
    {
        Services.AddUiLocalization(new Branding()).AddZoneCascade();
        Services.AddMockServices();
        Services.AddSingleton(new HostMode());
        Services.AddSingleton<RunningGame>();
        Services.AddSingleton<ModalService>();
        Services.AddSingleton(new AssetImages(new Dictionary<string, string>()));
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    // bUnit's Click, Input and Change start the handler and do not wait for it, and when the renderer is busy (an async handler going on) they only queue it, so the next line may run before it:
    // these run it on the renderer's own thread and return once it has started, so they never meet a render that is on its way (a timer's tick, the end of an async read);
    // an assertion after an async handler waits with WaitForAssertion.
    protected static void Click<T>(IRenderedComponent<T> cut, string selector) where T : Microsoft.AspNetCore.Components.IComponent =>
        cut.InvokeAsync(() => cut.Find(selector).Click()).GetAwaiter().GetResult();

    protected static void Input<T>(IRenderedComponent<T> cut, string selector, string value) where T : Microsoft.AspNetCore.Components.IComponent =>
        cut.InvokeAsync(() => cut.Find(selector).Input(value)).GetAwaiter().GetResult();

    protected static void Change<T>(IRenderedComponent<T> cut, string selector, object value) where T : Microsoft.AspNetCore.Components.IComponent =>
        cut.InvokeAsync(() => cut.Find(selector).Change(value)).GetAwaiter().GetResult();

    /// <summary>How long a test waits for what must come: only one whose state never comes gets that far.</summary>
    protected static readonly TimeSpan Guard = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Does <paramref name="act"/> and waits for the state it brings about by that state's event, however late a loaded PC gets there: <paramref name="reached"/> is asked at every call of the handler given to <paramref name="add"/>.
    /// What a component asked its renderer for at the same event is then drawn or queued, so an assertion in <c>cut.InvokeAsync</c> comes after it. A state that never comes fails the test after <see cref="Guard"/>, with its name;
    /// where <paramref name="act"/> returns a task (else null), its end before the state fails the test at once, with the task's own exception if it has one.
    /// </summary>
    protected static async Task Until(Func<Task?> act, Func<bool> reached, Action<Action> add, Action<Action> remove, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(reached))] string? state = null)
    {
        var stop = Xunit.TestContext.Current.CancellationToken;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Look() { if (reached()) done.TrySetResult(); }
        add(Look);
        try
        {
            var running = act() ?? done.Task;
            await Task.WhenAny(done.Task, running, Task.Delay(Guard, stop));
            if (done.Task.IsCompleted) return;
            stop.ThrowIfCancellationRequested(); // the run was cancelled: that says nothing about the state
            if (running.IsCompleted) await running;
            Assert.Fail(running.IsCompleted ? $"it ended before the state came: {state}" : $"the state never came: {state}");
        }
        finally { remove(Look); }
    }

    /// <summary><see cref="Until"/> for a call that blocks while the state lasts, such as a start: it runs on a thread of its own, because the thread pool's may all be held by the parallel tests and a queued call then begins seconds late.
    /// Returns the call, still running.</summary>
    protected static async Task<Task<T>> RunUntil<T>(Func<T> run, Func<bool> reached, Action<Action> add, Action<Action> remove, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(reached))] string? state = null)
    {
        Task<T> ran = null!;
        await Until(() => ran = Task.Factory.StartNew(run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default), reached, add, remove, state);
        return ran;
    }

    /// <summary>
    /// Does <paramref name="act"/> and waits until the work it handed to the thread pool has run, for a test that then asserts that nothing happened. That work carries this method's execution context, and .NET reports the context's
    /// change when a pool thread is done with it: no pause has to be long enough. The first such work ends the wait, so <paramref name="act"/> may start only the one.
    /// </summary>
    protected static async Task Ran(Action act)
    {
        var stop = Xunit.TestContext.Current.CancellationToken;
        var over = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mine = new AsyncLocal<bool>(change => { if (change is { ThreadContextChanged: true, PreviousValue: true, CurrentValue: false } && Thread.CurrentThread.IsThreadPoolThread) over.TrySetResult(); });
        mine.Value = true;
        try { act(); }
        finally { mine.Value = false; }
        if (await Task.WhenAny(over.Task, Task.Delay(Guard, stop)) == over.Task) return;
        stop.ThrowIfCancellationRequested(); // the run was cancelled: that says nothing about the work
        Assert.Fail("the work never ran");
    }
}
