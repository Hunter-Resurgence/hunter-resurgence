using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using Microsoft.Data.Sqlite;
using Resurgence.Server;
using static Resurgence.Server.Replay;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The first sign-in's "I played before" choice, with a fake archive.db of one made-up player (Alpha, hunterscore 500, one item).</summary>
public class SignUpClaimTests : StateTestBase, IAsyncLifetime
{
    const string LongName = "Long_Archived_Name_Of_Forty_Characters_X";  // 40 characters
    static readonly JsonObject Cfg = new(HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))).Append(KeyValuePair.Create("signup_webhook", (JsonNode?)"https://hooks.test/s/1")));
    static readonly (string, string)[] Form = [("Content-Type", "application/x-www-form-urlencoded")];
    readonly FakeSteam fake = new();
    Loopback server = null!;
    readonly Capture hook = new();
    readonly HttpClient oldShared = Alerts.Shared;

    sealed class Capture : HttpMessageHandler
    {
        public readonly List<string> Texts = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Texts) Texts.Add((string)JsonNode.Parse(request.Content!.ReadAsStringAsync(ct).Result)!["content"]!);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NoContent));
        }
    }

    async Task<string> OneAlert()
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && hook.Texts.Count == 0) await Task.Delay(20);
        await Task.Delay(100);
        return Assert.Single(hook.Texts);
    }

    public async ValueTask InitializeAsync()
    {
        Alerts.Shared = new HttpClient(hook);
        state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        MakeArchive();
        server = await Loopback.StartAsync(new Game(Cfg, state, tmp), tmp, steamHttp: new HttpClient(fake));  // the server looks for archive.db in the work folder
    }

    protected override async ValueTask StopServersAsync()
    {
        Alerts.Shared = oldShared;
        await server.DisposeAsync();
    }

    void MakeArchive()
    {
        using var con = new SqliteConnection($"Data Source={Path.Combine(tmp, "archive.db")};Pooling=False");
        con.Open();
        void Run(string sql, params (string, object)[] ps)
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v);
            cmd.ExecuteNonQuery();
        }
        Run("CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT); INSERT INTO meta VALUES ('format', '1');"
            + "CREATE TABLE player(uid INTEGER PRIMARY KEY, handle TEXT NOT NULL, hostname TEXT NOT NULL, hunterscore INTEGER NOT NULL);"
            + "CREATE UNIQUE INDEX player_hostname ON player(hostname);"
            + "CREATE TABLE reply(uid INTEGER NOT NULL, path TEXT NOT NULL, endpoint TEXT NOT NULL, params TEXT NOT NULL, status INTEGER NOT NULL, body BLOB NOT NULL, PRIMARY KEY(uid, path));");
        Run("INSERT INTO player VALUES (3001, 'Alpha', 'alpha', 500)");
        Run("INSERT INTO player VALUES (3002, $h, $l, 500)", ("$h", LongName), ("$l", LongName.ToLowerInvariant()));
        Run("INSERT INTO player VALUES (3003, 'Bravo', 'bravo', 12000)");  // a claim from 10,000 waits for the operator
        Run("INSERT INTO reply VALUES (3003, 'Inventory_dict__user_id=3003.json', '/v1/Inventory/dict', $q, 200, $b)", ("$q", new JsonObject { ["user_id"] = "3003" }.ToJsonString()), ("$b", Encoding.UTF8.GetBytes("""{"500":[{"id":9501,"slot":1,"units":1,"metadata":{}}]}""")));
        Run("INSERT INTO player VALUES (3004, 'Empty', 'empty', 500)");  // the archive holds nothing of him: a claim is refused
        void Reply(string path, string endpoint, string body, string key, string value) =>
            Run("INSERT INTO reply VALUES (3001, $p, $e, $q, 200, $b)", ("$p", path), ("$e", endpoint),
                ("$q", new JsonObject { [key] = value }.ToJsonString()), ("$b", Encoding.UTF8.GetBytes(body)));
        Reply("Public_user_getByHostname__hostname=Alpha.json", "/v1/Public_user/getByHostname", """{"id":3001,"handle":"Alpha","hostname":"alpha","hunterscore":500}""", "hostname", "Alpha");
        Reply("Inventory_dict__user_id=3001.json", "/v1/Inventory/dict", """{"500":[{"id":9001,"slot":1,"units":3,"metadata":{}}]}""", "user_id", "3001");
    }

    static string Body(Reply r) => Encoding.UTF8.GetString(r.Body);

    /// <summary>Steam confirms a new Steam id; the browser then holds a login that waits for its name.</summary>
    async Task<string> NewLogin(string steamId)
    {
        var start = await server.SendAsync("GET", "web.test", "/auth/steam/login");
        var login = start.Headers.Where(h => h.Name == "Set-Cookie" && h.Value.StartsWith("hr_login=")).Select(h => h.Value.Split(';')[0]["hr_login=".Length..]).First();
        var returnTo = HttpUtility.ParseQueryString(new Uri(start.Headers.Single(h => h.Name == "Location").Value).Query)["openid.return_to"]!;
        var path = returnTo["https://web.test".Length..];
        var back = await server.SendAsync("GET", "web.test", path + "&" + FakeSteam.Assertion(returnTo, steamId), [("Cookie", "hr_login=" + login)]);
        Assert.Equal("/signin/handle", back.Headers.Single(h => h.Name == "Location").Value);
        return login;
    }

    Task<Reply> Post(string login, string form) =>
        server.SendAsync("POST", "web.test", "/auth/handle", [.. Form, ("Origin", "https://web.test"), ("Cookie", "hr_login=" + login)], Encoding.UTF8.GetBytes($"csrf={login}&{form}"));

    [Fact]
    public async Task TestTheSignUpMessageIsInTheLanguageThePageWasShownInNotTheBrowsers()
    {
        var login = await NewLogin("99999999999999970");
        await server.SendAsync("POST", "web.test", "/auth/handle",
            [.. Form, ("Origin", "https://web.test"), ("Accept-Language", "en-US,en;q=0.9"), ("Cookie", $"hr_login={login}; .AspNetCore.Culture=c%3Dde%7Cuic%3Dde")],
            Encoding.UTF8.GetBytes($"csrf={login}&old=bravo&handle=BRAVO"));
        using var con = state.Store.Open(state.Store.AccountBySteam("99999999999999970")!.Value);
        Assert.StartsWith("Ihre Anfrage zu einem alten Profil", (string)con.Scalar("SELECT content FROM messages WHERE account_id = $a AND sender = ?", State.SYSTEM_SENDER)!);
    }

    [Fact]
    public async Task TestAReturningPlayerGetsTheArchivedProfileAtTheFirstSignIn()
    {
        var login = await NewLogin("99999999999999991");
        var pending = JsonNode.Parse(Body(await server.SendAsync("GET", "web.test", "/auth/pending", [("Cookie", "hr_login=" + login), ("X-Requested-With", "XMLHttpRequest")])))!;
        Assert.True((bool)pending["offer"]!);  // the website's page offers "I played before" only when the server has an archive

        var done = await Post(login, "old=ALPHA&handle=");  // empty name: the old one, free, any case of the typed old name
        Assert.Equal(302, done.Status);
        var account = state.Store.AccountBySteam("99999999999999991")!.Value;
        Assert.Equal("Alpha", state.Store.HandleOf(account));
        Assert.Contains(state.Inventory(account), i => (string)i!["guid"]! == "9001");
    }

    // #1709: a typed archived name without the claim of that profile is `taken`; with it, or as another player's name, the form works as before
    [Fact]
    public async Task TestATypedArchivedNameWithoutTheClaimIsTaken()
    {
        var login = await NewLogin("99999999999999997");
        foreach (var typed in new[] { "Alpha", "ALPHA" })
        {
            Assert.Equal("/signin/handle", (await Post(login, $"handle={typed}")).Headers.Single(h => h.Name == "Location").Value);
            var shown = JsonNode.Parse(Body(await server.SendAsync("GET", "web.test", "/auth/pending", [("Cookie", "hr_login=" + login), ("X-Requested-With", "XMLHttpRequest")])))!;
            Assert.Equal(("taken", typed), ((string)shown["error"]!, (string)shown["handle"]!));
        }
        Assert.Null(state.Store.AccountBySteam("99999999999999997"));

        Assert.Equal(302, (await Post(login, "old=ALPHA&handle=Alpha")).Status);  // with the claim the name is his
        Assert.Equal("Alpha", state.Store.HandleOf(state.Store.AccountBySteam("99999999999999997")!.Value));
    }

    [Fact]
    public async Task TestATypedArchivedNameOfAnotherProfileThanTheClaimedOneIsTaken()
    {
        var login = await NewLogin("99999999999999998");
        Assert.Equal("/signin/handle", (await Post(login, $"old={LongName}&handle=Alpha")).Headers.Single(h => h.Name == "Location").Value);
        var shown = JsonNode.Parse(Body(await server.SendAsync("GET", "web.test", "/auth/pending", [("Cookie", "hr_login=" + login), ("X-Requested-With", "XMLHttpRequest")])))!;
        Assert.Equal("taken", (string)shown["error"]!);
        Assert.Null(state.Store.AccountBySteam("99999999999999998"));
    }

    Claims OwnClaims() => new(state, new Archive(Path.Combine(tmp, "archive.db")), tmp) { Alert = _ => { } };

    string HandleOfSteam(string steam) => state.Store.HandleOf(state.Store.AccountBySteam(steam)!.Value)!;

    // #1709: a claimant never holds the archived name before the claim is restored: the account is made under a placeholder, and the name comes with the approval
    [Fact]
    public async Task TestAPendingClaimHoldsAPlaceholderAndTheApprovalGivesTheArchivedName()
    {
        var login = await NewLogin("99999999999999981");
        Assert.Equal(302, (await Post(login, "old=bravo&handle=BRAVO")).Status);  // "Use my old name", in another case
        var account = state.Store.AccountBySteam("99999999999999981")!.Value;
        Assert.StartsWith("Hunter_", HandleOfSteam("99999999999999981"));
        var claims = OwnClaims();
        var waiting = Assert.Single(claims.Waiting());

        var other = await NewLogin("99999999999999982");  // while the claim waits, nobody else can take the name
        Assert.Equal("/signin/handle", (await Post(other, "handle=Bravo")).Headers.Single(h => h.Name == "Location").Value);
        Assert.Equal("taken", (string)JsonNode.Parse(Body(await server.SendAsync("GET", "web.test", "/auth/pending", [("Cookie", "hr_login=" + other), ("X-Requested-With", "XMLHttpRequest")])))!["error"]!);
        Assert.Equal("claim", Handles.Own(state, account, "Anything", apply: false, claims).Status);  // and he cannot rename while it waits

        Assert.Equal("restored", claims.Approve(waiting.Id).Kind);
        Assert.Equal("Bravo", state.Store.HandleOf(account));
    }

    // #1709: the placeholder is never the reason for `taken`: a player may already hold `Hunter_<next id>`
    [Fact]
    public async Task TestAPlaceholderThatAPlayerAlreadyHoldsGetsASuffix()
    {
        var held = state.Store.NextServerId();
        state.CreateAccount(held, $"Hunter_{held + 1}", "99999999999999979");  // the next account's placeholder, already a player's name
        var login = await NewLogin("99999999999999980");
        Assert.Equal(302, (await Post(login, "old=bravo&handle=")).Status);
        var account = state.Store.AccountBySteam("99999999999999980")!.Value;
        Assert.Equal(held + 1, account);
        Assert.Equal($"Hunter_{account}_2", state.Store.HandleOf(account));
        Assert.Single(OwnClaims().Waiting());  // the claim went through
    }

    [Fact]
    public async Task TestAPlaceholderThatIsAnArchivedPlayersNameGetsASuffix()
    {
        var last = state.Store.NextServerId();
        using (var con = new SqliteConnection($"Data Source={Path.Combine(tmp, "archive.db")};Pooling=False"))
        {
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = "INSERT INTO player VALUES (3999, $h, $l, 1)";  // the next account's placeholder is an archived name
            cmd.Parameters.AddWithValue("$h", $"Hunter_{last + 1}");
            cmd.Parameters.AddWithValue("$l", $"hunter_{last + 1}");
            cmd.ExecuteNonQuery();
        }
        var login = await NewLogin("99999999999999978");
        Assert.Equal(302, (await Post(login, "old=bravo&handle=")).Status);
        var account = state.Store.AccountBySteam("99999999999999978")!.Value;
        Assert.Equal(last + 1, account);
        Assert.Equal($"Hunter_{account}_2", state.Store.HandleOf(account));
    }

    [Fact]
    public async Task TestAnApprovalKeepsThePlaceholderWhenTheArchivedNameWasTakenMeanwhile()
    {
        var login = await NewLogin("99999999999999983");
        Assert.Equal(302, (await Post(login, "old=bravo&handle=")).Status);
        var claims = OwnClaims();
        using (var con = state.Store.Open())  // the operator renamed another account to it (the archive check does not bind him)
            con.Exec("INSERT INTO accounts (id, steam_id64, handle, created_ts, account) VALUES (?, ?, ?, 0, '{}')", state.Store.NextServerId(), "76561190000000007", "bravo");
        Assert.Equal("restored", claims.Approve(Assert.Single(claims.Waiting()).Id).Kind);
        Assert.StartsWith("Hunter_", HandleOfSteam("99999999999999983"));
    }

    [Fact]
    public async Task TestARefusedClaimLeavesThePlaceholder()
    {
        var login = await NewLogin("99999999999999984");
        Assert.Equal(302, (await Post(login, "old=Empty&handle=")).Status);
        Assert.StartsWith("Hunter_", HandleOfSteam("99999999999999984"));
        Assert.Empty(OwnClaims().Waiting());
        Assert.Equal("ok", Handles.Own(state, state.Store.AccountBySteam("99999999999999984")!.Value, "Mine", apply: false).Status);  // the player may still choose his name
    }

    [Fact]
    public async Task TestASteamIdThatDeletedItsAccountAndSignsUpAgainGetsNoArchivedProfileWithin24HoursAndTheInboxSaysWhy()
    {
        const string steam = "99999999999999996";
        var first = state.Store.NextServerId();
        state.CreateAccount(first, "Earlier", steam);
        new Uploads(state, tmp).Delete(first);
        var login = await NewLogin(steam);
        Assert.Equal(302, (await Post(login, "old=ALPHA&handle=")).Status);
        var account = state.Store.AccountBySteam(steam)!.Value;
        Assert.DoesNotContain(state.Inventory(account), i => (string)i!["guid"]! == "9001");  // nothing was restored
        using var con = state.Store.Open(account);
        Assert.Contains("deleted less than 24 hours ago", (string)con.Scalar("SELECT group_concat(content, ' ') FROM messages WHERE account_id = $a AND sender = ?", State.SYSTEM_SENDER)!);
    }

    [Fact]
    public async Task TestAnArchivedNameLongerThanANewNameIsFoundAtTheFirstSignIn()
    {
        var login = await NewLogin("99999999999999995");
        await Post(login, $"old={LongName}&handle=!");  // refused: the form comes back with the whole old name, not cut to a new name's length
        var shown = JsonNode.Parse(Body(await server.SendAsync("GET", "web.test", "/auth/pending", [("Cookie", "hr_login=" + login), ("X-Requested-With", "XMLHttpRequest")])))!;
        Assert.Equal(LongName, (string)shown["old"]!);
        var done = await Post(login, $"old={LongName}&handle=Fresh");  // 40 characters: more than a new name may have
        Assert.Equal(302, done.Status);
        Assert.Equal("Fresh", state.Store.HandleOf(state.Store.AccountBySteam("99999999999999995")!.Value));
        Assert.Contains("archived: `", await OneAlert());
    }

    [Fact]
    public async Task TestAnUnknownOldNameShowsTheFormAgainAndMakesNoAccount()
    {
        var login = await NewLogin("99999999999999992");
        var page = await Post(login, "old=nobody&handle=Fresh");
        Assert.Equal("/signin/handle", page.Headers.Single(h => h.Name == "Location").Value);
        var shown = JsonNode.Parse(Body(await server.SendAsync("GET", "web.test", "/auth/pending", [("Cookie", "hr_login=" + login), ("X-Requested-With", "XMLHttpRequest")])))!;
        Assert.Equal(("unknown", "Fresh", "nobody"), ((string)shown["error"]!, (string)shown["handle"]!, (string)shown["old"]!));  // the page shows the form again, with the reason
        Assert.Null(state.Store.AccountBySteam("99999999999999992"));

        var taken = await Post(login, "handle=Fresh");  // a corrected form works on the same login
        Assert.Equal(302, taken.Status);
        Assert.Equal("Fresh", state.Store.HandleOf(state.Store.AccountBySteam("99999999999999992")!.Value));
    }

    Task<Reply> Find(string login, string form, string csrf = "", params (string, string)[] extra) =>
        server.SendAsync("POST", "web.test", "/auth/handle/find", [.. Form, .. extra, ("Cookie", "hr_login=" + login)], Encoding.UTF8.GetBytes($"csrf={(csrf == "" ? login : csrf)}&{form}"));

    [Fact]
    public async Task TestTheNameStepsFindShowsTheArchivedProfileAndWhetherItsNameIsFree()
    {
        var login = await NewLogin("99999999999999996");
        var found = JsonNode.Parse(Body(await Find(login, "old=ALPHA", extra: ("Origin", "https://web.test"))))!;
        Assert.Equal((true, "Alpha", 500L, true), ((bool)found["found"]!, (string)found["handle"]!, (long)found["hunterscore"]!, (bool)found["nameFree"]!));
        Assert.False((bool)JsonNode.Parse(Body(await Find(login, "old=nobody", extra: ("Origin", "https://web.test"))))!["found"]!);

        state.CreateAccount(state.Store.NextServerId(), "alpha", "99999999999999990");  // another account holds the name (a typed sign-up cannot take it any more, #1709)
        Assert.False((bool)JsonNode.Parse(Body(await Find(login, "old=Alpha", extra: ("Origin", "https://web.test"))))!["nameFree"]!);

        Assert.Equal(404, (await Find(login, "old=Alpha", "other", ("Origin", "https://web.test"))).Status);  // the step's own token only
        Assert.Equal(400, (await Find(login, "old=Alpha")).Status);  // from a page of this server only
    }

    [Fact]
    public async Task TestTheSteamPersonaOfAnArchivedPlayersNameIsNotSuggested()
    {
        var steamApi = new FakeSteamApi { Body = new JsonObject { ["response"] = new JsonObject { ["players"] = new JsonArray(new JsonObject { ["personaname"] = "alpha" }) } }.ToJsonString() };
        var cfg = (JsonObject)Cfg.DeepClone();
        (cfg["steam_web_api_key"], cfg["steam_app_id"]) = ("a-key", "12345");
        await server.DisposeAsync();
        server = await Loopback.StartAsync(new Game(cfg, state, tmp), tmp, steamHttp: new HttpClient(fake), licenceHttp: new HttpClient(steamApi));
        var start = await server.SendAsync("GET", "web.test", "/auth/steam/login");
        var login = start.Headers.Where(h => h.Name == "Set-Cookie" && h.Value.StartsWith("hr_login=")).Select(h => h.Value.Split(';')[0]["hr_login=".Length..]).First();
        var returnTo = HttpUtility.ParseQueryString(new Uri(start.Headers.Single(h => h.Name == "Location").Value).Query)["openid.return_to"]!;
        await server.SendAsync("GET", "web.test", returnTo["https://web.test".Length..] + "&" + FakeSteam.Assertion(returnTo, "99999999999999989"), [("Cookie", "hr_login=" + login)]);
        var shown = JsonNode.Parse(Body(await server.SendAsync("GET", "web.test", "/auth/pending", [("Cookie", "hr_login=" + login), ("X-Requested-With", "XMLHttpRequest")])))!;
        Assert.Equal("", (string)shown["handle"]!);  // a stranger could take an archived name with no claim
    }

    [Fact]
    public async Task TestAnArchivedNameOfAFormComesBackAsACardAndABannedSteamIdCannotFind()
    {
        var login = await NewLogin("99999999999999990");
        await Post(login, "old=Alpha&handle=!");
        var shown = JsonNode.Parse(Body(await server.SendAsync("GET", "web.test", "/auth/pending", [("Cookie", "hr_login=" + login), ("X-Requested-With", "XMLHttpRequest")])))!;
        Assert.Equal(("invalid", "Alpha", 500L), ((string)shown["error"]!, (string)shown["find"]!["handle"]!, (long)shown["find"]!["hunterscore"]!));

        state.Store.Ban("99999999999999990", "test", (long)state.Clock());
        Assert.Equal(404, (await Find(login, "old=Alpha", extra: ("Origin", "https://web.test"))).Status);
    }

    [Fact]
    public async Task TestTheNameStepsLookupsAreLimitedPerSteamIdAndAnUnknownOldNameCostsOne()
    {
        var origin = ("Origin", "https://web.test");
        var login = await NewLogin("99999999999999998");
        for (var i = 0; i < Claims.LookupsPerDay; i++) Assert.Equal(200, (await Find(login, "old=nobody", extra: origin)).Status);
        var sixth = await Find(login, "old=Alpha", extra: origin);
        Assert.Equal(429, sixth.Status);
        Assert.Equal("limit", (string)JsonNode.Parse(Body(sixth))!["status"]!);

        await Post(login, "old=Alpha&handle=!");  // a name posted with the form is a lookup too, found or not: once used up the answer is `limit`, never invalid/taken (which would say it exists)
        var shown = JsonNode.Parse(Body(await server.SendAsync("GET", "web.test", "/auth/pending", [("Cookie", "hr_login=" + login), ("X-Requested-With", "XMLHttpRequest")])))!;
        Assert.Equal("limit", (string)shown["error"]!);
        Assert.Null(shown["find"]);
        Assert.Null(state.Store.AccountBySteam("99999999999999998"));

        Assert.Equal(200, (await Find(await NewLogin("99999999999999999"), "old=nobody", extra: origin)).Status);  // another Steam id has its own five
    }

    [Fact]
    public async Task TestASignUpSendsOneSignupAlertWithItsOutcome()
    {
        var fresh = await Post(await NewLogin("99999999999999993"), "handle=Newbie");
        Assert.Equal(302, fresh.Status);
        var text = await OneAlert();
        Assert.StartsWith("\U0001F195 **New account**\nhandle: `Newbie`\naccount: ", text);
        Assert.Contains("\noutcome: fresh start", text);
        Assert.DoesNotContain("archived", text);
        Assert.Contains("\nsteam: [profile](<https://steamcommunity.com/profiles/99999999999999993>)", text);

        hook.Texts.Clear();
        await Post(await NewLogin("99999999999999994"), "old=Alpha&handle=");
        var claimed = await OneAlert();
        Assert.Contains("\narchived: `Alpha`, hunterscore 500\noutcome: claim restored", claimed);

        hook.Texts.Clear();
        Alerts.Signup(new JsonObject(), "unset", new HttpClient(hook));
        await Task.Delay(200);
        Assert.Empty(hook.Texts);
    }

    [Fact]
    public async Task AnAlertGoesToTheClientOfWhenItWasSent()
    {
        var later = new Capture();
        Alerts.Signup(Cfg, "sent");
        Alerts.Shared = new HttpClient(later);  // the next test's client: an earlier test's alert still on its way must not land there
        Assert.Equal("sent", await OneAlert());
        Assert.Empty(later.Texts);
    }
}
