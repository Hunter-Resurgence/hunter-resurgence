using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;

namespace Resurgence.Tests.ServicesTests;

public class ServerCompetitionsServiceTests : IDisposable
{
    readonly System.Globalization.CultureInfo before = System.Globalization.CultureInfo.CurrentUICulture;  // the paths carry the reader's language
    public ServerCompetitionsServiceTests() => System.Globalization.CultureInfo.CurrentUICulture = new("pt-BR");
    public void Dispose() => System.Globalization.CultureInfo.CurrentUICulture = before;

    sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(string PathAndQuery, string? Cookie)> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request.RequestUri!.PathAndQuery, request.Headers.TryGetValues("Cookie", out var c) ? c.Single() : null));
            return Task.FromResult(answer(request));
        }
    }

    static ServerCompetitionsService Make(HttpMessageHandler handler, string? cookie = "abc") =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://server.test:8080") }, new ServerCookie { Value = cookie, Host = "site.test" }, NullLogger<ServerCompetitionsService>.Instance);

    static HttpResponseMessage Json(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    static string One(int id, string name, string state, long from, long until, string metric = "score", string order = "highest", string own = "null", string extra = "") => $$"""
        {"id": {{id}}, "name": "{{name}}", "from": {{from}}, "until": {{until}}, "state": "{{state}}",
         "rule": {"species": 18, "species_name": "Reindeer", "client_species": 62, "coats": [{"id": 90, "name": "Clarice"}], "gender": "male", "reserves": [{"id": 5, "name": "Hemmeldal"}],
                  "weapons": {"include": [{"category": "bow"}, {"id": 7, "name": "Old Bow"}], "exclude": [{"category": "crossbow"}]}, "metric": "{{metric}}", "order": "{{order}}", "pick": {"best": 1} },
         "prizes": [{"place": 2, "em": 200, "gm": 0, "trophy": null}, {"place": 1, "em": 400, "gm": 0, "trophy": "trophy-gold"}], "own": {{own}}{{extra}}
        }
        """;

    const string FourthPlace = "{\"rank\": 4, \"value\": 12.346}";

    static readonly string List = "{\"competitions\": [" + One(3, "Later", "upcoming", 4_000_000_000, 4_100_000_000) + ", " + One(2, "Done", "ended", 1_000_000_000, 1_100_000_000) + ", "
        + One(1, "Now", "running", 1_700_000_000, 4_000_000_000, "weight", "lowest", FourthPlace) + "]}";

    [Fact]
    public async Task TheListIsTheServersWithRunningFirstThenUpcomingAndTheEndedOnesAreThePreviousPage()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, List));
        var service = Make(fake);

        var current = await service.UpcomingAsync(null);
        var ended = await service.PreviousAsync(1);

        Assert.True(service.Automatic);
        Assert.Equal(["/account/competitions?lang=pt-BR", "/account/competitions?lang=pt-BR"], fake.Seen.Select(s => s.PathAndQuery));
        Assert.Equal([1, 3], current.Select(c => c.Id));
        Assert.Equal([2], ended.Rows.Select(c => c.Id));
        Assert.Equal(("Started", "Upcoming", "Finished"), (current[0].Status, current[1].Status, ended.Rows[0].Status));
        Assert.False(current[0].Joinable);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000).UtcDateTime, current[0].Start);
        Assert.Equal(new Standing(4, "12.3 kg"), current[0].Own);  // the unit follows the metric
        Assert.Null(current[1].Own);
        var rule = current[0].Rule!;
        Assert.Equal((18L, 62L, "Reindeer", true, "male", 1), (rule.Species, rule.ClientSpecies, rule.SpeciesName, rule.Lowest, rule.Gender, rule.Best));
        Assert.Equal([new RuleItem(90, "Clarice")], rule.Coats);  // the ids stay in the model
        Assert.Equal([new RuleItem(5, "Hemmeldal")], rule.Reserves);
        Assert.Equal(["bow", "Old Bow"], rule.WeaponsOnly);  // a category by its key, an item by its name
        Assert.Equal(["crossbow"], rule.WeaponsNot);
    }

    [Fact]
    public async Task TheDetailsHavePrizesInPlaceOrderAndTheirTrophiesAndTheOwnPlace()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, One(1, "Now", "running", 1, 4_000_000_000, own: """{"rank": 2, "value": 812.5}""")));

        var d = (await Make(fake).DetailsAsync(1))!;

        Assert.Equal(["/account/competitions/1?page=1&lang=pt-BR"], fake.Seen.Select(s => s.PathAndQuery));
        Assert.Equal([new Prize(400, 0, true, "trophy-gold", 1), new Prize(200, 0, false, null, 2)], d.Prizes);
        Assert.Equal((2, new Standing(2, "812.5")), (d.Position, d.Competition.Own));
        Assert.Equal((0, 0), (d.Used, d.Max));
    }

    [Fact]
    public async Task TheLeaderboardPageHasTheRowsWithTheirUnitsAvatarsAndKillsAndIsOneReadWithTheDetails()
    {
        var rows = """, "page": 2, "pages": 3, "total": 45, "rows": [{"rank": 21, "handle": "Ann", "avatar": "https://site.test/images/avatars/256/12.png", "value": 640.5, "kill": 99, "ts": 1700000000}, {"rank": 22, "handle": "Bob", "avatar": null, "value": 600, "kill": 0, "ts": 0}]""";
        var fake = new Fake(_ => Json(HttpStatusCode.OK, One(1, "Now", "running", 1, 4_000_000_000, "distance", extra: rows)));
        var service = Make(fake);

        await service.DetailsAsync(1);  // what the page asks first ...
        await service.ParticipantsAsync(1, 1);  // ... its first page is the same read
        var page = await service.ParticipantsAsync(1, 2);

        Assert.Equal(["/account/competitions/1?page=1&lang=pt-BR", "/account/competitions/1?page=2&lang=pt-BR"], fake.Seen.Select(s => s.PathAndQuery));
        Assert.Equal((2, 3, 45), (page.Number, page.Pages, page.Total));
        Assert.Equal(new Participant(21, "Ann", "641 m", "avatar-12", 99, DateTimeOffset.FromUnixTimeSeconds(1_700_000_000)), page.Rows[0]);
        Assert.Equal(new Participant(22, "Bob", "600 m", Avatars.Default, 0, null), page.Rows[1]);
    }

    [Fact]
    public async Task AnUnknownCompetitionAnAnswerThatFailsAndNoSessionGiveNothing()
    {
        var gone = Make(new Fake(_ => Json(HttpStatusCode.NotFound, """{"status": "no_competition"}""")));
        Assert.Null(await gone.DetailsAsync(9));
        Assert.Empty((await gone.ParticipantsAsync(9, 1)).Rows);
        Assert.Empty(await gone.UpcomingAsync(null));

        var down = Make(new Fake(_ => throw new HttpRequestException("down")));
        Assert.Empty(await down.UpcomingAsync(null));
        Assert.Empty((await down.PreviousAsync(1)).Rows);

        var fake = new Fake(_ => Json(HttpStatusCode.OK, List));
        var signedOut = Make(fake, cookie: null);
        Assert.Empty(await signedOut.UpcomingAsync(null));
        Assert.Null(await signedOut.DetailsAsync(1));
        Assert.Empty(fake.Seen);
    }

    [Fact]
    public async Task ThereIsNoSignUpAttemptsHistoryOrLeague()
    {
        var service = Make(new Fake(_ => Json(HttpStatusCode.OK, List)));

        Assert.Empty(await service.EnrolledAsync());
        Assert.Empty(await service.HistoryAsync(1));
        Assert.Empty(await service.LeagueAsync());
        Assert.Empty(await service.SpeciesAsync());
        Assert.False((await service.JoinAsync(1)).Ok);
        Assert.False((await service.LeaveAsync(1)).Ok);
    }

    [Fact]
    public async Task ThePrizesAndTheIdsAreLongAndTwoValuesThatTrimAlikeAreShownWithTheirDecimals()
    {
        const long id = 3_000_000_000;
        var rows = """, "page": 1, "pages": 1, "total": 3, "rows": [{"rank": 1, "handle": "Ann", "avatar": null, "value": 612.441, "kill": 1, "ts": 1}, {"rank": 2, "handle": "Bob", "avatar": null, "value": 612.412, "kill": 2, "ts": 2}, {"rank": 3, "handle": "Cy", "avatar": null, "value": 600.1, "kill": 3, "ts": 3}]""";
        var body = One(1, "Big", "running", 1, 4_000_000_000, "weight", extra: rows).Replace("\"id\": 1,", $"\"id\": {id},").Replace("\"em\": 400", "\"em\": 5000000000");
        var fake = new Fake(_ => Json(HttpStatusCode.OK, body));
        var service = Make(fake);

        var d = (await service.DetailsAsync(id))!;
        var page = await service.ParticipantsAsync(id, 1);

        Assert.Equal((id, 5_000_000_000L), (d.Competition.Id, d.Prizes[0].Ems));
        Assert.Equal(["/account/competitions/3000000000?page=1&lang=pt-BR"], fake.Seen.Select(s => s.PathAndQuery));
        Assert.Equal(["612.441 kg", "612.412 kg", "600.1 kg"], page.Rows.Select(r => r.Result));  // 612.4 would be shown twice
    }
}
