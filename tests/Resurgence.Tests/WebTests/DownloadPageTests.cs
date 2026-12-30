using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Ui;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

public sealed class DownloadPageTests : UiContext
{
    string? SetupLink(Dictionary<string, string> links) => SetupLink(links, out _);

    string? SetupLink(Dictionary<string, string> links, out IRenderedComponent<Download> page)
    {
        Services.AddSingleton(new Branding(links));
        page = Render<Download>();
        return page.FindAll("a.get").SingleOrDefault()?.GetAttribute("href");
    }

    [Fact]
    public void WithoutAPinTheButtonIsTheLatestReleasesSetup() =>
        Assert.Equal("https://repo.test/o/r/releases/latest/download/HunterResurgence-win-Setup.exe", SetupLink(new() { ["link_source"] = "https://repo.test/o/r" }));

    [Fact]
    public void WithAPinTheButtonIsThatReleasesSetup() =>
        Assert.Equal("https://repo.test/o/r/releases/download/v1.2.3/HunterResurgence-win-Setup.exe", SetupLink(new() { ["link_source"] = "https://repo.test/o/r", ["setup_release"] = "v1.2.3" }));

    [Fact]
    public void WithAPinASecondLinkIsTheLatestReleasesSetup()
    {
        SetupLink(new() { ["link_source"] = "https://repo.test/o/r", ["setup_release"] = "v1.2.3" }, out var page);
        Assert.Equal("https://repo.test/o/r/releases/latest/download/HunterResurgence-win-Setup.exe", page.Find(".newest a").GetAttribute("href"));
    }

    [Fact]
    public void WithTheSmallInstallersReleaseTheButtonIsTheSmallInstallerAndTheNewestSetupIsTheSecondLink()
    {
        Assert.Equal("https://repo.test/o/r/releases/download/installer-1.0.0/HunterResurgence-Installer.exe", SetupLink(new() { ["link_source"] = "https://repo.test/o/r", ["setup_release"] = "installer-1.0.0" }, out var page));
        Assert.Equal("https://repo.test/o/r/releases/latest/download/HunterResurgence-win-Setup.exe", page.Find(".newest a").GetAttribute("href"));
        Assert.StartsWith("Installer can't download the launcher?", page.Find(".newest").TextContent);
    }

    [Fact]
    public void WithoutAPinThereIsNoSecondLink()
    {
        SetupLink(new() { ["link_source"] = "https://repo.test/o/r" }, out var page);
        Assert.Empty(page.FindAll(".newest"));
    }

    [Fact]
    public void WithoutTheRepositoryThereIsNoButtonPinned() => Assert.Null(SetupLink(new() { ["setup_release"] = "v1.2.3" }));
}
