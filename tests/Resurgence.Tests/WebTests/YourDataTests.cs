using Bunit;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

public sealed class YourDataTests : UiPageContext
{
    [Fact]
    public void ThePageShowsEveryParagraphOfItsSectionsInOrderAndADate()
    {
        var cut = Render<YourData>();

        Assert.Equal(T("Data.Title").ToUpperInvariant(), cut.Find("h2.page-title").TextContent);
        string[] items = ["Stored", "Why", "Helpers", "Keep", "Delete", "Who"];
        Assert.Equal(items.Select(i => T($"Data.{i}.Title")), cut.FindAll("h3").Select(h => h.TextContent));
        string[] paragraphs =
        [
            "Data.Intro", "Data.Stored.Text", "Data.Stored.Others", "Data.Stored.Report", "Data.Stored.FairPlay", "Data.Stored.Archive", "Data.Stored.Cookies",
            "Data.Why.Text", "Data.Helpers.Text", "Data.Keep.Text", "Data.Delete.Text", "Data.Delete.Records", "Data.Who.Text",
        ];
        Assert.Equal(paragraphs.Select(k => T(k)), cut.FindAll("p:not(.note)").Select(p => p.TextContent));
        Assert.Matches(@"20\d\d", cut.Find("p.note").TextContent);
        Assert.Empty(cut.FindAll("ul"));
    }
}
