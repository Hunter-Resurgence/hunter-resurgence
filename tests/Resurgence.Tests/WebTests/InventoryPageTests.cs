using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Ui;
using Resurgence.Ui.Modals;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

public sealed class InventoryPageTests : UiContext
{
    sealed class Items(params InventoryItem[] items) : IInventoryService
    {
        public bool Hunting { get; set; }
        public readonly List<long> Sold = [];
        public Task<IReadOnlyList<InventoryItem>> ItemsAsync() => Task.FromResult<IReadOnlyList<InventoryItem>>([.. items.Where(i => !Sold.Contains(i.Guid))]);
        public Task<Result> SellAsync(long guid, long refund) { Sold.Add(guid); return Task.FromResult(Result.Success); }
    }

    [Fact]
    public void ItemsShowGroupedWithTheirPictureSlotUnitsAndFlagItemZeroToo()
    {
        Services.AddSingleton<IInventoryService>(new Items(new(0, "Made-up Rifle", "Blue", "9004", "Rifles", null, true), new(9, "Made-up Refill", "", "9005", "Refills", 3, false), new(7, "Made-up Loose", "", "", "", null, false)));

        Services.GetRequiredService<HostMode>().Live = true;
        var cut = Render<Inventory>();

        Assert.Equal(["Rifles", "Refills", Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<Strings>>()["Inv.Other"].Value], cut.FindAll(".group h3").Select(h => h.TextContent));
        Assert.Contains("store-item-0", cut.Markup);
        Assert.Contains("store-item-9", cut.Markup);
        Assert.Single(cut.FindAll(".equipped"));
        Assert.Contains("3", cut.Find(".units").TextContent);
    }

    [Fact]
    public void AStackWithNoUnitsLeftIsNotListedAndALoneOneLeavesNoGroup()
    {
        Services.AddSingleton<IInventoryService>(new Items(new(9, "Made-up Refill", "", "9005", "Refills", 3, false), new(10, "Made-up Used-up Refill", "", "9005", "Refills", 0, true), new(11, "Made-up Used-up Pack", "", "9006", "Packs", 0, false)));

        var cut = Render<Inventory>();

        Assert.Equal(["Made-up Refill"], cut.FindAll(".card .name").Select(n => n.TextContent));
        Assert.Single(cut.FindAll(".group"));
        Assert.Empty(cut.FindAll(".equipped"));
    }

    // #1582: the heading is the launcher's own text of the sub-category, as in the store; a sub-category without one shows the server's name
    [Fact]
    public void AGroupIsNamedByTheStoresTextOfItsSubCategoryElseTheServersName()
    {
        Services.AddSingleton<IInventoryService>(new Items(new(1183, "Made-up Jacket", "", "117", "Whiterime Coming", null, false), new(1, "Made-up Rifle", "", "0", "Rifles", null, false), new(2, "Made-up Thing", "", "9004", "Made-up Name", null, false)));

        var cut = Render<Inventory>();

        Assert.Equal(["Long Night", "Made-up Name", "Rifles"], cut.FindAll(".group h3").Select(h => h.TextContent).Order());  // the order follows the store's
    }

    [Fact]
    public void UnlimitedLicensesAreNotListedAndLeaveNoOtherGroupButATimedOneStays()
    {
        Services.AddSingleton<IInventoryService>(new Items(new(77, "Made-up License", "7 days", "", "", null, false, Expires: 0), new(78, "Made-up License", "28 days", "", "", null, false, Expires: 0),
                                                          new(1, "Made-up Rifle", "", "9004", "Rifles", null, false), new(79, "Made-up Timed License", "7 days", "", "", null, false, Expires: 4102444800)));

        var cut = Render<Inventory>();

        Assert.Equal(["Rifles", Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<Strings>>()["Inv.Other"].Value], cut.FindAll(".group h3").Select(h => h.TextContent));
        Assert.Equal(["Made-up Rifle", "Made-up Timed License"], cut.FindAll(".card .name").Select(n => n.TextContent).Order());
    }

    [Fact]
    public void AnOpenHuntIsSaidSoInsteadOfLeavingTheCopiesWithoutASellButtonUnexplained()
    {
        Services.AddSingleton<IInventoryService>(new Items(new InventoryItem(1, "Made-up Rifle", "", "4", "Rifles", null, false, Guid: 11)) { Hunting = true });

        var cut = Render<Inventory>();

        Assert.Single(cut.FindAll("p.hunting"));
        Assert.Empty(cut.FindAll("button.sell"));
    }

    [Fact]
    public void OutsideAHuntThereIsNoHuntNotice()
    {
        Services.AddSingleton<IInventoryService>(new Items(new InventoryItem(1, "Made-up Rifle", "", "4", "Rifles", null, false, Guid: 11, Sell: new("gm", 40))));

        var cut = Render<Inventory>();

        Assert.Empty(cut.FindAll("p.hunting"));
        Assert.Single(cut.FindAll("button.sell"));
    }

