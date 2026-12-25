using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>`serve` through the real entry point (Program.cs): started on 127.0.0.1 and a free port from an invented settings file, then driven over HTTP the way the game, the launcher and the website call it.
/// The sign-in's Steam step is Steam's: the account it makes is made here on the same data folder (`ProgramHost.SignedIn`), then used over HTTP.</summary>
[Collection("ProcessState")]  // the entry point swaps the console, the exit and stop hooks and Scoring's config
public class ProgramServeTests : IDisposable
{
    static readonly (string, string)[] FormHeader = [("Content-Type", "application/x-www-form-urlencoded")];
    readonly ProgramHost host = new();

    public void Dispose() => host.Dispose();

    static (string, string) Cookie(string cookie) => ("Cookie", "hr_session=" + cookie);

    static JsonNode Json(string body) => JsonNode.Parse(body)!;

    /// <summary>A form call on the game's web API, as the player (no token: the local account).</summary>
    static async Task<JsonNode> Api(ProgramHost.Serving server, string path, string token, string form = "") =>
        Json((await server.SendAsync("POST", "api.test", path, FormHeader, Encoding.ASCII.GetBytes($"oauth_access_token={token}&{form}"))).Body);

    static Task<(int Status, string Body, HttpResponseMessage Response)> Game(ProgramHost.Serving server, string path, string token, byte[]? body = null) =>
        server.SendAsync("POST", "gameserver.test", path, token.Length > 0 ? [("X-Hun-Session", token)] : null, body ?? "{}"u8.ToArray());

    /// <summary>The website's read of a hunter's area.</summary>
    static async Task<JsonNode> Hunters(ProgramHost.Serving server, string handle, string area, string cookie) =>
        Json((await server.SendAsync("GET", "web.test", $"/hunters/{handle}{area}", [Cookie(cookie)])).Body);

    /// <summary>A hunt as the game sends it: the launch URL's start, the connect, a heartbeat with a rabbit's kill, a second one that brings the replies, the disconnect. The updates the replies carry.</summary>
    static async Task<List<JsonNode>> Hunt(ProgramHost.Serving server, string token, int individual, int ammo = 14, string[]? kill = null)
    {
        Assert.Equal(200, (await server.SendAsync("POST", "api.test", Replay.LAUNCH_START, FormHeader, Encoding.ASCII.GetBytes($"start=0&reserve=1&loctype=LODGE&oauth_access_token={token}"))).Status);
        Assert.Equal(200, (await Game(server, Replay.CONNECT, token)).Status);
        var updates = Json((await Game(server, Replay.HEARTBEAT, token, ProgramHost.Events(kill ?? ProgramHost.RabbitKill(individual, ammo)))).Body)["updates"]!.AsArray().ToList();
        updates.AddRange(Json((await Game(server, Replay.HEARTBEAT, token, ProgramHost.Events())).Body)["updates"]!.AsArray());
        Eq("""{"err": 0}""", Json((await Game(server, Replay.DISCONNECT, token, """{"distance_travelled": 466}"""u8.ToArray())).Body));
        return updates;
    }

    static JsonNode Update(List<JsonNode> updates, int kind) => updates.Single(u => Py.Eq(u["update"], kind));

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheStartLinesNameTheListenerAndTheStateTheServerStartedWith()
    {
        await using var server = await host.ServeAsync();
        var lines = server.Out;
        foreach (var file in new[] { "catalogue.json", "avatars.json", "challenges.json" })
            Assert.Contains(file + ": WARNING not found in data_dir", lines);  // a start without the operator's data files says so
        Assert.Contains("archives: 2 entries", lines);
        Assert.Contains("player state: " + Path.Combine(host.Data, "state.db"), lines);
        Assert.Contains($"listening on http://127.0.0.1:{host.Port} (admin)", lines);
        Assert.True(File.Exists(Path.Combine(host.Data, "state.db")));
    }

