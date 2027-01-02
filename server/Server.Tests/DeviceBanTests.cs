using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server.Tests;

// the operator's ban of a PC by its device key (docs/server.md#pc-bans), through the real sign-in and device routes
public partial class SignInFlowTests
{
    const string PcA = "99999999999999801", PcB = "99999999999999802", PcC = "99999999999999803", PcD = "99999999999999804", Friend = "99999999999999805";

    /// <summary>A launcher's sign-in of the Steam account on the PC that keeps <paramref name="key"/> (null: a launcher that sends none): the exchange's answer. <paramref name="confirmed"/> runs between the browser's confirm and the exchange.</summary>
    async Task<Reply> AppSignIn(string steam, ECDsa? key, Action? confirmed = null)
    {
        var (verifier, challenge) = Pkce();
        var begun = await Begin("web.test", $"?challenge={challenge}&port=51234&state={AppState}", "/auth/app/start");
        var back = await Return("web.test", begun, steam);
        if (Location(back) == "/signin/handle") back = await PostForm("web.test", "/auth/handle", $"csrf={begun.Login}&handle=Hunter_{steam[^3..]}", Ck("hr_login", begun.Login));
        var code = CodeOf(await PostForm("web.test", "/auth/confirm", "csrf=" + begun.Login, Ck("hr_login", begun.Login)));
        confirmed?.Invoke();
        var form = $"code={code}&verifier={verifier}" + (key is null ? "" : $"&key={Uri.EscapeDataString(Jwk(key))}&kind=tpm&sig={Sig(key, "hr-exchange\n" + code)}");
        return await server.SendAsync("POST", "web.test", "/auth/app/exchange", [.. Form, ("X-Requested-With", "launcher")], Encoding.UTF8.GetBytes(form));
    }

    /// <summary><see cref="AppSignIn"/> that is let in: the session cookie.</summary>
    async Task<string> SignedIn(string steam, ECDsa? key)
    {
        var ok = await AppSignIn(steam, key);
        Assert.Equal(200, ok.Status);
        return Cookie(ok, "hr_session")!;
    }

    async Task<int> MeStatus(string cookie) => (await Get("web.test", "/auth/me", Ck("hr_session", cookie))).Status;

    long Id(string steam) => state.Store.AccountBySteam(steam)!.Value;

    (int Code, string Out, string Err) Admin(params string[] words)
    {
        var (output, error) = (new StringWriter(), new StringWriter());
        var code = DeviceBans.Command.Parse(words)!.Run(state, output, error);
        return (code, output.ToString(), error.ToString());
    }

    /// <summary>The preview of these words, then `--apply` with the check code it prints for them.</summary>
    (int Code, string Out, string Err) Apply(params string[] words)
    {
        var preview = Admin(["ban-device", .. words]);
        Assert.Equal((0, ""), (preview.Code, preview.Err));
        return Admin(["ban-device", .. words, "--apply", "--expect", CheckCodeIn(preview.Out)]);
    }

    // of the first command the preview suggests: the one for its own switches
    static string CheckCodeIn(string preview) => Regex.Match(preview, "--apply --expect ([0-9a-f]{8})").Groups[1].Value;

    string CheckCodeOf(long account, bool withLinked = false) => DeviceBans.CheckCode(state.Store.DeviceBanList(account, withLinked: withLinked).List!.Keys);

    string Jkt(string steam) => Assert.Single(state.Store.DeviceKeysOf(Id(steam))).Jkt;

    static ECDsa Pc() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    // everything a ban could write
    string Written()
    {
        using var con = state.Store.Open();
        return string.Join('\n', new[]
        {
            "SELECT id || ' ' || banned FROM accounts ORDER BY id", "SELECT steam_id64 || ' ' || ts || ' ' || reason || ' ' || COALESCE(lifted_ts, '') FROM banned_steam ORDER BY steam_id64",
            "SELECT key_jkt || ' ' || ts || ' ' || reason FROM banned_devices ORDER BY key_jkt", "SELECT hash || ' ' || COALESCE(key_jkt, '') FROM web_sessions ORDER BY hash",
        }.SelectMany(sql => con.Rows(sql).Select(r => (string)r[0]!).ToList()));
    }

