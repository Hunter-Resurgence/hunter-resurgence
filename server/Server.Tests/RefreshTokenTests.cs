using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The refresh tokens of a launch (#1764): one token per launch, kept alive by use, ended by 24 hours unused or 7 days of age; an older server's tokens retired once at start-up.</summary>
public class RefreshTokenTests : StateTestBase
{
    const long Day = 86400;
    readonly GameTokens tokens;
    readonly long now = Store.Now();

    public RefreshTokenTests()
    {
        state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        state.CreateAccount(9, "nine");
        state.CreateAccount(10, "ten");
        tokens = new GameTokens(state.Store, "game_web.test");
    }

    string? LaunchOf(string token)
    {
        using var con = state.Store.Open();
        return con.Scalar("SELECT launch FROM tokens WHERE hash = ?", Store.Hash(token)) as string;
    }

    long Tokens(long account)
    {
        using var con = state.Store.Open();
        return (long)con.Scalar("SELECT COUNT(*) FROM tokens WHERE account_id = ?", account)!;
    }

    [Fact]
    public void ARefreshInFlightWhenTheCommandLineSignsOutKeepsNoToken()
    {
        var refresh = tokens.Refresh(9, GameTokens.GameScope, Store.NewLaunch());
        var used = tokens.UseRefresh(refresh)!.Value;  // the refresh resolved its token
        new Store(Db).SignOutEverywhere(9);  // another process (the admin command) commits before the new tokens are kept (#1761)
        Assert.Null(tokens.Sign(9, "access", GameTokens.GameScope, Lifetimes.AccessJwt, used.Launch, Store.Credential.OfToken(refresh)));
        Assert.Null(tokens.Renew(refresh, 9, used.Launch));
        Assert.Equal(0, Tokens(9));
        // the other order: kept first, then the sign-out ends it with the rest
        var again = tokens.Refresh(9, GameTokens.GameScope, Store.NewLaunch());
        var access = tokens.Sign(9, "access", GameTokens.GameScope, Lifetimes.AccessJwt, null, Store.Credential.OfToken(again));
        Assert.Equal(9L, state.Store.ResolveToken(access!));
        new Store(Db).SignOutEverywhere(9);
        Assert.Equal(0, Tokens(9));
    }

    [Fact]
    public void ALaunchWhoseCookieSessionEndedMeanwhileGetsNoUrlAndKeepsNoToken()
    {
        var cookie = Store.Credential.OfCookie(state.Store.CreateWebSession(9, TimeSpan.FromDays(30), "web", null, false));
        Assert.NotNull(tokens.LaunchUrl(9, null, "en_US", cookie, out _));
        Assert.Equal(3, Tokens(9));  // session, access, refresh
        new Store(Db).SignOutEverywhere(9);
        Assert.Equal(0, Tokens(9));
        Assert.Null(tokens.LaunchUrl(9, null, "en_US", cookie, out _));
        Assert.Null(state.Store.CreateTokenUnder(cookie, 9, Lifetimes.Session));
        Assert.Equal(0, Tokens(9));
    }

    (long Created, long Expires) Row(string token)
    {
        using var con = state.Store.Open();
        var row = con.Rows("SELECT created_ts, expires_ts FROM tokens WHERE hash = ?", Store.Hash(token))[0];
        return ((long)row[0], (long)row[1]);
    }

    /// <summary>Make the token look created <paramref name="age"/> seconds ago, ending <paramref name="ends"/> seconds from now.</summary>
    void Age(string token, long age, long ends)
    {
        using var con = state.Store.Open();
        con.Exec("UPDATE tokens SET created_ts = ?, expires_ts = ? WHERE hash = ?", now - age, now + ends, Store.Hash(token));
    }

    long LiveRefreshTokens(long account)
    {
        using var con = state.Store.Open();
        return (long)con.Scalar("SELECT COUNT(*) FROM tokens WHERE account_id = ? AND idle_s IS NOT NULL AND expires_ts > ?", account, now)!;
    }

    [Fact]
    public void TestEveryTokenOfALaunchCarriesItsLaunchAndARefreshCarriesItToTheAccessTokens()
    {
        var one = tokens.Launch(9);
        var (access, refresh, session) = ((string)one["access_token"]!, (string)one["refresh_token"]!, (string)one["session"]!);
        Assert.Matches("^[0-9a-f]{16}$", LaunchOf(refresh)!);
        Assert.Equal(LaunchOf(refresh), LaunchOf(access));
        Assert.Equal(LaunchOf(refresh), LaunchOf(session));
        Assert.NotEqual(LaunchOf(refresh), LaunchOf((string)tokens.Launch(9)["refresh_token"]!));  // one id per launch

        // a multiplayer start makes the session first: the launch is put on it
        var hosted = state.Store.CreateToken(9, Lifetimes.Session);
        Assert.Null(LaunchOf(hosted));
        var two = tokens.Launch(9, hosted);
        Assert.Equal(hosted, (string)two["session"]!);
        Assert.Equal(LaunchOf((string)two["refresh_token"]!), LaunchOf(hosted));

        // the launch URL: the same three tokens
        var url = tokens.LaunchUrl(9);
        var parts = url.Split('/');
        var (urlSession, urlAccess, urlRefresh) = (parts[3], parts[7], parts[9]);
        Assert.NotNull(LaunchOf(urlRefresh));
        Assert.Equal(LaunchOf(urlRefresh), LaunchOf(urlSession));
        Assert.Equal(LaunchOf(urlRefresh), LaunchOf(urlAccess));

        // what a refresh or a renewal hands out carries the launch of the refresh token that asked
        Assert.Equal(LaunchOf(urlRefresh), tokens.UseRefresh(urlRefresh)?.Launch);
        Assert.Equal(LaunchOf(urlRefresh), LaunchOf(tokens.Access(9, 4, LaunchOf(urlRefresh))));
        var renewed = (string)tokens.Renew(refresh, 9, state.Store.UseRefreshToken(refresh)?.Launch)["access_token"]!;
        Assert.Equal(LaunchOf(refresh), LaunchOf(renewed));
        Assert.NotNull(LaunchOf(renewed));
    }

    [Fact]
    public void TestRefreshingAHundredTimesLeavesTheLiveRefreshTokensAtOne()
    {
        var urlRefresh = tokens.LaunchUrl(9).Split('/')[9];
        var old = (string)tokens.Launch(9)["refresh_token"]!;
        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(9L, tokens.UseRefresh(urlRefresh)?.Account);  // the game presents the token it was given
            Assert.Equal(9L, state.Store.UseRefreshToken(old)?.Account);
        }
        Assert.Equal(2, LiveRefreshTokens(9));  // one per launch, never one per refresh
    }

    [Fact]
    public void TestARefreshTokenSlidesByUseAndNeverPastItsSeventhDay()
    {
        string Fresh() => (string)tokens.Launch(9)["refresh_token"]!;

        // used a day ago, not since: ended (its row says when)
        var idle = Fresh();
        Age(idle, 3600, -1);
        Assert.Null(state.Store.UseRefreshToken(idle));
        Assert.Null(state.Store.ResolveToken(idle));

        // within the limits: a use keeps it live for another 24 hours
        var inUse = Fresh();
        Age(inUse, 5 * Day, 60);
        Assert.Equal(9L, state.Store.UseRefreshToken(inUse)?.Account);
        Assert.InRange(Row(inUse).Expires, now + Day - 5, now + Day + 5);
        Assert.Equal(9L, state.Store.ResolveToken(inUse));

        // close to its seventh day: kept live, but only to that day
        var late = Fresh();
        Age(late, 6 * Day + Day / 2, 60);
        Assert.NotNull(state.Store.UseRefreshToken(late));
        Assert.Equal(Row(late).Created + 7 * Day, Row(late).Expires);

        // older than 7 days: refused although its row still says live
        var old = Fresh();
        Age(old, 7 * Day + 5, 3600);
        Assert.Null(state.Store.UseRefreshToken(old));

        // a banned account's
        var banned = (string)tokens.Launch(10)["refresh_token"]!;
        using (var con = state.Store.Open()) con.Exec("UPDATE accounts SET banned = 1 WHERE id = 10");
        Assert.Null(state.Store.UseRefreshToken(banned));
    }

    /// <summary>Insert refresh tokens as an older server made them: 30 days, no launch, no idle limit.</summary>
    void OldServerToken(long account, string name, long age)
    {
        using var con = state.Store.Open();
        con.Exec("INSERT INTO tokens (hash, account_id, created_ts, expires_ts) VALUES (?, ?, ?, ?)", Store.Hash(name), account, now - age, now - age + 30 * Day);
    }

    long Count(long account, string pattern)
    {
        using var con = state.Store.Open();
        return con.Rows("SELECT hash FROM tokens WHERE account_id = ?", account).Count(r => Enumerable.Range(0, 400).Any(i => (string)r[0] == Store.Hash(pattern + i)));
    }

    [Fact]
    public void TestTheCleanupDeletesNothingButLaunchesPastTheirSevenDays()
    {
        // account 9: a game that has run for 30 hours (a refresh every 10 minutes up to now), a launch of 3 days ago that ended, and a launch of 10 days ago
        for (var age = 30 * 3600; age >= 0; age -= 600) OldServerToken(9, $"run{(30 * 3600 - age) / 600}", age);  // run0 is the launch URL's, run180 the newest
        for (var i = 0; i < 20; i++) OldServerToken(9, $"ended{i}", 3 * Day - i * 600);
        for (var i = 0; i < 5; i++) OldServerToken(9, $"ancient{i}", 10 * Day - i * 600);
        // account 10: one launch of this server, and its other tokens
        var mine = tokens.Launch(10);
        var urlRefresh = tokens.LaunchUrl(10).Split('/')[9];
        var before = LiveRefreshTokens(10);
        var session = (string)mine["session"]!;
        // account 9's other tokens as a game that runs has them: its access JWT, its 7-day session and an old uploader refresh JWT (7 days, no idle limit): none is a 30-day refresh token
        string access = tokens.Access(9, 4), gameSession = state.Store.CreateToken(9, Lifetimes.Session), uploader = state.Store.CreateToken(9, Lifetimes.Session);
        Age(gameSession, 3 * Day, 4 * Day);
        Age(uploader, 2 * Day, 5 * Day);

        var (deleted, kept) = state.Store.RetireLegacyRefresh(now);

        // only the 5 ancient ones go (their launch is over 7 days old); every other converted token stays and ends 24 hours after the start unless a game uses it, so no running game loses its launch URL's token or its newest
        Assert.Equal(5, deleted);
        Assert.Equal(0, Count(9, "ancient"));
        Assert.Equal(20, Count(9, "ended"));
        Assert.Equal(181, Count(9, "run"));
        Assert.Equal(before + 20 + 181, kept);
        foreach (var name in new[] { "run0", "run90", "run180", "ended0", "ended19" })
            Assert.Equal(now + Day, Row(name).Expires);
        Assert.Matches(@"^9-\d+$", LaunchOf("run0")!);

        // the game keeps running whichever token it presents: the launch URL's, or the newest
        Assert.Equal(9L, state.Store.UseRefreshToken("run0")?.Account);
        Assert.Equal(9L, state.Store.UseRefreshToken("run180")?.Account);
        Assert.Equal(LaunchOf("run0"), LaunchOf("run180"));
        Assert.NotEqual(LaunchOf("run0"), LaunchOf("ended0"));
        Assert.Equal(LaunchOf("ended0"), LaunchOf("ended19"));

        // the account of this server's launches and every other token are as they were
        Assert.Equal(before, LiveRefreshTokens(10));
        Assert.Equal(10L, state.Store.ResolveToken(session));
        foreach (var other in new[] { access, gameSession, uploader })
        {
            Assert.Equal(9L, state.Store.ResolveToken(other));
            using var con = state.Store.Open();
            Assert.IsType<DBNull>(con.Scalar("SELECT idle_s FROM tokens WHERE hash = ?", Store.Hash(other)));  // not turned into refresh tokens
        }
        Assert.Null(LaunchOf(uploader));
        Assert.Equal(10L, state.Store.UseRefreshToken((string)mine["refresh_token"]!)?.Account);
        Assert.Equal(10L, tokens.UseRefresh(urlRefresh)?.Account);

        // a second run finds nothing
        Assert.Equal((0L, kept), state.Store.RetireLegacyRefresh(now));
    }

    [Fact]
    public void TestTheCleanupLeavesTheTokensOfThisServersLaunchesAlone()
    {
        // a launch of this server 3 days in, with the photo uploader's refresh JWTs of its game session made along the way (same launch, older than a day, still in use)
        var launch = Store.NewLaunch();
        long[] ages = [3 * Day, 2 * Day, Day + 3600];
        var rows = ages.Select(_ => tokens.Refresh(9, 4, launch)).ToArray();
        for (var i = 0; i < rows.Length; i++) Age(rows[i], ages[i], 3600);
        Assert.Equal((0L, 3L), state.Store.RetireLegacyRefresh(now));
        foreach (var row in rows) Assert.Equal(9L, state.Store.UseRefreshToken(row)?.Account);
    }

    [Fact]
    public void TestALaterStartNeverCutsAConvertedTokenThatAGameUsedSinceTheConversion()
    {
        // three old refresh rows 15, 10 and 5 minutes before the conversion: one launch; the middle one is a game's current token
        OldServerToken(9, "a0", 900);
        OldServerToken(9, "a1", 600);
        OldServerToken(9, "a2", 300);
        Assert.Equal((0L, 3L), state.Store.RetireLegacyRefresh(now));
        // the game used the middle one minutes ago (the clock of the test cannot move: its row says it was used just now); 23 h 55 min later the server restarts, when that row is over a day old
        Assert.Equal(9L, state.Store.UseRefreshToken("a1")?.Account);
        Assert.Equal((0L, 3L), state.Store.RetireLegacyRefresh(now + 23 * 3600 + 55 * 60));
        Assert.Equal(3, Count(9, "a"));
        Assert.Equal(9L, state.Store.UseRefreshToken("a1")?.Account);
    }

    [Fact]
    public void TestTheAccessTokenOfTheOldBuildEndsBeforeItsRefreshTokenCanIdleOut()
    {
        Assert.True(Lifetimes.Access < Lifetimes.RefreshIdle);
        var made = tokens.Launch(9);
        var (access, refresh) = ((string)made["access_token"]!, (string)made["refresh_token"]!);
        // the web client keeps the access token until it ends and renews on the expired-token reply: that is as long after the launch as the access token lives
        var age = (long)Lifetimes.Access.TotalSeconds + 60;
        Age(access, age, -60);
        Age(refresh, age, 86400 - age);
        Assert.Null(state.Store.ResolveToken(access));
        Assert.Equal(9L, state.Store.UseRefreshToken(refresh)?.Account);
        var renewed = tokens.Renew(refresh, 9, state.Store.LaunchOf(refresh));
        Assert.Equal(9L, state.Store.ResolveToken((string)renewed["access_token"]!));
        Assert.InRange((long)renewed["expires"]! - now, (long)Lifetimes.Access.TotalSeconds - 5, (long)Lifetimes.Access.TotalSeconds + 5);
        Assert.InRange(Row(refresh).Expires, now + 86400 - 5, now + 86400 + 5);  // and the next renewal is a full access lifetime away from its idle limit
    }

    [Fact]
    public void TestBackToBackLaunchesOfOneGroupAreNotCutAtTheConversion()
    {
        // the previous game's last refresh 10 min before the next game's launch URL token, which has been refreshed every 10 minutes since (30 hours): one inferred group
        OldServerToken(9, "first0", 30 * 3600 + 600);
        for (var age = 30 * 3600; age >= 0; age -= 600) OldServerToken(9, $"second{(30 * 3600 - age) / 600}", age);
        state.Store.RetireLegacyRefresh(now);
        Assert.Equal(LaunchOf("first0"), LaunchOf("second0"));  // really one group
        Assert.Equal(LaunchOf("first0"), LaunchOf("second180"));
        Assert.Equal(181 + 1, Count(9, "second") + Count(9, "first"));
        Assert.Equal(9L, state.Store.UseRefreshToken("second0")?.Account);  // the launch URL's token of the running game
    }

    [Fact]
    public void TestAConvertedLaunchesDeadlineIsItsFirstTokenPlusSevenDaysAndNoPurgeMovesIt()
    {
        // two old rows ten minutes apart, the first 6 days 23 h 50 min old
        var first = now - (7 * Day - 600);
        OldServerToken(9, "d0", now - first);
        OldServerToken(9, "d1", now - first - 600);
        Assert.Equal((0L, 2L), state.Store.RetireLegacyRefresh(now));
        Assert.Equal(first + 7 * Day, Row("d0").Expires);
        Assert.Equal(first + 7 * Day, Row("d1").Expires);  // not +20 minutes for the second: both end with the launch
        Assert.Equal(first + 7 * Day, state.Store.UseRefreshToken("d1")?.Deadline);
        // the first row is purged (it is the oldest): the second one's deadline does not move
        using (var con = state.Store.Open()) con.Exec("DELETE FROM tokens WHERE hash = ?", Store.Hash("d0"));
        Assert.Equal(first + 7 * Day, state.Store.UseRefreshToken("d1")?.Deadline);
        Assert.Equal(first + 7 * Day, state.Store.LaunchDeadline(9, LaunchOf("d1")!));
        // and at the boundary it neither resolves nor refreshes
        using (var con = state.Store.Open()) con.Exec("UPDATE tokens SET expires_ts = ? WHERE hash = ?", now - 1, Store.Hash("d1"));
        Assert.Null(state.Store.ResolveToken("d1"));
        Assert.Null(state.Store.UseRefreshToken("d1"));
    }

    [Fact]
    public void TestAMergedGroupOverSevenDaysKeepsTodaysGameAndNeverGivesAnOldTokenANewLife()
    {
        // a heavy player: every start follows the last within minutes, nine days in a row (one group of 1297 tokens); the game of today presents the newest
        for (var age = 9 * Day; age >= 0; age -= 600) OldServerToken(9, $"long{(9 * Day - age) / 600}", age);
        var (deleted, kept) = state.Store.RetireLegacyRefresh(now);
        Assert.Equal((289L, 1297L - 289), (deleted, kept));  // the 289 tokens that are 7 days old or older: each is capped at its own creation + 7 days
        Assert.Null(state.Store.UseRefreshToken("long0"));  // the 9-day-old credential neither resolves nor refreshes
        Assert.Null(state.Store.ResolveToken("long0"));
        var live = state.Store.UseRefreshToken("long1296");
        Assert.Equal(9L, live?.Account);
        Assert.Equal(now - 2 * Day + 7 * Day, live?.Deadline);  // the launch starts 2 days before its newest token, not 9
        // a token just under seven days old keeps working, but cannot slide past its own seventh day (10 more minutes)
        var young = state.Store.UseRefreshToken("long289");
        Assert.Equal(now + 600, young?.Deadline);
        Assert.Equal(now + 600, Row("long289").Expires);
        // a group that ended 4 days ago after 5 days: its start is 2 days before its newest token, so its tokens under 7 days old live (to the same day-7 cap, 1 day away), the older ones are gone
        for (var age = 9 * Day; age >= 4 * Day; age -= 600) OldServerToken(10, $"mid{(9 * Day - age) / 600}", age);
        Assert.Equal((289L, 1297L - 289 + 432), state.Store.RetireLegacyRefresh(now));
        Assert.Null(state.Store.ResolveToken("mid0"));
        Assert.Equal(10L, state.Store.ResolveToken("mid720"));  // age 4 days: capped at the launch's day 7 = 1 day from now
        Assert.Equal(now + Day, Row("mid720").Expires);
        Assert.Matches(@"^10-\d+$", LaunchOf("mid720")!);
        Assert.Equal(LaunchOf("mid289"), LaunchOf("mid720"));
    }
}
