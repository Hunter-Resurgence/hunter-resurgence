using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A ban holds the banned account's archived profiles, and its unban releases exactly those.</summary>
public class BanHoldTests : StateTestBase
{
    int accounts;
    readonly List<string> alerts = [];
    readonly Claims claims;

    public BanHoldTests()
    {
        state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        HoldArchive.Make(Path.Combine(tmp, "archive.db"));
        state.OldProfiles = new Archive(Path.Combine(tmp, "archive.db"));
        claims = new Claims(state, state.OldProfiles, tmp) { Alert = alerts.Add };
    }

    (long Id, string Steam) Account(string handle, long? id = null)
    {
        var number = id ?? state.Store.NextServerId();
        var steam = "7656119000000300" + accounts++;
        state.CreateAccount(number, handle, steam);
        return (number, steam);
    }

    AdminApi.BanResult Ban(long account) => AdminApi.Ban(state, account.ToString(), "reason").Done!;

    AdminApi.BanResult Unban(string steam) => AdminApi.Unban(state, steam).Done!;

    static long[] Uids(List<Holds.Profile>? list) => [.. (list ?? []).Select(p => p.Uid)];

    long[] Held()
    {
        using var con = state.Store.Open();
        return [.. con.Rows("SELECT archived_uid FROM held_profiles ORDER BY archived_uid").Select(r => (long)r[0])];
    }

    void Sql(string sql, params object[] args)
    {
        using var con = state.Store.Open();
        con.Exec(sql, args);
    }

    [Fact]
    public void AnAccountWithNothingInTheArchiveIsBannedWithoutAHold()
    {
        var (id, steam) = Account("nobody");
        var done = Ban(id);
        Assert.Equal((id, null, null, null), (done.Account, done.Held, done.NameOnly, done.HoldError));
        Assert.Empty(Held());
        Assert.Null(Unban(steam).Released);
    }

    [Fact]
    public void AnUnreadableArchiveStillBansAndHoldsTheClaimedProfile()
    {
        var (id, steam) = Account("nobody");
        Assert.Equal("restored", claims.Claim(id, "alpha", false, false).Kind);
        File.WriteAllText(Path.Combine(tmp, "broken.db"), "not a database, long enough to be refused as one by sqlite when it is read");
        state.OldProfiles = new Archive(Path.Combine(tmp, "broken.db"));
        var done = Ban(id);
        Assert.NotNull(done.HoldError);
        Assert.True(state.Store.IsBanned(steam));
        Assert.Equal([3001], Held());
    }

    [Fact]
    public void TheRestoredProfileIsHeldAndOneThatOnlyHasTheNameIsListed()
    {
        var (id, steam) = Account("delta");
        Assert.Equal("restored", claims.Claim(id, "alpha", false, false).Kind);
        var done = Ban(id);
        Assert.Equal([3001], Uids(done.Held));
        Assert.Equal([3004], Uids(done.NameOnly));
        Assert.Equal([3001], Held());
        Assert.Equal([3001], Uids(Unban(steam).Released));
        Assert.Empty(Held());
    }

    [Fact]
    public void TheProfileOfTheAccountsNumberAndOfARestoredZipAreHeld()
    {
        var (id, _) = Account("nobody", 3004);
        Sql("INSERT INTO restored_ids (user_id, account_id, ts) VALUES (3001, ?, 0)", id);
        Assert.Equal([3001, 3004], Uids(Ban(id).Held));
    }

    [Fact]
    public void AClaimOfABannedAccountsProfileWaitsAndNamesItToTheOperatorOnly()
    {
        var (cheat, _) = Account("cheat");
        Assert.Equal("restored", claims.Claim(cheat, "alpha", false, false).Kind);
        Ban(cheat);
        var (other, _) = Account("other");
        var outcome = claims.Claim(other, "alpha", false, false);
        Assert.Equal("review", outcome.Kind);
        Assert.DoesNotContain(cheat.ToString(), outcome.Message);
        Assert.Equal($"restored by banned account {cheat}", Assert.Single(claims.Waiting()).BannedTie);
        Assert.Contains($"restored by banned account {cheat}", Assert.Single(alerts));
        Assert.Contains($"\tprofile restored by banned account {cheat}", ReviewList());
    }