    /// <summary>A and B share the PC `shared`; B also uses `second`, a PC of B's that C uses too; D has a PC of its own. Each account's cookie.</summary>
    async Task<(string A, string B, string C, string D)> FourAccounts(ECDsa shared, ECDsa second, ECDsa own)
    {
        var (a, b) = (await SignedIn(PcA, shared), await SignedIn(PcB, shared));
        await SignedIn(PcB, second);
        return (a, b, await SignedIn(PcC, second), await SignedIn(PcD, own));
    }

    [Fact]
    public async Task ThePreviewListsTheAccountsOfAKeyAndApartFromThemWhatIsReachedThroughOneAndWritesNothing()
    {
        using ECDsa shared = Pc(), second = Pc(), own = Pc();
        await FourAccounts(shared, second, own);
        var before = Written();
        state.Store.ReadOnly();  // as the command opens it: a write would throw
        var (code, output, _) = Admin("ban-device", Id(PcA).ToString());
        state.Store.ReadOnly(false);
        Assert.Equal(0, code);
        Assert.Equal(before, Written());
        var parts = output.Split("reached through others, not included:");
        Assert.Equal(2, parts.Length);
        foreach (var steam in (string[])[PcA, PcB]) Assert.Contains($"account {Id(steam)}\t", parts[0]);
        Assert.DoesNotContain($"account {Id(PcC)}\t", parts[0]);
        Assert.Contains($"found through account {Id(PcB)}", parts[1]);
        Assert.Contains($"account {Id(PcC)}\t", parts[1]);
        Assert.DoesNotContain($"account {Id(PcD)}\t", output);
        var (own1, all) = (CheckCodeOf(Id(PcA)), CheckCodeOf(Id(PcA), withLinked: true));
        Assert.NotEqual(own1, all);
        Assert.Contains($"1 device key(s), 2 account(s)", output);
        Assert.Contains($"  admin ban-device {Id(PcA)} --apply --expect {own1}", output);
        Assert.Contains($"2 device key(s), 3 account(s):", output);
        Assert.Contains($"  admin ban-device {Id(PcA)} --with-linked --apply --expect {all}", output);
    }

    [Fact]
    public async Task AFriendWhoUsedThePcIsBannedAndHisOwnPcWithItsOtherUserOnlyWithTheSwitch()
    {
        using ECDsa banned = Pc(), friends = Pc();
        await SignedIn(PcA, banned);
        await SignedIn(Friend, banned);
        await SignedIn(Friend, friends);
        var brother = await SignedIn(PcC, friends);
        var (a, his) = (Id(PcA).ToString(), state.Store.DeviceKeysOf(Id(PcC)).Single().Jkt);

        Assert.Equal(0, Apply(a).Code);
        Assert.True(state.Store.IsBanned(Friend));
        Assert.False(state.Store.IsBanned(PcC));
        Assert.Null(state.Store.DeviceBannedAt(his));
        Assert.Equal(200, await MeStatus(brother));
        Assert.Equal(200, (await AppSignIn(PcC, friends)).Status);

        var without = CheckCodeOf(Id(PcA));
        var (code, _, error) = Admin("ban-device", a, "--with-linked", "--apply", "--expect", without);  // the code of another choice
        Assert.Equal(1, code);
        Assert.Contains("does not fit", error);
        (code, _, error) = Admin("ban-device", a, "--only-key", DeviceBans.Short(his), "--apply", "--expect", without);
        Assert.Equal(1, code);
        Assert.Contains("needs --with-linked", error);
        Assert.Null(state.Store.DeviceBannedAt(his));

        // that one key alone, reached through the friend: it and its two accounts
        (code, var output, _) = Apply(a, "--only-key", DeviceBans.Short(his), "--with-linked");
        Assert.Equal(0, code);
        Assert.Equal(1, output.Split('\n').Count(l => l.StartsWith("key ", StringComparison.Ordinal)));
        Assert.Contains("banned now: 1 device key(s) and 1 account(s)", output);
        Assert.Contains($"banned before and left as it was: account {Id(Friend)} ", output);
        Assert.True(state.Store.IsBanned(PcC));
        Assert.NotNull(state.Store.DeviceBannedAt(his));
        Assert.Equal(403, (await AppSignIn(PcD, friends)).Status);
        Assert.Contains("banned now: 0 device key(s) and 0 account(s)", Apply(a, "--with-linked").Out);
    }

