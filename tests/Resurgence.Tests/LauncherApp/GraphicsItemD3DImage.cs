using System.Runtime.CompilerServices;

namespace Microsoft.Web.WebView2.Wpf;

/// <summary>Stands in for WebView2's internal class of the same name: the call that fails after a display change.</summary>
static class Direct3DHelper
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void CreateD3D9Device() => throw new ArgumentException("Value does not fall within the expected range.");
}

/// <summary>Stands in for WebView2's internal class of the same name, whose frames <c>LauncherLog.FromDisplayChange</c> looks for: gives the stacks of #1262 and #2311.</summary>
sealed class GraphicsItemD3DImage
{
    int calls; // the lambdas use it, so that they are methods of this class or of its closure class, as the real ones are

    [MethodImpl(MethodImplOptions.NoInlining)]
    void RecoverAfterDisplayChange() => Direct3DHelper.CreateD3D9Device();

    /// <summary>The control's callbacks of a display change: with the rebuild's own frame, without it (the runtime inlined the method), and the retry timer's, which is in a closure class.</summary>
    public (Action WithFrame, Action WithoutFrame, Action Retry) OnDisplaySettingsChanged()
    {
        Action withFrame = () => { calls++; RecoverAfterDisplayChange(); };
        Action withoutFrame = () => { calls++; Direct3DHelper.CreateD3D9Device(); };
        {
            var retries = 0; // in a scope of its own: only the retry's lambda goes to a closure class
            return (withFrame, withoutFrame, () => { retries++; calls++; Direct3DHelper.CreateD3D9Device(); });
        }
    }

    /// <summary>The same error of the same call, outside a display change.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void UpdateSize() => Direct3DHelper.CreateD3D9Device();
}
