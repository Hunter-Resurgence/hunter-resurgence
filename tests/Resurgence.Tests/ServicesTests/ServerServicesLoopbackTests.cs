using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.ServicesTests;

/// <summary>Server-backed services against a real HTTP server on 127.0.0.1: what goes over the wire (method, path, session cookie, the header of a page of the server, the form) and what each answer becomes.</summary>
[Trait("Category", "Integration")]
public class ServerServicesLoopbackTests
{
    static ServerCookie Cookie(string? session = "secret") => new() { Value = session };

    [Fact]
    public async Task ABuyIsAMarkedFormOfTheWalletAndTheItemAndARefusedOneFails()
    {
        using var server = new Loopback(r => r.Path != "/account/buy" ? (404, "{}") : r.Body.StartsWith("id=1&", StringComparison.Ordinal) ? (200, """{"status":"bought","ems":15}""") : (409, """{"status":"refused"}"""));
        var store = new ServerStoreService(server.Client(), Cookie(), new ServerCache<ServerStore>(), new MockInventoryService(), NullLogger<ServerStoreService>.Instance);

        Assert.True((await store.BuyAsync(1, bundle: false, gms: true, count: 3)).Ok);
        Assert.Equal(Result.Fail("Store.Oops"), await store.BuyAsync(2, bundle: true, gms: false));

        Assert.Equal(["id=1&count=3&bundle=0&wallet=SILVER", "id=2&count=1&bundle=1&wallet=GOLD"], server.Requests.Select(r => r.Body));
        Assert.All(server.Requests, r => Assert.Equal((HttpMethod.Post, "hr_session=secret", true), (r.Method, r.Cookie, r.Marked)));
    }

    [Fact]
    public async Task ARenameIsAppliedByTheServerAndTellsThePagesAndATakenNameIsNot()
    {
        using var server = new Loopback(r => r.Path != "/account/rename" ? (404, "{}") : r.Body.Contains("handle=Taken", StringComparison.Ordinal) ? (409, """{"status":"taken"}""") : (200, """{"status":"ok","applied":true,"nextAt":1900000000}"""));
        var account = new ServerAccountService(server.Client(), Cookie(), new MockAccountService(), NullLogger<ServerAccountService>.Instance);
        var changed = 0;
        account.Changed += () => changed++;

        var taken = await account.RenameAsync("Taken_Name", check: true);
        var applied = await account.RenameAsync("Fresh_Name", check: false);

        Assert.Equal(("taken", false), (taken.Status, taken.Applied));
        Assert.Equal(("ok", true, DateTimeOffset.FromUnixTimeSeconds(1900000000)), (applied.Status, applied.Applied, applied.NextAt!.Value));
        Assert.Equal(1, changed);
        Assert.Equal(["handle=Taken_Name&check=1", "handle=Fresh_Name"], server.Requests.Select(r => r.Body));
    }

    [Fact]
    public async Task ALoadoutWithoutItemsIsReadAsEmptyAndOneThatDoesNotSayIsNot()
    {
        using var server = new Loopback(_ => (200, """[{"id": 1, "name": "Bare", "items": []}, {"id": 2, "name": "Kit", "items": [{"slot_id": 2, "item_id": 5, "item_guid": null}]}, {"id": 3, "name": "Old"}]"""));
        var servers = new ServerServersService(server.Client(), Cookie(), new ServerCache<ServerLaunchCatalogue>(), new BareBridge(), new MockGameSettingsService(NullLogger<MockGameSettingsService>.Instance), new MockAddonsService(), NullLogger<ServerServersService>.Instance);

        Assert.Equal([new(1, "Bare", Empty: true), new(2, "Kit"), new(3, "Old")], await servers.LoadoutsAsync());
    }

    [Fact]
    public async Task AStartIsALaunchFormOfTheServerAndItsAddressGoesToTheLauncher()
    {
        using var server = new Loopback(r => r.Path == "/auth/launch" ? (200, """{"url": "https://game.test/launch/session"}""") : (404, "{}"));
        var bridge = new BareBridge();
        var servers = new ServerServersService(server.Client(), Cookie(), new ServerCache<ServerLaunchCatalogue>(), bridge, new MockGameSettingsService(NullLogger<MockGameSettingsService>.Instance), new MockAddonsService(), NullLogger<ServerServersService>.Instance);

        Assert.True((await servers.StartSingleAsync(2, -77, 30, 1)).Ok);

        Assert.Equal(["https://game.test/launch/session"], bridge.Started);
        var launch = Assert.Single(server.Requests);
        Assert.StartsWith("reserve=2&tent=77&time=30&loadout=1&lang=", launch.Body);
        Assert.Equal((HttpMethod.Post, "hr_session=secret", true), (launch.Method, launch.Cookie, launch.Marked));
    }

