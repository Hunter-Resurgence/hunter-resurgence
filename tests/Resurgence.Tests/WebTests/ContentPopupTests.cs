using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services.Mocks;
using Resurgence.Ui.Shell;

namespace Resurgence.Tests.WebTests;

public sealed class ContentPopupTests : UiContext
{
    IRenderedComponent<ContentPopup> Show(string state)
    {
        Services.AddSingleton<Resurgence.Services.ILauncherBridge>(new MockLauncherBridge(NullLogger<MockLauncherBridge>.Instance, state));
        return Render<ContentPopup>();
    }

    [Fact]
    public void TheDownloadIsShownWithOnlyItsTitleAnnouncedAndCanBeClosed()
    {
        var cut = Show("content:background");
        Assert.Equal("New game content", cut.Find("[role=status]").TextContent);
        Assert.Contains("12\u00a0/\u00a085\u00a0MB", cut.Find(".content-popup").TextContent);
        cut.Find("button.close").Click();
        Assert.Empty(cut.FindAll(".content-popup"));
    }

    [Fact]
    public void AStoppedDownloadSaysThatItWaitsForTheGame() =>
        Assert.Contains("Paused while the game runs.", Show("content:paused").Find(".content-popup").TextContent);
}
