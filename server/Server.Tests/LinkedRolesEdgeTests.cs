using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Linked Roles when what is stored or what a row holds is not what the server wrote: tokens it cannot read, a table that is gone, a score that is no number. Discord faked.</summary>
[Trait("Category", "Integration")]
public class LinkedRolesEdgeTests : StateTestBase, IAsyncLifetime
{
    const string Guild = "900000000000000001", Verified = "900000000000000002", Veteran = "900000000000000003";
    const string A = "111111111111111111";
    readonly FakeDiscord discord = new();
    readonly List<string> log = [];
    Loopback server = null!;

    LinkedRoles Roles => server.Services.GetRequiredService<LinkedRoles>();

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        state.CreateAccount(8, "second");
        var cfg = new JsonObject(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))))
        {
            ["discord_client_id"] = "123456789012345678", ["discord_client_secret"] = "test-secret",
            ["discord_role_bot_token"] = "role-bot-token", ["discord_guild_id"] = Guild, ["discord_role_verified"] = Verified, ["discord_role_veteran"] = Veteran,
        };
        server = await Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp, discordHttp: new HttpClient(discord));
        Roles.Log = line => { lock (log) log.Add(line); };
        discord.Members[A] = [];
        discord.UserId = A;
        var cookie = state.Store.CreateWebSession(8, TimeSpan.FromHours(1));
        var reply = await server.SendAsync("GET", "web.test", $"/discord/callback?code=c&state={Uri.EscapeDataString(Roles.StateFor(cookie))}", [("Cookie", "hr_session=" + cookie)]);
        Assert.Matches("result=(linked|rewarded)$", reply.Headers.Single(h => h.Name == "Location").Value);
        log.Clear();
        discord.Asked.Clear();
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    void Exec(string sql, params object[] args)
    {
        using var con = state.Store.Open();
        con.Exec(sql, args);
    }

    [Theory]
    [InlineData("not base64 %%%")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]  // base64 of bytes sealed by no key
    public async Task TokensThisServersKeyCannotOpenAreDroppedAndTheLinkStays(string junk)
    {
        Exec("UPDATE discord_links SET access_token = ?, refresh_token = ?, expires_ts = 1 WHERE account_id = 8", junk, junk);
        Assert.False(await Roles.PushAsync(8));
        Assert.Contains("discord push of account 8: its tokens cannot be read with this server's key", log);
        using var con = state.Store.Open();
        Assert.Equal((A, true), (con.Rows("SELECT discord_id, refresh_token IS NULL FROM discord_links WHERE account_id = 8").Select(r => ((string)r[0], (long)r[1] == 1)).Single()));
        Assert.Empty(discord.Asked.Where(c => c.Path == "/api/v10/oauth2/token" && c.Form.GetValueOrDefault("grant_type") == "refresh_token"));  // Discord was not asked to refresh what could not be read
    }

    [Fact]
    public async Task DeletingAnAccountWhoseTokensCannotBeReadRevokesNothingAndStillDeletes()
    {
        Exec("UPDATE discord_links SET access_token = 'junk', refresh_token = 'junk' WHERE account_id = 8");
        var cookie = state.Store.CreateWebSession(8, TimeSpan.FromHours(1));
        var reply = await server.SendAsync("POST", "web.test", "/account/delete",
            [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "x"), ("Cookie", "hr_session=" + cookie)], "confirm=delete"u8.ToArray());
        Assert.Equal(200, reply.Status);
        await server.FinishDeletes(state);
        Assert.Contains("discord unlink of account 8: no token left to revoke", log);
        Assert.Empty(discord.Revokes);
        Assert.False(state.Store.AccountExists(8));
    }

    [Fact]
    public async Task ASweepThatCannotReadTheLinkTableIsLoggedAndPushesNothing()
    {
        Exec("ALTER TABLE discord_links RENAME TO discord_links_old");
        Assert.Equal(0, await Roles.SweepAsync());
        Assert.Contains(log, l => l.StartsWith("discord sweep: ", StringComparison.Ordinal) && l.Contains("discord_links", StringComparison.Ordinal));
        Assert.Empty(discord.Puts);
    }

    [Fact]
    public async Task AScoreThatIsNoNumberStopsThatAccountsRolesAndTheSweepSaysSo()
    {
        Exec("UPDATE accounts SET account = json_set(account, '$.hunterscore', 'lots') WHERE id = 8");
        Assert.Equal(0, await Roles.SweepAsync());
        Assert.Contains(log, l => l.StartsWith("discord roles of account 8: ", StringComparison.Ordinal));
        Assert.Contains(log, l => l.StartsWith("discord push of account 8: ", StringComparison.Ordinal));
        Assert.Empty(discord.Puts);  // nothing was pushed to Discord, and the guild's roles were not touched
        using var con = state.Store.Open();
        Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM discord_links WHERE account_id = 8"));  // the link stays
    }
}
