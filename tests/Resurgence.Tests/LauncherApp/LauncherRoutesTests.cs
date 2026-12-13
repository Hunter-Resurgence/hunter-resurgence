using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Launcher;
using Resurgence.Tests.WebTests;
using Resurgence.Ui;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The launcher's list of pictures can arrive late (#1118): every screen draws the slots that were boxes without a page change, whatever its layout.</summary>
public sealed class LauncherRoutesTests : UiContext
{
    // #1749: the page is built again during the hunt; the game's end is then seen by the service of the old page, and the page on screen shows the exit dialog
    [Theory]
    [InlineData(false, typeof(Resurgence.Ui.Modals.GameStartedModal))]
    [InlineData(true, typeof(Resurgence.Ui.Modals.GameExitDialog))]
    public void ADialogOfAGameThatEndsAfterThePageWasBuiltAgainShowsOnTheNewPage(bool crash, Type dialog)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var mode = Services.GetRequiredService<HostMode>();
        (mode.Launcher, mode.Mock) = (true, "start:hold");
        var game = Services.GetRequiredService<Resurgence.Ui.Modals.RunningGame>();
        var oldPage = new Resurgence.Ui.Modals.ModalService(game);
        var exits = new TaskCompletionSource<Resurgence.Services.GameExit?>();
        oldPage.GameStarted(exits.Task);

        Render<Routes>(); // the page built again
        var modals = Services.GetRequiredService<Resurgence.Ui.Modals.ModalService>();

        exits.SetResult(crash ? new Resurgence.Services.GameExit(16002, 45, "steam", false, null, Direct: "kit") : new Resurgence.Services.GameExit(0, 1800, "steam", false, null));
        SpinWait.SpinUntil(() => modals.Type == dialog && game.PendingExit is not null, TimeSpan.FromSeconds(10)); // Show comes before the exit is recorded
        Assert.Equal(dialog, modals.Type);
        Assert.True(modals.ClaimReportSend()); // the problem report by itself goes once
        Assert.False(modals.ClaimReportSend());
    }

    [Theory]
    [InlineData("/splash", "logo-splash")]   // SignupLayout: the splash and the signup flow
    [InlineData("/feed", "logo-bar")]        // ShellLayout: the pages
    public void APictureListThatArrivesLateIsDrawnOnEveryScreen(string path, string slot)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var mode = Services.GetRequiredService<HostMode>();
        (mode.Launcher, mode.Mock) = (true, "start:hold"); // the splash stays
        var images = Services.GetRequiredService<AssetImages>();
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(path);
        var cut = Render<Routes>();
        Assert.NotEmpty(cut.FindAll($"[aria-label={slot}]"));
        Assert.Empty(cut.FindAll($"img[alt={slot}]"));

        images.Replace(new Dictionary<string, string> { [slot + ".png"] = "1f", ["page-bg.png"] = "2" });

        cut.WaitForAssertion(() => Assert.Equal("/images/" + slot + ".png?v=1f", cut.Find($"img[alt={slot}]").GetAttribute("src")));
        if (path == "/feed") Assert.Contains("/images/page-bg.png?v=2", cut.Find("div.shell").GetAttribute("style")); // the shell's own page picture
    }
}
