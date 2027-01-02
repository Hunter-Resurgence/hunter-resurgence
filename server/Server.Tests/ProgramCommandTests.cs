using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The command-line tools of Program.cs, run through the real entry point against a data folder of their own (ProgramHost, an invented install and settings): what they print, their exit code and what they store.</summary>
[Collection("ProcessState")]  // the entry point swaps the console, the exit hook and Scoring's config
public class ProgramCommandTests : IDisposable
{
    const long Alice = 2000000001, Bob = 2000000002;
    const string AliceSteam = "76561190000000011";

    readonly ProgramHost host = new();

    public void Dispose() => host.Dispose();

    /// <summary>Two accounts on the data folder, made the way the sign-in makes them.</summary>
    State Seed(Facts? facts = null)
    {
        var state = host.Open(facts);
        state.CreateAccount(Alice, "alice", AliceSteam);
        state.CreateAccount(Bob, "bob", "76561190000000012");
        return state;
    }

    /// <summary>A command that must succeed: what it printed (the start-up lines of the state, `bests: filled ...`, are left out).</summary>
    List<string> Ok(params string[] words)
    {
        var (code, output, err) = host.Run(words);
        Assert.True(code == 0, $"exit {code}: {err}{output}");
        return Lines(output);
    }

    /// <summary>A command that must fail with exit 1: its error output.</summary>
    string Fails(params string[] words)
    {
        var (code, output, err) = host.Run(words);
        Assert.True(code == 1, $"exit {code}: {err}{output}");
        return err.Trim();
    }

