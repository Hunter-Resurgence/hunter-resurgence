using Microsoft.JSInterop;

namespace Resurgence.Ui;

/// <summary>Leaving the app for a page the server serves, with a full page load. <c>NavigationManager.NavigateTo(url, forceLoad: true)</c> in a circuit
/// waits for the browser's answer to its call, and a page that is already leaving closes the circuit first: the call is cancelled and the framework logs
/// it as an unhandled error. This call does the same load and takes that outcome for what it is: the page has gone.</summary>
// Every link to a page the server serves needs this or target="_top" in markup: otherwise Blazor's router takes the click, or the closing circuit logs an error.
public static class PageLeave
{
    public static async Task LeaveAsync(this IJSRuntime js, string url)
    {
        try { await js.InvokeVoidAsync("location.assign", url); }
        catch (Exception e) when (e is JSDisconnectedException or OperationCanceledException) { } // the page closed: it is leaving already
    }
}
