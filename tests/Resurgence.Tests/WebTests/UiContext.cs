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

    /// <summary>Runs <paramref name="run"/>, which blocks, on a thread of its own: the thread pool's may all be held by the parallel tests, and a queued one then starts seconds late.</summary>
    protected static Task<T> OwnThread<T>(Func<T> run) => Task.Factory.StartNew(run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>
    /// Waits for a state by its event, however late a loaded PC gets there: <paramref name="reached"/> is asked at every call of the handler that <paramref name="subscribe"/> adds. Call it before what brings the state about.
    /// What a component asked its renderer for at the same event is then drawn or queued, so an assertion in <c>cut.InvokeAsync</c> comes after it. A state that never comes fails the test after a minute, with its name.
    /// </summary>
    protected static async Task Until(Func<bool> reached, Action<Action> subscribe, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(reached))] string? state = null)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        subscribe(() => { if (reached()) done.TrySetResult(); });
        try { await done.Task.WaitAsync(TimeSpan.FromMinutes(1), Xunit.TestContext.Current.CancellationToken); }
        catch (TimeoutException) { Assert.Fail($"the state never came: {state}"); }
    }
}
