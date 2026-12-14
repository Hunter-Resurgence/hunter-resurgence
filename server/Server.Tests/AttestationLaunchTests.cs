using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>What a launch of an attesting server gives the launcher (its seed, launch id and payload), the hunt it binds, the payload route, a hunt tagged end to end over HTTP and the operator's list.</summary>
[Trait("Category", "Integration")]
public class AttestationLaunchTests : StateTestBase
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    // invented: a payload's bytes and its build secret
    internal static readonly byte[] Blob = [.. Enumerable.Range(0, 300).Select(i => (byte)(i * 31 + 5))];
    internal static readonly byte[] Secret = [.. Enumerable.Range(0, 32).Select(i => (byte)(i * 7 + 3))];

    static Attestation Report() => new(AttestationMode.Report, 3, Blob, new Dictionary<int, byte[]> { [3] = Secret });

    /// <summary>A server online: offline, the replay answers every /auth route.</summary>
    async Task<Loopback> Start(Attestation? attestation)
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false, attestation: attestation);
        return await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    (string, string) Cookie() => ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");

    /// <summary>POST /auth/launch of the <paramref name="form"/> (a hunt) as the launcher sends it, signed in as ME; the reply's JSON.</summary>
    async Task<JsonObject> Launch(Loopback server, string form = "reserve=1&lodge=11")
    {
        var reply = await server.SendAsync("POST", "web.test", "/auth/launch",
            [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"), ("User-Agent", "HunterResurgence-Launcher/0.50.1"), Cookie()],
            Encoding.UTF8.GetBytes(form));
        Assert.Equal(200, reply.Status);
        return JsonNode.Parse(reply.Body)!.AsObject();
    }

    /// <summary>The game session the launch URL carries (its first path segment).</summary>
    static string SessionOf(JsonObject launch) => Regex.Match((string)launch["url"]!, @"://game_web\.test/([0-9a-f]{40})/").Groups[1].Value;

    long LatestHunt()
    {
        using var con = state.Store.Open(ME);
        return (long)con.Scalar("SELECT id FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1")!;
    }

    /// <summary>The launch ME's latest hunt is bound to (null: none yet).</summary>
    string? Bound()
    {
        using var con = state.Store.Open(ME);
        return con.Scalar("SELECT launch FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1") as string;
    }

    [Fact]
    public async Task ALaunchOfAnAttestingServerGivesAFreshSeedItsLaunchIdAndThePayload()
    {
        await using var server = await Start(Report());
        var first = await Launch(server);
        Assert.Matches(@"\A[0-9a-f]{32}\z", (string)first["seed"]!);
        var launch = (string)first["launchId"]!;
        Assert.InRange(launch.Length, 1, 63);
        Assert.Equal(state.Store.LaunchOf(SessionOf(first)), launch);  // the launch the game's tokens carry
        Assert.Equal(3L, (long)first["payload"]!["version"]!);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Blob)), (string)first["payload"]!["sha256"]!);
        Assert.StartsWith(ProtocolLiterals.LaunchScheme + "://", (string)first["url"]!);

        var second = await Launch(server);
        Assert.NotEqual((string)first["seed"]!, (string)second["seed"]!);
        Assert.NotEqual(launch, (string)second["launchId"]!);
    }

    [Fact]
    public async Task WithAttestationOffTheLaunchReplyIsTheUrlAlone()
    {
        await using var server = await Start(null);
        var reply = await Launch(server);
        Assert.Equal(["url"], reply.Select(kv => kv.Key));
    }

    [Fact]
    public async Task ThePayloadIsServedToASignedInPlayerByItsHashOnly()
    {
        await using var server = await Start(Report());
        var sha = Convert.ToHexStringLower(SHA256.HashData(Blob));
        var reply = await server.SendAsync("GET", "web.test", "/auth/payload/" + sha, [Cookie()]);
        Assert.Equal(200, reply.Status);
        Assert.Contains(("Content-Type", "application/octet-stream"), reply.Headers);
        Assert.Equal(Blob, reply.Body);
        Assert.Equal(404, (await server.SendAsync("GET", "web.test", "/auth/payload/" + new string('0', 64), [Cookie()])).Status);
        Assert.Equal(401, (await server.SendAsync("GET", "web.test", "/auth/payload/" + sha, [])).Status);
    }

    [Fact]
    public async Task WithAttestationOffThereIsNoPayload()
    {
        await using var server = await Start(null);
        Assert.Equal(404, (await server.SendAsync("GET", "web.test", "/auth/payload/" + Convert.ToHexStringLower(SHA256.HashData(Blob)), [Cookie()])).Status);
    }

    [Fact]
    public async Task AHuntWhoseHeartbeatsCarryTheTagsOfItsLaunchStaysAttested()
    {
        await using var server = await Start(Report());
        var launch = await Launch(server);
        var (seed, id, session) = (Convert.FromHexString((string)launch["seed"]!), (string)launch["launchId"]!, SessionOf(launch));
        Assert.Equal(id, Bound());  // bound by the launch reply, before any heartbeat
        for (var number = 1u; number <= 3; number++)
        {
            // the first brings a minigame score to a board, so its tag is required
            var events = number == 1 ? """{"event": 17, "game_id": 1, "score": 200}""" : "";
            var body = Encoding.ASCII.GetBytes($$"""{"events": [{{events}}], "n": {{number}}}""");
            var reply = await server.SendAsync("POST", "gameserver.test", Replay.HEARTBEAT,
                [("X-Hun-Session", session), (Attestation.Header, AttestTags.Mint(Secret, seed, id, number * 10, body, 0x0002_0000))], body);
            Assert.Equal(200, reply.Status);
        }
        using var con = state.Store.Open(ME);
        var row = con.Rows("SELECT attestation, attested, tag_number, verdict_flags, verdict FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1").Single();
        Assert.Equal(("report", 1L, 30L, 0L, 0x0002_0000L), ((string)row[0], (long)row[1], (long)row[2], (long)row[3], (long)row[4]));  // counts in the high bits flag nothing
    }

    [Fact]
    public async Task ATutorialLaunchDoesNotBindTheHuntBeforeIt()
    {
        await using var server = await Start(Report());
        state.NoteLaunch(ME, "reserve=1&lodge_id=11"u8.ToArray());  // the game's own start: no launch bound
        var tutorial = await Launch(server, "tutorial=2");
        Assert.NotNull(tutorial["launchId"]);
        Assert.Null(Bound());
    }

    [Fact]
    public async Task TheOperatorListsTheUnattestedHuntAndNotTheAttestedOne()
    {
        await using var server = await Start(Report());
        state.NoteLaunch(ME, "reserve=1&lodge_id=11"u8.ToArray());
        state.HeartbeatReply(ME, Events());  // a hunt's first heartbeat may come untagged
        state.HeartbeatReply(ME, Events());  // a later one may not
        var unattested = LatestHunt();
        state.NoteLaunch(ME, "reserve=1&lodge_id=11"u8.ToArray());
        state.HeartbeatReply(ME, Events());
        Assert.NotEqual(unattested, LatestHunt());

        var list = JsonNode.Parse(await server.Http.GetStringAsync($"http://localhost/admin/attestation?account={ME}"))!.AsArray();
        var hunt = Assert.Single(list)!;
        Assert.Equal((unattested, "report", 0L, 0L), ((long)hunt["hunt"]!, (string)hunt["mode"]!, (long)hunt["attested"]!, (long)hunt["flags"]!));
    }
}

