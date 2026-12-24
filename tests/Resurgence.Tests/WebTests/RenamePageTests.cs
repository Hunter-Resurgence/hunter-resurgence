using System.Globalization;
using System.Net;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
using Resurgence.Ui.Modals;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

/// <summary>Settings → Name (#1268): the player renames himself; the name is checked as he types, a confirmation says when the next change is possible, and the reasons the server gives are shown in his language.</summary>
public sealed class RenamePageTests : UiContext
{
    sealed class Fake(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Seen.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            return answer(request, body);
        }
    }

    static HttpResponseMessage Json(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    const long Aug = 1_785_000_000;  // 2026-07-25

    public RenamePageTests() => CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");

    Fake Serve(string state, Func<string, (HttpStatusCode, string)>? post = null)
    {
        var fake = new Fake((request, body) => request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/account/rename" ? Json(HttpStatusCode.OK, state)
            : request.RequestUri!.AbsolutePath == "/account/rename" && post is not null ? post(body) is var (code, text) ? Json(code, text) : throw new InvalidOperationException()
            : Json(HttpStatusCode.OK, "{}"));
        Services.AddSingleton<IAccountService>(new ServerAccountService(new HttpClient(fake) { BaseAddress = new Uri("http://server.test") }, new ServerCookie { Value = "abc" }, new MockAccountService(), NullLogger<ServerAccountService>.Instance));
        return fake;
    }

    IRenderedComponent<Settings> Open()
    {
        Services.GetRequiredService<HostMode>().Live = true;
        return Render<Settings>(p => p.Add(s => s.Tab, "name"));
    }

    [Fact]
    public void ThePageShowsTheNameTheCooldownAndTheFormerNameTheServerSays()
    {
        Serve($$"""{"handle":"Fox","cooldownDays":30,"nextAt":{{DateTimeOffset.UtcNow.AddDays(12).ToUnixTimeSeconds()}},"blocked":null,"formerly":"Vixen"}""");
        var cut = Open();
        cut.WaitForAssertion(() => Assert.Equal("Fox", cut.Find("#name-current").TextContent));
        Assert.Contains("30 days", cut.Find("p.info").TextContent);
        Assert.Equal("Your old name, Vixen, is still reserved for you.", cut.Find("#name-formerly").TextContent);
        Assert.StartsWith("You can change your name again on ", cut.Find("#name-wait").TextContent);
        Assert.Empty(cut.FindAll("#name-blocked"));
        Assert.Equal(["Avatar", "Name", "Multiplayer bans", "Profile settings", "Signed-in devices", "Add-ons"], cut.FindAll("nav.menu li a").Select(a => a.TextContent.Trim()));
        Assert.True(cut.Find("#rename").HasAttribute("disabled"));  // nothing typed yet
    }

    // the date the next change is possible is on the player's clock, naming its offset (#936, Fmt.ClockLong)
    [Fact]
    public void TheDateOfTheNextChangeIsInThePlayersTimeZone()
    {
        Serve("""{"handle":"Fox","cooldownDays":30,"nextAt":1900000000,"blocked":null,"formerly":null}""");  // 2030-03-17 17:46 UTC
        Services.GetRequiredService<HostMode>().Live = true;
        var cut = Render<Settings>(p => p.Add(s => s.Tab, "name").AddCascadingValue("Zone", TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris")));
        cut.WaitForAssertion(() => Assert.Equal("You can change your name again on 2030-03-17, 18:46 UTC+1.", cut.Find("#name-wait").TextContent));
    }

    [Theory]
    [InlineData("hunt", "A hunt is open and the game holds your name. Close the game first, then try again.")]
    [InlineData("banned", "This account cannot change its name.")]
    [InlineData("claim", "Your old profile is waiting for review. You can change your name once it is decided.")]
    public void AReasonThatHoldsBeforeAnyNameIsTypedIsShownAndTheFieldIsOff(string blocked, string text)
    {
        Serve($$"""{"handle":"Fox","cooldownDays":30,"nextAt":null,"blocked":"{{blocked}}","formerly":null}""");
        var cut = Open();
        cut.WaitForAssertion(() => Assert.Equal(text, cut.Find("#name-blocked").TextContent));
        Assert.True(cut.Find("#new-name").HasAttribute("disabled"));
        Assert.Empty(cut.FindAll("#name-wait, #name-formerly"));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"status":"ok","handle":"Wolf","applied":false}""", "This name is free.", false)]
    [InlineData(HttpStatusCode.Conflict, """{"status":"taken"}""", "This name is taken.", true)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"status":"rate_limited"}""", "Too many tries. Try again later.", true)]
    [InlineData(HttpStatusCode.Conflict, """{"status":"same"}""", "This is already your name.", true)]
    [InlineData(HttpStatusCode.BadRequest, """{"status":"invalid"}""", "A name has 3 to 30 letters, digits, - or _ and starts with a letter or a digit.", true)]
    [InlineData(HttpStatusCode.Conflict, """{"status":"cooldown","until":1900000000}""", "You can change your name again on 2030-03-17, 17:46 UTC.", true)]
    public void TheTypedNameIsCheckedWithTheServerAndTheReasonIsShown(HttpStatusCode code, string reply, string text, bool refused)
    {
        var fake = Serve("""{"handle":"Fox","cooldownDays":30,"nextAt":null,"blocked":null,"formerly":null}""", _ => (code, reply));
        var cut = Open();
        cut.WaitForAssertion(() => Assert.Equal("Fox", cut.Find("#name-current").TextContent));
        cut.Find("#new-name").Input("Wolf");
        cut.WaitForAssertion(() => Assert.Equal(text, cut.Find("#new-name-note").TextContent), TimeSpan.FromSeconds(5));
        Assert.Equal(("POST", "/account/rename", "handle=Wolf&check=1"), fake.Seen.Where(s => s.Method == HttpMethod.Post).Select(s => (s.Method.Method, s.Path, s.Body)).Single());
        Assert.Equal(refused, cut.Find("#new-name").HasAttribute("aria-invalid"));
        Assert.Equal(refused, cut.Find("#rename").HasAttribute("disabled"));
    }

    [Fact]
    public void RenamingAsksFirstSaysWhenTheNextChangeIsPossibleAndShowsTheNewName()
    {
        var renamed = false;
        var next = Aug + 30 * 86400;
        var fake = new Fake((request, body) =>
        {
            if (request.Method == HttpMethod.Get)
                return Json(HttpStatusCode.OK, renamed ? $$"""{"handle":"Wolf","cooldownDays":30,"nextAt":{{next}},"blocked":null,"formerly":"Fox"}"""
                    : """{"handle":"Fox","cooldownDays":30,"nextAt":null,"blocked":null,"formerly":null}""");
            if (body.EndsWith("&check=1")) return Json(HttpStatusCode.OK, """{"status":"ok","applied":false}""");
            renamed = true;
            return Json(HttpStatusCode.OK, $$"""{"status":"ok","handle":"Wolf","applied":true,"nextAt":{{next}}}""");
        });
        Services.AddSingleton<IAccountService>(new ServerAccountService(new HttpClient(fake) { BaseAddress = new Uri("http://server.test") }, new ServerCookie { Value = "abc" }, new MockAccountService(), NullLogger<ServerAccountService>.Instance));
        var modal = Services.GetRequiredService<ModalService>();
        var cut = Open();
        cut.WaitForAssertion(() => Assert.Equal("Fox", cut.Find("#name-current").TextContent));
        cut.Find("#new-name").Input(" Wolf ");
        cut.WaitForAssertion(() => Assert.False(cut.Find("#rename").HasAttribute("disabled")), TimeSpan.FromSeconds(5));

        cut.Find("#rename").Click();
        cut.WaitForAssertion(() => Assert.NotNull(modal.Parameters));  // the question opens after the click handler runs
        var text = (string)modal.Parameters!["Text"]!;
        Assert.StartsWith("Change your name to Wolf? You will be able to change it again on ", text);
        Assert.DoesNotContain(fake.Seen, s => s.Method == HttpMethod.Post && !s.Body.EndsWith("&check=1"));  // nothing is renamed before the answer
        ((TaskCompletionSource<bool>)modal.Parameters["Answer"]!).SetResult(true);

        cut.WaitForAssertion(() => Assert.Equal("Wolf", cut.Find("#name-current").TextContent));
        Assert.Equal("handle=Wolf", fake.Seen.Last(s => s.Method == HttpMethod.Post).Body);  // the form's spaces are not sent
        Assert.StartsWith("Your name is now Wolf. You can change it again on ", cut.Find("#name-done").TextContent);
        Assert.Equal("Wolf", cut.Find("nav.menu h3").TextContent);  // the menu's heading follows
        Assert.Equal("", cut.Find("#new-name").GetAttribute("value"));
    }

    [Fact]
    public void ANoToTheConfirmationRenamesNothing()
    {
        var fake = Serve("""{"handle":"Fox","cooldownDays":30,"nextAt":null,"blocked":null,"formerly":null}""", _ => (HttpStatusCode.OK, """{"status":"ok","applied":false}"""));
        var modal = Services.GetRequiredService<ModalService>();
        var cut = Open();
        cut.WaitForAssertion(() => Assert.Equal("Fox", cut.Find("#name-current").TextContent));
        cut.Find("#new-name").Input("Wolf");
        cut.WaitForAssertion(() => Assert.False(cut.Find("#rename").HasAttribute("disabled")), TimeSpan.FromSeconds(5));
        cut.Find("#rename").Click();
        cut.WaitForAssertion(() => Assert.NotNull(modal.Parameters));  // the question opens after the click handler runs
        ((TaskCompletionSource<bool>)modal.Parameters!["Answer"]!).SetResult(false);
        Assert.Equal(["handle=Wolf&check=1"], fake.Seen.Where(s => s.Method == HttpMethod.Post).Select(s => s.Body));
        Assert.Equal("Fox", cut.Find("#name-current").TextContent);
    }

    [Fact]
    public void ARenameTheServerRefusesAtTheEndShowsTheReasonAndKeepsTheName()
    {
        var fake = Serve("""{"handle":"Fox","cooldownDays":30,"nextAt":null,"blocked":null,"formerly":null}""",
            body => body.EndsWith("&check=1") ? (HttpStatusCode.OK, """{"status":"ok","applied":false}""") : (HttpStatusCode.Conflict, """{"status":"taken"}"""));  // taken between the check and the click
        var modal = Services.GetRequiredService<ModalService>();
        var cut = Open();
        cut.WaitForAssertion(() => Assert.Equal("Fox", cut.Find("#name-current").TextContent));
        cut.Find("#new-name").Input("Wolf");
        cut.WaitForAssertion(() => Assert.False(cut.Find("#rename").HasAttribute("disabled")), TimeSpan.FromSeconds(5));
        cut.Find("#rename").Click();
        cut.WaitForAssertion(() => Assert.NotNull(modal.Parameters));  // the question opens after the click handler runs
        ((TaskCompletionSource<bool>)modal.Parameters!["Answer"]!).SetResult(true);
        cut.WaitForAssertion(() => Assert.Equal("This name is taken.", cut.Find("#new-name-note").TextContent));
        Assert.Equal("Fox", cut.Find("#name-current").TextContent);
        Assert.Empty(cut.FindAll("#name-done"));
    }
}