    static List<string> Lines(string text) =>
        [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).Where(l => !l.StartsWith("read ahead: ") && !l.StartsWith("bests: ") && !l.StartsWith("event_counts: ") && !l.StartsWith("daily missions: "))];

    /// <summary>The wallet of an account as stored (a connect would start a hunt, which a revoke counts as play).</summary>
    JsonNode Wallet(long account)
    {
        using var con = host.Open().Store.Open(account);
        return new JsonObject { ["em"] = Convert.ToDouble(con.Scalar("SELECT amount FROM wallet WHERE currency = 'em' AND account_id = $a")), ["gm"] = Convert.ToDouble(con.Scalar("SELECT amount FROM wallet WHERE currency = 'gm' AND account_id = $a")) };
    }

    /// <summary>`admin restore-stats` and `restore-skills` open an existing database of this schema and never create or migrate one, so a dry run beside the live server takes no write lock (#1199, #1514).</summary>
    [Fact]
    public void TheRestoreCommandsCreateNoDatabaseAndPreviewWhileAnotherConnectionHoldsTheWriteLock()
    {
        var file = Path.Combine(host.Data, "state.db");
        foreach (var command in new[] { "restore-stats", "restore-skills" })
        {
            Assert.Equal($"no database at {file}", Fails("admin", command));
            Assert.Equal($"no database at {file}", Fails("admin", command, "--apply"));
        }
        Assert.False(File.Exists(file));  // a missing database stays missing

        Seed();
        using var holder = host.Open().Store.Open(Alice);
        holder.Begin();  // a player's heartbeat, or the server's start: the write lock is taken
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(["""{"accounts":0,"skipped":0,"pending":0,"applied":false}"""], Ok("admin", "restore-stats"));
        Assert.Equal(["""{"accounts":0,"rows":0,"skipped":0,"applied":false}"""], Ok("admin", "restore-skills"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "the dry runs waited for the write lock");
        holder.Rollback();
    }

    /// <summary>`admin ban-ip --list <range>` (the preview before a ban) opens an existing database of this schema and writes nothing: no database is made, none is migrated or purged (a row the start's passes delete stays), no byte of the file or its log changes, for a valid and for an invalid target.</summary>
    [Fact]
    public void TheBanPreviewCreatesNoDatabaseAndWritesNothingToAnExistingOne()
    {
        var file = Path.Combine(host.Data, "state.db");
        Assert.Equal($"no database at {file}", Fails("admin", "ban-ip", "--list", "203.0.113.7"));
        Assert.False(File.Exists(file));

        var state = Seed();
        state.Ips.Seen(Alice, "203.0.113.7");
        using (var con = state.Store.Open()) con.Exec("INSERT INTO daily_link_claims (account_id, link, day, ts) VALUES (?, 'profile', '2020-01-01', 0)", Alice);  // the start's migration step deletes a claim this old
        var before = Snapshot();

        Assert.Equal([$"203.0.113.7/32\tmay be banned\taccounts {Alice}"], Ok("admin", "ban-ip", "--list", "203.0.113.7"));
        Assert.Contains("is not an IP address or a range", Fails("admin", "ban-ip", "--list", "nobody"));
        Assert.Equal(before, Snapshot());
        using var check = state.Store.Open();  // not host.Open(): that migrates, as the server's start does, and would delete the row
        Assert.Equal(1L, check.Scalar("SELECT COUNT(*) FROM daily_link_claims"));
    }

    /// <summary>The database file and its write-ahead log, after every pooled connection is closed so that nothing is waiting in memory.</summary>
    byte[] Snapshot()
    {
        var file = Path.Combine(host.Data, "state.db");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        using var db = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var all = new MemoryStream();
        db.CopyTo(all);
        if (File.Exists(file + "-wal"))
        {
            using var wal = new FileStream(file + "-wal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            wal.CopyTo(all);
        }
        return all.ToArray();
    }

    /// <summary>A writing command of the running container's list runs no schema step on a database of this schema (#2201): what a start's step deletes stays.</summary>
    [Fact]
    public void AWritingCommandRunsNoMigrationOnADatabaseOfThisSchema()
    {
        var state = Seed();
        using (var con = state.Store.Open()) con.Exec("INSERT INTO daily_link_claims (account_id, link, day, ts) VALUES (?, 'profile', '2020-01-01', 0)", Alice);

        Assert.Equal([$"sent to account {Alice}"], Ok("admin", "message", "--account", "alice", "hello"));
        Ok("admin", "em", "5", "--account", "alice");
        Ok("admin", "maintenance", "--cancel");
        Ok("admin", "traffic");
        using (var con = state.Store.Open()) con.Exec("INSERT OR REPLACE INTO aggregate_marks (name, fingerprint) VALUES ('event_counts', 'stale')");
        host.Run(["admin", "event-prizes"]);  // the dry run: it fills no counts beside a live server, whatever it says about the event

        using var check = state.Store.Open();
        Assert.Equal(1L, check.Scalar("SELECT COUNT(*) FROM daily_link_claims"));
        Assert.Equal("stale", check.Scalar("SELECT fingerprint FROM aggregate_marks WHERE name = 'event_counts'"));
    }

    [Fact]
    public void OnADatabaseOfAnOlderSchemaACommandWritesNothingAndNamesAdminMigrate()
    {
        var state = Seed();
        using (var con = state.Store.Open()) con.Script($"PRAGMA user_version = {Store.Version - 1}");
        var before = Snapshot();

        foreach (var words in new string[][] { ["message", "--account", "alice", "hello"], ["em", "5", "--account", "alice"], ["ban", "alice"], ["maintenance", "--cancel"], ["traffic"], ["news", "list"], ["event", "list"], ["rename", "alice", "carol", "--apply"] })
            Assert.Contains("run `admin migrate`", Fails(["admin", .. words]));

        Assert.Equal(before, Snapshot());
    }

    /// <summary>On a database any open refuses, a usage error still gets the usage: the database was not opened.</summary>
    [Fact]
    public void HelpAndBadArgumentsPrintTheUsageWithoutOpeningTheDatabase()
    {
        var state = Seed();
        using (var con = state.Store.Open()) con.Script("PRAGMA user_version = 1");
        var before = Snapshot();

        foreach (var words in new string[][] {
            ["traffic", "--help"], ["traffic", "--gap", "0"], ["news", "--help"], ["news", "list", "--bogus"], ["maintenance", "--help"], ["maintenance", "--minutes", "5"], ["message", "--account", "alice", "--help"],
            ["referral", "bogus"], ["bounty", "pay", "x"], ["event", "add", "x"], ["ban-ip"], ["unban-ip"], ["ban", "alice", "--help"], ["mission-weapons", "--help"] })
        {
            var error = Fails(["admin", .. words]);
            Assert.True(error.Contains("usage", StringComparison.OrdinalIgnoreCase), $"{string.Join(' ', words)}: {error}");
        }

        Assert.Equal(before, Snapshot());
    }

    /// <summary>The additive steps raise no schema version, so `admin avatars --from-game` must see the missing `photo_versions` before it writes: the picture store comes first in its write (#1910).</summary>
    [Fact]
    public void TheGameAvatarBackFillWritesNothingWithoutThePictureVersionsTable()
    {
        Seed();
        File.WriteAllText(Path.Combine(host.Data, "avatars.json"), """[{"id": 5, "url": "https://sample.example/media/avatar/256/5.png"}]""");
        var state = host.Open();
        Assert.True(state.SetAvatar(Alice, 5));  // an avatar of the list, which the back-fill replaces
        using (var con = state.Store.Open(Alice)) con.Exec("INSERT INTO photos (id, account_id, photo_type) VALUES (7, $a, 9)");
        state.Photos.Write(Alice, state.PhotoName(Alice, 7, "9", "thumb"), PhotoJpeg(242, 242));
        Assert.Contains($"{Alice} alice would set the picture of photo 7", Ok("admin", "avatars", "--from-game", "--account", "alice"));
        using (var con = state.Store.Open()) con.Script("DROP TABLE photo_versions");
        string[] Pictures() => [.. Directory.GetFiles(Path.Combine(host.Data, "photos"), "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)];
        var (pictures, database) = (Pictures(), Snapshot());

        Assert.Contains("run `admin migrate`", Fails("admin", "avatars", "--from-game", "--apply"));

        Assert.Equal(pictures, Pictures());
        Assert.Equal(database, Snapshot());
    }

    /// <summary>`admin ban --list` prints the bans in force with the operator's reason (private to him: no answer to a player has it), and none once they are lifted.</summary>
    [Fact]
    public void TheBanListShowsTheOperatorsReasonOfEveryBanInForce()
    {
        Seed();
        Assert.Equal(["no banned Steam id"], Ok("admin", "ban", "--list"));
        Ok("admin", "ban", "alice", "speed", "check", "pictures");
        Ok("admin", "ban", "76561190000000099");
        var lines = Ok("admin", "ban", "--list").Select(l => l.Split('\t')).ToList();
        Assert.Equal([(AliceSteam, "speed check pictures"), ("76561190000000099", "-")], lines.Select(l => (l[0], l[2])));
        Ok("admin", "unban", AliceSteam);
        Assert.Equal(["76561190000000099"], Ok("admin", "ban", "--list").Select(l => l.Split('\t')[0]));
    }

    /// <summary>`admin backfill-bundle-shares` (#1729) opens an existing database of this schema and never creates or migrates one: its dry run beside the live server takes no write lock, and `--apply` writes only the rows.</summary>
    [Fact]
    public void TheBundleBackFillCreatesNoDatabaseAndPreviewsWhileAnotherConnectionHoldsTheWriteLock()
    {
        var file = Path.Combine(host.Data, "state.db");
        Assert.Equal($"no database at {file}", Fails("admin", "backfill-bundle-shares"));
        Assert.Equal($"no database at {file}", Fails("admin", "backfill-bundle-shares", "--apply"));
        Assert.False(File.Exists(file));

        Seed();
        using var holder = host.Open().Store.Open(Alice);
        holder.Begin();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(["""{"accounts":0,"payments":0,"copies":0,"em":0,"gm":0,"done":0,"doubtful":0,"applied":false}"""], Ok("admin", "backfill-bundle-shares"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "the dry run waited for the write lock");
        holder.Rollback();
    }

    [Fact]
    public void TheBundleBackFillTakesExcludeAndForceRunOnlyWithAnAccountAndAPaymentAndNeverAnEmptyValue()
    {
        Seed();
        Assert.Contains("--force-run needs --account and --payment", Fails("admin", "backfill-bundle-shares", "--force-run"));
        Assert.Contains("--force-run needs --account and --payment", Fails("admin", "backfill-bundle-shares", "--force-run", "--account", "alice"));
        Assert.Contains("only goes with --force-run", Fails("admin", "backfill-bundle-shares", "--account", "alice", "--payment", "5"));
        Assert.Contains("a wallet row number", Fails("admin", "backfill-bundle-shares", "--account", "alice", "--force-run", "--payment", "x"));
        Assert.Equal("no account nobody", Fails("admin", "backfill-bundle-shares", "--exclude", "nobody"));
        foreach (var empty in new[] { "", "  " })
        {
            Assert.Contains("an empty value", Fails("admin", "backfill-bundle-shares", "--account", empty));
            Assert.Contains("an empty value", Fails("admin", "backfill-bundle-shares", "--exclude", empty));
        }
        Assert.Equal(["""{"accounts":0,"payments":0,"copies":0,"em":0,"gm":0,"done":0,"doubtful":0,"applied":false}"""], Ok("admin", "backfill-bundle-shares", "--exclude", "alice", "--exclude", "bob"));
        Assert.Contains("not a payment of that account", Fails("admin", "backfill-bundle-shares", "--account", "alice", "--force-run", "--payment", "5"));  // exit 1, no zero total
    }

    [Fact]
    public void ReviewShotsApprovesARangeInOneCallAndExits1WhenOneIdIsRefused()
    {
        var state = Seed();
        for (var i = 1; i <= 3; i++)
            Assert.Equal(200, state.AddLocalShot(Alice, $"2026-11-29 180{i} - Test Reserve - Test Dog (1.0).jpg", LocalShotTests.Jpeg(fill: (byte)i)).Status);
        var (code, output, err) = host.Run(["review", "shots", "1-4", "approve", "--gallery"]);  // 4 no longer waits
        Assert.Equal(1, code);
        Assert.Equal(["1 approved: it is a picture in the player's gallery now, with no kill", "2 approved: it is a picture in the player's gallery now, with no kill", "3 approved: it is a picture in the player's gallery now, with no kill"], Lines(output));
        Assert.Equal("4 refused: no file waits for review as 4", err.Trim());
        Assert.Equal("refused: no file waits for review as 1", Fails("review", "shots", "1", "approve", "--gallery"));  // one id keeps its message
        Assert.Equal(["1 rejected", "2 rejected", "3 rejected"], Ok("review", "shots", "1-3", "reject"));
    }

    [Fact]
    public void AnUnknownCommandAndMissingWordsStopWithExit1AndTheirUsage()
    {
        Assert.Equal("unknown command bogus: serve | admin | import | review | claim | coverage | backup | check-hosts | check-facts | check-in | mission-texts", Fails("bogus"));
        Assert.Equal("usage: backup <folder> [keep, default 7] [--offsite]", Fails("backup"));
        Assert.Equal("usage: check-hosts [--allow <host name or source>]...", Fails("check-hosts", "--bogus"));
        Assert.StartsWith("Server-side admin: give the player items or currency", Fails("admin", "nonsense"));
        Assert.StartsWith("Restore a backup zip into an account of state.db", Fails("import"));
        Assert.StartsWith("The backup zips and the archive claims players sent", Fails("review", "approve"));
        foreach (var words in new[] { new[] { "shots", "1,2", "approve", "9" }, ["shots", "3-1", "reject"], ["shots", "1,x", "approve", "--gallery"], ["shots", "1-2", "save", "out.jpg"], ["shots", "1", "approve", "9", "--gallery"] })
            Assert.StartsWith("The backup zips and the archive claims players sent", Fails(["review", .. words]));  // a kill id with several ids, a reversed range, a malformed id, `save` of two, a kill id with --gallery
        Assert.StartsWith("Restore an archived public profile onto an account at once", Fails("claim", "alice"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void TheSettingsFileIsTheOptionsFileThenTheEnvironmentsAndAMissingOneStopsTheCommand()
    {
        Assert.Equal("--settings needs a file", host.RunBare("backup", "--settings").Err.Trim());
        var (code, _, err) = host.RunBare("--settings", Path.Combine(host.Root, "none.json"), "backup", Path.Combine(host.Root, "bk"));
        Assert.Equal(1, code);
        Assert.Contains("none.json", err);
        File.WriteAllText(Path.Combine(host.Root, "half.json"), "{\"data_dir\": ");  // a settings file caught while it is written
        foreach (var file in new[] { "none.json", "half.json" })
        {
            var (offsite, _, why) = host.RunBare("--settings", Path.Combine(host.Root, file), "backup", Path.Combine(host.Root, "bk"), "7", "--offsite");
            Assert.Equal(3, offsite);  // never 1: compose's loop would take it for an image from before --offsite and make a copy without the upload
            Assert.NotEmpty(why);
            Assert.Equal(1, host.RunBare("--settings", Path.Combine(host.Root, file), "backup", Path.Combine(host.Root, "bk"), "7").Code);
        }
        Assert.False(Directory.Exists(Path.Combine(host.Root, "bk")));
        File.WriteAllText(host.SettingsFile, host.Config.ToJsonString());
        var old = Environment.GetEnvironmentVariable("SERVER_SETTINGS");
        Environment.SetEnvironmentVariable("SERVER_SETTINGS", host.SettingsFile);
        try
        {
            Directory.CreateDirectory(host.Data);
            host.Open();  // makes state.db
            var (code2, output, _) = host.RunBare("backup", Path.Combine(host.Root, "bk"));
            Assert.Equal(0, code2);
            Assert.StartsWith("backup: ", output);
        }
        finally { Environment.SetEnvironmentVariable("SERVER_SETTINGS", old); }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void AdminGivesMoneyAndItemsToTheAccountByHandleAndByUserIdAndTheBalanceIsStored()
    {
        Seed();
        Assert.Equal(["em balance: 1005.0"], Ok("admin", "em", "5", "--account", "alice"));
        Assert.Equal(["gm balance: 14997.0"], Ok("admin", "gm", "-3", "--account", Bob.ToString()));
        Assert.Equal(["granted 2 x Test Shells (14)"], Ok("admin", "item", "14", "2", "--account", "bob"));
        Eq("""[1005.0, 15000.0]""", T(Wallet(Alice)["em"], Wallet(Alice)["gm"]));
        Eq("""[1000.0, 14997.0]""", T(Wallet(Bob)["em"], Wallet(Bob)["gm"]));
        using var con = host.Open().Store.Open(Bob);
        var stacks = Convert.ToInt32(con.Scalar("SELECT COUNT(*) FROM items WHERE item_id = 14 AND account_id = $a"));
        Assert.Equal(3, stacks);  // the start kit's own and the two granted
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void AdminRefusesWhatCannotBeGivenAndChangesNothing()
    {
        Seed();
        Assert.Equal("item 999: unknown, bad count (1 to 1000) or more than the account may own of it", Fails("admin", "item", "999", "--account", "bob"));
        Assert.Equal("gm unchanged: balance would drop below 0", Fails("admin", "gm", "-99999", "--account", "bob"));
        Assert.Equal("no account nobody", Fails("admin", "em", "5", "--account", "nobody"));
        Assert.StartsWith("Server-side admin:", Fails("admin", "em", "abc"));
        Eq("[1000.0, 15000.0]", T(Wallet(Bob)["em"], Wallet(Bob)["gm"]));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void TheEventsLogTakesAPeriodAndListsIt()
    {
        Seed();
        Assert.Empty(Ok("admin", "event", "list"));
        Assert.Equal(["event 1: Bonus (seasonal), 2030-01-01T00:00:00Z .. 2030-02-01T00:00:00Z"], Ok("admin", "event", "add", "Bonus", "2030-01-01", "2030-02-01"));
        Assert.Equal(["1 | Bonus | seasonal | 2030-01-01T00:00:00Z .. 2030-02-01T00:00:00Z | no multiplier"], Ok("admin", "event", "list"));
        Assert.StartsWith("Server-side admin:", Fails("admin", "event", "add", "Backwards", "2030-02-01", "2030-01-01"));
    }

    /// <summary>#2510: `admin store-items` lists the entries in force and refuses a wrong installed block; `--check` judges a candidate file also then, exit 1 and the key for a wrong one.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public void AdminStoreItemsListsTheEntriesAndChecksACandidateFile()
    {
        Seed();
        string Candidate(string block)
        {
            var settings = (JsonObject)host.Config.DeepClone();
            settings["store_items"] = JsonNode.Parse(block);
            var file = Path.Combine(host.Root, "candidate.json");
            File.WriteAllText(file, settings.ToJsonString());
            return file;
        }
        const string Wrong = """{"items": {"424242": {"em": 1}}}""";
        host.Config["store_items"] = JsonNode.Parse(Wrong);
        Assert.Equal("store_items.items.424242: the catalogue has no item 424242", Fails("admin", "store-items"));
        // the server's start refuses the block alone and runs: any command that loads the state does
        Assert.Contains("store_items: not applied, the catalogue's own prices are in force: store_items.items.424242: the catalogue has no item 424242", Ok("admin", "sales"));

        Assert.Equal(["item 500 \"Test Hat\": em$ 5 -> 9, gm$ 50 -> 50, for sale -> for sale (no gm given: gm$ stays 50, the catalogue's own)"],
            Ok("admin", "store-items", "--check", Candidate("""{"items": {"500": {"em": 9}}}""")));
        Assert.Equal("store_items.items.424242: the catalogue has no item 424242", Fails("admin", "store-items", "--check", Candidate(Wrong)));
        Assert.Contains("store_items.items.500.em: a whole number", Fails("admin", "store-items", "--check", Candidate("""{"items": {"500": {"em": -1}}}""")));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void ABlockTheCatalogueRefusesStopsOnlyTheReferralAndBountyCommandsWithOneLine()
    {
        Seed();
        host.Config["referral"] = JsonNode.Parse("""{"recruit_reward": {"items": [{"id": 424242, "count": 1}]}}""");
        host.Config["bug_bounty"] = JsonNode.Parse("""
            {"levels": {"P1": {"items": [{"id": 424243, "count": 1}]}}, "repository": "owner/name", "forum": "123456789012345678", "closers": ["closer"], "secret": "a-shared-secret-of-16+"}
            """);
        Assert.Equal("referral: item 424242 is not in the catalogue", Fails("admin", "referral", "list"));
        Assert.Equal("bug_bounty: item 424243 is not in the catalogue", Fails("admin", "bounty", "list"));
        Assert.Equal([$"banned Steam id {AliceSteam} and its account {Alice}"], Lines(host.Run(["admin", "ban", "alice", "cheated"]).Out).Where(l => l.StartsWith("banned")).ToList());  // every other command runs
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void BanAndUnbanSetAndLiftTheSteamIdsBanAndItsAccounts()
    {
        Seed();
        Assert.Equal([$"banned Steam id {AliceSteam} and its account {Alice}"], Ok("admin", "ban", "alice", "cheated"));
        Assert.True(host.Open().Store.IsBanned(AliceSteam));
        Assert.Equal([$"lifted the ban of Steam id {AliceSteam} and of its account {Alice}"], Ok("admin", "unban", AliceSteam));
        Assert.False(host.Open().Store.IsBanned(AliceSteam));
        Assert.Equal("no account nobody", Fails("admin", "ban", "nobody"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void APcIsBannedOnlyByItsOwnCommandAndUnbanningAnAccountSaysThePcStaysBanned()
    {
        var store = Seed().Store;
        store.CreateWebSession(Alice, TimeSpan.FromHours(1), "app", keyJkt: "AAAAaaaaRestOfTheThumbprint", keyKind: "tpm");
        Ok("admin", "ban", "alice");
        Assert.Equal(["no banned device key"], Ok("admin", "ban-device", "--list"));
        Assert.Equal([$"lifted the ban of Steam id {AliceSteam} and of its account {Alice}"], Ok("admin", "unban", AliceSteam));

        var suggested = $"  admin ban-device {Alice} 'cheated' --apply --expect ";
        var check = Assert.Single(Ok("admin", "ban-device", "alice", "cheated"), l => l.StartsWith(suggested, StringComparison.Ordinal))[suggested.Length..];
        Assert.Equal("the check code 00000000 does not fit what these switches would ban now: nothing was changed; run the preview again", Fails("admin", "ban-device", "alice", "--apply", "--expect", "00000000"));
        Ok("admin", "ban-device", "alice", "cheated", "--apply", "--expect", check);
        Assert.Equal([$"lifted the ban of Steam id {AliceSteam} and of its account {Alice}", "its PC is still banned: device key AAAAaaaaRest (`admin unban-device AAAAaaaaRest` lifts that)"], Ok("admin", "unban", AliceSteam));
        Assert.Contains("lifted the ban of device key AAAAaaaaRest", Ok("admin", "unban-device", "AAAAaaaa"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void ANoticeSentToOneAccountOrToAllIsListedNewestFirst()
    {
        Seed();
        Assert.Equal(["no message sent"], Ok("admin", "messages", "--sent"));
        Assert.Equal([$"sent to account {Alice}"], Ok("admin", "message", "--account", "alice", "hello"));
        Assert.Equal(["sent to 3 accounts"], Ok("admin", "message", "--all", "--yes", "to everyone"));  // alice, bob and the local account
        var sent = Ok("admin", "messages", "--sent");
        Assert.Equal(2, sent.Count);
        Assert.EndsWith("all (3 accounts)\tto everyone", sent[0]);
        Assert.EndsWith($"account {Alice} alice\thello", sent[1]);
        Assert.Equal(["no reply"], Ok("admin", "messages"));
        Assert.Equal("--all asks for confirmation: add --yes to send without it", Fails("admin", "message", "--all", "x"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void ARenameIsADryRunUntilApplyAndThenTheHandleIsTheNewOne()
    {
        var state = Seed();
        Assert.Equal([$"Dry run: nothing was written. Add --apply to rename account {Alice} from alice to carol."], Ok("admin", "rename", "alice", "carol"));
        Assert.Equal("alice", state.Store.HandleOf(Alice));
        Assert.Equal([$"admin rename: account {Alice} alice is now carol"], Ok("admin", "rename", "alice", "carol", "--apply"));
        Assert.Equal("carol", host.Open().Store.HandleOf(Alice));
        Assert.Equal("A name has 3 to 30 letters, digits, - or _ and starts with a letter or a digit.", Fails("admin", "rename", "carol", "x", "--apply"));
        Assert.Equal("carol", host.Open().Store.HandleOf(Alice));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void EthicsListsTheKillAChangedRuleNowPermitsAndApplyScoresAndPaysItOnce()
    {
        // the kill is harvested under an older rule (a rabbit permits 14 and 15 only); the commands judge by the shipped facts, which permit 86
        var state = Seed(Fixtures.FactsWithLists(JsonNode.Parse(File.ReadAllText(host.SampleFile))!.AsObject()));
        state.NoteLaunch(Alice, "start=0&reserve=1"u8.ToArray());
        state.HeartbeatReply(Alice, ProgramHost.Events(ProgramHost.RabbitKill(81, ammo: 86)));
        var dry = Ok("admin", "ethics");
        Assert.Equal(3, dry.Count);
        Assert.StartsWith($"{{\"account\":{Alice},\"kill\":1,\"species\":17,\"change\":\"requalify\"", dry[0]);
        Assert.Contains("\"score\":1200,", dry[0]);
        Assert.Contains("\"context\":{", dry[0]);
        Assert.Contains("\"verdict\":{\"disqualified\":true,\"reason\":\"not_permitted\",\"ammo\":86", dry[0]);  // what the kill stored at its harvest, beside today's "requalify"
        Assert.Contains("\"changes\":{\"requalify\":1}", dry[1]);
        Assert.Equal("dry run: nothing written; add --apply to write", dry[2]);
        using (var con = state.Store.Open(Alice))
            con.Exec("UPDATE kills SET context = json_set(context, '$.hunt', json('{\"event\": \"no_such_event\"}')) WHERE account_id = $a");  // its hunt row has no decision: the stored hunt stands in
        var stored = Ok("admin", "ethics");
        Assert.Contains("\"huntStored\":true", stored[0]);
        Assert.Contains("\"changes\":{},", stored[1]);  // listed, but the totals are what --apply writes
        Assert.Contains("\"gmsPaid\":0,", stored[1]);
        Assert.Contains("\"huntStored\":1,", stored[1]);
        using (var con = state.Store.Open(Alice))
            con.Exec("UPDATE kills SET context = json_remove(context, '$.hunt') WHERE account_id = $a");
        Eq("15000.0", Wallet(Alice)["gm"]);

        var applied = Ok("admin", "ethics", "--apply");
        Assert.Equal("applied (the boards of a running server show it at once)", applied[^1]);
        Eq("15024.0", Wallet(Alice)["gm"]);
        Assert.Contains("\"changes\":{}", Ok("admin", "ethics", "--apply")[0]);  // a second run changes nothing
        Eq("15024.0", Wallet(Alice)["gm"]);
        Assert.Equal(["{\"total\":0,\"kinds\":{},\"reasons\":{}}"], Ok("admin", "ethics", "list"));
        Assert.StartsWith("Server-side admin:", Fails("admin", "ethics", "list", "--species", "x"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void ACatalogueSpeciesWithoutARowIsLoggedOutsideACommandsJson()
    {
        Directory.CreateDirectory(host.Data);
        File.WriteAllText(Path.Combine(host.Data, "catalogue.json"), """{"species": [{"id": 17, "name": "Test Rabbit"}, {"id": 99, "name": "Test Beast"}]}""");
        var state = Seed();
        state.NoteLaunch(Alice, "start=0&reserve=1"u8.ToArray());
        state.HeartbeatReply(Alice, ProgramHost.Events(ProgramHost.RabbitKill(81)));
        var (code, output, err) = host.Run(["admin", "kill", "alice", "1"]);
        Assert.True(code == 0, err);
        Assert.NotNull(JsonNode.Parse(Assert.Single(Lines(output))));
        Assert.Contains("species 99 Test Beast has no row", err);
        Assert.All(Ok("admin", "ethics")[..^1], line => Assert.NotNull(JsonNode.Parse(line)));  // the last line is the dry run's note
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void KillPrintsWhatWasStoredOfTheKillItsHitsAndItsHuntAndTheScoreSheetStaysAsIs()
    {
        var state = Seed();
        state.NoteLaunch(Alice, "start=0&reserve=1"u8.ToArray());
        state.HeartbeatReply(Alice, ProgramHost.Events(ProgramHost.RabbitKill(81)));
        var sheet = state.PublicSheet(Alice, 1, 0, "https://example.test")!.ToJsonString();
        var read = JsonNode.Parse(Assert.Single(Ok("admin", "kill", "alice", "1")))!;
        Assert.Equal((Alice, 1, 17), ((long)read["account"]!, (int)read["kill"]!, (int)read["species"]!));
        Assert.False((bool)read["context"]!["verdict"]!["disqualified"]!);
        var hit = Assert.Single(read["hits"]!.AsArray())!;
        Assert.Equal(14, (int)hit["context"]!["ammunition"]!);
        Assert.Null(read["hunt"]!["event"]);  // a hunt no connect decided: no record, no source
        Assert.Null(read["hunt"]!["source"]);
        Assert.Equal(sheet, state.PublicSheet(Alice, 1, 0, "https://example.test")!.ToJsonString());  // nothing a player reads changed
        Assert.DoesNotContain("context", sheet);

        using (var con = state.Store.Open(Alice))
            con.Exec("UPDATE expeditions SET event = 'halloween_2026', event_source = 'connect', event_at = 1700000000 WHERE account_id = $a");
        var decided = JsonNode.Parse(Assert.Single(Ok("admin", "kill", "alice", "1")))!["hunt"]!;
        Assert.Equal(("halloween_2026", "connect", "2023-11-14T22:13:20Z"), ((string)decided["event"]!, (string)decided["source"]!, (string)decided["at"]!));

        using (var con = state.Store.Open(Alice))
        {
            con.Exec("UPDATE kills SET context = NULL WHERE account_id = $a");  // a kill from before the context was stored
            con.Exec("DELETE FROM hit_context WHERE account_id = $a");
        }
        read = JsonNode.Parse(Assert.Single(Ok("admin", "kill", "alice", "1")))!;
        Assert.Null(read["context"]);
        Assert.Null(Assert.Single(read["hits"]!.AsArray())!["context"]);

        Assert.EndsWith("no kill 99 of account alice", Fails("admin", "kill", "alice", "99"));  // after the start-up's diagnostics, which go to stderr for this read
        Assert.EndsWith("no account nobody", Fails("admin", "kill", "nobody", "1"));
        Assert.StartsWith("Server-side admin:", Fails("admin", "kill", "alice"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void KillReadsACopyMadeBeforeTheContextAndTheDecisionSourceWereStoredAsNull()
    {
        var state = Seed();
        state.NoteLaunch(Alice, "start=0&reserve=1"u8.ToArray());
        state.HeartbeatReply(Alice, ProgramHost.Events(ProgramHost.RabbitKill(81)));
        using (var all = state.Store.Open())
        {
            all.Exec("ALTER TABLE kills DROP COLUMN context");  // a copy of this schema from before #1965 and #1964: the read opens it without adding them
            all.Exec("DROP TABLE hit_context");
            all.Exec("ALTER TABLE expeditions DROP COLUMN event_source");
            all.Exec("ALTER TABLE expeditions DROP COLUMN event_at");
            all.Exec("ALTER TABLE expeditions DROP COLUMN client_version");
        }
        var read = JsonNode.Parse(Assert.Single(Ok("admin", "kill", "alice", "1")))!;
        Assert.Equal((1, 17), ((int)read["kill"]!, (int)read["species"]!));
        Assert.Null(read["context"]);
        Assert.Null(read["hunt"]);
        Assert.Null(Assert.Single(read["hits"]!.AsArray())!["context"]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void RescoreIsADryRunUntilApplyAndRefusesAnUnknownAccountAndAKillWithoutAnAccount()
    {
        var state = Seed();
        state.NoteLaunch(Alice, "start=0&reserve=1"u8.ToArray());
        state.HeartbeatReply(Alice, ProgramHost.Events(ProgramHost.RabbitKill(81)));
        var dry = Ok("admin", "rescore");
        Assert.Equal(["dry run: nothing written; add --apply to write"], dry);
        using (var con = state.Store.Open(Alice))
            con.Exec("UPDATE harvests SET body = json_set(body, '$.score', 1) WHERE account_id = $a");  // a stale score: a changed line
        var changed = JsonNode.Parse(Ok("admin", "rescore")[0])!;
        Assert.Equal((1.0, 1200.0, false), ((double)changed["oldScore"]!, (double)changed["newScore"]!, (bool)changed["huntStored"]!));
        Assert.Equal(1200.0, (double)changed["context"]!["score"]!["value"]!);  // what it was paid by, beside the old and new score
        Assert.Equal("applied (the boards of a running server show it at once)", Ok("admin", "rescore", "--apply", "--account", "alice")[^1]);
        Assert.Equal("no account nobody", Fails("admin", "rescore", "--account", "nobody"));
        Assert.StartsWith("Server-side admin:", Fails("admin", "rescore", "--kill", "1"));  // a kill id is per account
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void SpawnAddsAGroupToSpawnJsonAndAnInvalidOneIsRefused()
    {
        Assert.Equal(["spawn entry 1 added: the next hunt has it"], Ok("admin", "spawn", "1", "deer", "3", "2"));
        Assert.Contains("deer", File.ReadAllText(Path.Combine(host.Data, "spawn.json")));
        Assert.Equal("males: males + females: 1 to 200", Fails("admin", "spawn", "1", "deer", "-3"));
        Assert.StartsWith("Server-side admin:", Fails("admin", "spawn", "x", "deer", "3"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void BackupCopiesTheDatabaseAndTheBoardsAndCampaignChecksRunOnThatCopyOnly()
    {
        Seed();
        var folder = Path.Combine(host.Root, "bk");
        var copy = Ok("backup", folder, "2").Single();
        var file = Directory.GetFiles(folder).Single();
        Assert.Equal("backup: " + file, copy);
        Assert.True(new Store(file).AccountExists(Alice));

        var boards = Ok("admin", "boards-check", file);
        Assert.Contains("every board from the players' data (before schema 54): ", string.Join('\n', boards));
        Assert.Equal("0 rows before, 0 in bests, 0 differ", boards[^1]);
        Assert.Equal($"no database at {Path.Combine(folder, "none.db")}", Fails("admin", "boards-check", Path.Combine(folder, "none.db")));

        var (code, output, _) = host.Run(["admin", "campaign-check", file, "1"]);
        Assert.Equal(1, code);  // the settings have no event with a campaign: nothing to check
        Assert.Contains("the event of settings.json has no campaign: nothing to check", output);
        Assert.Equal(file, Directory.GetFiles(folder).Single());  // the scratch copy it made is gone
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void TheReportsOfAFreshServerSayThereIsNothingToDoAndAnApplyChangesNothing()
    {
        Seed();
        Assert.Equal(["no store_sales"], Ok("admin", "sales"));
        Assert.Equal(["no referral"], Ok("admin", "referral", "list"));
        Assert.Equal(["0 stack(s) to move: dry run, nothing written; add --apply to write"], Ok("admin", "ammo-fit"));
        Assert.Equal(["0 stack(s) moved"], Ok("admin", "ammo-fit", "--apply"));
        Assert.Equal(["""{"accounts":0,"given":0,"skippedOverLimit":0,"skippedConsumables":0,"skippedServices":0,"skippedBundles":0,"undecided":0,"applied":false}"""], Ok("admin", "restore-repair"));
        Assert.Equal(["0 account(s) to change, 0 family(ies): dry run, nothing written; add --apply to write"], Ok("admin", "weapon-skills"));
        Assert.Equal(["0 account(s) changed, 0 family(ies)"], Ok("admin", "weapon-skills", "--apply", "--account", "bob"));
        Assert.Equal(["""{"accounts":0,"skipped":0,"pending":0,"applied":false}"""], Ok("admin", "restore-stats"));
        Assert.Equal(["""{"accounts":0,"rows":0,"skipped":0,"applied":false}"""], Ok("admin", "restore-skills"));
        Assert.Equal(["would move 0 harvests (gm$ 0 stay with the harvesters, none are moved), would reopen 0 mission objectives; kept 0 second harvests (dry run: nothing written, --apply writes)"], Ok("admin", "mp-harvests"));
        Assert.Equal(["no event with a campaign is set: nothing to give"], Ok("admin", "event-prizes"));
        Assert.Equal(["dry run: would give the items and trophy of completed event missions to 0 mission rows; add --apply to give"], Ok("admin", "mission-rewards"));
        Assert.Equal(["{\"total\":0,\"skipped\":0,\"applied\":false}"], Ok("admin", "renumber-lodge"));
        Assert.Equal(["{\"shots\":0,\"photos\":0,\"skipped\":0,\"applied\":false}"], Ok("admin", "shot-names"));
        Assert.Equal(["dry run: 0 to pay; add --apply to pay"], Ok("admin", "referral", "pay-qualified"));
        Assert.Equal(["would fix: 0 archive-restored account(s) with the restore's female body"], Ok("admin", "body-fix"));
        Assert.Equal(["dry run: nothing written; add --apply to write"], Ok("admin", "backfill-lodges"));
        Assert.Empty(Ok("admin", "gallery-details"));
        Assert.Equal(["no missions: no catalogue file, or a local server"], Ok("admin", "missions-audit"));
        Assert.Equal(["no missions: no catalogue file, or a local server"], Ok("admin", "missions-stuck"));
        Assert.Equal("account 2000000001 entered no code", Fails("admin", "referral", "revoke", "alice"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void FacesAreFixedOnlyWithApply()
    {
        Seed();
        Assert.Equal(["would fix: 0 body(ies) of another gender than their face, 1 face(s) that are no 3D face of their body"], Ok("admin", "faces"));
        Assert.Equal(["fixed: 0 body(ies) of another gender than their face, 1 face(s) that are no 3D face of their body"], Ok("admin", "faces", "--apply"));
        Assert.Equal(["would fix: 0 body(ies) of another gender than their face, 0 face(s) that are no 3D face of their body"], Ok("admin", "faces"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void WeaponFamiliesPrintsTheCatalogueTableAndTheMissionWeaponTablesNeedMissions()
    {
        var table = Ok("admin", "weapon-families");
        Assert.Contains("| 257 | Test Shotgun |  | 257 | alone |", table);
        Assert.Equal("1 weapons, 1 families, 0 with several members.", table[^1]);
        Assert.Equal("no missions: they need a catalogue file and offline_mode false", Fails("admin", "mission-weapons", Path.Combine(host.Root, "tables")));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void TheMissionToolsReadTheCatalogueFileOfACommunityServer()
    {
        host.WriteMissions("Harvest a Test Rabbit");
        Seed();
        var tables = Path.Combine(host.Root, "tables");
        Assert.Empty(Ok("admin", "mission-weapons", tables));
        Assert.Equal(["mission-objectives.md", "weapon-missions.md"], Directory.GetFiles(tables).Select(Path.GetFileName).Order());
        Assert.Equal(["missions audit, the last 24 h: 0 objectives completed by 0 accounts", "borderline 0, unmet 0, rule changed 0, fast 0, shared 0, spike 0"], Ok("admin", "missions-audit"));
        Assert.Equal(["missions stuck, the last 7 days: 0 objectives listed of 0 with candidates among 0 open on 0 accounts"], Ok("admin", "missions-stuck", "--days", "7", "--min-candidates", "1"));
        Assert.Equal(["would finish 0 objectives in 0 accounts, complete 0 missions and pay 0 gm$ and 0 em$; would reopen 0 (the start never reopens); dry run: nothing written"], Ok("admin", "missions-recheck"));
        Assert.Equal(["would reopen 0 objectives in 0 missions; kept: not understood 0 finished objectives (dry run: nothing written, --apply writes)"], Ok("admin", "missions-rollback"));
        Assert.Contains("| 1 | 0 | Harvest a Test Rabbit | none | |", File.ReadAllLines(Path.Combine(tables, "mission-objectives.md")));
        Assert.Contains("| 257 | Test Shotgun |  | 257 | none |", File.ReadAllLines(Path.Combine(tables, "weapon-missions.md")));
        Assert.StartsWith("Server-side admin:", Fails("admin", "missions-audit", "--hours", "0"));
        Assert.StartsWith("Server-side admin:", Fails("admin", "missions-stuck", "--days", "x"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void ANewsPostIsReadFromTheStandardInputAndListed()
    {
        Seed();
        var (code, output, err) = host.Run(["admin", "news", "add", "--title", "Opening day", "--body-file", "-"], input: "The server is open.");
        Assert.True(code == 0, err + output);
        var post = host.Run(["admin", "news", "list"]).Out;
        Assert.Contains("Opening day", post);
        Assert.Equal(1, host.Run(["admin", "news", "add", "--title", "No body"]).Code);
        Assert.StartsWith("Usage: admin news add", host.Run(["admin", "news", "bogus"]).Err);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void ABackupZipIsRestoredIntoTheNamedAccountAndRevokeUndoesIt()
    {
        Seed();
        var zip = TestZip.Own().Hunts().Write(host.Root);
        var report = host.Run(["import", "backup", zip, "--account", Alice.ToString()]);
        Assert.True(report.Code == 0, report.Err + report.Out);
        Eq("[1000.0, 20000.25]", T(Wallet(Alice)["em"], Wallet(Alice)["gm"]));  // the backup's gm$; the em$ are not restored
        Eq("[1000.0, 15000.0]", T(Wallet(Bob)["em"], Wallet(Bob)["gm"]));  // another account is not touched

        var dry = Ok("admin", "revoke", Alice.ToString());
        Assert.Contains(dry, l => l.StartsWith("items: "));
        Eq("20000.25", Wallet(Alice)["gm"]);  // a dry run
        Assert.NotEmpty(Ok("admin", "revoke", Alice.ToString(), "--apply", "a wrong restore"));
        Eq("[1000.0, 15000.0]", T(Wallet(Alice)["em"], Wallet(Alice)["gm"]));  // back to the starting profile
        Assert.Equal("refused: This account has no restore to revoke.", Fails("admin", "revoke", "bob"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void ImportRefusesWhatItCannotReadAndAnUnknownAccount()
    {
        Seed();
        Assert.StartsWith("cannot read: ", Fails("import", "backup", Path.Combine(host.Root, "none.zip")));
        var notZip = Path.Combine(host.Root, "not.zip");
        File.WriteAllText(notZip, "not a zip");
        Assert.StartsWith("refused: ", Fails("import", "backup", notZip, "--account", Alice.ToString()));
        Assert.StartsWith("refused: ", Fails("import", "pictures", notZip, "--account", Alice.ToString()));

        // a zip whose directory is damaged is told apart from one that is none, and is no crash either
        var damaged = TestZip.Own().Write(host.Root, "damaged.zip");
        var bytes = File.ReadAllBytes(damaged);
        bytes[bytes.AsSpan().LastIndexOf("PK\u0001\u0002"u8)] = 0;
        File.WriteAllBytes(damaged, bytes);
        Assert.StartsWith("cannot read: ", Fails("import", "backup", damaged, "--account", Alice.ToString()));
        Assert.StartsWith("cannot read: ", Fails("import", "pictures", damaged, "--account", Alice.ToString()));
    }

    [Fact]
    public void TextFromAPlayerOrAnArchiveCannotBreakALineOrSteerTheTerminal()
    {
        var state = Seed();
        Assert.Equal(200, state.AddLocalShot(Alice, "2026-11-29 1801 - Test Reserve - Test Dog (1\r\n\u001b\u009b).jpg", LocalShotTests.Jpeg()).Status);
        using (var con = state.Store.Open())
        {
            con.Exec("INSERT INTO claims (account_id, archived_uid, handle, hunterscore, state, ts, note, keep_handle) VALUES (?, 5, 'old' || char(10) || 'name', 1, 'waiting', 1, '', 1)", Bob);
            con.Exec("INSERT INTO held_profiles (archived_uid, handle, ts, reason) VALUES (6, 'he' || char(27) || 'ld', 1, 'why')");
        }
        using (var con = state.Store.Open(Alice))
            con.Exec("INSERT INTO messages (account_id, sender, content, ts) VALUES ($a, ?, ?, 1)", Alice, "hi\u001b[2J\u200f\U000E0041 \U0001F468\u200D\U0001F469");

        Assert.Contains("(1????).jpg", Assert.Single(Ok("review", "shots")));
        var list = Ok("review", "list");
        Assert.Contains("\thandle old?name\t", Assert.Single(list, l => l.StartsWith('c')));
        Assert.Contains("\thandle he?ld\t", Assert.Single(list, l => l.StartsWith("held profile")));
        Assert.EndsWith("\thi?[2J?? \U0001F468\u200D\U0001F469", Assert.Single(Ok("admin", "messages")));  // the joiner of an emoji stays
    }

    [Fact]
    public void WhatAZipSaysCannotBreakALineOfItsReportOrOfTheReviewList()
    {
        var state = Seed();
        var marked = TestZip.Own().Replace("Skill_list.json", """{"weapon":{"a\n\u001bb":1},"tracking":[],"spotting":[]}""").Write(host.Root, "marked.zip");
        Assert.Contains(Ok("import", "backup", marked, "--account", Alice.ToString()), l => l.Contains("skill weapon entry \"a??b\""));

        // one zip that waits for the operator and one that was refused, as the upload leaves them
        var data = host.Data;
        var kept = Directory.CreateDirectory(Path.Combine(data, "restores", Bob.ToString())).FullName;
        File.Copy(TestZip.Own(uid: "1002", handle: "zip\\nname").Write(host.Root), Path.Combine(kept, "abc.zip"));
        using (var con = state.Store.Open(Bob))
            con.Exec("INSERT INTO uploads (account_id, ts, zip_sha256, user_id, note) VALUES ($a, 1, 'abc', 1002, 'lodge ' || char(10) || 'refused')");
        var refused = Directory.CreateDirectory(Path.Combine(data, "refused", Bob.ToString())).FullName;
        File.WriteAllText(Path.Combine(refused, new string('d', 64) + ".zip"), "x");
        File.WriteAllText(Path.Combine(refused, new string('d', 64) + ".reason"), "bad\r\u001bzip");

        var list = Ok("review", "list");
        var waiting = Assert.Single(list, l => l.Contains("\thandle zip?name\t"));
        Assert.EndsWith("\tlodge ?refused", waiting);
        Assert.EndsWith("\tbad??zip", Assert.Single(list, l => l.Contains("\trefused\t")));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void ReviewSaysNothingWaitsAndRefusesWhatIsNotThere()
    {
        Seed();
        Assert.Equal(["nothing waits for review"], Ok("review", "list"));
        Assert.Equal(["no problem reports"], Ok("review", "reports"));
        Assert.Equal("no kept zip 5", Fails("review", "reject", "5"));
        Assert.Equal("no waiting claim c5", Fails("review", "reject", "c5"));
        Assert.Equal("no refused zip r1-abcd1234", Fails("review", "reject", "r1-abcd1234"));
        Assert.Equal("refused: No kept zip 5.", Fails("review", "approve", "5"));
        Assert.Equal("no problem report p1-abcd1234", Fails("review", "reports", "p1-abcd1234", Path.Combine(host.Root, "out.zip")));
        Assert.Equal("no account nobody", Fails("review", "diagnostics", "nobody"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void DiagnosticsListsTheHuntsThatEndedTooSoon()
    {
        var state = Seed();
        state.NoteLaunch(Alice, "start=0&reserve=1"u8.ToArray());
        state.Disconnect(Alice, """{"distance_travelled": 466}"""u8.ToArray());
        var lines = Ok("review", "diagnostics", "alice");
        Assert.Equal("crash reports, last 30 days: 0", lines[0]);
        Assert.Equal("hunts under 60 s: 1", lines[2]);
        Assert.StartsWith("  hunt 1\t", lines[3]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void ClaimNeedsAnArchiveAndAnAccount()
    {
        Seed();
        Assert.Equal("refused: There is no archive on this server.", Fails("claim", "alice", "ghost"));
        Assert.Equal("no account nobody", Fails("claim", "nobody", "ghost"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void CheckHostsCountsHowTheGameHostIsRewrittenAndWritesNothing()
    {
        Seed();
        var report = Ok("check-hosts");
        Assert.StartsWith("game_web.test: the game web host, rewritten to (game_direct_host unset)", report[0]);
        Assert.Contains("http:// addresses on a game host: none", report);
        Assert.Equal(report, Ok("check-hosts", "--allow", "x"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void CoverageListsTheMissionsOfTheCatalogueFileAndHowManyObjectivesTheServerReads()
    {
        host.WriteMissions("Harvest a Test Rabbit", "Harvest a Test Mystery");
        var lines = Ok("coverage", "--rules");
        Assert.Equal("missions:", lines[0]);
        Assert.Contains("  missions: 2, objectives: 2", lines);
        Assert.Contains("  understood: 1, not understood: 1 (never met until a version reads them)", lines);
        Assert.Contains("  mission 1 objective 0: Harvest a Test Rabbit => harvest; species: Test Rabbit", lines);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void CoverageWithoutACatalogueFileNamesNoMissions()
    {
        Assert.Equal(["missions:", "  missions: none (no catalogue file, or a local server)"], Ok("coverage"));
    }

    [Fact]
    public void MissionTextsNeedsNoSettingsAndPrintsItsUsage()
    {
        var (code, _, err) = host.RunBare("mission-texts", Path.Combine(host.Root, "texts"));
        Assert.Equal(1, code);
        Assert.StartsWith("Usage (repo root):", err);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void AMaintenanceIsAnnouncedAndCancelled()
    {
        Seed();
        var at = DateTime.UtcNow.AddDays(30);
        Assert.StartsWith($"announced: {at:yyyy-MM-dd HH:mm:ss} UTC (in ", Ok("admin", "maintenance", "--at", at.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), "--minutes", "30", "--note", "Update").Single());
        Assert.Equal(["maintenance cancelled: no more notices"], Ok("admin", "maintenance", "--cancel"));
    }

    /// <summary>`review messages` lists what players reported of the messages between friends with the reason (#1677), and `dismiss` closes one (#1545).</summary>
    [Fact]
    public void ReviewMessagesListsTheReportedMessagesAndDismissesOne()
    {
        var state = Seed();
        Assert.Equal(["no reported messages"], Ok("review", "messages"));
        long sent = 1_800_000_000;
        using (var con = state.Store.Open())
        {
            con.Exec("ALTER TABLE message_reports DROP COLUMN reason");  // a database of the server before reasons, with a stored report
            con.Exec("INSERT INTO private_messages (sender, recipient, content, ts) VALUES (?, ?, 'rude' || char(10) || 'words', ?)", Bob, Alice, sent);
            con.Exec("INSERT INTO message_reports (ts, reporter, sender, message_id, content, sent_ts) VALUES (?, ?, ?, 1, 'rude' || char(10) || 'words', ?)", sent + 60, Alice, Bob, sent);
        }

        Assert.Contains("no message_reports.reason", Fails("review", "messages"));  // a command never migrates (#2201)
        Ok("admin", "migrate");  // what the server's start does: the column is added, the report stays
        var line = Assert.Single(Ok("review", "messages")).Split('\t');
        Assert.Equal(["1", $"reported by account {Alice} alice", $"sent by account {Bob} bob", $"sent {DateTimeOffset.FromUnixTimeSeconds(sent):u}", $"reported {DateTimeOffset.FromUnixTimeSeconds(sent + 60):u}", "no reason", "rude\\nwords"], line);
        using (var con = state.Store.Open())
            con.Exec("INSERT INTO message_reports (ts, reporter, sender, message_id, content, sent_ts, reason) VALUES (?, ?, ?, 2, 'x', ?, NULL), (?, ?, ?, 3, 'y', ?, 'threat')", sent, Alice, Bob, sent, sent, Alice, Bob, sent);
        Assert.Equal(["reason threat", "no reason", "no reason"], Ok("review", "messages").Select(l => l.Split('\t')[^2]));  // newest first
        Assert.Equal(["3 dismissed"], Ok("review", "messages", "3", "dismiss"));
        Assert.Equal(["2 dismissed"], Ok("review", "messages", "2", "dismiss"));
        using (var con = state.Store.Open())  // a text with an escape sequence, a bell and a tab must not reach the operator's terminal as such
            con.Exec("UPDATE message_reports SET content = 'a' || char(27) || '[31mred' || char(7) || char(9) || 'tab' WHERE id = 1");
        Assert.Equal("a[31mredtab", Assert.Single(Ok("review", "messages")).Split('\t')[^1]);
        Assert.Equal("no reported message 9", Fails("review", "messages", "9", "dismiss"));
        Assert.Equal(["1 dismissed"], Ok("review", "messages", "1", "dismiss"));
        Assert.Equal(["no reported messages"], Ok("review", "messages"));
        Assert.StartsWith("The backup zips and the archive claims players sent", Fails("review", "messages", "1"));
    }

    [Fact]
    public void TheTextToolsNeedNoSettingsAndPrintTheirUsage()
    {
        foreach (var tool in new[] { "page-texts", "item-texts" })
        {
            var (code, _, err) = host.RunBare(tool, Path.Combine(host.Root, "texts"));
            Assert.Equal((1, true), (code, err.StartsWith("Usage (repo root):")));
        }
    }
}
