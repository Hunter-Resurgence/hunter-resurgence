using Microsoft.JSInterop;

namespace Resurgence.Ui;

/// <summary>shell.js for one use: imported, run, released. A page that closed meanwhile takes the script with it, which is no fault: without this, the
/// release (or the call) throws <see cref="JSDisconnectedException"/>, and in a task nobody awaits that ends up in error tracking (#2235).</summary>
public static class ShellScript
{
    public static async Task ShellAsync(this IJSRuntime js, Func<IJSObjectReference, ValueTask> use)
    {
        try
        {
            await using var shell = await js.InvokeAsync<IJSObjectReference>("import", "./_content/Resurgence.Ui/shell.js");
            await use(shell);
        }
        catch (JSDisconnectedException) { }
    }
}
