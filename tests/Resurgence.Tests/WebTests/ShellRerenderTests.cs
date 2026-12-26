using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Ui;
using Resurgence.Ui.Layouts;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

/// <summary>The shell's render sets the parameters of its page again (the zone cascade): the page must not read its list again nor jump to the top then (#1431), and scrolling the shell must not render it at all.</summary>
public sealed class ShellRerenderTests : UiContext
{
    sealed class Counting : IStoreService
    {
        public int Lists, Items;
        static readonly StoreItem Rifle = new(5, "Made-up Rifle", "", "0", 75, 100, 150, 0, true, 0, "", WasGms: 200, Sale: new("Made-up weekend", 25, new(2026, 11, 30, 7, 0, 0, TimeSpan.Zero)));
        public Task<IReadOnlyList<StoreCategory>> CategoriesAsync() => Task.FromResult<IReadOnlyList<StoreCategory>>([new("all", "All Items", [new("all", "All Items", [])])]);
        public Task<Page<StoreItem>> ItemsAsync(string view, string search, int page) { Lists++; return Task.FromResult(new Page<StoreItem>([Rifle], 1, 1)); }
        public Task<IReadOnlyList<StoreBundle>> BundlesAsync() => Task.FromResult<IReadOnlyList<StoreBundle>>([]);
        public Task<bool> HasSalesAsync() => Task.FromResult(false);
        public Task<StoreItem?> ItemAsync(int id) { Items++; return Task.FromResult<StoreItem?>(Rifle); }
        public Task<StoreBundle?> BundleAsync(int id) => Task.FromResult<StoreBundle?>(null);
        public Task<StoreProblem> ProblemAsync(bool again = false) => Task.FromResult(StoreProblem.None);
        public void RefreshOwned() { }
        public Task<Result> BuyAsync(int id, bool bundle, bool gms, int count = 1, int? price = null) => Task.FromResult(Result.Success);
    }

    static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    /// <summary>What the shell does around its page: a zone cascade, set again (the render of the shell) or changed.</summary>
    sealed class Host : ComponentBase
    {
        public TimeZoneInfo Zone = TimeZoneInfo.Utc;
        [Parameter] public RenderFragment Page { get; set; } = _ => { };
        protected override void BuildRenderTree(RenderTreeBuilder b)
        {
            b.OpenComponent<CascadingValue<TimeZoneInfo>>(0);
            b.AddComponentParameter(1, "Name", "Zone");
            b.AddComponentParameter(2, "Value", Zone);
            b.AddComponentParameter(3, "ChildContent", Page);
            b.CloseComponent();
        }
        public void Again() => StateHasChanged();
    }

    static RenderFragment Of<T>(params (string, object)[] parameters) where T : IComponent => b =>
    {
        b.OpenComponent<T>(0);
        foreach (var (name, value) in parameters) b.AddAttribute(1, name, value);
        b.CloseComponent();
    };

    IRenderedComponent<Host> InHost<T>(params (string, object)[] parameters) where T : IComponent
        => Render<Host>(p => p.Add(h => h.Page, Of<T>(parameters)));

    int Jumps => JSInterop.Invocations.Count(i => i.Identifier == "window.scrollTo");

    [Fact]
    public async Task ScrollingTheShellDoesNotReloadTheStoreNorScrollItToTheTop()
    {
        var store = new Counting();
        Services.AddSingleton<IStoreService>(store);
        var cut = Render<ShellLayout>(p => p.Add(l => l.Body, (RenderFragment)(b => { b.OpenComponent<Store>(0); b.AddAttribute(1, nameof(Store.Key), "all"); b.CloseComponent(); })));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".card")));
        var (lists, jumps) = (store.Lists, Jumps);

        await cut.InvokeAsync(() => cut.Instance.Scrolled(true));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".quick-nav")));   // the bar did render the strip
        Assert.Equal((lists, jumps), (store.Lists, Jumps));
    }

    [Fact]
    public void AnUnrelatedCascadeChangeKeepsTheStoreWhileANewCategoryReloadsAndStartsAtTheTop()
    {
        var store = new Counting();
        Services.AddSingleton<IStoreService>(store);
        var key = "all";
        var cut = Render<Host>(p => p.Add(h => h.Page, (RenderFragment)(b => Of<Store>((nameof(Store.Key), key))(b))));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".card")));
        var (lists, jumps) = (store.Lists, Jumps);

        cut.InvokeAsync(() => { cut.Instance.Zone = Paris; cut.Instance.Again(); });   // the shell rendered again, in another zone

        Assert.Equal((lists, jumps), (store.Lists, Jumps));
        Assert.Equal("Sale ends 11-30 08:00 UTC+1", cut.Find(".card .ends").TextContent);   // the times still follow the zone

        key = "weapons";
        cut.InvokeAsync(cut.Instance.Again);

        cut.WaitForAssertion(() => Assert.Equal((lists + 1, jumps + 1), (store.Lists, Jumps)));
    }

    [Fact]
    public void ANewPageOfTheSameCategoryReloadsAndStartsAtTheTop()
    {
        var store = new Counting();
        Services.AddSingleton<IStoreService>(store);
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/store/all?page=1");
        var cut = InHost<Store>((nameof(Store.Key), "all"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".card")));
        var (lists, jumps) = (store.Lists, Jumps);

        nav.NavigateTo("/store/all?page=2");

        cut.WaitForAssertion(() => Assert.Equal((lists + 1, jumps + 1), (store.Lists, Jumps)));
    }

    [Fact]
    public void AnItemKeepsItsReadWhenTheCascadeIsSetAgainAndReadsTheNextItemOnANewId()
    {
        var store = new Counting();
        Services.AddSingleton<IStoreService>(store);
        var id = 5;
        var cut = Render<Host>(p => p.Add(h => h.Page, (RenderFragment)(b => Of<ItemDetail>((nameof(ItemDetail.Id), id))(b))));
        cut.WaitForAssertion(() => Assert.Equal(1, store.Items));

        cut.InvokeAsync(() => { cut.Instance.Zone = Paris; cut.Instance.Again(); });
        Assert.Equal(1, store.Items);
        Assert.Equal("Sale ends 11-30 08:00 UTC+1", cut.Find(".ends").TextContent);

        id = 6;
        cut.InvokeAsync(cut.Instance.Again);
        cut.WaitForAssertion(() => Assert.Equal(2, store.Items));
    }
}
