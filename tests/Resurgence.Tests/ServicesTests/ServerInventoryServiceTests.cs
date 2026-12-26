using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;

namespace Resurgence.Tests.ServicesTests;

public class ServerInventoryServiceTests
{
    sealed class Fake(Func<HttpRequestMessage, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body, bool Marked)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request.Method, request.RequestUri!.AbsolutePath, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct), request.Headers.Contains("X-Requested-With")));
            var (code, body) = answer(request);
            return new HttpResponseMessage(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    static ServerInventoryService Make(Fake fake) =>
        new(new HttpClient(fake) { BaseAddress = new Uri("http://server.test:8080") }, new ServerCookie { Value = "secret", Host = "site.test" }, NullLogger<ServerInventoryService>.Instance);

    [Fact]
    public async Task TheCopyAndItsOfferComeFromTheServersRow()
    {
        var fake = new Fake(_ => (HttpStatusCode.OK, """
            {"items": [{"guid": 11, "id": 1, "name": "Test Rifle", "variant": "", "category": "0", "categoryName": "Rifles", "units": null, "slot": 0, "equipped": false, "expires": null, "sell": {"currency": "gm", "refund": 800}},
                       {"guid": 12, "id": 2, "name": "Test Scope", "variant": "", "category": "5", "categoryName": "Sights", "units": null, "slot": 3, "equipped": true, "expires": null, "sell": null}]}
            """));

        var items = await Make(fake).ItemsAsync();

        Assert.Equal([(11L, new SellOffer("gm", 800)), (12L, (SellOffer?)null)], items.Select(i => (i.Guid, i.Sell)));
    }

    // #1581: an event item of a known kind is listed under its kind's sub-category; a row without the members (any other item, an older server) keeps the store's
    [Fact]
    public async Task AnItemWithAKindIsListedUnderItsKindElseUnderTheStoresSubCategory()
    {
        var fake = new Fake(_ => (HttpStatusCode.OK, """
            {"items": [{"guid": 11, "id": 1212, "name": "Test Rifle", "variant": "Fiesta", "category": "116", "categoryName": "Summer Fiesta", "units": null, "slot": 0, "equipped": false, "expires": null, "sell": null, "kindCategory": "0", "kindCategoryName": "Rifles"},
                       {"guid": 12, "id": 203, "name": "Test Trinket", "variant": "", "category": "112", "categoryName": "Halloween", "units": null, "slot": 0, "equipped": false, "expires": null, "sell": null}]}
            """));

        var items = await Make(fake).ItemsAsync();

        Assert.Equal([("0", "Rifles"), ("112", "Halloween")], items.Select(i => (i.Category, i.CategoryName)));
    }

    [Fact]
    public async Task TheServerSayingAHuntIsOpenIsKeptUntilTheNextRead()
    {
        var hunting = true;
        var service = Make(new Fake(_ => (HttpStatusCode.OK, $$"""{"hunting": {{(hunting ? "true" : "false")}}, "items": []}""")));

        await service.ItemsAsync();
        Assert.True(service.Hunting);

        hunting = false;
        await service.ItemsAsync();
        Assert.False(service.Hunting);
    }

    [Fact]
    public async Task ASaleIsAFormWithTheGuidFromOurOwnPage()
    {
        var fake = new Fake(_ => (HttpStatusCode.OK, """{"status": "sold", "currency": "gm", "refund": 800, "balance": 15800}"""));

        var result = await Make(fake).SellAsync(11, 800);

        Assert.True(result.Ok);
        Assert.Equal((HttpMethod.Post, "/account/sell", "guid=11&refund=800", true), Assert.Single(fake.Seen));
    }

    [Fact]
    public async Task ASaleRefusedForAChangedAmountSaysSo() =>
        Assert.Equal(Result.Fail("Inv.PriceChanged"), await Make(new Fake(_ => (HttpStatusCode.Conflict, """{"status": "price_changed"}"""))).SellAsync(12, 40));

    [Fact]
    public async Task ARefusedSaleIsAFailureTheDialogCanShow()
    {
        var result = await Make(new Fake(_ => (HttpStatusCode.Conflict, """{"status": "equipped"}"""))).SellAsync(12, 0);

        Assert.Equal(Result.Fail("Inv.SellFailed"), result);
    }

    [Fact]
    public async Task TheItemsAreAskedInTheReadersLanguage()
    {
        var asked = new List<string>();
        var fake = new Fake(r => { asked.Add(r.RequestUri!.PathAndQuery); return (HttpStatusCode.OK, """{"items": []}"""); });
        var before = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("pt-BR");
            await Make(fake).ItemsAsync();
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
            await Make(fake).ItemsAsync();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = before;
        }
        Assert.Equal(["/account/inventory?lang=pt-BR", "/account/inventory"], asked);
    }
}
