using System.Runtime.CompilerServices;

namespace Microsoft.Web.WebView2.Wpf;

/// <summary>Stands in for WebView2's internal class of the same name, whose frame <c>LauncherLog.FromDisplayChange</c> looks for: fails the way it did in the launchers of #1262.</summary>
static class GraphicsItemD3DImage
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void RecoverAfterDisplayChange() => throw new ArgumentException("Value does not fall within the expected range.");
}

/// <summary>Stands in for WebView2's control base class: <c>LauncherLog.FromReplacedPage</c> looks for the frame of its <c>VerifyBrowserNotCrashed</c>.</summary>
static class WebView2Base
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void VerifyBrowserNotCrashed() => throw new InvalidOperationException("The WebView control is no longer valid because the browser process crashed.");
}
