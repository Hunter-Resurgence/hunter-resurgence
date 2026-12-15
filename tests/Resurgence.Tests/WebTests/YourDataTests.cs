using Bunit;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

public sealed class YourDataTests : UiPageContext
{
    [Fact]
    public void ThePagePutsWhatIsStoredWhatIsNeverStoredAndHowToDeleteInOrder()
    {
        var cut = Render<YourData>();

        Assert.Equal(T("Data.Title").ToUpperInvariant(), cut.Find("h2.page-title").TextContent);
        Assert.Equal(
            new[] { "Data.Stored.Title", "Data.Never.Title", "Data.Delete.Title", "Data.Reports.Title", "Data.Payload.Title", "Data.Contacts.Title", "Data.Who.Title", "Data.Why.Title", "Data.Keep.Title" }.Select(k => T(k)),
            cut.FindAll("h3").Select(h => h.TextContent));
        var lists = cut.FindAll("ul");
        Assert.Equal(12, lists[0].QuerySelectorAll("li").Length);
        Assert.Contains(T("Data.Stored.Pictures"), lists[0].TextContent);
        Assert.Contains(T("Data.Stored.Devices"), lists[0].TextContent);
        Assert.Contains(T("Data.Stored.Errors"), lists[0].TextContent);
        Assert.Contains(T("Data.Stored.Discord"), lists[0].TextContent);
        Assert.Contains(T("Data.Stored.Network"), lists[0].TextContent);
        Assert.Contains(T("Data.Stored.Messages"), lists[0].TextContent);
        Assert.Equal(8, lists[1].QuerySelectorAll("li").Length);
        Assert.Contains(T("Data.Keep.Errors"), lists[1].TextContent);
        Assert.Contains(T("Data.Keep.Holds"), lists[1].TextContent);
        Assert.Contains(T("Data.Keep.Locks"), lists[1].TextContent);
        Assert.Contains(T("Data.Keep.Discord"), lists[1].TextContent);
        Assert.Contains(T("Data.Keep.Bounty"), lists[1].TextContent);
        Assert.Contains(T("Data.Place"), cut.Markup);
        Assert.Contains(T("Data.Payload.Text"), cut.Markup);
        Assert.Contains(T("Data.Payload.Sends"), cut.Markup);
    }
}
