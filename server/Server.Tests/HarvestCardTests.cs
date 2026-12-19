using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The harvest card's settings (#1961): what the server accepts, keeps per account and gives back, and the default card's contrast.</summary>
public class HarvestCardTests : StateTestBase
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    const string Valid = """{"fields":["weight","species","date"],"place":"top-band","colors":{"bg":"#102030","fg":"#FFFFFF","accent":"#ff8800"},"opacity":0.25,"size":"large","mark":false}""";

    static string With(string from, string to) => Valid.Replace(from, to);

    [Fact]
    public void ACardKeepsItsFieldsInOrderAndItsColoursInLowerCase()
    {
        var card = HarvestCardSettings.Parse(Valid)!;
        Assert.Equal(["weight", "species", "date"], card.Fields);
        Assert.Equal(("top-band", "#ffffff", 0.25, "large", false), (card.Place, card.Colors.Fg, card.Opacity, card.Size, card.Mark));
        Assert.Equal(card.Fields, HarvestCardSettings.Parse(card.ToJson().ToJsonString())!.Fields);
        Assert.Equal([], HarvestCardSettings.Parse(With("[\"weight\",\"species\",\"date\"]", "[]"))!.Fields);  // no field at all is allowed: a card of the mark only
        Assert.Equal(1, HarvestCardSettings.Parse(With("0.25", "1"))!.Opacity);
        Assert.Equal(0, HarvestCardSettings.Parse(With("0.25", "0"))!.Opacity);
    }

    [Theory]
    [InlineData("""{"fields":["species"]}""")]  // keys missing
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("")]
    public void AnythingButTheExactShapeIsRefused(string json) => Assert.Null(HarvestCardSettings.Parse(json));

    [Theory]
    [InlineData("\"mark\":false", "\"mark\":false,\"font\":\"x\"")]  // an unknown key
    [InlineData("\"accent\":\"#ff8800\"", "\"accent\":\"#ff8800\",\"extra\":\"#000000\"")]
    [InlineData("\"weight\"", "\"body_part\"")]  // an unknown field
    [InlineData("\"weight\",\"species\"", "\"weight\",\"weight\"")]  // a field twice
    [InlineData("\"top-band\"", "\"middle\"")]
    [InlineData("\"large\"", "\"huge\"")]
    [InlineData("\"#102030\"", "\"red\"")]  // colours are #rrggbb
    [InlineData("\"#102030\"", "\"#123\"")]
    [InlineData("\"#102030\"", "\"102030\"")]
    [InlineData("\"#102030\"", "\"#10203g\"")]
    [InlineData("\"#102030\"", "\"#1020304\"")]
    [InlineData("0.25", "1.01")]  // opacity is 0 to 1
    [InlineData("0.25", "-0.01")]
    [InlineData("0.25", "\"0.25\"")]
    [InlineData("0.25", "null")]
    [InlineData("\"mark\":false", "\"mark\":0")]
    [InlineData("\"mark\":false", "\"mark\":\"false\"")]
    [InlineData("\"species\"", "7")]
    public void ABadValueIsRefused(string from, string to) => Assert.Null(HarvestCardSettings.Parse(With(from, to)));

    // a key twice, at the top or inside colors, is refused like any other bad shape (the JSON parser throws on it)
    static readonly string[] RepeatedKeys =
    [
        With("\"size\":\"large\"", "\"size\":\"large\",\"size\":\"small\""),
        With("\"bg\":\"#102030\"", "\"bg\":\"#102030\",\"bg\":\"#000000\""),
    ];

    [Fact]
    public void ARepeatedKeyIsRefused() => Assert.All(RepeatedKeys, json => Assert.Null(HarvestCardSettings.Parse(json)));

    [Fact]
    public void AMoreThanNineFieldsCardIsRefused() =>
        Assert.Null(HarvestCardSettings.Parse(With("[\"weight\",\"species\",\"date\"]", "[" + string.Join(",", HarvestCardSettings.FieldKeys.Concat(["species"]).Select(k => $"\"{k}\"")) + "]")));

    // the default card's text is readable on any picture: white on a black background at 70% over a white picture is the worst case
    [Fact]
    public void TheDefaultCardsTextHasContrastOverAWhitePicture()
    {
        var card = HarvestCardSettings.Default;
        static double Channel(int c) => c / 255.0 is var s && s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        static double Luminance(int rgb) => 0.2126 * Channel(rgb >> 16 & 255) + 0.7152 * Channel(rgb >> 8 & 255) + 0.0722 * Channel(rgb & 255);
        static int Rgb(string hex) => Convert.ToInt32(hex[1..], 16);
        // the background over a white picture, channel by channel
        var bg = Rgb(card.Colors.Bg);
        int Over(int shift) => (int)Math.Round(card.Opacity * (bg >> shift & 255) + (1 - card.Opacity) * 255);
        var shown = Over(16) << 16 | Over(8) << 8 | Over(0);
        foreach (var text in new[] { card.Colors.Fg, card.Colors.Accent })
        {
            var (a, b) = (Luminance(Rgb(text)), Luminance(shown));
            Assert.True((Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05) >= 4.5, text);
        }
    }

    [Fact]
    public void TheDefaultCardIsEveryFieldButTheWeightAndTheWebsiteAndTheLauncherKnowTheSameLists()
    {
        Assert.Equal(HarvestCardSettings.FieldKeys.Where(k => k != "weight"), HarvestCardSettings.Default.Fields);
        Assert.Equal(("bottom-left", true), (HarvestCardSettings.Default.Place, HarvestCardSettings.Default.Mark));
        Assert.Equal(Resurgence.Services.HarvestCardSettings.FieldKeys, HarvestCardSettings.FieldKeys);
        Assert.Equal(Resurgence.Services.HarvestCardSettings.Places, HarvestCardSettings.Places);
        Assert.Equal(Resurgence.Services.HarvestCardSettings.Sizes, HarvestCardSettings.Sizes);
        var pages = Resurgence.Services.HarvestCardSettings.Default;
        var server = HarvestCardSettings.Default;
        Assert.Equal(server.Fields, pages.Fields);
        Assert.Equal((server.Place, server.Colors.Bg, server.Colors.Fg, server.Colors.Accent, server.Opacity, server.Size, server.Mark), (pages.Place, pages.Colors.Bg, pages.Colors.Fg, pages.Colors.Accent, pages.Opacity, pages.Size, pages.Mark));
    }

    [Fact]
    public async Task TheCardIsSavedPerAccountRefusedWhenBadAndResetToTheDefault()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, (JsonObject)JsonNode.Parse("""{"species": [], "reserves": [], "locations": [], "items": [], "categories": [], "bundles": []}""")!, LOCALE, TEXTURES, offline: false);
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        var other = state.Store.NextServerId();
        state.CreateAccount(other, "Other", "76561190000001000");
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
        var own = ("X-Requested-With", "XMLHttpRequest");
        Task<Reply> Post(string form, params (string, string)[] headers) => server.SendAsync("POST", "web.test", "/account/harvest-card", headers, Encoding.ASCII.GetBytes(form));
        Task<Reply> Get(params (string, string)[] headers) => server.SendAsync("GET", "web.test", "/account/harvest-card", headers);
        string Card(Reply reply) => JsonNode.Parse(reply.Body)!.ToJsonString();

        Assert.Equal(401, (await Get()).Status);
        Assert.Equal(401, (await Post("reset=1", own)).Status);
        Assert.Equal(400, (await Post("reset=1", cookie)).Status);  // not from our page
        Assert.Equal(HarvestCardSettings.Default.ToJson().ToJsonString(), Card(await Get(cookie)));  // the default until one is saved

        var saved = await Post("card=" + Uri.EscapeDataString(Valid), cookie, own);
        Assert.Equal(200, saved.Status);
        var expected = HarvestCardSettings.Parse(Valid)!.ToJson().ToJsonString();
        Assert.Equal(expected, Card(saved));
        Assert.Equal(expected, Card(await Get(cookie)));
        Assert.Equal(["weight", "species", "date"], state.Store.HarvestCardOf(ME).Fields);
        Assert.Equal(HarvestCardSettings.Default.Fields, state.Store.HarvestCardOf(other).Fields);  // another account's card is its own

        foreach (var bad in (string[])[With("#102030", "blue"), With("0.25", "2"), With("\"species\"", "\"body_part\""), With("\"mark\":false", "\"mark\":false,\"x\":1"), .. RepeatedKeys])
            Assert.Equal(400, (await Post("card=" + Uri.EscapeDataString(bad), cookie, own)).Status);
        // a body over the small limit is refused before it is read, with a length or chunked, and changes nothing
        async Task<int> Raw(byte[] body, bool chunked)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "http://web.test/account/harvest-card") { Content = new ByteArrayContent(body) };
            request.Headers.Add("Cookie", cookie.Item2);
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            request.Headers.TransferEncodingChunked = chunked;
            using var response = await server.Http.SendAsync(request);
            return (int)response.StatusCode;
        }
        var big = Encoding.ASCII.GetBytes("card=" + new string('a', 9000));
        Assert.Equal(413, await Raw(big, chunked: false));
        Assert.Equal(413, await Raw(big, chunked: true));
        Assert.Equal(400, (await Post("", cookie, own)).Status);
        Assert.Equal(400, (await Post("reset=0", cookie, own)).Status);
        Assert.Equal(expected, Card(await Get(cookie)));  // a refused card changes nothing

        Assert.Equal(200, (await Post("reset=1", cookie, own)).Status);
        Assert.Equal(HarvestCardSettings.Default.ToJson().ToJsonString(), Card(await Get(cookie)));
    }
}