/// <summary>settings.json `attestation` and `payloads`.</summary>
public class AttestationSettingsTests : StateTestBase
{
    static readonly byte[] Blob = AttestationLaunchTests.Blob, Secret = AttestationLaunchTests.Secret;
    static readonly string SecretHex = Convert.ToHexStringLower(Secret);

    /// <summary>A settings file's root as read from disk, beside the payload file `payload.bin`.</summary>
    JsonObject Root(string? mode, params JsonObject[] payloads)
    {
        File.WriteAllBytes(Path.Combine(tmp, "payload.bin"), Blob);
        var root = new JsonObject { ["payloads"] = new JsonArray([.. payloads]) };
        if (mode is not null) root["attestation"] = mode;
        return JsonNode.Parse(root.ToJsonString())!.AsObject();
    }

    static JsonObject Entry(long version, string? file = "payload.bin", string? secret = null)
    {
        var e = new JsonObject { ["version"] = version, ["secret"] = secret ?? SecretHex };
        if (file is not null) e["file"] = file;
        return e;
    }

    [Fact]
    public void AnAttestingModeWithAServedPayloadGivesItsModeAndTheFilesFullPath()
    {
        var parsed = Attestation.Parse(Root("enforce", Entry(2, file: null), Entry(3)), tmp)!;
        Assert.Equal("enforce", (string)parsed["mode"]!);
        Assert.Equal(Path.Combine(tmp, "payload.bin"), (string)parsed["payloads"]![1]!["file"]!);
        var attestation = Attestation.Of(parsed)!;
        Assert.Equal((AttestationMode.Enforce, 3, Convert.ToHexStringLower(SHA256.HashData(Blob))), (attestation.Mode, attestation.Version, attestation.Sha256));
        Assert.Equal(Blob, attestation.Blob);
        Assert.Equal(Secret, attestation.SecretOf(2));  // an older build whose launches may still run
        Assert.Null(attestation.SecretOf(4));
    }