    [Fact]
    public async Task ApplyWithoutTheCheckCodeOfWhatItWouldBanChangesNothing()
    {
        using ECDsa shared = Pc(), second = Pc(), own = Pc(), another = Pc();
        await FourAccounts(shared, second, own);
        var (a, shown, before) = (Id(PcA).ToString(), CheckCodeOf(Id(PcA)), Written());
        foreach (var (words, why) in new (string[], string)[] { (["--apply"], "--apply needs --expect"), (["--apply", "--expect", "00000000"], "does not fit"), (["--apply", "--expect", CheckCodeOf(Id(PcA), withLinked: true)], "does not fit") })
        {
            var (code, _, error) = Admin(["ban-device", a, .. words]);
            Assert.Equal(1, code);
            Assert.Contains(why, error);
        }
        Assert.Equal(before, Written());

        await SignedIn(PcA, another);  // the same accounts, one more key than the preview showed
        Assert.Equal(1, Admin("ban-device", a, "--apply", "--expect", shown).Code);
        Assert.False(state.Store.IsBanned(PcA));
        Assert.Contains("no banned device key", Admin("ban-device", "--list").Out);
    }

    [Fact]
    public async Task AfterTheBanEverySessionOfTheListedAccountsIsRefusedAndTheirReasonIsTheOneGiven()
    {
        using ECDsa shared = Pc(), second = Pc(), own = Pc();
        var (a, b, c, d) = await FourAccounts(shared, second, own);
        state.Store.Ban(PcC, "an older ban", 1);
        var preview = Admin("ban-device", Id(PcA).ToString(), "came", "back", "--with-linked").Out;
        Assert.Contains($"  admin ban-device {Id(PcA)} 'came back' --with-linked --apply --expect ", preview);
        Assert.Equal(0, Apply(Id(PcA).ToString(), "came", "back", "--with-linked").Code);
        foreach (var cookie in (string[])[a, b, c]) Assert.Equal(401, await MeStatus(cookie));
        Assert.Equal(200, await MeStatus(d));
        Assert.Equal(("came back", "came back", "an older ban"), (state.Store.BanReason(PcA), state.Store.BanReason(PcB), state.Store.BanReason(PcC)));  // a ban that stood keeps its reason
        Assert.False(state.Store.IsBanned(PcD));
        Assert.Contains("came back", Admin("ban-device", "--list").Out);
    }

    /// <summary>settings.json `closed_value_file` (ClosedValueTests).</summary>
    [Fact]
    public async Task ASessionOfABannedPcGetsNoValueForTheClosedPart()
    {
        var file = Path.Combine(tmp, "closed.bin");
        File.WriteAllBytes(file, RandomNumberGenerator.GetBytes(1000));
        state.ClosedValue.Source = file;
        state.ClosedValue.Look(_ => { }, null);
        using var pc = Pc();
        var cookie = await SignedIn(PcA, pc);
        Task<Reply> Launch() => server.SendAsync("POST", "web.test", "/auth/launch", [.. Form, ("X-Requested-With", "launcher"), Ck("hr_session", cookie)], "closed_value=1"u8.ToArray());
        Assert.NotNull(JsonNode.Parse((await Launch()).Body)!["closed"]);

        Assert.Equal(0, Apply(Id(PcA).ToString()).Code);
        var refused = await Launch();
        Assert.Equal((401, """{"error":"signed out"}"""), (refused.Status, JsonNode.Parse(refused.Body)!.ToJsonString()));
    }

