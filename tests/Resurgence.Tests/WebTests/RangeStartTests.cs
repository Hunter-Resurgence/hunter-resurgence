using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
using Resurgence.Ui.Modals;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

/// <summary>The shooting range's start on the Hunt now page (docs/launcher.md#shooting-range).</summary>
public sealed class RangeStartTests : UiContext
{
    ServiceSpy<IServersService> Servers(bool offered)
    {
        var mock = new MockServersService(Microsoft.Extensions.Logging.Abstractions.NullLogger<MockServersService>.Instance, new ServicesTests.BareBridge(), offered ? "range" : null);
        Services.AddSingleton(ServiceSpy<IServersService>.Wrap(mock, out var spy));
        return spy;
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]  // the server offers none
    [InlineData(false, true, false)]  // the website cannot start a game
    public void TheShootingRangeIsOnlyOfferedInTheLauncherWhileTheServerOffersIt(bool launcher, bool offered, bool shown)
    {
        Servers(offered);
        Services.GetRequiredService<HostMode>().Launcher = launcher;

        var cut = Render<Dashboard>();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".quick-join")));  // the games list comes after the range's answer
        Assert.Equal(shown, cut.FindAll("#start-range").Count == 1);
    }

    [Fact]
    public async Task ARangeGameThatEndsOpensNoDoneHuntingWindow()
    {
        var servers = Servers(offered: true);
        servers.Replace[nameof(IServersService.StartRangeAsync)] = _ => Task.FromResult(Result.Success);
        var bridge = ServiceSpy<ILauncherBridge>.Wrap(new MockLauncherBridge(NullLogger<MockLauncherBridge>.Instance), out var launcher);
        var exit = new TaskCompletionSource<GameExit?>();
        launcher.Replace[nameof(ILauncherBridge.WhenGameExitsAsync)] = _ => exit.Task;
        Services.AddSingleton(bridge);
        Services.GetRequiredService<HostMode>().Launcher = true;
        var game = Services.GetRequiredService<RunningGame>();
        var modal = Services.GetRequiredService<ModalService>();
        var cut = Render<Dashboard>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#start-range")));

        Click(cut, "#start-range");
        cut.WaitForAssertion(() => Assert.True(game.Running));
        // the watch says that the game is gone, then decides on a dialog, both under one lock
        await Until(() => { exit.SetResult(new GameExit(0, 1800, "steam", false, null)); return null; }, () => !game.Running, h => modal.Changed += h, h => modal.Changed -= h);
        modal.HearExit(); // takes that lock: the watch has decided when it returns

        Assert.Null(modal.Type);
    }

    [Fact]
    public void ARefusedRangeStartSaysWhy()
    {
        var spy = Servers(offered: true);
        spy.Replace[nameof(IServersService.StartRangeAsync)] = _ => Task.FromResult(Result.Fail("Launch.HuntRunning"));
        Services.GetRequiredService<HostMode>().Launcher = true;
        var modal = Services.GetRequiredService<ModalService>();
        var cut = Render<Dashboard>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#start-range")));

        Click(cut, "#start-range");

        cut.WaitForAssertion(() => Assert.Equal((typeof(StartFailedDialog), "Launch.HuntRunning"), (modal.Type, modal.Parameters?["Error"] as string)));
    }
}
