using Bunit;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

public sealed class YourDataTests : UiPageContext
{
    [Fact]
    public void ThePageHasItsSectionsInOrderAndTheDateOfTheLastChange()
    {
        var cut = Render<YourData>();

        Assert.Equal(T("Data.Title").ToUpperInvariant(), cut.Find("h2.page-title").TextContent);
        string[] items = ["Stored", "Why", "Helpers", "Keep", "Delete", "Who"];
        Assert.Equal(items.Select(i => T($"Data.{i}.Title")), cut.FindAll("h3").Select(h => h.TextContent));
        Assert.Contains("December 25, 2026", cut.Find("p.note").TextContent);
        Assert.Empty(cut.FindAll("ul"));
    }
}