    [Fact]
    public async Task OnlyKeyBansThatPcAndItsAccountsAlone()
    {
        using ECDsa shared = Pc(), second = Pc(), own = Pc();
        var (_, _, c, _) = await FourAccounts(shared, second, own);
        var key = DeviceBans.Short(Jkt(PcA));
        Assert.Equal(0, Apply(Id(PcA).ToString(), "--only-key", key).Code);
        Assert.Equal((true, true, false), (state.Store.IsBanned(PcA), state.Store.IsBanned(PcB), state.Store.IsBanned(PcC)));
        Assert.Equal(200, await MeStatus(c));
        Assert.Equal(200, (await AppSignIn(PcC, second)).Status);
        Assert.Equal(403, (await AppSignIn(PcC, shared)).Status);
    }

    [Fact]
    public async Task ABannedPcIsRefusedAtTheExchangeAndTheAccountThatIsNotBannedRaisesOneAlert()
    {
        using ECDsa shared = Pc(), own = Pc();
        await SignedIn(PcA, shared);
        Assert.Equal(0, Apply(Id(PcA).ToString()).Code);
        var alerts = new List<string>();
        state.Guard.Post = alerts.Add;
        for (var i = 0; i < 3; i++)
        {
            var refused = await AppSignIn(Friend, shared);
            Assert.Equal((403, "locked"), (refused.Status, Status(refused)));
            Assert.Null(Cookie(refused, "hr_session"));
        }
        Assert.Contains("Refused on a banned PC", Assert.Single(alerts));
        Assert.False(state.Store.IsBanned(Friend));
        Assert.Empty(state.Store.DeviceKeysOf(Id(Friend)));  // the refused use is not recorded
        Assert.Equal(200, await MeStatus(await SignedIn(Friend, own)));  // from another PC
    }

    [Theory]
    [InlineData("/auth/device/refresh")]
    [InlineData("/auth/device/bind")]
    public async Task ABannedPcIsRefusedAtTheDeviceRoutesAndOnlyThatSessionEnds(string route)
    {
        using ECDsa shared = Pc(), own = Pc();
        await SignedIn(PcA, shared);
        // the friend's session made on another PC, and one that carried no key yet and now proves the banned one
        var elsewhere = await SignedIn(Friend, own);
        var here = await SignedIn(Friend, key: null);
        Assert.Equal(0, Apply(Id(PcA).ToString()).Code);
        var alerts = new List<string>();
        state.Guard.Post = alerts.Add;
        var (refused, _) = await Prove(here, shared, route);
        Assert.Equal((401, "signed_out"), (refused.Status, Status(refused)));
        Assert.Equal((401, 200), (await MeStatus(here), await MeStatus(elsewhere)));
        Assert.Single(alerts);
        Assert.False(state.Store.IsBanned(Friend));
        Assert.DoesNotContain(state.Store.DeviceKeysOf(Id(Friend)), k => k.Jkt == Jkt(PcA));
    }

    [Fact]
    public async Task OtherSignInsStayAsTheyWere()
    {
        using var shared = Pc();
        await SignedIn(PcA, shared);
        var keyless = await SignedIn(Friend, key: null);
        Assert.Equal(0, Apply(Id(PcA).ToString()).Code);
        Assert.Equal(200, await MeStatus(keyless));
        Assert.Equal(200, await MeStatus(await SignedIn(Friend, key: null)));
        Assert.Equal(200, await MeStatus(await SignIn(Friend)));
    }

