using System.ComponentModel;
using System.Windows;
using Microsoft.Extensions.Logging;

namespace Resurgence.Launcher;

/// <summary>
/// #1256: a window that cleans up before it closes for good. The launcher's page control must end on the UI thread while the window and its message loop still run (its text-input clean-up on the thread's end crashes
/// on Windows 10), so the first close is cancelled, the window is hidden, <paramref name="cleanUp"/> runs (at most <paramref name="timeout"/>: a hung one must not keep the launcher open) and the window closes again. A page control disposed after the window is gone never finishes its clean-up.
/// </summary>
sealed class CleanClose(Window window, Func<Task> cleanUp, TimeSpan timeout, ILogger log)
{
    bool done;

    /// <summary>The clean-up has begun: the window is going, so nothing may rebuild its page or ask the player about it.</summary>
    public bool Cleaning { get; private set; }

    /// <summary>Call from <c>Closing</c> once the close is allowed.</summary>
    public void OnClosing(CancelEventArgs e)
    {
        if (done) return;
        e.Cancel = true;
        if (Cleaning) return;
        Cleaning = true;
        _ = Run();
    }

    async Task Run()
    {
        try
        {
            window.Hide();
            var task = cleanUp();
            if (await Task.WhenAny(task, Task.Delay(timeout)) != task) log.LogWarning("The page did not stop within {Seconds} seconds", timeout.TotalSeconds);
            else await task;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { log.LogWarning(e, "The page did not stop cleanly"); }
        finally
        {
            done = true;
            // not Close() here: a clean-up that is already done (no page) gets here inside the Closing event, where Close throws
            _ = window.Dispatcher.InvokeAsync(window.Close);
        }
    }
}
