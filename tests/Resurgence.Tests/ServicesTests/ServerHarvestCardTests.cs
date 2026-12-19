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

    const string Saved = """{"fields":["date","species"],"place":"top-band","colors":{"bg":"#102030","fg":"#ffffff","accent":"#ff8800"},"opacity":0.25,"size":"large","mark":false}""";

    [Fact]
    public async Task TheCardIsReadFromTheServerAndTheDefaultWithoutASessionOrAnAnswer()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, Saved));
        var card = await Make(fake).HarvestCardAsync();
        Assert.Equal(["date", "species"], card.Fields);
        Assert.Equal(("top-band", "#ff8800", 0.25, "large", false), (card.Place, card.Colors.Accent, card.Opacity, card.Size, card.Mark));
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
        Assert.True((await service.SetHarvestCardAsync(HarvestCardSettings.Default with { Place = "top-band" })).Ok);
        var (request, body) = fake.Seen[0];
        Assert.Equal((HttpMethod.Post, "/account/harvest-card", "XMLHttpRequest"), (request.Method, request.RequestUri!.AbsolutePath, request.Headers.GetValues("X-Requested-With").Single()));
        var sent = System.Web.HttpUtility.ParseQueryString(body)["card"]!;
        var parsed = System.Text.Json.JsonDocument.Parse(sent).RootElement;
        Assert.Equal(("top-band", "#ffd24a", 0.7, true), (parsed.GetProperty("place").GetString(), parsed.GetProperty("colors").GetProperty("accent").GetString(), parsed.GetProperty("opacity").GetDouble(), parsed.GetProperty("mark").GetBoolean()));
        Assert.Equal(HarvestCardSettings.FieldKeys.Where(k => k != "weight"), parsed.GetProperty("fields").EnumerateArray().Select(f => f.GetString()));

        Assert.True((await service.SetHarvestCardAsync(null)).Ok);
        Assert.Equal("reset=1", fake.Seen[1].Body);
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