    [Fact]
    public void AStrangersProfileABannedAccountOnlyClaimedIsNotCalledItsOwn()
    {
        var (cheat, steam) = Account("cheat");
        Assert.Equal("review", claims.Claim(cheat, "bravo", false, false).Kind);
        Ban(cheat);
        var (owner, _) = Account("owner");
        Assert.Equal("review", claims.Claim(owner, "bravo", false, false).Kind);
        var said = $"claimed by banned account {cheat}, not checked";
        Assert.Equal(said, claims.Waiting().Single(w => w.Account == owner).BannedTie);
        Assert.Contains(said, alerts[^1]);
        Assert.True(claims.Reject(claims.Waiting().Single(w => w.Account == cheat).Id, "not yours"));
        Assert.Null(Assert.Single(claims.Waiting()).BannedTie);
        Assert.DoesNotContain("banned", ReviewList().Split('\n').Single(l => l.Contains("\tclaim\t")));
        Assert.Equal([3002], Uids(Unban(steam).Released));
    }

    [Fact]
    public void AnAccountThatIsNotBannedAndHoldsTheProfileIsNamedInstead()
    {
        var (innocent, _) = Account("innocent");
        var (cheat, _) = Account("cheat");
        Assert.Equal("restored", claims.Claim(innocent, "alpha", false, false).Kind);
        claims.Claim(cheat, "alpha", false, false);
        Ban(cheat);
        Assert.Equal($"restored by account {innocent}, which is not banned; claimed by banned account {cheat}, not checked", state.Store.BannedTie(3001));
    }

    [Fact]
    public void AProfileOfAnImportedBackupIsHeldAndARevokeForgetsIt()
    {
        var (id, _) = Account("nobody");
        var zip = TestZip.Public();
        Restorer.Import(state, zip.Write(tmp), id, tmp);
        var uid = long.Parse(zip.Uid);
        using (var con = state.Store.Open()) Assert.Equal(id, con.Scalar("SELECT account_id FROM imported_ids WHERE user_id = ?", uid));
        Sql("INSERT INTO imported_ids (user_id, account_id, ts) VALUES (3004, ?, 0)", id);
        Assert.Contains(3004L, Uids(Ban(id).Held));
        Assert.Equal($"restored by banned account {id}", state.Store.BannedTie(3004));
        claims.Revoke(id, false, true, true, null, new Uploads(state, tmp));
        Assert.Null(state.Store.BannedTie(3004));
    }

    [Fact]
    public void AFailedHoldWriteLeavesTheBanAndTheUnbanDone()
    {
        var (id, steam) = Account("nobody");
        claims.Claim(id, "alpha", false, false);
        Sql("CREATE TRIGGER no_hold BEFORE INSERT ON held_profiles BEGIN SELECT RAISE(ABORT, 'refused'); END");
        var done = Ban(id);
        Assert.Equal((null, true), (done.Held, done.HoldError is not null));
        Assert.True(state.Store.IsBanned(steam));
        Assert.Empty(Held());
        Sql("DROP TRIGGER no_hold");
        Ban(id);
        Sql("CREATE TRIGGER no_release BEFORE DELETE ON held_profiles BEGIN SELECT RAISE(ABORT, 'refused'); END");
        var lifted = Unban(steam);
        Assert.Equal((null, true), (lifted.Released, lifted.HoldError is not null));
        Assert.False(state.Store.IsBanned(steam));
        Assert.Equal([3001], Held());
    }

    string ReviewList()
    {
        using var output = new StringWriter();
        var context = new PictureCommand.Context(state, () => new Uploads(state, tmp), () => claims, [], tmp, output, output);
        Assert.Equal(0, PictureCommand.Parse(["review", "list"])!.RunAsync(context).GetAwaiter().GetResult());
        return output.ToString().ReplaceLineEndings("\n");
    }