    [Fact]
    public void WithoutTheAttestationKeyItIsOff()
    {
        Assert.Null(Attestation.Parse(Root(null), tmp));
        Assert.Null(Attestation.Parse(Root(null, Entry(3)), tmp));
        Assert.Null(Attestation.Parse(Root("off", Entry(3)), tmp));
    }

    [Fact]
    public void ReportWithoutAServedPayloadIsRefused()
    {
        Assert.Throws<InvalidDataException>(() => Attestation.Parse(Root("report"), tmp));
        Assert.Throws<InvalidDataException>(() => Attestation.Parse(Root("report", Entry(3, file: null)), tmp));
    }

    [Fact]
    public void AShortSecretIsRefusedWithoutBeingQuoted()
    {
        var secret = SecretHex[..63];
        var error = Assert.Throws<InvalidDataException>(() => Attestation.Parse(Root("report", Entry(3, secret: secret)), tmp));
        Assert.DoesNotContain(secret, error.Message);
    }

    [Fact]
    public void TwoServedPayloadsAreRefused() =>
        Assert.Throws<InvalidDataException>(() => Attestation.Parse(Root("report", Entry(2), Entry(3)), tmp));
}

/// <summary>The database of attested hunts: what a store opened without the setting (an admin tool) takes from the server that enforced, and the upgrade from schema 55.</summary>
public class AttestationStoreTests : StateTestBase
{
    static readonly long Second = Store.SecondSeasonStart;
    const long Deer = 1, A = 30, B = 31;

    static Attestation Enforce() => new(AttestationMode.Enforce, 1, "invented payload"u8.ToArray(), new Dictionary<int, byte[]> { [1] = [.. Enumerable.Range(0, 32).Select(i => (byte)(i * 5 + 1))] });

    State Open(Attestation? attestation) => new(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, attestation: attestation);

    static string Iso(long ts) => DateTimeOffset.FromUnixTimeSeconds(ts).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    /// <summary>A deer harvest of this server, made in the hunt <paramref name="hunt"/> (null: none).</summary>
    void Harvest(long id, long kill, long? hunt, string score, long ts)
    {
        var e3 = $$"""{"event": 3, "individual": {{kill}}, "extended_species": {{Deer}}}""";
        var made = hunt is { } h ? $$""", "expedition_id": {{h}}""" : "";
        using var con = state.Store.Open(id);
        con.Exec("INSERT INTO events (account_id, event, body) VALUES ($a, 3, ?)", e3);
        con.Exec("INSERT INTO kills (account_id, kill_id, individual, species, harvest) VALUES ($a, ?, ?, ?, ?)", kill, kill, Deer, e3);
        con.Exec("INSERT INTO harvests (account_id, kill_id, body, hidden) VALUES ($a, ?, ?, 0)", kill, $$"""{"score": {{score}}, "species": {{Deer}}, "timestamp": "{{Iso(ts)}}"{{made}}}""");
        Aggregates.OnHarvest(con, kill);
    }

