using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Restore;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Restore layer B: a zip's model becomes the rows of one account, and the client is answered from them.</summary>
public class RestoreTests : StateTestBase
{
    static readonly string[] ProfileTables = ["items", "wallet", "skills", "profile", "statistics", "achievements", "trophies", "lodges", "extras"];

    public RestoreTests()
    {
        var app = APP;
        // item 500 counts units, 610 is not in the catalogue at all
        app["items"]!.AsArray().Add(O("""
            {"id": 500, "name": "Test Ammo", "description": "", "define": "TEST_AMMO", "type": 2, "group": 1, "cat": 1, "client_type": 1, "image": "ammo",
             "variationname": null, "units": {"count": 50}, "fit": {}, "inventory": {"slots": [0, 1], "capacity": 0, "weight": 10}}
            """));
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false);
    }

    [Theory]
    [InlineData("Doc")]     // the server's own name
    [InlineData("no/good")] // characters no name has
    public void AnImportDoesNotStoreANameAnApprovedUploadWouldNot(string name)
    {
        var created = Restorer.Import(state, Zip(TestZip.Own(handle: name)), null, tmp);
        Assert.Equal("user-1001", (string)state.Store.AccountJson(1001)["handle"]!);
        Assert.Contains($"name: the zip's name {name} is not allowed or is taken: the account is named user-1001", created.Report);
        Assert.Equal(("user-1001", "user-1001"), OtherNames(1001));

        state.CreateAccount(4242, "mine");
        var into = Restorer.Import(state, Zip(TestZip.Own(handle: name), "into.zip"), 4242, tmp);
        Assert.Equal("mine", (string)state.Store.AccountJson(4242)["handle"]!);
        Assert.Contains("the account keeps the name mine", into.Report);
        Assert.Equal(("mine", "mine"), OtherNames(4242));
    }

    [Fact]
    public void AnImportWritesTheAccountsNameIntoTheProfilesOtherNameField()
    {
        Restorer.Import(state, Zip(TestZip.Own(handle: "Newname")), null, tmp);  // the zip's other name field says "sample"
        Assert.Equal(("newname", "newname"), OtherNames(1001));
    }

    [Fact]
    public void ANewAccountsMadeNameTakesANumberWhenItIsTaken()
    {
        state.CreateAccount(4242, "user-1001");
        var created = Restorer.Import(state, Zip(TestZip.Own(handle: "Doc")), null, tmp);
        Assert.Equal("user-1001-2", (string)state.Store.AccountJson(1001)["handle"]!);
        using var con = state.Store.Open(1001);
        Assert.Contains("the account is named user-1001-2", (string)con.Scalar("SELECT report FROM restore_audit WHERE account_id = $a")!);
    }

    (string, string) OtherNames(long account)
    {
        using var con = state.Store.Open(account);
        var profile = JsonNode.Parse((string)con.Scalar("SELECT body FROM profile WHERE account_id = $a")!)!;
        return ((string)state.Store.AccountJson(account)["hostname"]!, (string)profile["hostname"]!);
    }

    [Fact]
    public void AnImportStoresAnAllowedNameAsItIs()
    {
        var created = Restorer.Import(state, Zip(TestZip.Own()), null, tmp);
        Assert.Equal("sample", (string)state.Store.AccountJson(1001)["handle"]!);
        Assert.DoesNotContain("name: the zip's name", created.Report);

        state.CreateAccount(4242, "mine");
        Restorer.Import(state, Zip(TestZip.Own(handle: "other"), "into.zip"), 4242, tmp);
        Assert.Equal("other", (string)state.Store.AccountJson(4242)["handle"]!);
    }

    [Fact]
    public void TestAnAccountGivenAnotherUserIdKeepsItsMultiplayerBansBothWays()
    {
        foreach (var (id, handle) in new[] { (105L, "host"), (106L, "other"), (107L, "third") })
            state.CreateAccount(id, handle);
        state.Store.BanFromGames(105, 106);  // account 105 banned 106
        state.Store.BanFromGames(107, 105);  // and 107 banned account 105
        using (var con = state.Store.Open(105))
        {
            con.Begin();
            Restorer.Adopt(con, 105, 150);
            con.Commit();
        }
        Assert.Equal([106L], state.Store.GameBansOf(150).Select(b => b.Account));
        Assert.Equal([150L], state.Store.GameBansOf(107).Select(b => b.Account));  // the ban of the account moved with it
        Assert.Empty(state.Store.GameBansOf(105));
        Assert.Empty(state.Store.BannedBy(106).Where(h => h == 105));
    }

    [Fact]
    public void ABackupZipCannotBringInWhatARunningGameWasShown()
    {
        TestZip Planted() => TestZip.Own().Reply("ShownStore.json", "v1/Planted/one", "{}").Reply("Planted.json", "v1/Planted/two", "{}");
        var created = Restorer.Import(state, Zip(Planted()), null, tmp);
        Restorer.Import(state, Zip(Planted(), "into.zip"), created.Account, tmp);  // and into a player's account
        using var con = state.Store.Open(created.Account);
        Assert.NotNull(con.Scalar("SELECT body FROM extras WHERE account_id = $a AND path = 'Planted.json'"));  // an unknown file is kept
        Assert.Null(con.Scalar("SELECT body FROM extras WHERE account_id = $a AND path = 'ShownStore.json'"));
    }

    string Zip(TestZip zip, string name = "backup.zip") => zip.Write(tmp, name);

    /// <summary>Every row of the account's profile tables, as text.</summary>
    string Snapshot(long account)
    {
        using var con = state.Store.Open(account);
        return string.Join("\n", ProfileTables.SelectMany(t =>
            con.Rows($"SELECT * FROM {t} WHERE account_id = $a").Select(r => t + ": " + string.Join(" | ", r.Select(v => v.ToString())))));
    }

    long Count(long account, string table)
    {
        using var con = state.Store.Open(account);
        return (long)con.Scalar($"SELECT COUNT(*) FROM {table} WHERE account_id = $a")!;
    }

    [Fact]
    public void TestARestoreWritesTheBoardRowsOfItsSavedBestsAndALaterOneReplacesThem()
    {
        static TestZip Backup(string score, int mm) =>
            TestZip.Own().Reply("Leaderboard_personal__user_id=1001__season_no=0.json", "/v1/Leaderboard/personal",
                                $$"""{"status": "done", "data": [{"specie": 1, "score": {{Rec(score, mm)}}, "distance": {{Rec(score, mm)}}}]}""", ("user_id", "1001"), ("season_no", "0"));
        static string Rec(string score, int mm) =>
            $$"""{"distance": {{mm}}, "confirm_ts": 1700000000, "weapon_id": 5, "animal_id": 900, "gender": 0, "texture": 0, "score": "{{score}}", "species": 1}""";
        string Rows()
        {
            using var con = state.Store.Open();
            return string.Join(" ", con.Rows("SELECT season, kind, value FROM bests WHERE account_id = 1001 ORDER BY season, kind").Select(r => $"{r[0]}/{r[1]}/{r[2]}"));
        }
        Restorer.Import(state, Zip(Backup("60.0000", 90000)), null, tmp);
        Assert.Equal("0/0/60 0/1/90000 1/0/60 1/1/90000", Rows());
        Restorer.Import(state, Zip(Backup("70.0000", 80000), "second.zip"), 1001, tmp);  // a second restore into the account
        Assert.Equal("0/0/70 0/1/80000 1/0/70 1/1/80000", Rows());
        Assert.Equal(70.0, state.Boards.Place(false, 1, 1, 1001)!.Value);
    }

    JsonNode Connect(long account) => JsonNode.Parse(state.ConnectReply(account))!;

    /// <summary>JSON member of a node by name, as a node of its own.</summary>
    static JsonNode? At(JsonNode? n, string key) => n![key]?.DeepClone();

    [Fact]
    public void TheChosenAvatarIsRestoredFromTheRecordedList()
    {
        var none = Restorer.Import(state, Zip(TestZip.Own()), null, tmp);  // no list recorded: the default, no line about it
        Assert.DoesNotContain("avatar", none.Report.Replace("avatar and background pictures", ""));
        var list = (JsonArray)JsonNode.Parse("""[{"id": 1000001, "url": "https://pics.test/avatar/256/b.png"}, {"id": 1000042, "url": "https://pics.test/media/a.png"}]""")!;
        var connect = CONNECT;
        connect["account"]!["avatar"] = 5;  // the account's own copies of the avatar follow `face`
        connect["account"]!["avatar_id"] = 5;
        state = new State(Path.Combine(tmp, "avatars.db"), Py.DumpBytes(connect), BASE, ICON, APP, LOCALE, TEXTURES, offline: false, avatars: list);  // the state keeps this list: the test edits it below
        var result = Restorer.Import(state, Zip(TestZip.Own(), "list.zip"), null, tmp);  // the zip's picture is /a.png: no entry has that path
        Assert.Equal(1000000, (int)Connect(1001)["account"]!["face"]!);
        Assert.Contains("matches no avatar", result.Report);

        list[1]!["url"] = "https://other.test/a.png";  // another host, the same path
        result = Restorer.Import(state, Zip(TestZip.Own(), "again.zip"), null, tmp);
        Assert.Equal(1000042, (int)Connect(1001)["account"]!["face"]!);
        Assert.Contains("avatar 1000042", result.Report);
        var account = state.Store.AccountJson(1001);
        Assert.Equal((1000042, 1000042), ((int)account["avatar"]!, (int)account["avatar_id"]!));
    }

    static readonly byte[] Uploaded = "the picture the player uploaded"u8.ToArray();

    State StateWithAvatars(string name, string url = "https://other.test/a.png") =>
        new(Path.Combine(tmp, name), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false,
            avatars: (JsonArray)JsonNode.Parse($$"""[{"id": 1000000, "url": "https://avatar.test/256/1000000.png"}, {"id": 1000042, "url": "{{url}}"}]""")!);

    [Fact]
    public void APictureTheZipHoldsIsTheImportedAvatarAtAStableLink()
    {
        state = StateWithAvatars("imported.db", "https://other.test/b.png");
        Restorer.Import(state, Zip(TestZip.Own().Media("images/avatars.example_a.png", Uploaded)), null, tmp);  // the zip's picture is /a.png: no avatar of the list
        var link = $"{BASE}/photos/1001/avatar.jpg";
        var account = Connect(1001)["account"]!;
        Eq($$"""["{{link}}", 1000000]""", T(account["avatar_url"], account["face"]));  // the game's values: the picture's link, the default avatar
        Assert.Equal(Uploaded, state.PhotoBytes("/photos/1001/avatar.jpg")!);
        using (var con = state.Store.Open(1001))
            Assert.Equal(link, (string)RestoredReads.Me(con)!["avatar"]!);  // the restored profile follows
        Assert.Equal("https://web.test/photos/1001/avatar.jpg", state.AvatarUrl(1001, "https://web.test"));
        Assert.Equal("https://web.test/photos/1001/avatar.jpg", (string)state.AvatarChoices(1001, "https://web.test")["imported"]!);

        // a restore again that holds no picture: the default avatar, and the imported picture is gone
        Restorer.Import(state, Zip(TestZip.Own(), "again.zip"), null, tmp);
        Assert.Null(state.PhotoBytes("/photos/1001/avatar.jpg"));
        Assert.Equal($"{BASE}/media/avatar/256/1000000.png", (string)Connect(1001)["account"]!["avatar_url"]!);
        Assert.Equal("https://web.test/images/avatars/256/1000000.png", state.AvatarUrl(1001, "https://web.test"));
    }

    [Fact]
    public void AnUploadedPictureSavedUnderItsOtherAddressIsTheImportedAvatar()
    {
        state = StateWithAvatars("uploaded.db", "https://other.test/b.png");
        var zip = TestZip.Own(avatar: "https://site.example/media/avatar/uploads/thumb/242x242/12345.jpg?v=3")  // the profile's address; the backup saved the lists' one
            .Media($"images/{Importer.CleanName("avatars.example/uploads/thumb/242x242/12345.jpg")}", Uploaded);
        Restorer.Import(state, Zip(zip), null, tmp);
        Assert.Equal($"{BASE}/photos/1001/avatar.jpg", (string)Connect(1001)["account"]!["avatar_url"]!);
        Assert.Equal(Uploaded, state.PhotoBytes("/photos/1001/avatar.jpg")!);
    }

    [Fact]
    public void AnAvatarOfTheListIsThisServersAddressEvenWithItsPicture()
    {
        state = StateWithAvatars("listed.db", "https://other.test/256/1000042.png");  // the zip's picture /256/1000042.png is the avatar 1000042
        Restorer.Import(state, Zip(TestZip.Own(avatar: "https://avatars.example/256/1000042.png").Media("images/avatars.example_256_1000042.png", Uploaded)), null, tmp);
        var account = Connect(1001)["account"]!;
        Eq($$"""["{{BASE}}/media/avatar/256/1000042.png", 1000042]""", T(account["avatar_url"], account["face"]));
        Assert.Null(state.PhotoBytes("/photos/1001/avatar.jpg"));  // not the player's own picture
        Assert.Equal("https://web.test/images/avatars/256/1000042.png", state.AvatarUrl(1001, "https://web.test"));
    }

    [Fact]
    public void AnAddressOfNoAvatarOfTheListShowsNoAvatarToThePages()
    {
        state = StateWithAvatars("unknown.db", "https://other.test/b.png");
        state.CreateAccount(5, "old");
        state.Store.SetAvatar(5, "https://avatar.test/256/1.png", null);
        Assert.Null(state.AvatarUrl(5, "https://web.test"));
    }

    [Fact]
    public void AnAvatarOfTheListNamedOnTheWebHostIsShownToThePages()
    {
        state = StateWithAvatars("webhost.db");
        state.CreateAccount(5, "old");
        state.Store.SetAvatar(5, "https://site.test/media/avatar/256/1000000.png", null);  // the list names it https://avatar.test/256/1000000.png
        Assert.Equal("https://web.test/images/avatars/256/1000000.png", state.AvatarUrl(5, "https://web.test"));  // the website's copy, whatever host the stored one names
        state.Store.SetAvatar(5, "https://site.test/media/avatar/256/11000000.png", null);  // no avatar of the list
        Assert.Null(state.AvatarUrl(5, "https://web.test"));
    }

    [Fact]
    public void AnUploadedPictureOfAnEarlierRestoreBecomesTheImportedAvatarAtStart()
    {
        state = StateWithAvatars("migrate.db", "https://other.test/b.png");
        const string Upload = "https://site.example/media/avatar/uploads/thumb/242x242/12345.jpg?v=3";  // the profile's address; the copy is named after the lists' one
        foreach (var id in new[] { 15, 16, 17 })
            state.CreateAccount(id, $"old{id}");
        var copy = $"images_{Importer.CleanName("avatars.example/uploads/thumb/242x242/12345.jpg")}";
        Directory.CreateDirectory(Path.Combine(tmp, "photos", "15"));
        File.WriteAllBytes(Path.Combine(tmp, "photos", "15", copy), Uploaded);  // account 15 kept its picture, 16 did not, 17 has an avatar of the list
        state.Store.SetAvatar(15, Upload, null);
        state.Store.SetAvatar(16, Upload, null);
        state.Store.SetAvatar(17, "https://avatar.test/256/1000000.png", null);

        state.MigrateAvatars();
        state.MigrateAvatars();  // once is enough: a second start changes nothing
        Assert.Equal($"{BASE}/photos/15/avatar.jpg", state.Store.AvatarUrl(15));
        Assert.Equal(Uploaded, state.PhotoBytes("/photos/15/avatar.jpg")!);
        Assert.Equal("https://web.test/photos/15/avatar.jpg", state.AvatarUrl(15, "https://web.test"));
        Assert.Equal(Upload, state.Store.AvatarUrl(16));  // no copy: nothing to show
        Assert.Null(state.AvatarUrl(16, "https://web.test"));
        Assert.Equal("https://avatar.test/256/1000000.png", state.Store.AvatarUrl(17));
    }

    [Fact]
    public void TestALocalServerKeepsTheRankOfTheRestoredProfile()
    {
        var local = new State(Path.Combine(tmp, "local.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: true);
        Restorer.Import(local, Zip(TestZip.Own()), local.LocalAccount, tmp);
        // the backup's rank, not the place by hunterscore (the only account would be 1)
        Eq("3", local.MeReply(local.LocalAccount, new JsonObject())!["rank"]);
    }

    [Fact]
    public void TestAZipBecomesTheRowsOfANewAccount()
    {
        var result = Restorer.Import(state, Zip(TestZip.Own()), null, tmp);
        Assert.Equal((1001L, true), (result.Account, result.Created));
        Assert.Contains("stored: items 2, wallet 2, skills 120, profile 1, statistics 1, achievements 2, trophies 1, lodges 1,", result.Report);
        Assert.Equal("sample", state.Store.AccountJson(1001)["handle"]!.ToString());
        Eq("""{"em": 12.5, "gm": 20000.25}""", state.Wallet(1001));
        var skills = JsonNode.Parse(state.SkillListReply(1001, "user_id=1001"u8.ToArray()))!;
        Eq("[10.2, 4.75]", T(skills["weapon"]!["200"], skills["weapon"]!["300"]));  // the zip's rows, among the catalogue weapons at the fresh value
        Eq("[1.5, 2]", T(skills["tracking"]![0], skills["spotting"]![0]));
        using var con = state.Store.Open(1001);
        var items = new JsonObject();
        foreach (var i in State.Items(con, state.Clock()))
            items[(string)i!["guid"]!] = i.DeepClone();
        // units only where the catalogue says so; a placed item's position and direction are millimetres and leave the metadata
        Eq("""{"item_id": 500, "slot": 1, "guid": "9001", "metadata": {}, "units": 3}""", items["9001"]);
        Eq("""{"item_id": 610, "slot": 23, "guid": "9101", "metadata": {"dog_name": "Rex"}, "units": null, "position": {"x": 3144645, "y": -999, "z": 10001}, "direction": {"x": 500, "y": 0, "z": -500}}""", items["9101"]);
        Eq("""{"collectables": {}, "weapon": {}, "animal": {"5": {"kills": 2}}, "daily_missions": {}}""",
           JsonNode.Parse((string)con.Scalar("SELECT user_stats FROM statistics WHERE account_id = $a")!));
        Eq("[420, null]", T(Py.FromSql(con.Scalar("SELECT bust_through_score FROM statistics WHERE account_id = $a")),
                            Py.FromSql(con.Scalar("SELECT lane_bandit_score FROM statistics WHERE account_id = $a"))));
        Eq("""{"1": 1600000000, "3": 1600000100}""", JsonNode.Parse((string)con.Scalar("SELECT triggers FROM achievements WHERE account_id = $a AND id = 12")!));
        Eq("""{"id": 81, "trophy_id": 3, "ts": 1600000000}""", JsonNode.Parse((string)con.Scalar("SELECT node FROM trophies WHERE account_id = $a")!));
        Eq("""{"id": 61, "name": "Lodge"}""", JsonNode.Parse((string)con.Scalar("SELECT node FROM lodges WHERE account_id = $a")!));
        Assert.Contains(con.Rows("SELECT path FROM extras WHERE account_id = $a"), r => (string)r[0] == "loadout.json");
        var audit = con.Rows("SELECT zip_sha256, mode FROM restore_audit WHERE account_id = $a");
        Assert.Equal([(result.Sha256, "my-account")], audit.Select(r => ((string)r[0], (string)r[1])));
        Assert.True(File.Exists(Path.Combine(tmp, "restores", "1001", result.Sha256 + ".zip")));  // the zip is kept for a reset
    }

    [Fact]
    public void TestTheSameZipTwiceGivesTheSameStateAndTheOldDatabaseIsCopied()
    {
        var path = Zip(TestZip.Own());
        Restorer.Import(state, path, null, tmp);
        var first = Snapshot(1001);
        Assert.Empty(Directory.GetFiles(tmp, "state.db.bak-*"));  // a new account replaced nothing
        var again = Restorer.Import(state, path, null, tmp);
        Assert.False(again.Created);
        Assert.Equal(first, Snapshot(1001));
        Assert.Single(Directory.GetFiles(tmp, "state.db.bak-*"));
        Assert.Single(Directory.GetFiles(Path.Combine(tmp, "restores", "1001")));
        Assert.Equal(2L, Count(1001, "restore_audit"));
    }

    [Fact]
    public void TestAnotherZipReplacesTheProfileWithoutMerging()
    {
        Restorer.Import(state, Zip(TestZip.Own()), null, tmp);
        Restorer.Import(state, Zip(TestZip.Public(), "public.zip"), 1001, tmp);
        // the public zip has no wallet and no skills: the account's own stay (#1924), and nothing else of the first zip is left
        Eq("""{"em": 12.5, "gm": 20000.25}""", state.Wallet(1001));
        using var con = state.Store.Open(1001);
        Assert.DoesNotContain(con.Rows("SELECT path FROM extras WHERE account_id = $a"), r => (string)r[0] is "loadout.json" or "Me_me.json");
        Assert.Equal(124L, Count(1001, "skills"));  // tracking and spotting of 59 species and the two add-ons, and the two weapon rows of the first zip
        Assert.Equal(2L, Count(1001, "restore_audit"));
    }

    [Fact]
    public void TestPersonalFieldsAreNotStored()
    {
        var result = Restorer.Import(state, Zip(TestZip.Own()), null, tmp);
        Assert.Contains("personal field(s)", result.Report);
        using var con = state.Store.Open(1001);
        using var shared = state.Store.Open();
        var all = string.Join("\n", shared.Rows("SELECT account FROM accounts").Select(r => (string)r[0]))
                  + string.Join("\n", new[] { "profile", "extras", "trophies", "lodges", "restore_audit" }.SelectMany(t =>
                      con.Rows($"SELECT * FROM {t} WHERE account_id = $a").Select(r => string.Join("|", r))));
        Assert.DoesNotContain("example.invalid", all);
        Assert.DoesNotContain("Person", all);
        Assert.DoesNotContain("Test Street", all);
        Assert.DoesNotContain("\"email\"", all.Replace("\"email\": null", ""));
    }

    [Fact]
    public void TestASecondAccountIsUntouched()
    {
        state.CreateAccount(8, "second");
        var (before7, before8) = (Snapshot(ME), Snapshot(8));
        Restorer.Import(state, Zip(TestZip.Own()), null, tmp);  // creates 1001
        Assert.Equal((before7, before8), (Snapshot(ME), Snapshot(8)));
        Restorer.Import(state, Zip(TestZip.Own("\"ems\":1.0,\"gms\":2.0"), "other.zip"), ME, tmp);  // replaces the profile of 7 only
        Assert.Equal(before8, Snapshot(8));
        Assert.NotEqual(before7, Snapshot(ME));
        Eq("""{"em": 12.5, "gm": 20000.25}""", state.Wallet(1001));
        Eq("""{"em": 182.0, "gm": 2.0}""", state.Wallet(ME));  // the zip's 1 em$ is under the account's unspent start em$; its 2 gm$ stay, no floor
        Eq("7", state.Store.AccountJson(ME)["user_id"]);  // the account keeps its id
    }

    [Fact]
    public void TestARefusedImportLeavesNothingBehind()
    {
        var path = Zip(TestZip.Own());
        Assert.Contains("does not exist", Assert.Throws<RestoreException>(() => Restorer.Import(state, path, 555, tmp)).Message);
        File.WriteAllText(Path.Combine(tmp, "bad.zip"), "not a zip");
        Assert.Throws<RestoreException>(() => Restorer.Import(state, Path.Combine(tmp, "bad.zip"), null, tmp));
        state.CreateAccount(8, "sample");  // the zip's handle is another account's
        Assert.Contains("handle", Assert.Throws<RestoreException>(() => Restorer.Import(state, path, null, tmp)).Message);
        Assert.False(state.Store.AccountExists(1001));
        Assert.False(Directory.Exists(Path.Combine(tmp, "restores", "1001")));
    }

    [Fact]
    public void TestAnExistingAccountKeepsItsHandleWhenTheZipsIsTaken()
    {
        state.CreateAccount(8, "sample");
        Restorer.Import(state, Zip(TestZip.Own()), ME, tmp);
        Assert.Equal("hunter", (string)state.Store.AccountJson(ME)["handle"]!);
        Restorer.Import(state, Zip(TestZip.Own(), "again.zip"), 8, tmp);  // its own handle: nothing to settle
        Assert.Equal("sample", (string)state.Store.AccountJson(8)["handle"]!);
    }

    [Fact]
    public void TestConnectAnswersFromTheRestoredRowsAndNotFromTheRecordedPlayer()
    {
        Restorer.Import(state, Zip(TestZip.Own()), null, tmp);
        var reply = Connect(1001);
        Eq("""{"em": 12.5, "gm": 20000.25}""", reply["wallet"]);
        var skills = reply["skills"]!;
        Eq("[10, 4]", T(skills["weapon"]!["200"], skills["weapon"]!["300"]));
        Eq("[59, 59, 1, 2]", T(skills["tracking"]!.AsArray().Count, skills["spotting"]!.AsArray().Count, skills["tracking"]![0], skills["spotting"]![0]));
        // the restored rows first, then the starting items the zip lacks (a restore leaves at least a new account's kit)
        Eq("""["9001", "9101"]""", new JsonArray(reply["inventory"]!["items"]!.AsArray().Take(2).Select(i => At(i, "guid")).ToArray()));
        Eq("""{"x": 3144645, "y": -999, "z": 10001}""", reply["inventory"]!["items"]![1]!["position"]);
        // hunterscore: the computed value, the zip's statistics hold no ethical kills
        Eq("""{"handle": "sample", "user_id": 1001, "account_id": 1001, "hostname": "sample", "gender": 1, "hunterscore": 0, "membership": 0, "avatar_url": "https://gameserver.test/media/avatar/256/1000000.png", "face": 1000000, "facebook_enabled": false, "share_on_facebook": false, "use_imperial": 0}""",
           reply["account"]);
        var stats = reply["user_stats"]!;
        Eq("""{"collectables": {}, "weapon": {}, "animal": {"5": {"kills": 2}}, "daily_missions": {}, "distance": 12.5, "duration": 3600}""", stats["user_stats"]);
        Eq("[420, null, 0]", T(stats["bust_through_score"], stats["lane_bandit_score"], stats["first_time"]));
        Eq("""[{"category_id": 1, "group_id": 1, "id": 4, "value": 0}, {"category_id": 1, "group_id": 2, "id": 12, "triggers": {"1": 1600000000, "3": 1600000100}, "value": 3}]""", stats["achievement_stats"]);
        Eq("""{"locale": "en_US", "facebook_id": null, "has_password": 0, "share_on_facebook": 0, "timezone": "UTC", "id": 1001, "user_id": 1001, "uuid": "00000000-0000-0000-0000-000000000001", "country": "XX", "account_state": 0, "steam_id": "", "user_group": 7, "email_verified": 0, "email": null}""",
           reply["account_info"]);
        Assert.DoesNotContain("example.invalid", reply.ToJsonString());
        // an account that restored nothing has its own account and empty statistics, not the recorded player's
        Assert.Equal("hunter", Connect(ME)["account"]!["handle"]!.ToString());
        Eq("""{"collectables": {}, "weapon": {}, "animal": {}, "daily_missions": {}, "distance": 0, "duration": 0}""", Connect(ME)["user_stats"]!["user_stats"]);
    }

    [Fact]
    public void TestARestoreHasNoGmFloorAndKeepsAnEm()
    {
        var result = Restorer.Import(state, Zip(TestZip.Own("\"ems\":5.5,\"gms\":2.0")), null, tmp);
        Eq("""{"em": 5.5, "gm": 2.0}""", state.Wallet(1001));
        Assert.DoesNotContain("raised", result.Report);
    }

    [Theory]
    [InlineData(1000, 1000)]  // the start em$ not spent: kept
    [InlineData(300, 300)]    // the rest of it after a purchase: kept, never refilled
    [InlineData(4000, 1000)]  // more than the start: only the start em$ is kept
    public void TestARestoreKeepsTheStartEmTheAccountHasNotSpent(double before, double after)
    {
        state.Give(ME, "em", before - (double)(state.Wallet(ME)?["em"] ?? 0.0));
        var result = Restorer.Import(state, Zip(TestZip.Own("\"ems\":6.0,\"gms\":20000.0")), ME, tmp);
        Eq($$"""{"em": {{after}}.0, "gm": 20000.0}""", state.Wallet(ME));
        Assert.Contains($"wallet: em raised from 6 to {after}", result.Report);
    }

    [Fact]
    public void TestConnectOfAPublicZipHasNoWalletOrSkillsOfAnotherPlayer()
    {
        Restorer.Import(state, Zip(TestZip.Public()), null, tmp);
        var reply = Connect(1001);
        Eq("""{"em": 0.0, "gm": 15000.0}""", reply["wallet"]);
        Assert.Equal(59, reply["skills"]!["tracking"]!.AsArray().Count);
        Assert.All(reply["skills"]!["weapon"]!.AsObject(), w => Assert.Equal(1, (long)w.Value!));  // no rows of the zip: every catalogue weapon at level 1
        Assert.Equal("user-1001", reply["account"]!["handle"]!.ToString());
    }

    [Fact]
    public void TestRestoredHuntsFollowTheServerHuntsAndAreNotCounted()
    {
        Restorer.Import(state, Zip(TestZip.Own().Hunts()), null, tmp);
        var none = "{\"total\": 0, \"expeditions\": []}"u8.ToArray();
        JsonNode Page(string form) => JsonNode.Parse(state.ExpeditionListReply(1001, none, Encoding.UTF8.GetBytes(form)))!;
        string Ids(JsonNode p) => string.Join(",", p["expeditions"]!.AsArray().Select(e => e!["id"]!.ToString()));
        Assert.Equal(("9003,9002", "3", true), (Ids(Page("limit=2&offset=0")), Page("limit=2&offset=0")["total"]!.ToString(), (bool)Page("limit=2&offset=0")["has_more"]!));
        Assert.Equal("9001", Ids(Page("limit=2&offset=2")));
        var statistics = JsonNode.Parse(state.StatisticsReply(1001, "user_id=1001"u8.ToArray()))!.ToJsonString();
        // a server hunt comes first; `total` counts both
        state.NoteLaunch(1001, "start=100&reserve=2"u8.ToArray());
        var all = Page("limit=10&offset=0");
        Assert.Equal(("4", 4), (all["total"]!.ToString(), all["expeditions"]!.AsArray().Count));
        Assert.Equal("9003,9002,9001", string.Join(",", all["expeditions"]!.AsArray().Skip(1).Select(e => e!["id"]!.ToString())));
        // a restored hunt by id answers the saved reply; an unsaved id is the recorded reply; without an id the server hunt is the latest
        byte[] Hunt(string form) => state.ExpeditionReply(1001, "{\"replayed\": 1}"u8.ToArray(), Encoding.UTF8.GetBytes(form));
        Eq("9001", JsonNode.Parse(Hunt("expedition_id=9001"))!["expedition"]!["id"]);
        Assert.Equal("{\"replayed\": 1}"u8.ToArray(), Hunt("expedition_id=9002"));
        Assert.NotEqual("9003", JsonNode.Parse(Hunt(""))!["expedition"]!["id"]!.ToString());
        Assert.Equal(statistics, JsonNode.Parse(state.StatisticsReply(1001, "user_id=1001"u8.ToArray()))!.ToJsonString());
    }

    [Fact]
    public void TestARestoredHuntIsAPublicHuntAndItsKillHasNoSheet()
    {
        var connect = CONNECT;
        connect["achievements"] = JsonNode.Parse("""[{"id": 6, "category": 0, "group": 6, "title": "Marksman", "description": "Harvest %d animal", "value": "animal.*.kills", "triggers": [1, 5]}]""");
        state = new State(Path.Combine(tmp, "saved.db"), Py.DumpBytes(connect), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        var zip = TestZip.Own()
            .Reply("Expedition_list__user_id=1001__offset=0__limit=2.json", "/v1/Expedition/list",
                   """{"total":1,"expeditions":[{"id":9100,"kills":1,"collectables":2,"start_ts":1700000100,"end_ts":1700003700,"reserve":2,"location_id":101}]}""", ("offset", "0"), ("limit", "2"))
            .Reply("Public_user_expedition__user_id=1001__expedition_id=9100.json", "/v1/Public_user/expedition", """
                {"stats":{"duration":3600,"distance":4000,"data":{"achievements":[{"id":6,"category_id":0,"group_id":6,"value":1,"triggers":{"1":1700001000}}],"weapon":{"5":{"10":{"hits":1,"misses":0,"kills":1,"distance":82000}}},"animal":{"1":{"kills":1}},"collectables":{"9":{"collected":2,"max":78,"sum":"96.500"}}}},
                 "antler_collectables":[{"id":5,"species":1,"score":40.5,"type":"double","ts":1700002000}],
                 "kills":[{"id":777,"speciesName":"Test Deer","weight":64350,"kill":{"score":120.5,"confirmTs":1700000500},"hits":[{"distance":82000,"weapon_id":5,"ammo_id":10,"organ":1}]}],
                 "expedition":{"id":9100,"reserve":2,"location_id":101,"start_ts":1700000100,"end_ts":1700003700}}
                """, ("user_id", "1001"), ("expedition_id", "9100"));
        Restorer.Import(state, Zip(zip), null, tmp);

        var row = state.PublicHunts(1001, 1)["rows"]!.AsArray().Single()!;
        Eq("""[9100, 1700000100, 3600, "Test Reserve", "Lodge 1", 2, 1]""", T(row["id"], row["start"], row["seconds"], row["reserve"], row["lodge"], row["collectables"], row["kills"]));
        var hunt = state.PublicHunt(1001, 9100)!;
        Eq("""[1700003700, 4.0, 3600, "Test Rifle", "Test Bullet", 1, "Test Deer (Typical)", 1]""", T(hunt["end"], hunt["distanceKm"], hunt["seconds"], hunt["weapons"]![0]!["weapon"], hunt["weapons"]![0]!["ammo"],
            hunt["weapons"]![0]!["shots"], hunt["animals"]![0]!["name"], hunt["animals"]![0]!["harvested"]));
        var kill = hunt["kills"]!.AsArray().Single()!;
        Eq("""[777, "Test Deer", "Test Rifle", "Test Bullet", 82.0, 120.5, 64.35, 1700000500, false]""", T(kill["id"], kill["species"], kill["weapon"], kill["ammo"], kill["distanceM"], kill["score"], kill["weightKg"], kill["when"], kill["sheet"]));
        Assert.Null(state.PublicSheet(1001, 777));  // until the saved kill page is unpacked
        Eq("""[{"name": "#9", "category": "", "collected": 2, "total": 96.5, "max": 78}]""", hunt["collectableTypes"]);  // the backup's per-type sums, which are all a saved hunt has
        Assert.Null(state.PublicHunt(1001, 9101));
        // what the backup lists: its antlers and the achievements of its stats, no pickups
        Eq("""[[], [{"id": 1099511627781, "species": "Test Deer (Typical)", "define": "mule_deer", "double": true, "score": 40.5, "ts": 1700002000}], [{"title": "Marksman", "description": "Harvest 1 animal", "value": 1, "icon": null}]]""", T(hunt["collectables"], hunt["antlers"], hunt["achievements"]));
        // the short sheet of the restored antler (its backup id 5 plus 2^40); the plain id, which a made-here antler could have, is none
        var shed = state.PublicAntler(1001, 1099511627781)!;
        Eq("""["Test Deer (Typical)", "mule_deer", true, 40.5, 1700002000, 9100]""", T(shed["species"], shed["define"], shed["double"], shed["score"], shed["ts"], shed["expeditionId"]));
        Assert.Null(state.PublicAntler(1001, 5));
        Assert.Null(state.PublicAntler(1001, 1099511627782));
        // a hunt made here that has the saved hunt's id does not stand in for it: the antler is still found in the saved hunt
        state.NoteLaunch(1001, "start=100&reserve=2"u8.ToArray());
        using (var con = state.Store.Open(1001))
            con.Exec("UPDATE expeditions SET id = 9100 WHERE account_id = $a");
        Eq("""["Test Deer (Typical)", 9100]""", T(state.PublicAntler(1001, 1099511627781)!["species"], state.PublicAntler(1001, 1099511627781)!["expeditionId"]));
    }

    /// <summary>A restored hunt's kill gives the card's X-ray as a made-here one: its species id and the organs of its hits when they carry the organ value, none when they do not (#1472).</summary>
    [Fact]
    public void TestARestoredKillListsItsSpeciesIdAndTheOrgansOfItsHits()
    {
        state = new State(Path.Combine(tmp, "saved.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        var zip = TestZip.Own()
            .Reply("Expedition_list__user_id=1001__offset=0__limit=2.json", "/v1/Expedition/list",
                   """{"total":1,"expeditions":[{"id":9100,"kills":2,"collectables":0,"start_ts":1700000100,"end_ts":1700003700,"reserve":2,"location_id":101}]}""", ("offset", "0"), ("limit", "2"))
            .Reply("Public_user_expedition__user_id=1001__expedition_id=9100.json", "/v1/Public_user/expedition", """
                {"stats":{"duration":3600,"distance":4000,"data":{}},
                 "kills":[{"id":777,"species":1,"gender":1,"speciesName":"Test Deer","weight":64350,"kill":{"score":120.5,"confirmTs":1700000500},"hits":[{"distance":82000,"weapon_id":5,"ammo_id":10,"organ":3},{"distance":50000,"weapon_id":5,"ammo_id":10,"organ":1026}]},
                          {"id":778,"species":1,"gender":0,"speciesName":"Test Deer","weight":64350,"kill":{"score":100,"confirmTs":1700000600},"hits":[{"distance":82000,"weapon_id":5,"ammo_id":10}]}],
                 "expedition":{"id":9100,"reserve":2,"location_id":101,"start_ts":1700000100,"end_ts":1700003700}}
                """, ("user_id", "1001"), ("expedition_id", "9100"));
        Restorer.Import(state, Zip(zip), null, tmp);
        var kills = state.PublicHunt(1001, 9100)!["kills"]!.AsArray();
        Eq("""[[1, [1, 2, 11]], [1, []]]""", new JsonArray(kills.Select(k => (JsonNode?)T(k!["speciesId"], k["organs"])).ToArray()));  // a hit saved without the organ value has none
    }

    JsonArray Gallery(long account) => JsonNode.Parse(state.GalleryListReply(account, []))!["photos"]!.AsArray();

    static string Link(JsonNode? url) => new Uri((string)url!).AbsolutePath;

    [Fact]
    public void TestTheGalleryPicturesOfAZipAreListedAtTheServersLinksWithTheirSavedLabels()
    {
        var result = Restorer.Import(state, Zip(TestZip.Own().Pictures()), null, tmp);
        Assert.Contains("pictures stored: gallery 2, kill photos and score pages 2, avatar and background pictures 1; pictures from links: 0 of 1", result.Report);
        var gallery = Gallery(1001);
        Eq("""[2, 2, "120.5", "Test Deer", 3, "", ""]""", T(JsonNode.Parse(state.GalleryListReply(1001, []))!["total"], gallery[0]!["type"], gallery[0]!["label"], gallery[0]!["animal"],
            gallery[1]!["type"], gallery[1]!["label"], gallery[1]!["animal"]));  // newest first, as saved
        using (var con = state.Store.Open(1001))
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM photos WHERE account_id = $a AND ts IS NULL"));  // a restored picture is dated by the restore
        Assert.Matches(@"^/photos/1001/\d+-2-[0-9a-f]{32}\.jpg$", Link(gallery[0]!["url"]));
        Assert.Equal(TestZip.Jpeg("b"), state.PhotoBytes(Link(gallery[0]!["url"]))!);
        Assert.Equal(TestZip.Jpeg("a"), state.PhotoBytes(Link(gallery[1]!["url"]))!);
        Assert.Equal(gallery[0]!["url"]!.ToString(), gallery[0]!["thumbnail"]!.ToString());  // the tool saved no thumbnail
        Assert.Matches(@"^/photos/1001/display-[0-9a-f]{32}\.jpg$", Link(state.PublicGallery(1001, 1, "https://web.test", 1001)["rows"]![0]!["url"]));  // the website's link: an opaque name
        using var zip = new ZipArchive(new MemoryStream(state.GalleryZip(1001)));
        Assert.Equal(2, zip.Entries.Count);
        var rows = state.PublicGallery(1001, 1, "https://web.test", 1001)["rows"]!.AsArray();  // the website's rows: the species and score of the real entry's object `animal`, and the kill whose score page the zip saved
        Eq("""["Test Deer", "120.5", 777, "", "", null]""", T(rows[0]!["animal"], rows[0]!["label"], rows[0]!["kill"], rows[1]!["animal"], rows[1]!["label"], rows[1]!["kill"]));
    }

    [Fact]
    public void TestTheGalleryPicturesOfAnArchiveExportAreStoredFromItsZipWithoutAFetch()
    {
        var files = new Dictionary<string, byte[]>
        {
            ["authenticated/account.json"] = """{"id":1001,"handle":"sample","hunterscore":10,"ems":1,"gms":2,"membershipType":"freeplay"}"""u8.ToArray(),
            ["profile/resume/pages/gallery/000000000.json"] = """
                {"total":2,"photos":[{"id":53,"type":2,"url":"https://photos.example/p/c.jpg","label":null,"animal":null},{"id":52,"type":2,"url":"https://photos.example/p/b.jpg","label":null,"animal":null}]}
                """u8.ToArray(),
            ["profile/media/gallery/53_full.jpg"] = TestZip.Jpeg("c"),
            ["profile/media/gallery/52_full.jpg"] = TestZip.Jpeg("b"),
        };
        var manifest = new JsonObject
        {
            ["schema"] = "example-account-file-manifest-v1",
            ["files"] = new JsonArray([.. files.Select(f => (JsonNode?)new JsonObject { ["path"] = f.Key, ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(f.Value)) })]),
        };
        var path = Path.Combine(tmp, "archive.zip");
        using (var z = ZipFile.Open(path, ZipArchiveMode.Create))
            foreach (var (name, body) in files.Append(new("ARCHIVE_MANIFEST.json", Encoding.UTF8.GetBytes(manifest.ToJsonString()))))
            {
                using var s = z.CreateEntry(name).Open();
                s.Write(body);
            }
        var result = Restorer.Import(state, path, null, tmp);
        Assert.Contains("pictures stored: gallery 2", result.Report);
        Assert.DoesNotContain("pictures from links", result.Report);
        var gallery = Gallery(1001);
        Assert.Equal(2, gallery.Count);
        Assert.Equal(TestZip.Jpeg("c"), state.PhotoBytes(Link(gallery[0]!["url"]))!);  // the first of the page is the newest
    }

    [Fact]
    public void TestAGalleryEntryWhoseAnimalIsTextStillKeepsItsDetails()
    {
        var zip = TestZip.Own().Gallery("""[{"id":1,"type":2,"url":"https://photos.example/p/t.jpg","thumbnail":"","label":"9.5","animal":"Test Deer","kill_id":777}]""")
            .Media("photos/photos.example_p_t.jpg", TestZip.Jpeg("t")).Media("kills/score_777.html", "<div>saved sheet</div>"u8.ToArray());
        Restorer.Import(state, Zip(zip), null, tmp);
        var row = state.PublicGallery(1001, 1, "https://web.test", 1001)["rows"]![0]!;
        Eq("""["Test Deer", "9.5", 777]""", T(row["animal"], row["label"], row["kill"]));
    }

    [Fact]
    public void TestAGalleryEntryWithAScoreThatIsANumberOrNullKeepsItsDetails()
    {
        var zip = TestZip.Own().Gallery("""
            [{"id":2,"type":2,"url":"https://photos.example/p/n.jpg","thumbnail":"","label":null,"animal":{"scoreType":1,"species_id":1,"score":null,"id":778,"species":"Test Deer"}},
             {"id":1,"type":2,"url":"https://photos.example/p/f.jpg","thumbnail":"","label":null,"animal":{"scoreType":0,"species_id":1,"score":318.3466,"id":777,"species":"Test Deer"}}]
            """).Media("photos/photos.example_p_n.jpg", TestZip.Jpeg("n")).Media("photos/photos.example_p_f.jpg", TestZip.Jpeg("f")).Media("kills/score_777.html", "<div>saved sheet</div>"u8.ToArray());
        Restorer.Import(state, Zip(zip), null, tmp);
        var rows = state.PublicGallery(1001, 1, "https://web.test", 1001)["rows"]!.AsArray();
        Eq("""[["Test Deer", "", null], ["Test Deer", "318.3466", 777]]""", T(T(rows[0]!["animal"], rows[0]!["label"], rows[0]!["kill"]), T(rows[1]!["animal"], rows[1]!["label"], rows[1]!["kill"])));  // no score page saved for kill 778: no link
    }

    [Fact]
    public void TestTheSavedProfileBackgroundIsFoundWhenTheAccountKeepsAnIdOfItsOwn()
    {
        state.CreateAccount(555, "mine");
        Restorer.Import(state, Zip(TestZip.Own().Reply("game_user_1001_profile.json", "/game/user/1001/profile", """{"background":"b.png","ribbon":"r.png"}""")), 555, tmp);  // the zip's user id is 1001
        Assert.Equal("b.png", (string)state.ProfileBackground(555)!);
        Assert.Equal("r.png", (string)JsonNode.Parse(state.UserProfileReply(555))!["ribbon"]!);
    }

    [Fact]
    public void TestASavedKillWithoutAPhotoGetsItsRestoredTrophyShotInBothReplies()
    {
        var zip = TestZip.Own().Gallery("""
            [{"id":3,"type":2,"url":"https://photos.example/p/new.jpg","thumbnail":"","label":null,"animal":{"scoreType":0,"species_id":1,"score":"9","id":777,"species":"Test Deer"}},
             {"id":2,"type":2,"url":"https://photos.example/p/old.jpg","thumbnail":"","label":null,"animal":{"scoreType":0,"species_id":1,"score":"9","id":777,"species":"Test Deer"}}]
            """).Media("photos/photos.example_p_new.jpg", TestZip.Jpeg("new")).Media("photos/photos.example_p_old.jpg", TestZip.Jpeg("old"))
            .Reply("Public_user_expedition__user_id=1001__expedition_id=9100.json", "/v1/Public_user/expedition",
                   """{"stats":null,"kills":[{"id":777,"speciesName":"Test Deer","kill":{"score":9,"photo":null},"hits":[]},{"id":779,"speciesName":"Test Deer","kill":{"score":8,"photo":null},"hits":[]}],"expedition":{"id":9100,"reserve":2}}""",
                   ("user_id", "1001"), ("expedition_id", "9100"));
        Restorer.Import(state, Zip(zip), null, tmp);
        var kills = JsonNode.Parse(state.ExpeditionReply(1001, "null"u8.ToArray(), "expedition_id=9100"u8.ToArray()))!["kills"]!.AsArray();
        Assert.Equal(TestZip.Jpeg("new"), state.PhotoBytes(Link(kills[0]!["kill"]!["photo"]))!);  // the newest picture of kill 777
        Assert.Null(kills[1]!["kill"]!["photo"]);
        var hunt = state.PublicHunt(1001, 9100, own: true, viewer: 1001, site: "https://web.test")!["kills"]!.AsArray();
        // the website's keyed link of the same picture, by an opaque name
        Assert.StartsWith("https://web.test/photos/1001/display-", (string)hunt[0]!["photo"]!);
        Assert.Null(hunt[1]!["photo"]);
        Assert.Null(state.PublicHunt(1001, 9100)!["kills"]![0]!["photo"]);  // no viewer: no link
    }

    [Fact]
    public void AdminGalleryDetailsRestoresTheSavedProfileBackgroundTheAccountLacks()
    {
        Restorer.Import(state, Zip(TestZip.Own().Reply("game_user_1001_profile.json", "/game/user/1001/profile", """{"background":"b.png","ribbon":"r.png"}""")), null, tmp);
        using (var con = state.Store.Open(1001)) con.Exec("DELETE FROM extras WHERE account_id = $a AND path LIKE 'game!_user!_%' ESCAPE '!'");
        Assert.Null(state.ProfileBackground(1001));
        Assert.EndsWith(", profile background restored", Assert.Single(state.SweepGalleryDetails(tmp, 1001)));
        Assert.Equal("b.png", (string)state.ProfileBackground(1001)!);
        Assert.DoesNotContain("profile", Assert.Single(state.SweepGalleryDetails(tmp, 1001)));
    }

    [Fact]
    public void AdminGalleryDetailsGivesTheRestoredPicturesTheirDetailsFromTheKeptZipAndChangesNothingElse()
    {
        Restorer.Import(state, Zip(TestZip.Own().Pictures()), null, tmp);
        var urls = Gallery(1001).Select(g => (string)g!["url"]!).ToList();
        using (var con = state.Store.Open(1001))  // as the restore stored them when it read `animal` as text
            con.Exec("""UPDATE photos SET saved = '{"label":"","animal":""}' WHERE account_id = $a""");
        Assert.Equal("", (string)Gallery(1001)[0]!["animal"]!);
        Assert.Empty(state.SweepGalleryDetails(tmp, 555));
        Assert.Equal(["1001 sample 2 of 2 gallery pictures updated"], state.SweepGalleryDetails(tmp, 1001));
        var gallery = Gallery(1001);
        Eq("""["Test Deer", "120.5", "", ""]""", T(gallery[0]!["animal"], gallery[0]!["label"], gallery[1]!["animal"], gallery[1]!["label"]));
        Assert.Equal(urls, gallery.Select(g => (string)g!["url"]!));
        Assert.Equal(["1001 sample 2 of 2 gallery pictures updated"], state.SweepGalleryDetails(tmp, null));
    }

    [Fact]
    public void TestAGalleryPictureSavedUnderKillsIsRestoredAndOneUnderPhotosWins()
    {
        var zip = TestZip.Own().Gallery("""
            [{"id":2,"type":2,"url":"https://photos.example/p/b.jpg","thumbnail":"","label":"","animal":""},
             {"id":1,"type":2,"url":"https://photos.example/p/a.jpg","thumbnail":"","label":"","animal":""}]
            """).Media("kills/photos.example_p_a.jpg", TestZip.Jpeg("old")).Media("kills/photos.example_p_b.jpg", TestZip.Jpeg("old-b")).Media("photos/photos.example_p_b.jpg", TestZip.Jpeg("new-b"));
        var result = Restorer.Import(state, Zip(zip), null, tmp);
        Assert.DoesNotContain("pictures from links", result.Report);
        var gallery = Gallery(1001);
        Assert.Equal(TestZip.Jpeg("new-b"), state.PhotoBytes(Link(gallery[0]!["url"]))!);
        Assert.Equal(TestZip.Jpeg("old"), state.PhotoBytes(Link(gallery[1]!["url"]))!);
    }

    /// <summary>#1890: a hunt's page finds the saved score pages of the kills not made here with one listing of their prefix, never one lookup per kill (a bucket answers each in about 120 ms).</summary>
    [Fact]
    public void TheHuntPageFindsTheSavedScorePagesWithOneListingAndNoLookupPerKill()
    {
        Restorer.Import(state, Zip(TestZip.Own().Pictures()), null, tmp);
        var memory = new MemoryPhotoStore();
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Photos = memory };
        memory.Write(1001, "kills_score_777.html", [1]);  // the backup saved the first kill's page only

        var hunt = state.PublicHunt(1001, 9100)!["kills"]!.AsArray();
        Eq("[true, false]", T(hunt[0]!["sheet"], hunt[1]!["sheet"]));
        Assert.Equal(0, memory.Calls(nameof(IPhotoStore.Stat)));
        Assert.Equal(0, memory.Calls(nameof(IPhotoStore.Read)));
        Assert.Equal(2, memory.Calls(nameof(IPhotoStore.List)));  // the other one is of the kill photos
        Assert.Single(memory.ListedPrefixes, "kills_score_");
    }

    [Fact]
    public void TestARestoredKillIsLinkedToItsSavedPictureAndScoreSheetPage()
    {
        Restorer.Import(state, Zip(TestZip.Own().Pictures()), null, tmp);
        var kills = JsonNode.Parse(state.ExpeditionReply(1001, "null"u8.ToArray(), "expedition_id=9100"u8.ToArray()))!["kills"]!.AsArray();
        Assert.Equal("/photos/1001/kills_photos.example_k_777.jpg", Link(kills[0]!["kill"]!["photo"]));
        Assert.Equal(TestZip.Jpeg("kill"), state.PhotoBytes(Link(kills[0]!["kill"]!["photo"]))!);
        Assert.Equal("https://photos.example/k/778.jpg", (string)kills[1]!["kill"]!["photo"]!);  // its picture is not in the zip: as saved
        var hunt = state.PublicHunt(1001, 9100)!["kills"]!.AsArray();
        Eq("[true, false]", T(hunt[0]!["sheet"], hunt[1]!["sheet"]));
        Eq("""["male", ""]""", T(hunt[0]!["gender"], hunt[1]!["gender"]));  // kill 778 saved no gender: none is shown, not a male
        Assert.Equal("<div>saved sheet</div>", Encoding.UTF8.GetString(state.SavedScorePage(1001, 777)!));
        Assert.Null(state.SavedScorePage(1001, 778));
        Assert.Null(state.ScorePageReply(1001, 777));  // no kill made here: the game route answers with the saved page
        var sheet = state.PublicSheet(1001, 777)!;
        Eq("""["antler", "Test Deer", "Test Rifle", 82.0, 1, 120.5, 64.35, 1.5, 88, "Test Reserve (10, 30)", 9100]""",
           T(sheet["kind"], sheet["species"], sheet["weapon"], sheet["distanceM"], sheet["shots"], sheet["score"], sheet["weightKg"], sheet["woundTime"], sheet["integrity"], sheet["shotLocation"], sheet["expeditionId"]));
        Assert.Empty(sheet["rows"]!.AsArray());
        Eq("""[true, true, 1]""", T(sheet["ethical"], sheet["hasScore"], sheet["shotRows"]!.AsArray().Count));  // a restored kill with a score and no verdict against it
        Assert.Null(state.PublicSheet(1001, 778));
        Assert.EndsWith(" (M)", (string)sheet["type"]!);
        Assert.Equal("male", (string)sheet["gender"]!);
        using (var con = state.Store.Open(1001))  // a backup that saved no gender: none is shown, not a male
            con.Exec("UPDATE extras SET body = json_remove(body, '$.kills[0].gender') WHERE account_id = $a AND path LIKE 'Public!_user!_expedition%' ESCAPE '!'");
        var plain = state.PublicSheet(1001, 777)!;
        Eq("""["Test Deer", ""]""", T(plain["species"], plain["gender"]));
        Assert.DoesNotContain("(", (string)plain["type"]!);

        // the saved kill's photo is the viewer's keyed link, as on the hunt page; none without a viewer
        Assert.Null(sheet["photo"]);
        var link = (string)state.PublicSheet(1001, 777, 7, "https://web.test")!["photo"]!;
        Assert.StartsWith("https://web.test/photos/1001/display-", link);
        Assert.Equal((string)state.PublicHunt(1001, 9100, false, 7, "https://web.test")!["kills"]![0]!["photo"]!, link);
        var served = state.WebPhoto(new Uri(link).AbsolutePath["/photos/".Length..], 7);  // the link opens: the picture of the zip
        Assert.Equal(TestZip.Jpeg("kill"), served.Body);
        Assert.Null(state.PublicSheet(1001, 778, 7, "https://web.test"));  // no page saved for kill 778
        Assert.False(state.PublicHunt(1001, 9100, own: true)!.ContainsKey("harvestGm"));  // no payment records: no line, not a 0 (#2209)
        Assert.Null(state.PublicHunt(1001, 9100, false, 7, "https://web.test")!["kills"]![1]!["photo"]);  // its picture is not in the zip: no link on the official host
    }

    [Fact]
    public void TestARestoredKillsSavedHitsAreOnTheMapOfItsReserve()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false,
                          facts: Facts.Parse("""{"format": 1, "reserves": [{"id": 2, "name": "Test Reserve", "map": [-10000, 4000, -6000, 8000]}]}"""));
        Restorer.Import(state, Zip(TestZip.Own().Pictures()), null, tmp);
        var sheet = state.PublicSheet(1001, 777)!;
        Eq("""[2, [{"n": 1, "x": 25, "y": 25, "animalX": 50, "animalY": 50}]]""", T(sheet["reserve"], sheet["hits"]));
    }

    [Fact]
    public void TestRestoringAgainReplacesTheUnpackedPicturesAndKeepsThePhotosTakenHere()
    {
        Restorer.Import(state, Zip(TestZip.Own().Pictures()), null, tmp);
        var dir = Path.Combine(tmp, "photos", "1001");
        Assert.Equal(5, Directory.GetFiles(dir).Length);  // two gallery pictures, a kill photo, a score page, an avatar
        using (var con = state.Store.Open(1001))
            con.Exec("INSERT INTO photos (id, account_id, photo_type, file) VALUES (900, $a, 2, '900-2.jpg')");  // a photo taken here
        File.WriteAllBytes(Path.Combine(dir, "900-2.jpg"), TestZip.Jpeg("mine"));
        var other = TestZip.Own("\"ems\":1.0,\"gms\":2.0")
            .Gallery("""[{"id":60,"type":2,"url":"https://photos.example/p/d.jpg","thumbnail":"","label":"","animal":""}]""").Media("photos/photos.example_p_d.jpg", TestZip.Jpeg("d"));
        Restorer.Import(state, Zip(other, "again.zip"), null, tmp);
        var gallery = Gallery(1001);
        Assert.Equal(2, gallery.Count);  // the new picture, then the one taken here
        Assert.Equal(TestZip.Jpeg("d"), state.PhotoBytes(Link(gallery[0]!["url"]))!);
        Assert.Equal(TestZip.Jpeg("mine"), state.PhotoBytes("/photos/1001/900-2.jpg")!);
        Assert.Equal(gallery.Select(g => Path.GetFileName(Link(g!["url"]))).Order(), Directory.GetFiles(dir).Select(Path.GetFileName).Order());  // no file of the first zip is left
        Assert.Null(state.SavedScorePage(1001, 777));
        using var check = state.Store.Open(1001);
        Assert.Equal(1L, check.Scalar("SELECT COUNT(*) FROM photos WHERE account_id = $a AND saved IS NOT NULL"));
    }

    [Fact]
    public void ImportPicturesAddsOnlyThePicturesAndTheAvatarToAnAccountThatHasPlayedSince()
    {
        Restorer.Import(state, Zip(TestZip.Own()), null, tmp);  // restored before pictures were stored
        state.Give(1001, "em", 5);
        var wallet = state.Wallet(1001)!.ToJsonString();
        Assert.Empty(Gallery(1001));
        var (report, avatar) = Restorer.ImportPictures(state, Zip(TestZip.Own().Pictures().Media("images/avatars.example_a.png", Uploaded), "pictures.zip"), 1001, tmp);  // the picture named by the profile's address (Pictures() holds another one)
        Assert.Contains("pictures stored: gallery 2", report);
        Assert.Equal($"{BASE}/photos/1001/avatar.jpg", avatar);
        Assert.Equal(wallet, state.Wallet(1001)!.ToJsonString());
        Assert.Equal(2, Gallery(1001).Count);
        Assert.Equal($"{BASE}/photos/1001/avatar.jpg", (string)Connect(1001)["account"]!["avatar_url"]!);
        Assert.Equal(7, Directory.GetFiles(Path.Combine(tmp, "photos", "1001")).Length);  // two gallery pictures, a kill photo, a score page, two images_ pictures, the avatar
        Assert.Throws<RestoreException>(() => Restorer.ImportPictures(state, Zip(TestZip.Own(), "x.zip"), 555, tmp));
    }

    [Fact]
    public void TestADatabaseOfSchema9GetsTheSavedColumnOfThePhotos()
    {
        var file = Path.Combine(tmp, "old9.db");
        using (var con = new Store(file).Open())
        {
            con.Exec("ALTER TABLE photos DROP COLUMN saved");
            con.Exec("DROP TABLE loadouts");
            con.Exec("DROP TABLE wallet_log");
            con.Exec("DROP TABLE missions");
            con.Exec("DROP TABLE mission_prefs");
            con.Exec("DROP TABLE daily_missions");
            con.Exec("DROP TABLE claim_lookups");
            con.Exec("DROP TABLE claims");
            con.Exec("PRAGMA user_version = 9");
        }
        using var migrated = new Store(file).Open();
        Assert.Equal(1L, migrated.Scalar("SELECT COUNT(*) FROM pragma_table_info('photos') WHERE name = 'saved'"));
        Assert.Equal((long)Store.Version, migrated.Scalar("PRAGMA user_version"));
    }

    [Fact]
    public void TestWithoutAServerHuntTheNewestRestoredHuntIsTheLatest()
    {
        Restorer.Import(state, Zip(TestZip.Own().Hunts()), null, tmp);
        Eq("9003", JsonNode.Parse(state.ExpeditionReply(1001, "{}"u8.ToArray()))!["expedition"]!["id"]);
    }

    [Fact]
    public void TestTheNewestRestoredHuntIsTheHighestIdNotTheLastInText()
    {
        var zip = TestZip.Own()
            .Reply("Public_user_expedition__user_id=1001__expedition_id=999.json", "/v1/Public_user/expedition", """{"stats":null,"kills":[],"expedition":{"id":999}}""", ("user_id", "1001"), ("expedition_id", "999"))
            .Reply("Public_user_expedition__user_id=1001__expedition_id=1000.json", "/v1/Public_user/expedition", """{"stats":null,"kills":[],"expedition":{"id":1000}}""", ("user_id", "1001"), ("expedition_id", "1000"));
        Restorer.Import(state, Zip(zip), null, tmp);
        Eq("1000", JsonNode.Parse(state.ExpeditionReply(1001, "{}"u8.ToArray()))!["expedition"]!["id"]);
    }
}