    [Theory]
    [InlineData("password", "Join.WrongPassword")]
    [InlineData("full", "Join.Full")]
    [InlineData("not_allowed", "Join.NotAllowed")]
    [InlineData("something_else", "Launch.Failed")]
    public async Task AJoinTheServerRefusesFailsWithTheReasonAndStartsNothing(string reason, string key)
    {
        using var server = new Loopback(_ => (400, $$"""{"error": "{{reason}}"}"""));
        var bridge = new BareBridge();
        var servers = new ServerServersService(server.Client(), Cookie(), new ServerCache<ServerLaunchCatalogue>(), bridge, new MockGameSettingsService(NullLogger<MockGameSettingsService>.Instance), new MockAddonsService(), NullLogger<ServerServersService>.Instance);

        Assert.Equal(Result.Fail(key), await servers.JoinAsync(7, 101, "guess", 1));

        Assert.Empty(bridge.Started);
        Assert.StartsWith("mp=join&network_id=7&lodge=101&loadout=1&password=guess&lang=", server.Requests[0].Body);
    }

    [Fact]
    public async Task TheSessionIsReadAtMeAndSigningOutPostsTheSignOutAndForgetsTheCookie()
    {
        var cookie = Cookie("abc");
        using var server = new Loopback(r => (r.Method.Method, r.Path) switch
        {
            ("GET", "/auth/me") => (200, """{"userId": 1, "handle": "Hunter01", "hunterscore": 74, "avatar": null, "timeZone": "Europe/Paris", "dateFormat": "dd/MM/yyyy", "timeFormat": "h:mm tt"}"""),
            ("POST", "/auth/signout") => (204, ""),
            _ => (404, "{}"),
        });
        var session = new ServerSessionService(server.Client(), cookie, NullLogger.Instance);
        var changed = 0;
        session.Changed += () => changed++;

        var current = (await session.CurrentAsync())!;
        await session.SignOutAsync();

        Assert.Equal(("Hunter01", 74, "Europe/Paris", "dd/MM/yyyy", "h:mm tt"), (current.Handle, current.HunterScore, current.TimeZone, current.DateFormat, current.TimeFormat));
        Assert.Equal(["GET /auth/me", "POST /auth/signout"], server.Requests.Select(r => $"{r.Method} {r.Path}"));
        Assert.Equal([false, true], server.Requests.Select(r => r.Marked));
        Assert.Null(cookie.Value);
        Assert.Equal(1, changed);
        Assert.Null(await session.CurrentAsync());
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task AFriendRequestAndTheListGoThroughTheServerAndAnUnknownHandleFails()
    {
        using var server = new Loopback(r => (r.Method.Method, r.Path) switch
        {
            ("POST", "/account/friends/add") when r.Body == "handle=Ranger_Test" => (200, "{}"),
            ("GET", "/account/friends") => (200, """{"friends": [{"handle": "Ranger_Test", "online": true, "avatar": null}], "requests": [], "pending": [{"handle": "Moss_Walker"}]}"""),
            _ => (404, "{}"),
        });
        var friends = new ServerFriendsService(server.Client(), Cookie(), NullLogger<ServerFriendsService>.Instance);

        Assert.True((await friends.SendRequestAsync("Ranger_Test")).Ok);
        Assert.Equal(Result.Fail("Store.Oops"), await friends.SendRequestAsync("Nobody"));
        Assert.Equal([("Ranger_Test", true)], (await friends.FriendsAsync()).Select(f => (f.Handle, f.Online)));
        Assert.Equal(["Moss_Walker"], await friends.PendingAsync());
    }

    [Fact]
    public async Task AReferralCodeTheServerRefusesIsTheReasonsKeyAndTheSessionItRefusesIsDropped()
    {
        var cookie = Cookie("old");
        using var server = new Loopback(r => r.Body.Contains("OWN", StringComparison.Ordinal) ? (409, """{"status": "own"}""") : (401, """{"status": "signed_out"}"""));
        var referral = new ServerReferralService(server.Client(), cookie, NullLogger<ServerReferralService>.Instance);

        Assert.Equal(Result<ReferralEntered>.Fail("Referral.Error.own"), await referral.EnterAsync("OWN"));
        Assert.Equal("old", cookie.Value);
        Assert.Equal(Result<ReferralEntered>.Fail("Referral.Error.failed"), await referral.EnterAsync("CODE"));

        Assert.Null(cookie.Value);
        Assert.Equal("""{"code":"OWN"}""", server.Requests[0].Body);
    }
}