    /// <summary>A slow start is read off these lines (docs/server.md#start-log): every step with its own time, in the order they ran, the whole time last.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheStartLogsEveryStepWithItsTimeAndTheTimeToListening()
    {
        await using var server = await host.ServeAsync();
        await Until(() => server.Out.Contains(" ms after the process started", StringComparison.Ordinal));  // the ports answer before the line is printed
        var lines = server.Out.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith("start: ", StringComparison.Ordinal)).ToList();
        Assert.All(lines.SkipLast(1), l => Assert.Matches(@"^start: .+: \d+ ms$", l));
        var total = long.Parse(Regex.Match(lines[^1], @"^start: listening (\d+) ms after the process started$").Groups[1].Value, CultureInfo.InvariantCulture);
        var steps = lines.SkipLast(1).Select(l => (Name: l[7..l.LastIndexOf(':')], Ms: long.Parse(l[(l.LastIndexOf(':') + 2)..^3], CultureInfo.InvariantCulture))).ToList();
        Assert.Equal(["process and settings", "archive index", "game files and data files", "items and facts", "database: opened, write lock taken", "database: schema", "database: aggregate tables",
                      "database: schema after the aggregate tables", "database: trophy post keys", "database: rest of the schema step, commit", "database: data passes", "accounts: tokens, start items, add-on skills",
                      "settings in force", "competitions", "picture and avatar names", "places, NAT clients, games", "lodge backfill", "ownership limits", "server services", "anti-cheat decisions", "server routes",
                      "purges", "server built", "ports opened"], steps.Select(s => s.Name));
        Assert.InRange(steps.Sum(s => s.Ms), 0, total + steps.Count);  // each line its own time, not the time so far (+ the rounding of each)
    }

    static async Task Until(Func<bool> done)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), "it did not happen");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheAdminApiAnswersOnTheAdminListenerAndAGameHostDoesNotGetIt()
    {
        await using var server = await host.ServeAsync();
        var status = await server.SendAsync("GET", "127.0.0.1", "/admin/status");
        Assert.Equal(200, status.Status);
        Assert.Equal(404, (await server.SendAsync("GET", "web.test", "/admin/status")).Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheSignInSendsTheBrowserToSteamAndAnUnknownSessionIsSignedOut()
    {
        await using var server = await host.ServeAsync();
        var login = await server.SendAsync("GET", "web.test", "/auth/steam/login?next=%2F");
        Assert.Equal(302, login.Status);
        Assert.StartsWith(SteamOpenId.Endpoint + "?", login.Response.Headers.Location!.ToString());
        Assert.Equal(401, (await server.SendAsync("GET", "web.test", "/auth/me", [Cookie("0000"), ("X-Requested-With", "XMLHttpRequest")])).Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ACommunityServerRefusesARequestWithoutAToken()
    {
        await using var server = await host.ServeAsync();
        Assert.Equal(401, (await Game(server, Replay.CONNECT, "")).Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ServeStopsWhenItIsToldToAndTheNextStartFindsTheSameAccounts()
    {
        var (id, _, _) = host.SignedIn("hunter1", ProgramHost.Steam);
        await using (var first = await host.ServeAsync())
            Assert.Equal(0, await first.StopAsync());
        await using var second = await host.ServeAsync();
        var admin = await second.SendAsync("GET", "127.0.0.1", $"/admin/wallet?account={id}");
        Assert.Equal(200, admin.Status);
        Eq("""{"em": 1000.0, "gm": 15000.0}""", Json(admin.Body));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ATableWhoseRuleChangedServesItsOldRowsUntilItIsFilledAfterThePortsOpen()
    {
        static string Iso(TimeSpan fromNow) => DateTime.UtcNow.Add(fromNow).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        host.Config["competitions"] = new JsonArray(JsonNode.Parse($$$"""{"id": 1000001, "name": "Cup", "from": "{{{Iso(TimeSpan.FromDays(-1))}}}", "until": "{{{Iso(TimeSpan.FromDays(1))}}}", "rule": {"species": 17, "metric": "weight"}, "prizes": []}"""));
        var (_, cookie, token) = host.SignedIn("hunter1", ProgramHost.Steam);
        static async Task<string> Value(ProgramHost.Serving server, string cookie) =>
            Json((await server.SendAsync("GET", "web.test", "/account/competitions/1000001", [Cookie(cookie), ("X-Requested-With", "XMLHttpRequest")])).Body)["rows"]![0]!["value"]!.ToJsonString();
        string value;
        await using (var first = await host.ServeAsync())
        {
            await Hunt(first, token, 1);
            value = await Value(first, cookie);
            await first.StopAsync();
        }
        var store = new Store(Path.Combine(host.Data, "state.db"), null, upkeep: false, migrate: false);
        using (var con = store.Open())
        {
            con.Exec("UPDATE aggregate_marks SET fingerprint = fingerprint || '1' WHERE name = 'competition_entries'");  // the same competition with other weapons
            con.Exec("UPDATE competition_entries SET value = value * 1000");  // what only the previous rows hold
        }

        using var gate = new ManualResetEventSlim();
        bool? watchedAfterTheRefills = null;
        var (beforeRefill, beforeWatch) = (CliHooks.BeforeRefill, CliHooks.BeforeSettingsWatch);
        CliHooks.BeforeRefill = () => gate.Wait();
        CliHooks.BeforeSettingsWatch = () => watchedAfterTheRefills = gate.IsSet;
        try
        {
            await using var second = await host.ServeAsync();
            Assert.NotEqual(value, await Value(second, cookie));  // answered, and by the old rows
            gate.Set();
            await Until(() => second.Out.Contains("competition_entries: filled", StringComparison.Ordinal) && watchedAfterTheRefills is not null);
            Assert.Equal(value, await Value(second, cookie));
            Assert.True(watchedAfterTheRefills);  // a settings edit is read only when no refill of the start is under way
            Assert.True(second.Out.IndexOf("competition_entries: its rule changed", StringComparison.Ordinal) < second.Out.IndexOf("start: listening", StringComparison.Ordinal));
        }
        finally
        {
            gate.Set();
            (CliHooks.BeforeRefill, CliHooks.BeforeSettingsWatch) = (beforeRefill, beforeWatch);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void AListenerWhoseCertificateFileIsMissingStopsTheStart()
    {
        host.Config["listeners"] = new JsonArray(new JsonObject { ["address"] = "127.0.0.1", ["port"] = host.Port, ["cert"] = "none.pem", ["key"] = "none.key" });
        var (code, _, err) = host.Run(["serve"]);
        Assert.Equal(1, code);
        Assert.Equal($"{Path.Combine(host.Root, "none.pem")}: not found (listener 127.0.0.1:{host.Port})", err.Trim());
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task ANewHunterSignsInHuntsARabbitAndFindsTheKillInTheGameAndOnTheWebsite()
    {
        await using var server = await host.ServeAsync();
        var (id, cookie, token) = host.SignedIn("hunter1", ProgramHost.Steam);

        // the website knows the session; a new account starts with the facts file's wallet
        var me = Json((await server.SendAsync("GET", "web.test", "/auth/me", [Cookie(cookie), ("X-Requested-With", "XMLHttpRequest")])).Body);
        Eq("""["hunter1", 1000, 15000]""", T(me["handle"], me["ems"], me["gms"]));

        // the hunt: the kill is scored and paid
        var updates = await Hunt(server, token, 81);
        Eq("""[1, 1200.0]""", T(Update(updates, 6)["kill_id"], Update(updates, 6)["score"]));
        Eq("""{"amount": 15024.0, "type": "gm", "update": 15}""", Update(updates, 15));

        // the game's statistics and hunt list, the website's pages: the same kill
        var stats = await Api(server, Replay.STATISTICS_TOTAL, token, $"user_id={id}");
        var total = stats["data"]!;
        Eq("""[1, 1, 466.0]""", T(total["animal"]!["17"]!["kills"], total["weapon"]!["257"]!["14"]!["kills"], stats["distance"]));
        var list = await Api(server, Replay.EXPEDITION_LIST, token, $"user_id={id}&offset=0&limit=10");
        Eq("""[1, 1]""", T(list["total"], list["expeditions"]![0]!["kills"]));
        var profile = await Hunters(server, "hunter1", "", cookie);
        Eq("""[2, "hunter1"]""", T(profile["hunterscore"], profile["handle"]));
        var animals = (await Hunters(server, "hunter1", "/statistics", cookie))["animals"]!.AsArray();
        Assert.Equal(1L, (long)animals.Single(a => (string)a!["name"]! == "Test Rabbit")!["harvested"]!);
        var hunts = await Hunters(server, "hunter1", "/hunts", cookie);
        Eq("""[1, 1]""", T(hunts["total"], hunts["rows"]![0]!["kills"]));
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task AHunterBuysInTheStoreAndSeesTheItemInTheInventoryAndTheDebitInTheWallet()
    {
        await using var server = await host.ServeAsync();
        var (_, _, token) = host.SignedIn("hunter1", ProgramHost.Steam);

        Eq("""{"price": 5.0, "success": true}""", await Api(server, Replay.BUY, token, "item_id=500&amount=1&wallet=GOLD"));
        Eq("""{"price": 50.0, "success": true}""", await Api(server, Replay.BUY, token, "item_id=500&amount=1&wallet=SILVER"));

        var owned = (await Api(server, Replay.INVENTORY_LIST, token)).AsArray().Where(i => (long)i!["item"]!["id"]! == 500).ToList();
        Assert.Equal(2, owned.Sum(i => i!["own"]!.AsArray().Count));
        var wallet = await Api(server, Replay.ME, token);
        Eq("""[995.0, 14950.0]""", T(wallet["ems"], wallet["gms"]));
        var debit = (await Api(server, Replay.WALLET_TRANSACTIONS, token, "offset=0&limit=5")).AsArray().Single();
        Eq("""["D", 5.0, 1000.0, 995.0]""", T(debit!["type"]!["id"], debit["amount"], debit["preBalance"], debit["postBalance"]));

        // more than the wallet holds is refused and nothing is taken
        Assert.NotEqual(true, (bool?)(await Api(server, Replay.BUY, token, "item_id=500&amount=300&wallet=GOLD"))["success"]);
        Eq("995.0", (await Api(server, Replay.ME, token))["ems"]);
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task AKillShotWithTheWrongAmmunitionIsScoredAfterTheOperatorChangesTheRuleAndRunsTheToolBetweenTwoStarts()
    {
        var (id, cookie, token) = host.SignedIn("hunter1", ProgramHost.Steam);
        await using (var first = await host.ServeAsync())
        {
            Eq("1", Update(await Hunt(first, token, 81), 6)["kill_id"]);
            var refused = await Hunt(first, token, 82, ammo: 10);  // not permitted on a rabbit: no score, no gm$
            Eq("""["Disqualified ", -1]""", T(Update(refused, 6)["score_text"], Update(refused, 6)["score"]));
            Assert.Equal(0, await first.StopAsync());
        }

        // the rule now permits it: the operator's tool lists the kill and, with --apply, scores and pays it
        File.WriteAllText(host.SampleFile, File.ReadAllText(host.SampleFile).Replace("[14, 15]]", "[14, 15, 10]]"));
        var (code, dry, _) = host.Run(["admin", "ethics"]);
        Assert.Equal(0, code);
        Assert.Contains($"\"account\":{id},\"kill\":2,\"species\":17,\"change\":\"requalify\"", dry);
        Assert.Contains("\"gmsPaid\":24", dry);
        Assert.Equal(0, host.Run(["admin", "ethics", "--apply"]).Code);

        await using var second = await host.ServeAsync();
        Eq("15048.0", (await Api(second, Replay.ME, token))["gms"]);  // 15000 and the two kills' 24 each
        Eq("[2, 2]", T((await Api(second, Replay.STATISTICS_TOTAL, token, $"user_id={id}"))["data"]!["animal"]!["17"]!["kills"],
            (await Hunters(second, "hunter1", "/hunts", cookie))["total"]));
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task OnALocalServerTheOnePlayerHuntsWithoutASignInAndHisWalletSurvivesARestart()
    {
        using var local = new ProgramHost(offline: true);
        await using (var first = await local.ServeAsync())
        {
            var updates = await Hunt(first, "", 81);
            Eq("""[1, 1200.0]""", T(Update(updates, 6)["kill_id"], Update(updates, 6)["score"]));
            Assert.Equal(0, await first.StopAsync());
        }
        await using var second = await local.ServeAsync();
        var connect = Json((await Game(second, Replay.CONNECT, "")).Body);
        Eq("""["hunter", 15024.0]""", T(connect["account"]!["handle"], connect["wallet"]!["gm"]));
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task AHunterActivatesAMissionHuntsWhatItAsksForAndIsPaidItsReward()
    {
        host.WriteMissions("Harvest a Test Rabbit");  // the operator's recording of the catalogue: the community server then has missions
        await using var server = await host.ServeAsync();
        var (_, _, token) = host.SignedIn("hunter1", ProgramHost.Steam);
        async Task<JsonNode> Missions(string path = Replay.MISSIONS, string form = "") => Json((await server.SendAsync("POST", "api.test", path, FormHeader, Encoding.ASCII.GetBytes($"oauth_access_token={token}&{form}"))).Body);

        Eq("""[[1], [], []]""", T((await Missions())["available"], (await Missions())["active"], (await Missions())["completed"]));
        Eq("true", await Missions(Replay.MISSION_ACTIVATE, "mission_id=1"));
        Eq("""[[], [1], []]""", T((await Missions())["available"], (await Missions())["active"], (await Missions())["completed"]));

        var updates = await Hunt(server, token, 81);
        Assert.Contains(updates, u => Py.Eq(u["update"], 3) && (string?)u["text"] == "Mission Harvest a Test Rabbit completed.");
        Eq("""[[], [], [1]]""", T((await Missions())["available"], (await Missions())["active"], (await Missions())["completed"]));
        Eq("15034.0", (await Api(server, Replay.ME, token))["gms"]);  // the kill's 24 and the mission's 10
    }

    /// <summary>#2122: the game never tells of the marsh, so the hunt there finishes nothing until the operator installs the place's shape: the next start then finishes it, and a new hunter's hunt there counts at once.</summary>
    [Fact]
    [Trait("Category", "E2E")]
    public async Task AHarvestInAnAreaTheGameNeverTellsOfCountsOnceTheOperatorInstallsItsShape()
    {
        host.WriteMissions("Harvest a Test Rabbit in the marsh");
        File.WriteAllText(Path.Combine(host.Data, State.MissionRulesFile), """{"1/0": "harvest; species: Test Rabbit; place: TEST_MARSH"}""");
        string[] Kill(int individual, int x) => [.. ProgramHost.RabbitKill(individual).Select(e => e.Replace("\"player_x\": -9593", $"\"player_x\": {x}, \"player_y\": 230"))];
        static async Task<JsonNode> Missions(ProgramHost.Serving server, string token, string path = Replay.MISSIONS, string form = "") => await Api(server, path, token, form);

        string token;
        await using (var first = await host.ServeAsync())
        {
            Assert.Contains("mission_areas.json: WARNING not found in data_dir", first.Out);
            (_, _, token) = host.SignedIn("hunter1", ProgramHost.Steam);
            Eq("true", await Missions(first, token, Replay.MISSION_ACTIVATE, "mission_id=1"));
            await Hunt(first, token, 81, kill: Kill(81, -9593));
            Eq("[1]", (await Missions(first, token))["active"]);
            Assert.Equal(0, await first.StopAsync());
        }
        File.WriteAllText(Path.Combine(host.Data, State.MissionAreasFile), """[{"define": "TEST_MARSH", "type": "cube", "p1": {"x": -9600, "y": 200, "z": 8000}, "p2": {"x": -9000, "y": 400, "z": 8200}}]""");
        Assert.Contains("would finish 1 objectives in 1 accounts, complete 1 missions and pay 10 gm$", host.Run(["admin", "missions-recheck"]).Out);

        await using var second = await host.ServeAsync();
        Assert.Contains("missions: 1 shapes from mission_areas.json", second.Out);
        for (var waited = 0; waited < 60_000 && !second.Out.Contains("start passes: missions checked", StringComparison.Ordinal); waited += 20)
            await Task.Delay(20);
        Eq("[1]", (await Missions(second, token))["completed"]);

        var (_, _, other) = host.SignedIn("hunter2", "76561190000000002");
        Eq("true", await Missions(second, other, Replay.MISSION_ACTIVATE, "mission_id=1"));
        await Hunt(second, other, 82, kill: Kill(82, -8999));  // a metre outside
        Eq("[1]", (await Missions(second, other))["active"]);
        await Hunt(second, other, 83, kill: Kill(83, -9001));
        Eq("[1]", (await Missions(second, other))["completed"]);
    }

    /// <summary>The website's upload of a backup zip, as the player's browser sends it: it waits for the operator.</summary>
    async Task<string> Upload(ProgramHost.Serving server, string cookie)
    {
        var reply = await server.SendAsync("POST", "web.test", "/account/restore", [("Content-Type", "application/zip"), ("X-Requested-With", "XMLHttpRequest"), Cookie(cookie)],
            File.ReadAllBytes(TestZip.Own().Write(host.Root)));
        Assert.Equal(200, reply.Status);
        return (string)Json(reply.Body)["status"]!;
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task ABackupUploadedOnTheWebsiteWaitsForTheOperatorWhoApprovesItWithTheReviewToolAndThePlayerHasItNext()
    {
        var (id, cookie, token) = host.SignedIn("player", "76561190000000000");  // the steam id the backup's claim key names
        await using (var first = await host.ServeAsync())
        {
            Assert.Equal("review", await Upload(first, cookie));
            Eq("[1000.0, \"player\"]", T((await Api(first, Replay.ME, token))["ems"], (await Api(first, Replay.ME, token))["handle"]));  // nothing is restored by itself
            Assert.Equal(0, await first.StopAsync());
        }

        var (code, list, _) = host.Run(["review", "list"]);
        Assert.Equal(0, code);
        var line = list.Split('\n').Single(l => l.StartsWith("1\t"));
        Assert.StartsWith($"1\taccount {id}\tuser id 1001\thandle sample\t", line);
        Assert.Contains("\tsteam id matches", line);
        var approved = host.Run(["review", "approve", "1", "--account", id.ToString()]);
        Assert.Equal(0, approved.Code);
        Assert.Contains($"approved 1, account {id}", approved.Out.Split(Environment.NewLine));
        Assert.Contains("nothing waits for review", host.Run(["review", "list"]).Out);

        await using var second = await host.ServeAsync();
        var me = await Api(second, Replay.ME, token);  // the same token: the account is the backup's now
        Eq("[\"sample\", 20000.25]", T(me["handle"], me["gms"]));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARejectedBackupIsDeletedAndTheAccountStaysAsItWas()
    {
        var (id, cookie, token) = host.SignedIn("player", "76561190000000000");
        await using (var first = await host.ServeAsync())
        {
            Assert.Equal("review", await Upload(first, cookie));
            Assert.Equal(0, await first.StopAsync());
        }
        var (code, output, _) = host.Run(["review", "reject", "1", "not", "yours"]);
        Assert.Equal(0, code);
        Assert.Contains($"rejected 1, account {id}: the zip and its row are deleted", output);
        Assert.Contains("nothing waits for review", host.Run(["review", "list"]).Out);
        await using var second = await host.ServeAsync();
        Eq("[\"player\", 15000.0]", T((await Api(second, Replay.ME, token))["handle"], (await Api(second, Replay.ME, token))["gms"]));
    }
}
