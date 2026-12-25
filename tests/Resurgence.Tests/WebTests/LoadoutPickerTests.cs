using Bunit;
using Resurgence.Services;
using Resurgence.Ui.Components;

namespace Resurgence.Tests.WebTests;

/// <summary>The loadout picker keeps its text on one line (ellipsis in the style); the title carries the whole text.</summary>
public sealed class LoadoutPickerTests : UiContext
{
    const string Long = "Sniper rifle with scope and the long range ammunition";

    [Fact]
    public void TheChosenTextAndEveryOptionCarryTheirFullTextInTheTitle()
    {
        var cut = Render<LoadoutPicker>(p => p
            .Add(x => x.Loadouts, [new Loadout(1, "Short"), new Loadout(2, Long)])
            .Add(x => x.Value, 2));

        Assert.Equal(Long, cut.Find(".field .text").GetAttribute("title"));
        Assert.Equal(["Last used equipment", "Short", Long], cut.FindAll(".pop li button").Select(b => b.GetAttribute("title")));
    }

    /// <summary>The browser focuses the autofocus entry when the list opens, so a long list shows the chosen one (#2366).</summary>
    [Theory]
    [InlineData(0, "Last used equipment")]
    [InlineData(2, "Loadout 2")]
    public void OnlyTheChosenEntryTakesTheFocusWhenTheListOpens(int value, string chosen)
    {
        var cut = Render<LoadoutPicker>(p => p
            .Add(x => x.Loadouts, [new Loadout(1, "Loadout 1"), new Loadout(2, "Loadout 2"), new Loadout(3, "Loadout 3")])
            .Add(x => x.Value, value));

        Assert.Equal(chosen, Assert.Single(cut.FindAll(".pop li button[autofocus]")).GetAttribute("title"));
    }
}
