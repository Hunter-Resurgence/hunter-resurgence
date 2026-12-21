using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.ServicesTests;

public class ServerSignInSignupTests
{
    const string Step = """{"step": "handle", "csrf": "tok1", "offer": true, "handle": "Hunter01", "old": "", "error": "taken"}""";

    static ServerSignInService SignIn(HttpClient http, string? login = "L1", string? session = null) =>
        new(http, new ServerCookie { Login = login, Value = session, Host = "site.test" }, NullLogger<ServerSignInService>.Instance);

    static ServerSignupService Signup(HttpClient http, string? session = "abc") =>
        new(http, new ServerCookie { Value = session }, new MockSignupService(), NullLogger<ServerSignupService>.Instance);

    [Fact]
    public async Task ThePendingStepIsReadWithTheLoginCookieAndTheHeaderOfAPage()
    {
        var fake = new Canned(HttpStatusCode.OK, Step);

        var step = await SignIn(fake.Client(), session: "S1").PendingAsync();

        Assert.Equal(new SignInStep("handle", "tok1", true, "Hunter01", "", "taken"), step);
        Assert.Equal((HttpMethod.Get, "/auth/pending", "hr_session=S1; hr_login=L1", true), (fake.Requests[0].Method, fake.Requests[0].Path, fake.Requests[0].Cookie, fake.Requests[0].Marked));
    }

    [Fact]
    public async Task TheOldProfileACardTheServerSentBackWithARefusedFormIsReadIntoTheStep()
    {
        var fake = new Canned(HttpStatusCode.OK, """{"step": "handle", "csrf": "tok1", "offer": true, "handle": "Taken_One", "old": "oldhunter", "error": "taken", "find": {"found": true, "handle": "OldHunter", "hunterscore": 1234, "items": 40, "trophies": 12, "lodges": 3, "skills": true, "skillsEstimated": false, "statistics": true, "achievements": false, "nameFree": true}}""");

        var step = await SignIn(fake.Client()).PendingAsync();

        Assert.Equal(new ArchiveFindJson(true, "OldHunter", 1234, 40, 12, 3, true, true, false, true), step!.Find);
        Assert.Equal(new ArchiveFind("found", new("OldHunter", 1234, 40, 12, 3, true, true, false, true)), step.Find!.ToFind());
        Assert.Null((await SignIn(new Canned(HttpStatusCode.OK, Step).Client()).PendingAsync())!.Find);  // a step without one has none
    }

    [Fact]
    public async Task WithoutASignInInProgressNothingIsAsked()
    {
        var fake = new Canned(HttpStatusCode.OK, Step);

        Assert.Null(await SignIn(fake.Client(), login: null).PendingAsync());

        Assert.Empty(fake.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "not json")]
    public async Task ASignInThatRanOutOfTimeOrAnUnreadableAnswerIsNoStep(HttpStatusCode status, string body) =>
        Assert.Null(await SignIn(new Canned(status, body).Client()).PendingAsync());

