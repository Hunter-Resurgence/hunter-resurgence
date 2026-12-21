using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The harvest card's settings (#1961): what the server accepts, keeps per account and gives back, and the default card's contrast.</summary>
public class HarvestCardTests : StateTestBase
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    const string Valid = """{"fields":["weight","species","date"],"place":"free","colors":{"bg":"#102030","fg":"#FFFFFF","accent":"#ff8800"},"opacity":0.25,"size":0.025,"mark":false}""";

    // the same card as it was saved before #1994: a stored card in this shape is still read, a save in it is refused
    static readonly string Legacy = Valid.Replace("\"free\"", "\"top-band\"").Replace("0.025", "\"large\"");

    static string With(string from, string to) => Valid.Replace(from, to);

    [Fact]
    public void ACardKeepsItsFieldsInOrderAndItsColoursInLowerCase()
    {
        var card = HarvestCardSettings.Parse(Valid)!;
        Assert.Equal(["weight", "species", "date"], card.Fields);
        Assert.Equal(("free", "#ffffff", 0.25, 0.025, false), (card.Place, card.Colors.Fg, card.Opacity, card.Size, card.Mark));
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
    [InlineData("\"free\"", "\"middle\"")]
    [InlineData("0.025", "\"huge\"")]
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
        With("\"size\":0.025", "\"size\":0.025,\"size\":0.02"),
        With("\"bg\":\"#102030\"", "\"bg\":\"#102030\",\"bg\":\"#000000\""),
    ];

    [Fact]
    public void ARepeatedKeyIsRefused() => Assert.All(RepeatedKeys, json => Assert.Null(HarvestCardSettings.Parse(json)));

    // a card saved before #1994 is the same card now: each corner and band, each size name, the layout its place implied, nothing else changed
    [Theory]
    [InlineData("bottom-left", "free", 0.0, 1.0, "column")]
    [InlineData("bottom-right", "free", 1.0, 1.0, "column")]
    [InlineData("top-left", "free", 0.0, 0.0, "column")]
    [InlineData("top-right", "free", 1.0, 0.0, "column")]
    [InlineData("top-band", "band", 0.0, 0.0, "lines")]
    [InlineData("bottom-band", "band", 0.0, 1.0, "lines")]
    public void AnOldPlaceIsTheSameCardInTheNewValues(string old, string place, double x, double y, string layout)
    {
        var card = HarvestCardSettings.Parse(Legacy.Replace("\"top-band\"", $"\"{old}\""), stored: true)!;
        Assert.Equal((place, layout), (card.Place, card.Layout));
        if (place == "free") Assert.Equal((x, y), (card.X, card.Y));
        // the old look: no extra spacing, the padding and rounding of before, the species alone in the accent colour
        Assert.Equal((0.0, 0.8, 0.5, false), (card.Gap, card.Pad, card.Radius, card.Shadow));
        Assert.Empty(card.Bare);
        Assert.Equal(["species"], card.Accented);
    }

    [Theory]
    [InlineData("small", 0.0155)]
    [InlineData("medium", 0.0195)]
    [InlineData("large", 0.025)]
    public void AnOldSizeNameIsItsFractionOfThePicturesWidth(string name, double size) => Assert.Equal(size, HarvestCardSettings.Parse(Legacy.Replace("\"large\"", $"\"{name}\""), stored: true)!.Size);

    [Fact]
    public void ACardKeepsItsNewValuesAndWritesThemAllBack()
    {
        var json = With("\"size\":0.025", "\"size\":0.0333").Replace("\"mark\":false", "\"mark\":false,\"x\":0.25,\"y\":0.75,\"layout\":\"line\",\"gap\":1.5,\"pad\":2,\"radius\":0,\"shadow\":true,\"bare\":[\"date\",\"weight\"],\"accented\":[\"date\"]");
        var card = HarvestCardSettings.Parse(json)!;
        Assert.Equal(("free", 0.25, 0.75, "line", 0.0333, 1.5, 2.0, 0.0, true), (card.Place, card.X, card.Y, card.Layout, card.Size, card.Gap, card.Pad, card.Radius, card.Shadow));
        Assert.Equal(["date", "weight"], card.Bare);
        Assert.Equal(["date"], card.Accented);
        Assert.Equal(card.ToJson().ToJsonString(), HarvestCardSettings.Parse(card.ToJson().ToJsonString())!.ToJson().ToJsonString());
        Assert.Equal([], HarvestCardSettings.Parse(json.Replace("[\"date\"]}", "[]}"))!.Accented);  // none in the accent colour is a card too
    }

    // every range's ends are allowed; a step past them, a value of the wrong type, an unknown name, a key twice are refused
    const string Ends = """{"fields":["species"],"place":"free","x":0,"y":0,"layout":"line","colors":{"bg":"#000000","fg":"#ffffff","accent":"#ffd24a"},"opacity":1,"size":0.01,"gap":0,"pad":0,"radius":0,"shadow":true,"bare":[],"accented":[],"mark":true}""";

    static string Set(string key, string value)
    {
        var o = JsonNode.Parse(Ends)!.AsObject();
        o[key] = JsonNode.Parse(value);
        return o.ToJsonString();
    }

    [Theory]
    [InlineData("x", "0"), InlineData("x", "1"), InlineData("y", "0"), InlineData("y", "1"), InlineData("size", "0.01"), InlineData("size", "0.05"), InlineData("gap", "0"), InlineData("gap", "3"),
     InlineData("pad", "0"), InlineData("pad", "3"), InlineData("radius", "0"), InlineData("radius", "2"), InlineData("layout", "\"lines\""), InlineData("layout", "\"column\""), InlineData("place", "\"band\"")]
    public void TheEndsOfEveryRangeAreAllowed(string key, string value) => Assert.NotNull(HarvestCardSettings.Parse(Set(key, value)));

    [Theory]
    [InlineData("x", "-0.001"), InlineData("x", "1.001"), InlineData("y", "-0.001"), InlineData("y", "1.001"), InlineData("size", "0.0099"), InlineData("size", "0.0501"), InlineData("size", "0"), InlineData("size", "\"huge\""),
     InlineData("gap", "-0.01"), InlineData("gap", "3.01"), InlineData("pad", "-0.01"), InlineData("pad", "3.01"), InlineData("radius", "-0.01"), InlineData("radius", "2.01"),
     InlineData("x", "\"0\""), InlineData("x", "null"), InlineData("size", "null"), InlineData("layout", "\"grid\""), InlineData("layout", "1"), InlineData("shadow", "1"), InlineData("shadow", "\"true\""),
     InlineData("bare", "[\"body_part\"]"), InlineData("bare", "[\"date\",\"date\"]"), InlineData("bare", "\"date\""), InlineData("accented", "[7]"), InlineData("accented", "[\"species\",\"score\",\"weapon\",\"distance\",\"organs\",\"shooter\",\"reserve\",\"date\",\"weight\",\"date\"]")]
    public void ANewValueOutOfItsRangeOrTypeIsRefused(string key, string value) => Assert.Null(HarvestCardSettings.Parse(Set(key, value)));

    [Fact]
    public void AnUnknownNewKeyOrANewKeyTwiceIsRefused()
    {
        Assert.Null(HarvestCardSettings.Parse(Ends.Replace("\"gap\":0", "\"gap\":0,\"z\":1")));
        Assert.Null(HarvestCardSettings.Parse(Ends.Replace("\"gap\":0", "\"gap\":0,\"gap\":1")));
        Assert.Equal(["species"], HarvestCardSettings.Parse(Ends.Replace("\"accented\":[],", ""))!.Accented);  // an optional key may be left out: it is today's behaviour
    }

    // a stored card in the old shape is read; saved in it, it is refused (an old launcher or a stale page must fail visibly, not overwrite the card)
    [Fact]
    public void AnOldShapeIsReadFromTheStoreAndRefusedOnASave()
    {
        Assert.NotNull(HarvestCardSettings.Parse(Legacy, stored: true));
        Assert.Null(HarvestCardSettings.Parse(Legacy));
        Assert.Null(HarvestCardSettings.Parse(Valid.Replace("\"free\"", "\"top-left\"")));
        Assert.Null(HarvestCardSettings.Parse(Valid.Replace("0.025", "\"large\"")));
        Assert.NotNull(HarvestCardSettings.Parse(Valid));
    }

    [Fact]
    public void AnOutOfRangePositionNextToAnOldPlaceIsRefused() =>
        Assert.Null(HarvestCardSettings.Parse(Legacy.Replace("\"top-band\"", "\"top-left\",\"x\":2"), stored: true));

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
    public void TheDefaultCardIsOneLineAcrossTheTopAndTheWebsiteAndTheLauncherKnowTheSameLists()
    {
        Assert.Equal(["species", "score", "weapon", "distance", "date"], HarvestCardSettings.Default.Fields);
        Assert.Equal(("band", 0.0, "line", true), (HarvestCardSettings.Default.Place, HarvestCardSettings.Default.Y, HarvestCardSettings.Default.Layout, HarvestCardSettings.Default.Mark));
        Assert.Equal(Resurgence.Services.HarvestCardSettings.FieldKeys, HarvestCardSettings.FieldKeys);
        Assert.Equal(Resurgence.Services.HarvestCardSettings.Places, HarvestCardSettings.Places);
        Assert.Equal(Resurgence.Services.HarvestCardSettings.Layouts, HarvestCardSettings.Layouts);
        Assert.Equal((Resurgence.Services.HarvestCardSettings.SizeMin, Resurgence.Services.HarvestCardSettings.SizeMax, Resurgence.Services.HarvestCardSettings.GapMax, Resurgence.Services.HarvestCardSettings.PadMax, Resurgence.Services.HarvestCardSettings.RadiusMax),
                     (HarvestCardSettings.SizeMin, HarvestCardSettings.SizeMax, HarvestCardSettings.GapMax, HarvestCardSettings.PadMax, HarvestCardSettings.RadiusMax));
        var pages = Resurgence.Services.HarvestCardSettings.Default;
        var server = HarvestCardSettings.Default;
        Assert.Equal(server.Fields, pages.Fields);
        Assert.Equal((server.Place, server.X, server.Y, server.Layout, server.Colors.Bg, server.Colors.Fg, server.Colors.Accent, server.Opacity, server.Size, server.Gap, server.Pad, server.Radius, server.Shadow, server.Mark),
                     (pages.Place, pages.X, pages.Y, pages.Layout, pages.Colors.Bg, pages.Colors.Fg, pages.Colors.Accent, pages.Opacity, pages.Size, pages.Gap, pages.Pad, pages.Radius, pages.Shadow, pages.Mark));
        Assert.Equal(server.Bare, pages.Bare);
        Assert.Equal(server.Accented, pages.Accented);
        // the editor's quick starts are cards the server reads as they are
        foreach (var (name, p) in Resurgence.Services.HarvestCardSettings.Presets)
        {
            var read = HarvestCardSettings.Parse(With("\"free\"", $"\"{p.Place}\",\"x\":{p.X},\"y\":{p.Y},\"layout\":\"{p.Layout}\""))!;
            Assert.Equal((p.Place, p.X, p.Y, p.Layout), (read.Place, read.X, read.Y, read.Layout));
        }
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
        // the number 0 may be written 0 or 0.0: compared as values
        static void Same(JsonNode expected, JsonNode actual) => Assert.True(JsonNode.DeepEquals(expected, actual), $"expected {expected.ToJsonString()}, got {actual.ToJsonString()}");
        JsonNode Card(Reply reply) => JsonNode.Parse(reply.Body)!;

        Assert.Equal(401, (await Get()).Status);
        Assert.Equal(401, (await Post("reset=1", own)).Status);
        Assert.Equal(400, (await Post("reset=1", cookie)).Status);  // not from our page
        Same(HarvestCardSettings.Default.ToJson(), Card(await Get(cookie)));  // the default until one is saved

        var saved = await Post("card=" + Uri.EscapeDataString(Valid), cookie, own);
        Assert.Equal(200, saved.Status);
        var expected = HarvestCardSettings.Parse(Valid)!.ToJson();
        Same(expected, Card(saved));
        Same(expected, Card(await Get(cookie)));
        Assert.Equal(["weight", "species", "date"], state.Store.HarvestCardOf(ME).Fields);
        var refused = await Post("card=" + Uri.EscapeDataString(Legacy), cookie, own);  // the old shape: refused, with what to do, and the card is as it was
        Assert.Equal(400, refused.Status);
        Assert.Contains("old format", Encoding.UTF8.GetString(refused.Body));
        Same(expected, Card(await Get(cookie)));
        using (var con = state.Store.Open()) con.Exec("UPDATE accounts SET harvest_card = ? WHERE id = ?", Legacy, ME);  // a card kept before #1994
        Assert.Equal(("band", 0.025), (state.Store.HarvestCardOf(ME).Place, state.Store.HarvestCardOf(ME).Size));
        Assert.Equal(200, (await Post("card=" + Uri.EscapeDataString(Valid), cookie, own)).Status);
        Assert.Equal(HarvestCardSettings.Default.Fields, state.Store.HarvestCardOf(other).Fields);  // another account's card is its own

        foreach (var bad in (string[])[With("#102030", "blue"), With("0.25", "2"), With("\"species\"", "\"body_part\""), With("\"mark\":false", "\"mark\":false,\"font\":1"), .. RepeatedKeys])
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
        Same(expected, Card(await Get(cookie)));  // a refused card changes nothing

        Assert.Equal(200, (await Post("reset=1", cookie, own)).Status);
        Same(HarvestCardSettings.Default.ToJson(), Card(await Get(cookie)));
    }
}
