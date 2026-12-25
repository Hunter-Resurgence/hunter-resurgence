using Microsoft.Web.WebView2.Core;
using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

public class WebViewRecoveryTests
{
    // #1482: a page built again opens where the old one was (the app's origin is https://0.0.0.1/ in the WPF BlazorWebView of .NET 10; with 0.0.0.0 every rebuild went back to the splash)
    [Theory]
    [InlineData("https://0.0.0.1/store?tab=ammo", "/store?tab=ammo")]
    [InlineData("https://0.0.0.1/", "/")]
    [InlineData("https://example.org/store", null)]
    [InlineData("http://0.0.0.1/store", null)]
    [InlineData("https://0.0.0.1:8443/store", null)]
    [InlineData(null, null)]
    public void APageBuiltAgainKeepsTheRouteOfTheApp(string? source, string? route) =>
        Assert.Equal(route, Resurgence.Launcher.MainWindow.Route(source is null ? null : new Uri(source)));

    // #1831: a page whose browser has not started is never laid out in a minimized window (WebView2 makes its Direct3D device then, which fails without a drawing area and closed a launcher started minimized); a started one only hides (#1171)
    [Theory]
    [InlineData(System.Windows.WindowState.Minimized, false, System.Windows.Visibility.Collapsed)]
    [InlineData(System.Windows.WindowState.Minimized, true, System.Windows.Visibility.Hidden)]
    [InlineData(System.Windows.WindowState.Normal, false, System.Windows.Visibility.Visible)]
    [InlineData(System.Windows.WindowState.Maximized, true, System.Windows.Visibility.Visible)]
    public void APageStartsOnlyInAWindowThatIsShown(System.Windows.WindowState window, bool started, System.Windows.Visibility expected) =>
        Assert.Equal(expected, MainWindow.PageVisibility(window, started));

    // #2172: a failed graphics process needs a new page control (a reload leaves a control black whose drawing went with the driver)
    [Theory]
    [InlineData(CoreWebView2ProcessFailedKind.RenderProcessExited, MainWindow.Recovery.Reload)]
    [InlineData(CoreWebView2ProcessFailedKind.RenderProcessUnresponsive, MainWindow.Recovery.Reload)]
    [InlineData(CoreWebView2ProcessFailedKind.GpuProcessExited, MainWindow.Recovery.Redraw)]
    [InlineData(CoreWebView2ProcessFailedKind.BrowserProcessExited, MainWindow.Recovery.Recreate)]
    [InlineData(CoreWebView2ProcessFailedKind.UtilityProcessExited, MainWindow.Recovery.None)]
    public void AFailedProcessAsksForTheMatchingRecovery(CoreWebView2ProcessFailedKind kind, MainWindow.Recovery expected) =>
        Assert.Equal(expected, MainWindow.Recover(kind));
}
