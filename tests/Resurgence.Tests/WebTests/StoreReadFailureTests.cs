using System.Net;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

/// <summary>A store that could not be read says so and can be read again at once; a store that is really empty still says "No items in this category" (#1106).</summary>
public sealed class StoreReadFailureTests : UiContext
{
    // fictional values only
    const string Catalogue = """
        {"categories": [{"key": "0", "name": "Weapons", "children": [{"key": "0", "name": "Rifles"}]}],
         "items": [{"id": 1, "name": "Test Rifle", "variant": "Blue", "description": "", "category": "0", "ems": 50, "was": null, "gms": 0, "buyable": true}],
         "bundles": []}
        """;

    const string Empty = """{"categories": [], "items": [], "bundles": []}""";

    /// <summary>What the server does now; <see cref="Hang"/> never answers (the client's time-out ends it).</summary>
    sealed class Server(Func<HttpResponseMessage?> answer) : HttpMessageHandler
    {
        public Func<HttpResponseMessage?> Answer { get; set; } = answer;
        /// <summary>When set, the answer comes when this task ends (null: hang).</summary>
        public Func<Task<HttpResponseMessage?>>? AnswerAsync { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if ((AnswerAsync is { } later ? await later() : Answer()) is { } reply) return reply;
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }
    }

    static HttpResponseMessage Reply(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    string Text(string key) => Services.GetRequiredService<IStringLocalizer<Resurgence.Ui.Strings>>()[key].Value;

    IRenderedComponent<Store> Open(Server server)
    {
        // a client that gives up after 50 ms stands in for the launcher's time-out
        Services.AddSingleton<IStoreService>(new ServerStoreService(new HttpClient(server) { BaseAddress = new Uri("http://server.test"), Timeout = TimeSpan.FromMilliseconds(50) },
            new ServerCookie { Value = "secret" }, new ServerCache<ServerStore>(), new NoItems(), NullLogger<ServerStoreService>.Instance));
        return Render<Store>();
    }

    // on a phone the category list is folded away, so its button must be there for every key (#1794)
    [Theory]
    [InlineData("")]        // an item without a sub-category
    [InlineData("bundles")] // a catalogue without bundles has no such category
    [InlineData("nope")]    // an old or mistyped address
    public void AKeyThatIsNoCategoryStillHasTheCategoriesButton(string key)
    {
        Services.AddSingleton<IStoreService>(new ServerStoreService(new HttpClient(new Server(() => Reply(HttpStatusCode.OK, Catalogue))) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie { Value = "secret" }, new ServerCache<ServerStore>(), new NoItems(), NullLogger<ServerStoreService>.Instance));
        var cut = Render<Resurgence.Ui.Components.StoreFrame>(p => p.Add(x => x.Active, key));

        cut.WaitForAssertion(() => Assert.Equal(Text("Menu.Store"), cut.Find("nav.menu summary").TextContent.Trim()));
        Assert.Contains(cut.FindAll("#store-categories a.top"), a => a.TextContent.Trim() == "Weapons");
    }

    [Fact]
    public void ASlowServerShowsTheErrorAndTryAgainLoadsTheItemsWithoutARestart()
    {
        var server = new Server(() => null);
        var cut = Open(server);

        cut.WaitForAssertion(() => Assert.Equal(Text("Store.LoadFailed"), cut.Find(".failed").TextContent));
        Assert.Empty(cut.FindAll("p.none"));  // not "No items in this category"
        Assert.Equal(["All Items"], cut.FindAll("nav.menu a.top").Select(a => a.TextContent.Trim()));

        server.Answer = () => Reply(HttpStatusCode.OK, Catalogue);  // the server is fast again, within the pause after the failure
        cut.Find(".main > button").Click();

        cut.WaitForAssertion(() => Assert.Equal(["Test Rifle"], cut.FindAll(".card a.name").Select(a => a.TextContent.Trim())));
        Assert.Empty(cut.FindAll(".failed"));
        Assert.Contains(cut.FindAll("nav.menu a.top"), a => a.TextContent.Trim() == "Weapons");  // the menu is read again too
    }

    /// <summary>The mock's store that can go down.</summary>
    sealed class Flaky(IStoreService inner) : IStoreService
    {
        public bool Down { get; set; }
        public Task<StoreProblem> ProblemAsync(bool again = false) => Task.FromResult(Down ? StoreProblem.Unreadable : StoreProblem.None);
        public Task<IReadOnlyList<StoreCategory>> CategoriesAsync() => inner.CategoriesAsync();
        public Task<Page<StoreItem>> ItemsAsync(string view, string search, int page) => Down ? Task.FromResult(new Page<StoreItem>([], 1, 1)) : inner.ItemsAsync(view, search, page);
        public Task<IReadOnlyList<StoreBundle>> BundlesAsync() => inner.BundlesAsync();
        public Task<bool> HasSalesAsync() => inner.HasSalesAsync();
        public Task<StoreItem?> ItemAsync(int id) => inner.ItemAsync(id);
        public Task<StoreBundle?> BundleAsync(int id) => inner.BundleAsync(id);
        public void RefreshOwned() { }
        public Task<Result> BuyAsync(int id, bool bundle, bool gms, int count = 1, int? price = null) => inner.BuyAsync(id, bundle, gms, count, price);
    }

    // a read of the page after the first (here the next category) that fails shows the error, not "No items in this category"
    [Fact]
    public void ALaterReadThatFailsShowsTheErrorNotAnEmptyList()
    {
        var store = new Flaky(new Resurgence.Services.Mocks.MockStoreService(new Resurgence.Services.Mocks.MockWalletState()));
        Services.AddSingleton<IStoreService>(store);
        var cut = Render<Store>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".card")));

        store.Down = true;
        cut.Render(p => p.Add(s => s.Key, "0"));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".failed")));
        Assert.Empty(cut.FindAll("p.none"));
    }

    // one read at a time: the button is disabled while it runs
    [Fact]
    public void TryAgainIsDisabledWhileItReadsAndAsksOnce()
    {
        var gate = new TaskCompletionSource<HttpResponseMessage?>();
        var asked = 0;
        var server = new Server(() => null);
        var cut = Open(server);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".failed")));

        server.AnswerAsync = () => { asked++; return gate.Task; };
        cut.Find(".main > button").Click();
        cut.WaitForAssertion(() => Assert.True(cut.Find(".main > button").HasAttribute("disabled")));
        Assert.Equal("true", cut.Find(".main > button").GetAttribute("aria-busy"));

        gate.SetResult(Reply(HttpStatusCode.OK, Catalogue));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".failed")));
        Assert.Equal(1, asked);
    }

    [Fact]
    public void TryAgainThatFailsAgainKeepsTheError()
    {
        var cut = Open(new Server(() => null));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".failed")));

        cut.Find(".main > button").Click();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".failed")));
        Assert.Empty(cut.FindAll("p.none"));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.OK, """{"hello": "world"}""")]  // a reply that is not the store
    [InlineData(HttpStatusCode.OK, "<html>maintenance</html>")]
    public void AnErrorOrAReplyThatIsNotTheStoreShowsTheErrorAndNotAnEmptyStore(HttpStatusCode code, string body)
    {
        var cut = Open(new Server(() => Reply(code, body)));

        cut.WaitForAssertion(() => Assert.Equal(Text("Store.LoadFailed"), cut.Find(".failed").TextContent));
        Assert.Empty(cut.FindAll("p.none"));
        Assert.Equal(Text("Board.Retry"), cut.Find(".main > button").TextContent.Trim());
    }

    [Fact]
    public void ARefusedSessionSaysToSignInAgain()
    {
        var cut = Open(new Server(() => Reply(HttpStatusCode.Unauthorized, """{"status": "signed_out"}""")));

        cut.WaitForAssertion(() => Assert.Equal(Text("SignIn.Required"), cut.Find(".main h2").TextContent));
        Assert.Empty(cut.FindAll(".failed"));
        Assert.Empty(cut.FindAll("p.none"));
    }

    [Fact]
    public void ARealEmptyCatalogueStillSaysNoItemsInThisCategory()
    {
        var cut = Open(new Server(() => Reply(HttpStatusCode.OK, Empty)));

        cut.WaitForAssertion(() => Assert.Equal("No items in this category", cut.Find("p.none").TextContent));
        Assert.Empty(cut.FindAll(".failed"));
    }

    [Theory]
    [InlineData("store:readfail")]
    [InlineData("store:signin")]
    public void ThePreviewStatesShowTheErrorOrTheSignInPrompt(string mock)
    {
        Services.AddSingleton<IStoreService>(new Resurgence.Services.Mocks.MockStoreService(new Resurgence.Services.Mocks.MockWalletState(), mock));
        var cut = Render<Store>();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(mock == "store:readfail" ? ".failed" : ".main h2")));
        Assert.Empty(cut.FindAll("p.none"));
    }
}