    [Fact]
    public void AnOpenClaimIsHeldAndBanningAndUnbanningTwiceDoesNoHarm()
    {
        var (id, steam) = Account("nobody");
        Assert.Equal("review", claims.Claim(id, "bravo", false, false).Kind);
        Assert.Equal([3002], Uids(Ban(id).Held));
        var again = Ban(id);
        Assert.Equal((null, 3002L), (again.Held, Assert.Single(again.AlreadyHeld!).Uid));
        Assert.Equal([3002], Uids(Unban(steam).Released));
        Assert.Equal(404, AdminApi.Unban(state, steam).Status);
        Assert.Empty(Held());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheOperatorsOwnHoldStaysWhetherSetBeforeOrAfterTheBan(bool before)
    {
        var (id, steam) = Account("nobody");
        claims.Claim(id, "alpha", false, false);
        if (before) claims.HoldProfile("alpha", "mine");
        Ban(id);
        if (!before) claims.HoldProfile("alpha", "mine");
        Assert.Null(Unban(steam).Released);
        Assert.Equal([3001], Held());
    }

    [Fact]
    public void UnbanAfterTheOperatorReleasedTheHoldByHandReleasesNothing()
    {
        var (id, steam) = Account("nobody");
        claims.Claim(id, "alpha", false, false);
        Ban(id);
        state.Store.UnholdProfile("alpha");
        Assert.Null(Unban(steam).Released);
    }

    [Fact]
    public void UnbanReleasesTheHandWrittenHoldOfThatAccountOnly()
    {
        var (id, steam) = Account("nobody");
        Ban(id);
        claims.HoldProfile("alpha", $"banned account {id} nobody");
        claims.HoldProfile("bravo", $"banned account {id}9 someone");
        claims.HoldProfile("delta", $"banned account {id} and his friend");
        Assert.Equal([3001], Uids(Unban(steam).Released));
        Assert.Equal([3002, 3004], Held());
        Assert.Null(state.Store.BannedTie(3004));  // its reason names the account, whose ban is lifted
    }

    [Fact]
    public void ADeletedAccountsHoldStaysUntilTheUnban()
    {
        var (id, steam) = Account("nobody");
        claims.Claim(id, "alpha", false, false);
        Ban(id);
        state.Store.DeleteAccount(id);
        Assert.Equal([3001], Held());
        Assert.Equal($"restored by banned account {id} (deleted)", state.Store.BannedTie(3001));
        Assert.Equal([3001], Uids(Unban(steam).Released));
    }

    [Fact]
    public void ADeletedAccountsUncheckedClaimIsNotCalledARestore()
    {
        var (id, steam) = Account("nobody");
        claims.Claim(id, "bravo", false, false);
        Ban(id);
        claims.HoldProfile("alpha", $"banned account {id} nobody");
        state.Store.DeleteAccount(id);
        Assert.Equal($"held since the ban of account {id}", state.Store.BannedTie(3002));
        Assert.Equal($"held since the ban of account {id}", state.Store.BannedTie(3001));  // the hand-written hold too
        Assert.Equal([3001, 3002], Uids(Unban(steam).Released));
        Assert.Null(state.Store.BannedTie(3002));
    }

    [Fact]
    public void AProfileOfTwoBannedAccountsStaysHeldUntilBothAreUnbanned()
    {
        var (first, firstSteam) = Account("first");
        var (second, secondSteam) = Account("second");
        claims.Claim(first, "alpha", false, false);
        claims.Claim(second, "alpha", false, false);  // waits: another claimed it
        Ban(first);
        Ban(second);
        Assert.Null(Unban(firstSteam).Released);
        Assert.Equal($"restored by account {first}, which is not banned; claimed by banned account {second}, not checked", state.Store.BannedTie(3001));  // the first, unbanned, holds it
        Assert.Equal([3001], Uids(Unban(secondSteam).Released));
    }

    [Fact]
    public void AHoldStaysForASecondBannedAccountThatWasDeleted()
    {
        var (first, firstSteam) = Account("first");
        var (second, secondSteam) = Account("second");
        claims.Claim(first, "alpha", false, false);
        claims.Claim(second, "alpha", false, false);
        Ban(first);
        Ban(second);
        state.Store.DeleteAccount(second);
        Assert.Null(Unban(firstSteam).Released);
        Assert.Equal([3001], Held());
        Assert.Equal([3001], Uids(Unban(secondSteam).Released));
    }

    [Fact]
    public void APcBanHoldsTheProfilesOfEveryAccountItBans()
    {
        var (a, _) = Account("one");
        var (b, _) = Account("two");
        var (c, _) = Account("three", 3004);
        claims.Claim(a, "alpha", false, false);
        claims.Claim(b, "bravo", false, false);
        foreach (var account in new[] { a, b, c }) Sql("INSERT INTO devices (account_id, key_jkt, key_kind, first_ts, last_ts) VALUES (?, 'sharedkey0000', 'tpm', 1, 1)", account);
        var code = DeviceBans.CheckCode(state.Store.DeviceBanList(a).List!.Keys);
        using var output = new StringWriter();
        Assert.Equal(0, DeviceBans.Command.Parse(["ban-device", a.ToString(), "--apply", "--expect", code])!.Run(state, output, output));
        Assert.Equal([3001, 3002, 3004], Held());
        Assert.Contains($"account {b}: held archived profile 3002 (Bravo)", output.ToString());
    }
}
