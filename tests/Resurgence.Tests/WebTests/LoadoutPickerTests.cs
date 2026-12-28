using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Ui.Components;
using Resurgence.Ui.Modals;
using Fake = Resurgence.Tests.WebTests.MultiplayerPagesTests.Fake;

namespace Resurgence.Tests.WebTests;

/// <summary>The loadout picker keeps its text on one line (ellipsis in the style); the title carries the whole text.</summary>
public sealed class LoadoutPickerTests : UiContext
{
    const string Long = "Sniper rifle with scope and the long range ammunition";

    readonly Fake server = new();
    int pick;

    IRenderedComponent<LoadoutPicker> Picker(int value, params Loadout[] saved)
    {
        server.Saved = saved;
        pick = value;
        Services.AddSingleton<IServersService>(server);
        IRenderedComponent<LoadoutPicker>? cut = null;
        cut = Render<LoadoutPicker>(p => p.Add(x => x.Value, value).Add(x => x.ValueChanged, id =>
        {
            pick = id;
            cut?.Render(again => again.Add(x => x.Value, id));
        }));
        return cut;
    }

    static string?[] Titles(IRenderedComponent<LoadoutPicker> cut) => [.. cut.FindAll(".pop li button").Select(b => b.GetAttribute("title"))];

    static Task Focus(IRenderedComponent<LoadoutPicker> cut) => cut.InvokeAsync(cut.Instance.Focused);

    [Fact]
    public void TheChosenTextAndEveryOptionCarryTheirFullTextInTheTitle()
    {
        var cut = Picker(2, new Loadout(1, "Short"), new Loadout(2, Long));

        Assert.Equal(Long, cut.Find(".field .text").GetAttribute("title"));
        Assert.Equal(["Last used equipment", "Short", Long], Titles(cut));
    }

    [Fact]
    public void AnEmptyLoadoutIsNotListed() =>
        Assert.Equal(["Last used equipment", "Filled"], Titles(Picker(0, new Loadout(1, "Empty", Empty: true), new Loadout(2, "Filled"))));

    [Fact]
    public void WithOnlyEmptyLoadoutsThereIsNoList() => Assert.Equal("", Picker(0, new Loadout(1, "Empty", Empty: true)).Markup.Trim());

    [Fact]
    public void OfTwoLoadoutsWithOneNameThePickedOneIsChosen()
    {
        var cut = Picker(0, new Loadout(1, "Deer"), new Loadout(2, "Deer"));

        cut.FindAll(".pop li button")[2].Click();

        Assert.Equal(2, pick);
        Assert.Equal(cut.FindAll(".pop li button")[2].OuterHtml, Assert.Single(cut.FindAll(".pop li button[autofocus]")).OuterHtml);
    }

    [Fact]
    public async Task ALoadoutFilledInTheGameIsListedWhenTheGameHasEnded()
    {
        var cut = Picker(0, new Loadout(1, "Kit", Empty: true));
        var modal = Services.GetRequiredService<ModalService>();
        var game = new TaskCompletionSource<GameExit?>();
        await cut.InvokeAsync(() => modal.GameStarted(game.Task));
        server.Saved = [new(1, "Kit")];

        game.SetResult(null);

        cut.WaitForAssertion(() => Assert.Equal(["Last used equipment", "Kit"], Titles(cut)));
    }

    [Fact]
    public async Task APickEmptiedInTheGameGoesBackToLastUsedEquipment()
    {
        var cut = Picker(1, new Loadout(1, "Kit"), new Loadout(2, "Other"));
        server.Saved = [new(1, "Kit", Empty: true), new(2, "Other")];

        await Focus(cut);

        Assert.Equal(0, pick);
        Assert.Equal(["Last used equipment", "Other"], Titles(cut));
    }

    [Fact]
    public async Task AFailedReadKeepsTheListAndThePick()
    {
        var cut = Picker(1, new Loadout(1, "Kit"));
        server.Saved = null;

        await Focus(cut);

        Assert.Equal(1, pick);
        Assert.Equal(["Last used equipment", "Kit"], Titles(cut));
    }

    [Fact]
    public async Task AnEarlierAnswerCountsWhenTheLaterReadFails()
    {
        var cut = Picker(0, new Loadout(1, "Kit"));
        TaskCompletionSource<IReadOnlyList<Loadout>?> first = new(), second = new();
        server.Reads = new([first, second]);
        var reads = new[] { Focus(cut), Focus(cut) };

        second.SetResult(null);
        first.SetResult([new(1, "Kit"), new(2, "New")]);
        await Task.WhenAll(reads);

        Assert.Equal(["Last used equipment", "Kit", "New"], Titles(cut));
    }

    [Fact]
    public async Task ARefreshWhileTheListIsOpenKeepsEveryEntryItsOwnLoadout()
    {
        var cut = Picker(0, new Loadout(1, "Bow"), new Loadout(2, "Rifle"), new Loadout(3, "Shotgun"));
        server.Saved = [new(2, "Rifle"), new(3, "Shotgun")];

        await Focus(cut);
        cut.Find(".pop li button[title=Shotgun]").Click();

        Assert.Equal(3, pick);
    }

    /// <summary>The browser focuses the autofocus entry when the list opens, so a long list shows the chosen one (#2366).</summary>
    [Theory]
    [InlineData(0, "Last used equipment")]
    [InlineData(2, "Loadout 2")]
    public void OnlyTheChosenEntryTakesTheFocusWhenTheListOpens(int value, string chosen)
    {
        var cut = Picker(value, new Loadout(1, "Loadout 1"), new Loadout(2, "Loadout 2"), new Loadout(3, "Loadout 3"));

        Assert.Equal(chosen, Assert.Single(cut.FindAll(".pop li button[autofocus]")).GetAttribute("title"));
    }
}
