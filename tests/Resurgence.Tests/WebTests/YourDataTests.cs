using Bunit;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

public sealed class YourDataTests : UiPageContext
{
    [Fact]
    public void ThePageIsSixShortItemsInOrderWithNoLists()
    {
        var cut = Render<YourData>();

        Assert.Equal(T("Data.Title").ToUpperInvariant(), cut.Find("h2.page-title").TextContent);
        string[] items = ["Stored", "Why", "Helpers", "Keep", "Delete", "Who"];
        Assert.Equal(items.Select(i => T($"Data.{i}.Title")), cut.FindAll("h3").Select(h => h.TextContent));
        Assert.Equal(new[] { T("Data.Intro") }.Concat(items.SelectMany(i => i == "Stored" ? new[] { T("Data.Stored.Text"), T("Data.Stored.Hang") } : i == "Keep" ? [T("Data.Keep.Text"), T("Data.Keep.Terms")] : [T($"Data.{i}.Text")])), cut.FindAll("p").Select(p => p.TextContent));
        Assert.Empty(cut.FindAll("ul"));
    }
}