/// <summary>The restored account's profile reads over HTTP: Me/me, Statistics/total and Achievement/stats, with the tokens of two accounts.</summary>
public class RestoredRequestTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    static readonly (string, string)[] FormHeader = [("Content-Type", "application/x-www-form-urlencoded")];
    string token7 = "", token1001 = "";
    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        Restorer.Import(state, TestZip.Own().Write(tmp), null, tmp);
        (token7, token1001) = (state.Store.CreateToken(ME), state.Store.CreateToken(1001));
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    Task<Reply> Post(string path, string token, string extra = "") =>
        server.SendAsync("POST", "api.test", path, FormHeader, Encoding.ASCII.GetBytes($"oauth_access_token={token}{extra}"));

    [Fact]
    public async Task TestMeMeIsTheRestoredProfileWithTheWalletOfTheState()
    {
        var reply = await Post(Replay.ME, token1001);
        Assert.Equal((200, "state"), (reply.Status, reply.Source));
        var me = JsonNode.Parse(reply.Body)!;
        // hunterscore: the computed value, the zip's statistics hold no ethical kills
        Eq("""[1001, "sample", 0, 1, 7, 12.5, 20000.25, 0, "freeplay"]""", T(me["id"], me["handle"], me["hunterscore"], me["rank"], me["user_group"], me["ems"], me["gms"],
            me["unread_messages"], me["membershipType"]));
        Eq("""{"best": 9}""", me["records"]);
        Eq("[]", me["worlditems"]);
        Assert.DoesNotContain("example.invalid", Encoding.UTF8.GetString(reply.Body));
        Assert.DoesNotContain("Person", Encoding.UTF8.GetString(reply.Body));
        // the account that restored nothing gets a new account's profile, not the recorded player's; 1001's computed 0 does not rank
        // above it (equal hunterscores: the lower id first)
        var other = JsonNode.Parse((await Post(Replay.ME, token7)).Body)!;
        Eq("""{}""", other["records"]);
        Eq("1", other["rank"]);
    }

    [Fact]
    public async Task TestTheRecordedAccountsHunterscoreDoesNotCountInTheRank()
    {
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET account = json_set(account, '$.hunterscore', 5000) WHERE id = ?", state.LocalAccount);
        Eq("1", JsonNode.Parse((await Post(Replay.ME, token1001)).Body)!["rank"]);
    }

    [Fact]
    public async Task TestStatisticsAndAchievementsOfTheOwnUserIdAreRestoredAndOthersAreEmpty()
    {
        var stats = JsonNode.Parse((await Post(Replay.STATISTICS_TOTAL, token1001, "&user_id=1001")).Body)!;
        Eq("""{"duration": 3600, "distance": 12.5, "data": {"collectables": {}, "weapon": {}, "animal": {"5": {"kills": 2}}, "daily_missions": {}}}""", stats);
        var achievements = await Post(Replay.ACHIEVEMENT_STATS, token1001, "&user_id=1001");
        Assert.Equal("state", achievements.Source);
        Assert.Equal(2, JsonNode.Parse(achievements.Body)!.AsArray().Count);
        // another player's user id gets the empty reply, never the restored one; an account without a restore has a new account's
        // statistics (its server hunts only) and achievements (none earned yet)
        Assert.Equal("empty", (await Post(Replay.STATISTICS_TOTAL, token1001, "&user_id=555")).Source);
        var fresh = await Post(Replay.STATISTICS_TOTAL, token7, "&user_id=7");
        Assert.Equal("state", fresh.Source);
        Eq("""{"duration": 0, "distance": 0, "data": {"collectables": {}, "weapon": {}, "animal": {}, "daily_missions": {}}}""", JsonNode.Parse(fresh.Body));
        var none = await Post(Replay.ACHIEVEMENT_STATS, token7, "&user_id=7");
        Assert.Equal(("state", "[]"), (none.Source, Encoding.UTF8.GetString(none.Body)));
    }
}