    [Fact]
    public async Task UnbanDeviceLetsTheKeyInAndLeavesTheAccountsBannedAndUnbanningAnAccountLeavesThePc()
    {
        using ECDsa shared = Pc(), own = Pc();
        var onPc = await SignedIn(PcA, shared);
        var elsewhere = await SignedIn(PcA, own);
        var key = DeviceBans.Short(state.Store.DeviceKeysOf(Id(PcA)).Single(k => k.Jkt == state.Store.FindWebSession(onPc)!.KeyJkt).Jkt);
        Assert.Equal(0, Apply(Id(PcA).ToString(), "--only-key", key).Code);

        Assert.Equal([key], AdminApi.Unban(state, PcA).Done!.PcStillBanned);
        Assert.Matches(@"\tban lifted \d{4}-\d{2}-\d{2}\b", Admin("ban-device", Id(PcA).ToString()).Out);
        Assert.Equal((401, 200), (await MeStatus(onPc), await MeStatus(elsewhere)));  // the session of the banned PC does not come back
        Assert.Equal(403, (await AppSignIn(PcA, shared)).Status);

        state.Store.Ban(PcA, "again", (long)state.Clock());
        var (code, output, _) = Admin("unban-device", key);
        Assert.Equal(0, code);
        Assert.Contains("stay banned", output);
        Assert.Contains(PcA, output);
        Assert.True(state.Store.IsBanned(PcA));
        Assert.Equal(200, (await AppSignIn(Friend, shared)).Status);
        Assert.Equal(1, Admin("unban-device", key).Code);
    }

    [Fact]
    public async Task TheCleanupKeepsABannedKeysRowsAndDeletingTheAccountDoesNotLiftThePcBan()
    {
        using ECDsa shared = Pc(), own = Pc();
        await SignedIn(PcA, shared);
        await SignedIn(PcD, own);
        Assert.Equal(0, Apply(Id(PcA).ToString()).Code);
        var (later, a, d) = ((long)state.Clock() + (DeviceKeys.DeviceDays + 1) * 86400L, Id(PcA), Id(PcD));
        state.Store.PurgeDevices(later);
        Assert.Single(state.Store.DeviceKeysOf(a));
        Assert.Empty(state.Store.DeviceKeysOf(d));
        state.Store.DeleteAccount(a, later);
        Assert.Equal(403, (await AppSignIn(Friend, shared)).Status);
        Assert.Contains("accounts -", Admin("ban-device", "--list").Out);
        var unbanned = AdminApi.Unban(state, PcA).Done!;  // the account's keys went with it: those banned in one step with the Steam id are still named
        Assert.Null(unbanned.Account);
        Assert.Single(unbanned.PcStillBanned!);
    }

    [Fact]
    public async Task APlainAccountBanLeavesThePcFree()
    {
        using var shared = Pc();
        await SignedIn(PcA, shared);
        Assert.Equal(200, AdminApi.Ban(state, Id(PcA).ToString(), "cheating").Status);
        Assert.Equal("no banned device key\n", Admin("ban-device", "--list").Out.ReplaceLineEndings("\n"));
        var friend = await SignedIn(Friend, shared);
        Assert.Equal(200, (await Prove(friend, shared)).Reply.Status);
    }

    [Fact]
    public async Task ABannedPcStaysRefusedAtTheSignInWhileBindingIsOff()
    {
        using var shared = Pc();
        await SignedIn(PcA, shared);
        Assert.Equal(0, Apply(Id(PcA).ToString()).Code);
        state.Guard.Modes = state.Guard.Modes with { Bind = false };
        var refused = await AppSignIn(Friend, shared);
        Assert.Equal((403, "locked"), (refused.Status, Status(refused)));
    }

    [Fact]
    public async Task NoSessionIsBoundToABannedKeyByTheWriteItself()  // a sign-in or a proof that passed the first check while `ban-device` ran
    {
        using var shared = Pc();
        await SignedIn(PcA, shared);
        var keyless = await SignedIn(Friend, key: null);
        Assert.Equal(0, Apply(Id(PcA).ToString()).Code);
        var (friend, jkt) = (Id(Friend), Jkt(PcA));
        string[] made = [state.Store.CreateWebSession(friend, TimeSpan.FromHours(1), "app", launcher: true, keyJkt: jkt, keyKind: "tpm"), state.Store.CreateWebSession(friend, TimeSpan.FromHours(1), "app", shownJkt: jkt)];
        Assert.All(made, cookie => Assert.Null(state.Store.FindWebSession(cookie)));
        Assert.False(state.Store.UseKey(state.Store.FindWebSession(keyless)!.Hash, friend, null, jkt, "tpm", rekey: false, (long)state.Clock()));
        Assert.Null(state.Store.FindWebSession(keyless)!.KeyJkt);
        Assert.Empty(state.Store.DeviceKeysOf(friend));
    }