    [Fact]
    public async Task TheOldProfileIsLookedUpWithTheLoginCookieTheStepsTokenAndTheTypedName()
    {
        var fake = new Canned(HttpStatusCode.OK, """{"found": true, "handle": "OldHunter", "hunterscore": 1234, "items": 40, "trophies": 12, "lodges": 3, "skills": true, "statistics": true, "achievements": false, "nameFree": true}""");

        var found = await SignIn(fake.Client()).FindAsync("tok1", "old hunter&");

        Assert.Equal(new ArchiveFind("found", new("OldHunter", 1234, 40, 12, 3, true, true, false, true)), found);
        var sent = fake.Requests.Single();
        Assert.Equal((HttpMethod.Post, "/auth/handle/find", "hr_login=L1", true), (sent.Method, sent.Path, sent.Cookie, sent.Marked));
        Assert.Equal("csrf=tok1&old=old+hunter%26", sent.Body);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"found": false}""", "notfound")]
    [InlineData(HttpStatusCode.NotFound, """{"status": "expired"}""", "unavailable")]
    [InlineData(HttpStatusCode.TooManyRequests, """{"status": "limit"}""", "limit")]
    [InlineData(HttpStatusCode.OK, "not json", "unavailable")]
    public async Task AnOldNameThatIsNotThereOrASignInThatRanOutIsNotFound(HttpStatusCode status, string body, string expected) =>
        Assert.Equal(expected, (await SignIn(new Canned(status, body).Client()).FindAsync("tok1", "x")).Status);

    [Fact]
    public async Task WithoutASignInInProgressNothingIsLookedUp()
    {
        var fake = new Canned(HttpStatusCode.OK, "{}");

        Assert.Equal("unavailable", (await SignIn(fake.Client(), login: null).FindAsync("tok1", "x")).Status);

        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task ADownServerIsNoStep() => Assert.Null(await SignIn(new Down().Client()).PendingAsync());

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ABannedStepComesThroughARealServer()
    {
        using var server = new Loopback(r => r.Path == "/auth/pending" && r.Cookie == "hr_login=L1" && r.Marked
            ? (200, """{"step": "banned", "csrf": "", "reason": ""}""") : (404, "{}"));

        var step = await SignIn(server.Client()).PendingAsync();

        Assert.Equal("banned", step!.Step);
    }

    [Fact]
    public async Task TheCarouselHoldsTheAvatarsTheServerOffersAsSlots()
    {
        var fake = new Canned(HttpStatusCode.OK, """{"current": null, "ids": [3, 5, 12], "locked": [], "imported": null}""");

        Assert.Equal(["avatar-3", "avatar-5", "avatar-12"], await Signup(fake.Client()).AvatarsAsync());
        Assert.Equal("/account/avatars", fake.Requests[0].Path);
    }

    [Fact]
    public async Task WithoutASessionOrAnAnswerTheCarouselIsEmpty()
    {
        var fake = new Canned(HttpStatusCode.OK, """{"ids": [3]}""");
        Assert.Empty(await Signup(fake.Client(), session: null).AvatarsAsync());
        Assert.Empty(fake.Requests);
        Assert.Empty(await Signup(new Down().Client()).AvatarsAsync());
    }

    [Fact]
    public async Task TheRestOfTheSignUpScreensIsTheMocks()
    {
        var signup = Signup(new Down().Client());

        Assert.False(await signup.UsernameAvailableAsync("taken_name"));
        Assert.True(await signup.UsernameAvailableAsync("free_name"));
        Assert.NotEmpty(await signup.SuggestNamesAsync());
        Assert.False(await signup.EmailConfirmedAsync());
        Assert.True((await signup.ResendEmailAsync()).Ok);
        Assert.Equal(Result.Fail("Dialog.EmailTaken"), await signup.ChangeEmailAsync("taken@example.com"));
        Assert.True((await signup.ChangeEmailAsync("new@example.com")).Ok);
        Assert.Equal("new@example.com", await signup.EmailAsync());
        Assert.Equal(Result.Fail("Browser.Failed"), await signup.AutoLoginAsync("bad"));
        Assert.True((await signup.AutoLoginAsync("good")).Ok);
        Assert.Equal(Result.Fail("Browser.Failed"), await signup.ConfirmEmailAsync("email", "bad", null, null));
        Assert.True((await signup.ConfirmEmailAsync("email", "123456", null, null)).Ok);
        Assert.Equal(Result.Fail("Browser.Failed"), await signup.SharedDataAsync("bad"));
        Assert.True((await signup.SharedDataAsync(null)).Ok);
    }

    [Fact]
    public async Task TheWebsiteSessionSignsInByThePageLoadSoItsOtherStepsHaveNothingToDo()
    {
        var session = new ServerSessionService(new Canned(HttpStatusCode.Unauthorized, "{}").Client(), new ServerCookie(), NullLogger.Instance);

        Assert.Equal("/discord/link", session.DiscordLinkUrl);
        Assert.Equal(Result.Fail("Signup.P1.Taken"), await session.SetHandleAsync("Hunter01"));
        Assert.True(await session.LicenseAcceptedAsync());
        await session.AcceptLicenseAsync();
    }

    [Fact]
    public async Task StartingIsSignedInOnlyWhileTheServerKnowsTheSession()
    {
        static ServerSessionService Make(HttpStatusCode status, string body, string? cookie) =>
            new(new Canned(status, body).Client(), new ServerCookie { Value = cookie }, NullLogger.Instance);

        Assert.Equal(StartOutcome.LoggedOut, await Make(HttpStatusCode.Unauthorized, "{}", "old").StartAsync());
        Assert.Equal(StartOutcome.LoggedOut, await Make(HttpStatusCode.OK, "{}", null).StartAsync());
        Assert.Equal(StartOutcome.LoggedIn, await Make(HttpStatusCode.OK, """{"handle": "Hunter01", "hunterscore": 5}""", "abc").StartAsync());
    }

    [Fact]
    public async Task ChoosingATimeZonePostsItAsAFormAndTellsThePages()
    {
        var fake = new Canned(HttpStatusCode.OK, "{}");
        var account = new ServerAccountService(fake.Client(), new ServerCookie { Value = "abc" }, new MockAccountService(), NullLogger<ServerAccountService>.Instance);
        var changed = 0;
        account.Changed += () => changed++;

        Assert.True((await account.SetTimeZoneAsync("Europe/Paris")).Ok);

        var seen = Assert.Single(fake.Requests);
        Assert.Equal((HttpMethod.Post, "/account/settings", true, "time_zone=Europe%2FParis"), (seen.Method, seen.Path, seen.Marked, seen.Body));
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task ChoosingADateFormatPostsItAsAFormAndTellsThePages()
    {
        var fake = new Canned(HttpStatusCode.OK, "{}");
        var account = new ServerAccountService(fake.Client(), new ServerCookie { Value = "abc" }, new MockAccountService(), NullLogger<ServerAccountService>.Instance);
        var changed = 0;
        account.Changed += () => changed++;

        Assert.True((await account.SetDateFormatAsync("dd/MM/yyyy")).Ok);

        var seen = Assert.Single(fake.Requests);
        Assert.Equal((HttpMethod.Post, "/account/settings", true, "date_format=dd%2FMM%2Fyyyy"), (seen.Method, seen.Path, seen.Marked, seen.Body));
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task ChoosingATimeFormatPostsItAsAFormAndTellsThePages()
    {
        var fake = new Canned(HttpStatusCode.OK, "{}");
        var account = new ServerAccountService(fake.Client(), new ServerCookie { Value = "abc" }, new MockAccountService(), NullLogger<ServerAccountService>.Instance);
        var changed = 0;
        account.Changed += () => changed++;

        Assert.True((await account.SetTimeFormatAsync("h:mm tt")).Ok);

        var seen = Assert.Single(fake.Requests);
        Assert.Equal((HttpMethod.Post, "/account/settings", true, "time_format=h%3Amm+tt"), (seen.Method, seen.Path, seen.Marked, seen.Body));
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task AChangeToADownServerFailsAndTheHeaderPicturesAreNone()
    {
        var account = new ServerAccountService(new Down().Client(), new ServerCookie { Value = "abc" }, new MockAccountService(), NullLogger<ServerAccountService>.Instance);
        var changed = 0;
        account.Changed += () => changed++;

        Assert.Equal(Result.Fail("Store.Oops"), await account.SetImperialAsync(true));
        Assert.Equal(Result.Fail("Store.Oops"), await account.SetTimeZoneAsync("Europe/Paris"));
        Assert.Equal(new HeaderChoices(null, []), await account.HeaderPicturesAsync());
        Assert.Equal(0, changed);
    }

    [Fact]
    public async Task TheRecruitPageIsStillTheMocks()
    {
        var account = new ServerAccountService(new Down().Client(), new ServerCookie(), new MockAccountService(), NullLogger<ServerAccountService>.Instance);

        var recruiting = await account.RecruitingAsync();

        Assert.NotEmpty(recruiting.Rewards);
        Assert.Empty(recruiting.Recruits);
    }
}
