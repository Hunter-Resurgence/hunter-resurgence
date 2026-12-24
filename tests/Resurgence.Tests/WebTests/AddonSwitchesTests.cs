using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Ui;
using Resurgence.Ui.Components;
using Resurgence.Ui.Modals;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

/// <summary>The add-on switches (#2285): in the launcher's "Seasonal events" dialog and on the website's settings page.</summary>
public sealed class AddonSwitchesTests : UiPageContext
{
    sealed class Fake(params Addon[]? offered) : IAddonsService
    {
        readonly Addon[]? addons = offered;
        public bool Saves = true;
        public TaskCompletionSource? Hold;
        public TaskCompletionSource? Answer;  // set: the list waits for it
        public List<(string Id, bool On)> Set { get; } = [];

        public async Task<IReadOnlyList<Addon>?> GetAsync()
        {
            if (Answer is not null) await Answer.Task;
            return addons is null ? null : [.. addons];
        }

        public async Task<bool> SetAsync(string id, bool on)
        {
            Set.Add((id, on));
            if (Hold is not null) await Hold.Task;
            if (Saves) addons![Array.FindIndex(addons, a => a.Id == id)] = new(id, on);
            return Saves;
        }
    }

    Fake Offer(params Addon[]? offered)
    {
        var fake = new Fake(offered);
        Services.AddSingleton<IAddonsService>(fake);
        return fake;
    }

    static bool On(IRenderedComponent<AddonSwitches> cut, string id) => cut.Find("#addon-" + id).HasAttribute("checked");

    [Fact]
    public void EachOfferedAddonHasASwitchNamedForAScreenReaderInAGroup()
    {
        Offer(new("wolverine", true), new("mandarin_duck", false));
        var cut = Render<AddonSwitches>();
        Assert.Equal(T("Addons.Title"), cut.Find("fieldset > legend").TextContent.Trim());
        // the label around the box is its accessible name, the sentence its description
        Assert.Equal([T("Addon.wolverine.Name"), T("Addon.mandarin_duck.Name")], cut.FindAll("label:has(input[type=checkbox])").Select(l => l.TextContent.Trim()));
        Assert.Equal([T("Addon.wolverine.Text"), T("Addon.mandarin_duck.Text")], cut.FindAll("input[type=checkbox]").Select(i => cut.Find("#" + i.GetAttribute("aria-describedby")).TextContent.Trim()));
        Assert.Equal((true, false), (On(cut, "wolverine"), On(cut, "mandarin_duck")));
        Assert.Equal($"{T("Addons.NextStart")} {T("Addons.Host")}", cut.Find("p.rules").TextContent.Trim());
    }

    [Fact]
    public void OnlyOfferedAddonsThisVersionKnowsAreShown()
    {
        Offer(new("mandarin_duck", true), new("yeti", true));
        var cut = Render<AddonSwitches>();
        Assert.Equal("addon-mandarin_duck", Assert.Single(cut.FindAll("input")).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoAddonsNoGroup(bool none)
    {
        Offer(none ? null : []);
        Assert.Empty(Render<AddonSwitches>().Markup.Trim());
    }

    [Fact]
    public void ASwitchIsStoredAndShownAgainAfterAReload()
    {
        var fake = Offer(new("wolverine", true), new("mandarin_duck", true));
        var cut = Render<AddonSwitches>();
        Change(cut, "#addon-wolverine", false);
        Assert.Equal([("wolverine", false)], fake.Set);
        var again = Render<AddonSwitches>();
        Assert.Equal((false, true), (On(again, "wolverine"), On(again, "mandarin_duck")));
    }

    [Fact]
    public void AFailedSavePutsTheSwitchBackAndSaysSo()
    {
        var fake = Offer(new Addon("wolverine", true));
        fake.Saves = false;
        var cut = Render<AddonSwitches>();
        Change(cut, "#addon-wolverine", false);
        cut.WaitForAssertion(() => Assert.Equal(T("Events.Failed"), cut.Find("[role=alert]").TextContent));
        Assert.True(On(cut, "wolverine"));
    }

    [Fact]
    public void NoSwitchCanBeUsedWhileASaveIsRunning()
    {
        var fake = Offer(new("wolverine", true), new("mandarin_duck", true));
        fake.Hold = new();
        var cut = Render<AddonSwitches>();
        Change(cut, "#addon-wolverine", false);
        cut.WaitForAssertion(() => Assert.All(cut.FindAll("input"), i => Assert.True(i.HasAttribute("disabled"))));
        fake.Hold.SetResult();
        cut.WaitForAssertion(() => Assert.All(cut.FindAll("input"), i => Assert.False(i.HasAttribute("disabled"))));
    }

    [Fact]
    public void TheLaunchersDialogHasTheGroup() => Assert.Equal(2, Render<SeasonalEventsModal>().FindAll(".addons input").Count);

    [Fact]
    public void TheWebsiteHasThemOnTheSettingsPage()
    {
        var page = Render<Settings>(p => p.Add(s => s.Tab, "addons"));
        Assert.Equal(T("Addons.Title"), page.Find("nav.menu li.on a").TextContent.Trim());
        Assert.Equal(2, page.FindAll(".addons input").Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSettingsPageHasNoTabWithoutAddonsOrInTheLauncher(bool launcher)
    {
        if (!launcher) Offer(null);
        Services.GetRequiredService<HostMode>().Launcher = launcher;
        var page = Render<Settings>(p => p.Add(s => s.Tab, "addons"));
        Assert.DoesNotContain(page.FindAll("nav.menu li a"), a => a.GetAttribute("href") == "/settings/addons");
        Assert.Empty(page.FindAll(".addons"));
        Assert.NotEmpty(page.FindAll(".avatars"));  // the avatar tab instead, loaded
    }

    [Theory]
    [InlineData(null)]
    [InlineData("addons")]
    public void NoTabWaitsForTheAddonsAnswer(string? tab)
    {
        var fake = Offer(new Addon("wolverine", true));
        fake.Answer = new();
        var page = Render<Settings>(p => p.Add(s => s.Tab, tab));
        Assert.NotEmpty(page.FindAll("nav.menu li a[href='/settings/name']"));
        Assert.Empty(page.FindAll("nav.menu li a[href='/settings/addons']"));
        Assert.Equal(tab is null, page.FindAll(".avatars").Count > 0);  // only the add-ons panel waits
        fake.Answer.SetResult();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("nav.menu li a[href='/settings/addons']")));
    }
}
