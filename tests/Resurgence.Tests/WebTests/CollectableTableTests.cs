using Bunit;
using Resurgence.Services;
using Resurgence.Ui.Components;

namespace Resurgence.Tests.WebTests;

public sealed class CollectableTableTests : UiContext
{
    [Fact]
    public void TheTableShowsTheDecimalTotalAndMaxAsHuntScoresAreShownInTheServersOrder()
    {
        var cut = Render<CollectableTable>(p => p.Add(x => x.Rows, [new CollectableStat("Rare Fungus", 3, 12.345, 4.5), new CollectableStat("Old Knife", 1, 2, 883), new CollectableStat("Antler", 1, 88.9, 88.9),
            new CollectableStat("Old Knife", 1, 2, 1780), new CollectableStat("Old Knife", 1, 2, 2828)]));
        var rows = cut.FindAll("tbody tr").Select(r => r.QuerySelectorAll("td").Skip(1).Select(c => c.TextContent).ToArray()).ToArray();
        Assert.Equal([["Rare Fungus", "3", "12.3450", "4.5000"], ["Old Knife", "1", "2.0000", "883.0000"], ["Antler", "1", "88.9000", "88.9000"],
            ["Old Knife", "1", "2.0000", "1780.0000"], ["Old Knife", "1", "2.0000", "2828.0000"]], rows);
    }
}
