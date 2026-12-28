using System.Security.Cryptography;
using Resurgence.Server;

namespace Resurgence.Server.Tests;

/// <summary>`serve` on a database that holds the anti-cheat service's decisions, with the key file their hashes were made with, without it and with another one (Decisions.CheckKey). All values are invented.</summary>
[Collection("ProcessState")]  // the entry point swaps the console, the exit and stop hooks and Scoring's config
public sealed class DecisionKeyTests : IDisposable
{
    const string Gone = "76561190000000009";  // a player no account has

    readonly ProgramHost host = new();

    public void Dispose() => host.Dispose();

    string KeyFile => Path.Combine(host.Data, "state.db.jwtkey");

    void CallService()
    {
        var secret = Path.Combine(host.Root, "secret");
        File.WriteAllText(secret, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        host.Config[SeamSettings.Mode] = SeamSettings.Enforce;
        host.Config[SeamSettings.Service] = "http://127.0.0.1:1";  // nobody listens: every call fails
        host.Config[SeamSettings.SecretFile] = secret;
    }

    static string Player(State state, string steam) => new SeamRefs(state.Store.JwtKey).Player(steam);

    static void Decide(State state, string player)
    {
        var now = Store.Now();
        Assert.True(Decisions.Solo(state.Store, player, now + 86400, now * 1000));
        Assert.True(Decisions.Brought(state.Store, player, null, hidden: true, now * 1000));
    }

    /// <summary>An account with a solo-only limit and a `brought` decision about its player.</summary>
    (State State, long Account, string Player) Limited()
    {
        var (id, _, _) = host.SignedIn("hunter1", ProgramHost.Steam);
        var state = host.Open();
        var player = Player(state, ProgramHost.Steam);
        Decide(state, player);
        return (state, id, player);
    }

    static string Rows(State state, string sql)
    {
        using var con = state.Store.Open();
        return string.Join("\n", con.UncheckedRows(sql).Select(r => string.Join("|", r)));
    }

    /// <summary>Everything the start's purge could take.</summary>
    static string Stored(State state) =>
        string.Join("\n--\n", Rows(state, "SELECT * FROM solo_players ORDER BY player"), Rows(state, "SELECT * FROM brought_decisions ORDER BY player"), Rows(state, "SELECT * FROM decision_deletions ORDER BY player"));

    /// <summary>`serve` until the start's purge of the decisions ran, then stopped: what it printed.</summary>
    async Task<string> Served()
    {
        await using var server = await host.ServeAsync();
        for (var waited = 0; !server.Out.Contains("sessions, device keys, decisions", StringComparison.Ordinal); waited += 20)
        {
            Assert.True(waited < 30_000, server.Out);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Assert.Equal(0, await server.StopAsync());
        return server.Out;
    }

    /// <summary>A `serve` that ends before it listens: what it printed.</summary>
    async Task<string> Refused()
    {
        try { await using var server = await host.ServeAsync(); }
        catch (InvalidOperationException e) { return e.Message; }
        Assert.Fail("the server started");
        return "";
    }

    static void Run(State state, string sql, params object?[] args)
    {
        using var con = state.Store.Open();
        con.Exec(sql, args);
    }

    string Fingerprint(State state) => Rows(state, "SELECT fingerprint FROM decision_key");

    static string Of(byte[] key) => new SeamRefs(key).Fingerprint;

    void Damage(string damage)
    {
        if (damage == "lost") File.Delete(KeyFile);
        else File.WriteAllBytes(KeyFile, damage == "empty" ? [] : RandomNumberGenerator.GetBytes(32));
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("lost", false, true)]
    [InlineData("empty", false, true)]
    [InlineData("changed", false, true)]
    [InlineData("lost", true, true)]  // a database from before the key's fingerprint was kept
    [InlineData("changed", true, true)]
    [InlineData("lost", false, false)]  // the service off: the start's purge runs all the same
    public async Task AKeyFileThatDoesNotMatchTheStoredDecisionsStopsTheStartAndTheOldOneBringsThemBack(string damage, bool noFingerprint, bool service)
    {
        if (service) CallService();
        var (state, _, _) = Limited();
        await Served();
        if (noFingerprint) Run(state, "DELETE FROM decision_key");
        var key = File.ReadAllBytes(KeyFile);
        var stored = Stored(state);
        Damage(damage);

        Assert.Contains($"decisions are stored that {KeyFile} does not match", await Refused());
        Assert.Equal(stored, Stored(state));
        Assert.Equal(damage != "lost", File.Exists(KeyFile));  // none is made in the lost one's place

        File.WriteAllBytes(KeyFile, key);
        await Served();
        Assert.Equal(stored, Stored(state));
        var restarted = host.Open();
        _ = Decided.Seam(restarted, new FakeService(), host.Root, SeamSettings.Enforce);
        Assert.Contains(ProgramHost.Steam, restarted.SoloUntil.Keys);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task WithNoDecisionStoredAnyKeyFileStarts()
    {
        Decisions.CheckKey(host.Open().Store, calls: false);
        Assert.False(File.Exists(KeyFile));  // with the service off no key is made for it

        CallService();
        await Served();
        File.Delete(KeyFile);
        await Served();
        File.WriteAllBytes(KeyFile, RandomNumberGenerator.GetBytes(32));
        await Served();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFingerprintDoesNotOutliveItsKeyWhileNothingIsStored()
    {
        CallService();
        await Served();
        File.WriteAllBytes(KeyFile, RandomNumberGenerator.GetBytes(32));
        host.Config[SeamSettings.Mode] = SeamSettings.Off;
        await Served();
        Limited();  // stored since, under the key that is there now
        CallService();
        await Served();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AKeyThatNoAccountCanProveIsKeptWithOneWarningAndNothingIsDropped()
    {
        CallService();
        var state = host.Open();
        var first = state.Store.JwtKey;
        // a database from before the fingerprint was kept, with the limit of a player no account has, and a key file replaced since
        Assert.True(Decisions.Solo(state.Store, new SeamRefs(first).Player(Gone), Store.Now() + 86400, Store.Now() * 1000, known: false));
        var stored = Stored(state);
        var second = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(KeyFile, second);

        Assert.Contains($"nothing tells whether {KeyFile} made them", await Served());
        Assert.Equal(Of(second), Fingerprint(state));
        Assert.Equal(stored, Stored(state));
        Assert.DoesNotContain("nothing tells whether", await Served());

        // the way back the warning names
        File.WriteAllBytes(KeyFile, first);
        await Refused();
        Run(state, "DELETE FROM decision_key");
        await Served();
        Assert.Equal(Of(first), Fingerprint(state));
        Assert.Equal(stored, Stored(state));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheOperatorCanVouchForAKeyNoAccountProves()
    {
        var state = host.Open();
        Decide(state, Player(state, Gone));  // as an older server's delete leaves it: an account had it, and no delete is on record
        Assert.Contains("INSERT OR REPLACE INTO decision_key VALUES (1, 'accept')", await Refused());
        Run(state, "INSERT OR REPLACE INTO decision_key VALUES (1, 'accept')");
        Assert.Contains($"{KeyFile} is kept, as decision_key says", await Served());
        Assert.Equal(Of(File.ReadAllBytes(KeyFile)), Fingerprint(state));
    }

    [Fact]
    public void NoKeyFileIsMadeWhileDecisionsAreStored()
    {
        Limited();
        File.Delete(KeyFile);
        Assert.Throws<InvalidOperationException>(() => new Store(Path.Combine(host.Data, "state.db")).JwtKey);
        Assert.False(File.Exists(KeyFile));
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("lost", false)]
    [InlineData("changed", false)]
    [InlineData("lost", true)]
    [InlineData("changed", true)]
    public void MpHarvestsRefusesAKeyThatDoesNotMatchBeforeItReadsOrMakesOne(string damage, bool apply)
    {
        CallService();
        var (state, _, _) = Limited();
        var stored = Stored(state);
        Damage(damage);
        var (code, _, err) = host.Run(apply ? ["admin", "mp-harvests", "--apply"] : ["admin", "mp-harvests"]);
        Assert.Equal(1, code);
        Assert.Contains($"{KeyFile} does not match", err);
        Assert.Equal(damage != "lost", File.Exists(KeyFile));
        Assert.Equal("", Fingerprint(state));
        Assert.Equal(stored, Stored(state));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void ADryRunOfMpHarvestsMakesNoKeyFile()
    {
        CallService();
        host.Open();
        var (code, _, err) = host.Run(["admin", "mp-harvests"]);
        Assert.True(code == 0, err);
        Assert.False(File.Exists(KeyFile));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void TheCommandsThatWriteUnderTheKeyRefuseAnotherOne()
    {
        var (state, id, player) = Limited();
        var zip = TestZip.Own().Hunts().Write(host.Root);
        var imported = host.Run(["import", "backup", zip, "--account", id.ToString()]);
        Assert.True(imported.Code == 0, imported.Err + imported.Out);
        var stored = Stored(state);
        Damage("changed");
        foreach (string[] words in (string[][])[
                     ["admin", "restore-brought", player],
                     ["admin", "revoke", id.ToString(), "--delete", "--force", "--apply"],
                     ["admin", "bounty", "pay", "1", "hunter1", "P1", "--no-thread", "--apply"]])
        {
            var (code, _, err) = host.Run(words);
            Assert.True(code == 1 && err.Contains($"{KeyFile} does not match", StringComparison.Ordinal), $"{string.Join(' ', words)}: {code} {err}");
        }
        Assert.True(state.Store.AccountExists(id));
        Assert.Equal(stored, Stored(state));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADecidedPlayerWhoseAccountWasDeletedStopsNoStart()
    {
        var (state, id, _) = Limited();
        state.Store.DeleteAccount(id);  // its solo-only limit stays, and no account has its hash
        Assert.Equal("", Rows(state, "SELECT * FROM brought_decisions"));
        await Served();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheStartStillPurgesThePlayerAnOlderServerDeleted()
    {
        var (state, _, player) = Limited();
        var gone = Player(state, Gone);
        Decide(state, gone);
        await Served();
        Assert.Equal(player, Rows(state, "SELECT player FROM brought_decisions"));
        Assert.Equal(gone, Rows(state, "SELECT player FROM decision_deletions"));
    }
}