    [Fact]
    public void WithoutItemsThePageSaysSo()
    {
        Services.AddSingleton<IInventoryService>(new Items());
        var cut = Render<Inventory>();
        Assert.Empty(cut.FindAll(".card"));
        Assert.Single(cut.FindAll(".none"));
    }

    // #1581: the server's reply as the page draws it: event weapons with their kind's group, the finish telling them from the standard one; an item with no kind, and every item of an older server, under its event
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnEventWeaponStandsWithItsKindAndItsFinishIsShown(bool kinds)
    {
        static string Row(int id, string name, string variant, string sub, string subName, string? kind = null, string? kindName = null) =>
            $$"""{"guid": {{id}}, "id": {{id}}, "name": "{{name}}", "variant": "{{variant}}", "category": "{{sub}}", "categoryName": "{{subName}}", "units": null, "slot": 0, "equipped": false, "expires": null, "sell": null{{(kind is null ? "" : $", \"kindCategory\": \"{kind}\", \"kindCategoryName\": \"{kindName}\"")}}}""";
        var reply = $$"""
            {"items": [{{Row(95, "Made-up Rifle", "Walnut", "0", "Rifles")}},
                       {{Row(1212, "Made-up Rifle", "Fiesta", "116", "Summer Fiesta", kinds ? "0" : null, "Rifles")}},
                       {{Row(967, "Made-up Crossbow", "Wolfsbane", "112", "Halloween", kinds ? "3" : null, "Bows & Crossbows")}},
                       {{Row(203, "Made-up Trinket", "", "112", "Halloween")}}]}
            """;
        Services.AddSingleton<IInventoryService>(new ServerInventoryService(new HttpClient(new Reply(reply)) { BaseAddress = new Uri("http://server.test:8080") },
            new ServerCookie { Value = "secret", Host = "site.test" }, Microsoft.Extensions.Logging.Abstractions.NullLogger<ServerInventoryService>.Instance));

        var cut = Render<Inventory>();

        cut.WaitForAssertion(() => Assert.Equal(
            kinds ? ["Bows & Crossbows: Made-up Crossbow Wolfsbane", "Halloween: Made-up Trinket ", "Rifles: Made-up Rifle Fiesta, Made-up Rifle Walnut"]
                  : ["Halloween: Made-up Crossbow Wolfsbane, Made-up Trinket ", "Rifles: Made-up Rifle Walnut", "Summer Fiesta: Made-up Rifle Fiesta"],
            cut.FindAll(".group").Select(g => g.QuerySelector("h3")!.TextContent + ": " + string.Join(", ", g.QuerySelectorAll(".card").Select(c => $"{c.QuerySelector(".name")!.TextContent} {c.QuerySelector(".variant")!.TextContent}"))).Order()));
    }

    sealed class Reply(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") });
    }

    [Fact]
    public void OnlyACopyTheServerOffersToBuyBackHasASellButtonAndTheConfirmationNamesTheAmountAndTheCurrency()
    {
        var items = new Items(new(1, "Made-up Rifle", "", "4", "Rifles", null, false, Guid: 11, Sell: new("gm", 40)),
                              new(2, "Made-up Scope", "", "4", "Rifles", null, false, Guid: 12),
                              new(3, "Made-up Tent", "", "4", "Rifles", null, true, Guid: 13),
                              new(4, "Made-up Boots", "", "4", "Rifles", null, false, Guid: 14, Sell: new("em", 7)));
        Services.AddSingleton<IInventoryService>(items);
        var modal = Services.GetRequiredService<ModalService>();
        var raised = 0;
        modal.Changed += () => raised++;
        var cut = Render<Inventory>();

        Assert.Equal(2, cut.FindAll("button.sell").Count);
        Assert.Contains("7 em$", cut.FindAll("button.sell")[0].TextContent);  // A to Z: Boots, then Rifle
        Assert.Contains("40 gm$", cut.FindAll("button.sell")[1].TextContent);
        cut.FindAll("button.sell")[0].Click();

        var text = (string)modal.Parameters!["Text"]!;
        Assert.Contains("Made-up Boots", text);
        Assert.Contains("7 em$", text);
        Assert.Empty(items.Sold);  // nothing is sold before the answer
        ((TaskCompletionSource<bool>)modal.Parameters["Answer"]!).SetResult(true);

        cut.WaitForAssertion(() => Assert.Equal([14L], items.Sold));
        cut.WaitForAssertion(() => Assert.Equal(2, raised));  // the confirmation opened, then the balances changed after the answer
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("button.sell")));  // read again: the sold copy is gone
    }

    [Fact]
    public void ANoToTheConfirmationSellsNothing()
    {
        var items = new Items(new InventoryItem(1, "Made-up Rifle", "", "4", "Rifles", null, false, Guid: 11, Sell: new("gm", 40)));
        Services.AddSingleton<IInventoryService>(items);
        var modal = Services.GetRequiredService<ModalService>();
        var cut = Render<Inventory>();

        cut.Find("button.sell").Click();
        ((TaskCompletionSource<bool>)modal.Parameters!["Answer"]!).SetResult(false);

        Assert.Empty(items.Sold);
        Assert.Single(cut.FindAll("button.sell"));
    }
}
