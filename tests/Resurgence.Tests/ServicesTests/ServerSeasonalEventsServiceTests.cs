using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;

namespace Resurgence.Tests.ServicesTests;

public class ServerSeasonalEventsServiceTests
{
    sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body, string? Cookie, bool Own)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request.Method, request.RequestUri!.AbsolutePath, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct),
                      request.Headers.TryGetValues("Cookie", out var c) ? c.Single() : null, request.Headers.Contains("X-Requested-With")));
            return answer(request);
        }
    }

    static ServerSeasonalEventsService Make(HttpMessageHandler handler, string? cookie = "abc") =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://server.test:8080") }, new ServerCookie { Value = cookie, Host = "site.test" },
            NullLogger<ServerSeasonalEventsService>.Instance);

    static HttpResponseMessage Json(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    [Fact]
    public async Task ThePanelIsAskedInTheReadersLanguage()
    {
        var asked = new List<string>();
        var fake = new Fake(r => { asked.Add(r.RequestUri!.PathAndQuery); return Json(HttpStatusCode.OK, """{"name":"e","title":"E","start":1,"end":2,"community":[],"contributors":[],"missions":[],"items":[]}"""); });
        var before = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("de");
            Assert.NotNull(await Make(fake).PanelAsync());
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
            Assert.NotNull(await Make(fake).PanelAsync());
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = before;
        }
        Assert.Equal(["/account/events/panel?lang=de", "/account/events/panel"], asked);  // no culture: no language, the server answers English
    }

    [Fact]
    public async Task ThePanelIsKeptForAMinuteAskedAgainWhenFreshOrWhenThereWasNoneAndDroppedByTheSetting()
    {
        const string panel = """{"name":"e","title":"E","start":1,"end":2,"missions":[],"items":[]}""";
        var body = panel;
        var fake = new Fake(r => Json(HttpStatusCode.OK, r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.EndsWith("/panel") ? body : "{}"));
        var service = Make(fake);
        int Asked() => fake.Seen.Count(s => s.Path == "/account/events/panel");

        Assert.NotNull(await service.PanelAsync());
        Assert.NotNull(await service.PanelAsync());
        Assert.Equal(1, Asked());
        Assert.NotNull(await service.PanelAsync(fresh: true));
        Assert.Equal(2, Asked());
        await service.SetAsync(false);  // the panel depends on the setting
        Assert.NotNull(await service.PanelAsync());
        Assert.Equal(3, Asked());

        body = """{"event":null}""";
        Assert.Null(await service.PanelAsync(fresh: true));
        Assert.Null(await service.PanelAsync());  // no panel is not kept
        Assert.Equal(5, Asked());
    }

    [Fact]
    public async Task ASessionOrLanguageChangeAsksAgainAndAThrownReadIsNotKept()
    {
        const string panel = """{"name":"e","title":"E","start":1,"end":2,"missions":[],"items":[]}""";
        var cookie = new ServerCookie { Value = "abc", Host = "site.test" };
        var fail = false;
        var fake = new Fake(_ => fail ? throw new InvalidOperationException("boom") : Json(HttpStatusCode.OK, panel));
        var service = new ServerSeasonalEventsService(new HttpClient(fake) { BaseAddress = new Uri("http://server.test:8080") }, cookie, NullLogger<ServerSeasonalEventsService>.Instance);
        var before = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("de");
            await service.PanelAsync();
            await service.PanelAsync();
            Assert.Single(fake.Seen);
            cookie.Value = "other";  // another account: its own panel
            await service.PanelAsync();
            Assert.Equal(2, fake.Seen.Count);
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("fr");  // another language
            await service.PanelAsync();
            Assert.Equal(3, fake.Seen.Count);

            fail = true;
            cookie.Value = "third";
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.PanelAsync());
            fail = false;
            Assert.NotNull(await service.PanelAsync());  // the failed read was not kept
            Assert.Equal(5, fake.Seen.Count);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = before;
        }
    }

    [Fact]
    public async Task TheRunningEventAndTheSettingAreTheServers()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"play":false,"event":{"name":"halloween_2026","define":"HALLOWEEN_2026","reserves":[0,1,9]}}"""));
        var events = await Make(fake).GetAsync();
        Assert.Equal((false, "halloween_2026"), (events.Play, events.Event));
        Assert.Equal([0, 1, 9], events.Reserves);
        var seen = Assert.Single(fake.Seen);
        Assert.Equal((HttpMethod.Get, "/account/events", "hr_session=abc"), (seen.Method, seen.Path, seen.Cookie));
        Assert.False(events.Shows(2));  // the player opted out
    }

    [Fact]
    public async Task ALockedEventIsPlayedWhateverTheStoredChoiceIs()
    {
        var events = await Make(new Fake(_ => Json(HttpStatusCode.OK, """{"play":false,"locked":true,"event":{"name":"halloween_2026","define":"HALLOWEEN_2026","reserves":[0,1,9]}}"""))).GetAsync();
        Assert.True(events.Locked);
        Assert.True(events.Play);
        Assert.True(events.Shows(2));
    }

    [Fact]
    public async Task WithNoEventNoneShows()
    {
        var events = await Make(new Fake(_ => Json(HttpStatusCode.OK, """{"play":true,"event":null}"""))).GetAsync();
        Assert.Equal((true, null), (events.Play, events.Event));
        Assert.False(events.Shows(2));
    }

    [Theory]
    [InlineData(1, true)]   // the game's reserve 0
    [InlineData(2, true)]
    [InlineData(5, false)]  // the game's reserve 4
    public async Task AnEventShowsOnItsReservesOnlyAndOnNoneListedItShowsOnEvery(int id, bool shows)
    {
        var listed = await Make(new Fake(_ => Json(HttpStatusCode.OK, """{"play":true,"event":{"name":"e","define":"E","reserves":[0,1]}}"""))).GetAsync();
        Assert.Equal(shows, listed.Shows(id));
        var every = await Make(new Fake(_ => Json(HttpStatusCode.OK, """{"play":true,"event":{"name":"e","define":"E","reserves":[]}}"""))).GetAsync();
        Assert.True(every.Shows(id));
    }

    // #2019: the reserves where only an animal of the event is drawn are marked too; the start hours stay on the event's own
    [Fact]
    public async Task ADrawnReserveIsMarkedAndNamedButGetsNoStartHours()
    {
        const string Body = """{"play":true,"event":{"name":"e","define":"E","reserves":[5],"drawn_reserves":[4],"start_hours":[18]}}""";
        var events = await Make(new Fake(_ => Json(HttpStatusCode.OK, Body))).GetAsync();
        Assert.Equal((true, true, false), (events.Shows(6), events.Shows(5), events.Shows(1)));  // covered, drawn, neither
        Assert.Equal([18], events.StartHours(6));
        Assert.Null(events.StartHours(5));
        Assert.Equal(["Covered", "Drawn"], events.ReserveNames([new(1, "Neither"), new(6, "Covered"), new(5, "Drawn")]).Order());
        Assert.False((await Make(new Fake(_ => Json(HttpStatusCode.OK, Body.Replace("true", "false")))).GetAsync()).Shows(5));  // opted out
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{"status":"signed_out"}""")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task NoAnswerIsNoEventAndThePlayerPlays(HttpStatusCode code, string body)
    {
        var events = await Make(new Fake(_ => Json(code, body))).GetAsync();
        Assert.Equal((true, null), (events.Play, events.Event));
    }

    [Fact]
    public async Task SignedOutAsksNothing()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, "{}"));
        var service = Make(fake, cookie: null);
        Assert.Null((await service.GetAsync()).Event);
        Assert.False((await service.SetAsync(false)).Ok);
        Assert.Empty(fake.Seen);
    }

    [Theory]
    [InlineData(false, "play=0")]
    [InlineData(true, "play=1")]
    public async Task TheSettingIsPostedAsTheFormOfOurOwnPage(bool play, string form)
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"play":true,"event":null}"""));
        Assert.True((await Make(fake).SetAsync(play)).Ok);
        var seen = Assert.Single(fake.Seen);
        Assert.Equal((HttpMethod.Post, "/account/events", form, "hr_session=abc", true), seen);
    }

    [Fact]
    public async Task ARefusedSettingIsAFailureTheDialogShows()
    {
        var result = await Make(new Fake(_ => Json(HttpStatusCode.BadRequest, "{}"))).SetAsync(false);
        Assert.Equal((false, "Events.Failed"), (result.Ok, result.Error));
    }

    [Fact]
    public async Task ThePanelsCompetitionsHaveTheOwnPlaceTheTopRowsAndTheirUnits()
    {
        const string body = """
            {"name":"e","title":"E","start":1,"end":2,"missions":[],"items":[],"competitions":[
              {"id":1000001,"name":"Heavy","state":"running","from":1700000000,"until":4000000000,"metric":"weight","order":"highest","own":{"rank":2,"value":612.4},
               "top":[{"rank":1,"handle":"Ann","avatar":"https://site.test/images/avatars/256/12.png","value":655.1},{"rank":2,"handle":"Me","avatar":null,"value":612.4}]},
              {"id":1000002,"name":"Later","state":"upcoming","from":3900000000,"until":4000000000,"metric":"distance","order":"lowest","own":null,"top":[]}]}
            """;

        var panel = (await Make(new Fake(_ => Json(HttpStatusCode.OK, body))).PanelAsync())!;

        var (running, upcoming) = (panel.Competitions![0], panel.Competitions[1]);
        Assert.Equal((true, new Standing(2, "612.4 kg")), (running.Running, running.Own));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(4_000_000_000), running.Until);
        Assert.Equal([new EventTop(1, "Ann", "avatar-12", "655.1 kg"), new EventTop(2, "Me", Avatars.Default, "612.4 kg")], running.Top);
        Assert.False(upcoming.Running);
        Assert.Null(upcoming.Own);
        Assert.Empty(upcoming.Top);
        Assert.Empty((await Make(new Fake(_ => Json(HttpStatusCode.OK, """{"name":"e","start":1,"end":2}"""))).PanelAsync())!.Competitions!);
    }
}