    [Fact]
    public async Task ASignInThatEndsUpWithNoSessionGetsTheBanAnswerAndNoCookie()
    {
        using var shared = Pc();
        await SignedIn(PcA, shared);
        var alerts = new List<string>();
        state.Guard.Post = alerts.Add;
        var refused = await AppSignIn(Friend, shared, () => state.Store.Ban(Friend, "cheating", (long)state.Clock()));
        Assert.Equal((403, "banned"), (refused.Status, Status(refused)));
        Assert.Null(Cookie(refused, "hr_session"));
        Assert.Empty(alerts);  // no "two accounts on one device" for a session that was not made
    }

    [Fact]
    public async Task ABannedAccountOnABannedPcIsAnsweredAsBanned()
    {
        using var shared = Pc();
        await SignedIn(PcA, shared);
        Assert.Equal(0, Apply(Id(PcA).ToString()).Code);
        var refused = await AppSignIn(Friend, shared, () => state.Store.Ban(Friend, "cheating", (long)state.Clock()));
        Assert.Equal((403, "banned"), (refused.Status, Status(refused)));
        Assert.Null(Cookie(refused, "hr_session"));
    }

    [Fact]
    public async Task ANewBanAfterAnUnbanAlertsAgain()
    {
        using var shared = Pc();
        await SignedIn(PcA, shared);
        var (jkt, alerts) = (Jkt(PcA), new List<string>());
        state.Guard.Post = alerts.Add;
        foreach (var at in (long[])[1000, 2000])
        {
            Assert.Null(state.Store.BanDevices(Id(PcA), null, false, CheckCodeOf(Id(PcA)), "cheating", at).Error);
            Assert.Equal(403, (await AppSignIn(Friend, shared)).Status);
            Assert.Equal(403, (await AppSignIn(Friend, shared)).Status);
            Assert.Null(state.Store.UnbanDevice(jkt).Error);
            var later = state.Clock() + SessionGuard.AlertSeconds;  // past the limit of one alert per account an hour
            state.Clock = () => later;
        }
        Assert.Equal(2, alerts.Count);
    }

    [Fact]
    public async Task AKeyIsNamedByAPrefixThatFitsItAlone()
    {
        const string One = "AAAAaaaaBBBBone-thumbprint", Two = "AAAAaaaaBBBBtwo-thumbprint";
        await SignedIn(PcA, key: null);
        var account = Id(PcA);
        foreach (var jkt in (string[])[One, Two]) state.Store.CreateWebSession(account, TimeSpan.FromHours(1), "app", keyJkt: jkt, keyKind: "tpm");
        var a = account.ToString();
        foreach (var (prefix, why) in new[] { ("AAAAaaa", "too short"), ("CCCCcccc", "no key that account"), ("AAAAaaaa", "2 keys begin with AAAAaaaa") })
        {
            var (code, _, error) = Admin("ban-device", a, "--only-key", prefix);
            Assert.Equal(1, code);
            Assert.Contains(why, error);
        }
        foreach (var jkt in (string[])[One, Two]) Assert.Equal(0, Apply(a, "--only-key", jkt[..15]).Code);
        Assert.Contains("2 keys begin with", Admin("unban-device", "AAAAaaaa").Err);
        Assert.Contains("too short", Admin("unban-device", "AAAA").Err);
        Assert.Equal(0, Admin("unban-device", One[..15]).Code);
        Assert.Equal((false, true), (state.Store.DeviceBannedAt(One) is not null, state.Store.DeviceBannedAt(Two) is not null));
    }

    [Theory]
    [InlineData("ban-device 1 --apply --expect")]
    [InlineData("ban-device 1 --expect 0a1b2c3d")]
    [InlineData("ban-device 1 --aply --expect 0a1b2c3d")]
    [InlineData("ban-device --apply")]
    [InlineData("unban-device")]
    public void ACommandWithAStrayOrAMissingWordIsNotRun(string line) => Assert.Null(DeviceBans.Command.Parse(line.Split(' ')));
}