    /// <summary>The all-time deer score board as <paramref name="viewer"/> sees it, "handle:value" in rank order.</summary>
    static string Board(BoardQueries boards, long? viewer) =>
        string.Join(" ", boards.Rows(false, 0, Deer, 0, 10, viewer).Select(r => FormattableString.Invariant($"{r.Handle}:{r.Value}")));

    [Fact]
    public void TestAStoreOpenedWithoutTheSettingKeepsTheShadowedHuntsOfAnEnforcingServerOffTheBoards()
    {
        state = Open(Enforce());
        state.CreateAccount(A, "alpha");
        state.CreateAccount(B, "bravo");
        state.NoteLaunch(A, "start=100&reserve=2"u8.ToArray());
        long hunt;
        using (var con = state.Store.Open(A))
        {
            hunt = (long)con.Scalar("SELECT MAX(id) FROM expeditions WHERE account_id = $a")!;
            con.Exec("UPDATE expeditions SET attestation = 'enforce', attested = 0 WHERE account_id = $a AND id = ?", hunt);
        }
        Harvest(A, 1, hunt, "90", Second + 20);
        Harvest(B, 1, null, "70", Second + 15);
        using (var con = state.Store.Open(A))
            Aggregates.Rebuild(con, A);
        Assert.Equal("bravo:70", Board(state.Boards, B));
        Assert.Equal("alpha:90 bravo:70", Board(state.Boards, A));

        var bare = new Store(Db);
        Assert.Equal("bravo:70", Board(new BoardQueries(bare, -1), B));
        Assert.Equal("alpha:90 bravo:70", Board(new BoardQueries(bare, -1), A));
        using var check = bare.Open();
        Assert.EndsWith(";shadow", (string)check.Scalar("SELECT fingerprint FROM aggregate_marks WHERE name = 'bests'")!);
    }

    [Fact]
    public void TestSchemaOfVersion55GetsTheOwnersRowsAndTheShownCounts()
    {
        state = Open(null);
        state.CreateAccount(A, "alpha");
        Harvest(A, 1, null, "90", Second + 20);
        using (var con = state.Store.Open())
        {
            con.Exec("DROP TABLE bests");
            con.Exec("""
                CREATE TABLE bests (
                    account_id INTEGER NOT NULL, season INTEGER NOT NULL, species INTEGER NOT NULL, kind INTEGER NOT NULL,
                    value REAL NOT NULL, kill INTEGER NOT NULL, ts INTEGER NOT NULL, weapon TEXT, animal INTEGER NOT NULL, unsure INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (account_id, season, species, kind)) WITHOUT ROWID
                """);
            con.Exec("CREATE INDEX bests_board ON bests (season, kind, species, value DESC, ts, account_id)");
            con.Exec("INSERT INTO bests (account_id, season, species, kind, value, kill, ts, weapon, animal, unsure) VALUES (?, 0, ?, 0, 12, 1, ?, NULL, 1, 0)", A, Deer, Second + 20);
            con.Exec("DROP TABLE event_counts");
            con.Exec("CREATE TABLE event_counts (account_id INTEGER NOT NULL, event TEXT NOT NULL, count INTEGER NOT NULL, PRIMARY KEY (account_id, event)) WITHOUT ROWID");
            con.Exec("CREATE INDEX event_counts_board ON event_counts (event, count DESC)");
            con.Exec("INSERT INTO event_counts (account_id, event, count) VALUES (?, 'invented_event', 3)", A);
            con.Exec("PRAGMA user_version = 55");
        }

        state = Open(null);
        Assert.Equal("alpha:90", Board(state.Boards, null));
        using var check = state.Store.Open();
        Assert.Equal((long)Store.Version, check.Scalar("PRAGMA user_version"));
        Assert.Equal(1L, check.Scalar("SELECT COUNT(*) FROM pragma_table_info('bests') WHERE name = 'own'"));
        Assert.Equal(3L, check.Scalar("SELECT shown FROM event_counts WHERE account_id = ? AND event = 'invented_event'", A));
    }
}
