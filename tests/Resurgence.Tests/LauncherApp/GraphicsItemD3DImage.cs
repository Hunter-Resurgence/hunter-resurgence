using System.Runtime.CompilerServices;

namespace Microsoft.Web.WebView2.Wpf;

/// <summary>Stands in for WebView2's internal class of the same name, whose frame <c>LauncherLog.FromDisplayChange</c> looks for: fails the way it did in the launchers of #1262.</summary>
static class GraphicsItemD3DImage
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void RecoverAfterDisplayChange() => throw new ArgumentException("Value does not fall within the expected range.");
}
