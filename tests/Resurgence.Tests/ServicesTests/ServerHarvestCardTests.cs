using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.ServicesTests;

/// <summary>The player's harvest card (<see cref="IAccountService.HarvestCardAsync"/>, <see cref="IAccountService.SetHarvestCardAsync"/>) against the community server's <c>/account/harvest-card</c> (#1961).</summary>
public class ServerHarvestCardTests
{
    sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return answer(request);
        }
    }

    static ServerAccountService Make(HttpMessageHandler handler, string? session = "abc") =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://server.test:8080") }, new ServerCookie { Value = session, Host = "site.test" }, new MockAccountService(), NullLogger<ServerAccountService>.Instance);

    static HttpResponseMessage Json(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    const string Saved = """{"fields":["date","species"],"place":"band","x":0,"y":1,"layout":"lines","colors":{"bg":"#102030","fg":"#ffffff","accent":"#ff8800"},"opacity":0.25,"size":0.025,"gap":0.5,"pad":0.8,"radius":0.5,"shadow":true,"bare":["date"],"accented":["species","date"],"mark":false}""";

    [Fact]
    public async Task TheCardIsReadFromTheServerAndTheDefaultWithoutASessionOrAnAnswer()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, Saved));
        var card = await Make(fake).HarvestCardAsync();
        Assert.Equal(["date", "species"], card.Fields);
        Assert.Equal(("band", "#ff8800", 0.25, 0.025, false), (card.Place, card.Colors.Accent, card.Opacity, card.Size, card.Mark));
        Assert.Equal(("lines", 0.5, 0.8, 0.5, true), (card.Layout, card.Gap, card.Pad, card.Radius, card.Shadow));
        Assert.Equal(["date"], card.Bare);
        Assert.Equal(["species", "date"], card.Accented);
        var (request, _) = Assert.Single(fake.Seen);
        Assert.Equal(("/account/harvest-card", "hr_session=abc"), (request.RequestUri!.AbsolutePath, request.Headers.GetValues("Cookie").Single()));

        var none = new Fake(_ => Json(HttpStatusCode.OK, Saved));
        Assert.Same(HarvestCardSettings.Default, await Make(none, session: null).HarvestCardAsync());
        Assert.Empty(none.Seen);  // the server is not asked
        Assert.Same(HarvestCardSettings.Default, await Make(new Fake(_ => Json(HttpStatusCode.Unauthorized, """{"status":"signed_out"}"""))).HarvestCardAsync());
        Assert.Same(HarvestCardSettings.Default, await Make(new Fake(_ => throw new HttpRequestException("down"))).HarvestCardAsync());
    }

    [Fact]
    public async Task SavingPostsTheCardAsJsonInAFormFromOurOwnPageAndResettingPostsReset()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, Saved));
        var service = Make(fake);
        Assert.True((await service.SetHarvestCardAsync(HarvestCardSettings.Default with { Place = "band" })).Ok);
        var (request, body) = fake.Seen[0];
        Assert.Equal((HttpMethod.Post, "/account/harvest-card", "XMLHttpRequest"), (request.Method, request.RequestUri!.AbsolutePath, request.Headers.GetValues("X-Requested-With").Single()));
        var sent = System.Web.HttpUtility.ParseQueryString(body)["card"]!;
        var parsed = System.Text.Json.JsonDocument.Parse(sent).RootElement;
        Assert.Equal(("band", "#ffd24a", 0.7, true), (parsed.GetProperty("place").GetString(), parsed.GetProperty("colors").GetProperty("accent").GetString(), parsed.GetProperty("opacity").GetDouble(), parsed.GetProperty("mark").GetBoolean()));
        Assert.Equal(HarvestCardSettings.Default.Fields, parsed.GetProperty("fields").EnumerateArray().Select(f => f.GetString()));
        // every setting under the name the server reads (its Parse refuses an unknown key and takes a missing optional one as today's card)
        Assert.Equal(["accented", "bare", "colors", "fields", "gap", "layout", "mark", "opacity", "pad", "place", "radius", "reservePosition", "shadow", "size", "x", "y"], parsed.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal((0.0, 0.0, 0.014, "line"), (parsed.GetProperty("x").GetDouble(), parsed.GetProperty("y").GetDouble(), parsed.GetProperty("size").GetDouble(), parsed.GetProperty("layout").GetString()));

        Assert.True((await service.SetHarvestCardAsync(null)).Ok);
        Assert.Equal("reset=1", fake.Seen[1].Body);
    }

    [Fact]
    public async Task AfterAFailedReadTheNextSaveTurnsAKeptPositionTickOff()
    {
        // the account may have the tick on; the window could not read the card and shows the default, the tick off
        var fake = new Fake(r => Json(r.Method == HttpMethod.Get ? HttpStatusCode.InternalServerError : HttpStatusCode.OK, "{}"));
        var service = Make(fake);
        var shown = await service.HarvestCardAsync();
        Assert.False(shown.ReservePosition);

        Assert.True((await service.SetHarvestCardAsync(shown with { Mark = false })).Ok);

        var sent = System.Net.WebUtility.UrlDecode(fake.Seen[1].Body["card=".Length..]);
        Assert.False(System.Text.Json.JsonDocument.Parse(sent).RootElement.GetProperty("reservePosition").GetBoolean());
    }

    /// <summary>Answers every request, the first one only when <see cref="Release"/> is set; says when a second request arrives while the first is waiting.</summary>
    sealed class Gated : HttpMessageHandler
    {
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously), FirstSeen = new(TaskCreationOptions.RunContinuationsAsynchronously), SecondWhileFirstWaits = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<string> Order = [];
        int seen;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            int n;
            lock (Order) { Order.Add($"{request.Method} {body}"); n = ++seen; }
            if (n == 1) { FirstSeen.SetResult(); await Release.Task; }
            else if (!Release.Task.IsCompleted) SecondWhileFirstWaits.TrySetResult();
            return Json(HttpStatusCode.OK, Saved);
        }
    }

    [Fact]
    public async Task ASaveStillOnItsWayCannotLandAfterALaterResetAndAReadComesAfterThePendingWrites()
    {
        var handler = new Gated();
        var service = Make(handler);
        var save = service.SetHarvestCardAsync(HarvestCardSettings.Default with { Place = "band" });
        await handler.FirstSeen.Task;
        var reset = service.SetHarvestCardAsync(null);
        var read = service.HarvestCardAsync();

        // the reset and the read wait for the save: the server never sees them before it
        await Task.WhenAny(handler.SecondWhileFirstWaits.Task, Task.Delay(200));
        Assert.False(handler.SecondWhileFirstWaits.Task.IsCompleted);

        handler.Release.SetResult();
        Assert.True((await save).Ok && (await reset).Ok);
        await read;
        Assert.Equal(["POST", "POST", "GET"], handler.Order.Select(o => o.Split(' ')[0]));
        Assert.Contains("band", handler.Order[0]);
        Assert.Equal("POST reset=1", handler.Order[1]);
    }

    [Fact]
    public async Task WorkQueuedByOneAccountIsNotSentAsTheNextOneSignedIn()
    {
        var handler = new Gated();
        var cookie = new ServerCookie { Value = "account-a", Host = "site.test" };
        var service = new ServerAccountService(new HttpClient(handler) { BaseAddress = new Uri("http://server.test:8080") }, cookie, new MockAccountService(), NullLogger<ServerAccountService>.Instance);
        var save = service.SetHarvestCardAsync(HarvestCardSettings.Default with { Place = "band" });
        await handler.FirstSeen.Task;
        var reset = service.SetHarvestCardAsync(null);
        var read = service.HarvestCardAsync();

        cookie.Value = "account-b";  // A signed out and B signed in before the queue drained
        handler.Release.SetResult();
        await save;
        Assert.False((await reset).Ok);
        Assert.Same(HarvestCardSettings.Default, await read);
        Assert.Single(handler.Order);  // only A's save, sent while A was current: nothing of A's goes out as B
    }

    [Fact]
    public async Task ARefusedOrUnansweredSaveFailsAndASaveWithoutASessionAsksNothing()
    {
        Assert.False((await Make(new Fake(_ => Json(HttpStatusCode.BadRequest, """{"status":"invalid"}"""))).SetHarvestCardAsync(HarvestCardSettings.Default)).Ok);
        Assert.False((await Make(new Fake(_ => throw new HttpRequestException("down"))).SetHarvestCardAsync(null)).Ok);
        var fake = new Fake(_ => Json(HttpStatusCode.OK, Saved));
        Assert.False((await Make(fake, session: null).SetHarvestCardAsync(HarvestCardSettings.Default)).Ok);
        Assert.Empty(fake.Seen);
    }
}
