using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Restore;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Restore, id adoption, account deletion and the evidence archive keep the pictures in `State.Photos` (#1850), here a <see cref="MemoryPhotoStore"/>: nothing of them is a file under `photos/`.</summary>
public class PhotoStoreRestoreTests : StateTestBase
{
    static readonly string[] KillFiles = ["images_avatars.example_a_1.png", "kills_photos.example_k_777.jpg", "kills_score_777.html"];
    readonly MemoryPhotoStore photos = new();

    public PhotoStoreRestoreTests() =>
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Photos = photos };

    string Zip(TestZip zip, string name = "backup.zip") => zip.Write(tmp, name);

    string[] Names(long account) => [.. photos.List(account).Select(p => p.Name)];

    /// <summary>The file names of the account's gallery rows, oldest first.</summary>
    string[] Gallery(long account)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT file FROM photos WHERE account_id = $a AND file IS NOT NULL ORDER BY id").Select(r => (string)r[0])];
    }

    static string[] Sorted(IEnumerable<string> names) => [.. names.Order(StringComparer.Ordinal)];

    /// <summary>An account with a Steam id and the given pictures (name, bytes) in the store, and an event row.</summary>
    long Account(string steam, params (string Name, byte[] Bytes)[] files)
    {
        var id = state.Store.NextServerId();
        state.CreateAccount(id, "player" + id, steam);
        using (var con = state.Store.Open(id))
            con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 7, '{\"n\": 1}', 100)");
        foreach (var (name, bytes) in files) photos.Write(id, name, bytes);
        return id;
    }

    long Events(long account)
    {
        using var con = state.Store.Open(account);
        return (long)con.Scalar("SELECT COUNT(*) FROM events WHERE account_id = $a")!;
    }

    string EvidenceDir => Path.Combine(tmp, "evidence");

    [Fact]
    public void ARestoreStoresItsPicturesInTheStoreAndNoFileOnDisk()
    {
        Restorer.Import(state, Zip(TestZip.Own().Pictures()), null, tmp);
        var gallery = Gallery(1001);
        Assert.Equal(2, gallery.Length);
        Assert.Equal(Sorted([.. gallery, .. KillFiles]), Names(1001));
        Assert.Equal(TestZip.Jpeg("kill"), photos.Read(1001, "kills_photos.example_k_777.jpg"));
        Assert.Equal(Sorted(new[] { "a", "b" }.Select(s => Convert.ToHexString(TestZip.Jpeg(s)))), Sorted(gallery.Select(f => Convert.ToHexString(photos.Read(1001, f)!))));
        Assert.False(Directory.Exists(Path.Combine(tmp, "photos")));
        Assert.Equal("<div>saved sheet</div>", Encoding.UTF8.GetString(state.SavedScorePage(1001, 777)!));  // the saved score page, read from the store
        Assert.Null(state.SavedScorePage(1001, 778));
        var kills = JsonNode.Parse(state.ExpeditionReply(1001, "null"u8.ToArray(), "expedition_id=9100"u8.ToArray()))!["kills"]!.AsArray();
        Assert.EndsWith("/photos/1001/kills_photos.example_k_777.jpg", (string)kills[0]!["kill"]!["photo"]!);  // linked to the stored picture, not to a file
        Assert.Equal("https://photos.example/k/778.jpg", (string)kills[1]!["kill"]!["photo"]!);
    }

    [Fact]
    public void ARestoreAgainWithReplaceRemovesTheEarlierPicturesAndAvatarAndKeepsThePhotosTakenHere()
    {
        Restorer.Import(state, Zip(TestZip.Own().Pictures().Media("images/avatars.example_a.png", [7, 7])), null, tmp);  // the picture the profile's address names: stored as avatar.jpg
        Assert.Equal([7, 7], photos.Read(1001, State.ImportedAvatar));
        using (var con = state.Store.Open(1001))
            con.Exec("INSERT INTO photos (id, account_id, photo_type, file) VALUES (900, $a, 2, '900-2.jpg')");  // a photo taken here
        photos.Write(1001, "900-2.jpg", TestZip.Jpeg("mine"));
        var other = TestZip.Own("\"ems\":1.0,\"gms\":2.0")
            .Gallery("""[{"id":60,"type":2,"url":"https://photos.example/p/d.jpg","thumbnail":"","label":"","animal":""}]""").Media("photos/photos.example_p_d.jpg", TestZip.Jpeg("d"));
        Restorer.Import(state, Zip(other, "again.zip"), null, tmp);
        var restored = Assert.Single(Gallery(1001).Where(f => f != "900-2.jpg"));
        Assert.Equal(Sorted([restored, "900-2.jpg"]), Names(1001));  // no kill page, no image, no avatar and no picture of the first zip is left
        Assert.Null(photos.Read(1001, State.ImportedAvatar));
        Assert.Equal(TestZip.Jpeg("d"), photos.Read(1001, restored));
        Assert.Equal(TestZip.Jpeg("mine"), photos.Read(1001, "900-2.jpg"));
        Assert.Null(state.SavedScorePage(1001, 777));
    }

    /// <summary>A drawn copy (#1962) of `photo` in the account's card folder, as a draw leaves it.</summary>
    string Copy(long account, long photo)
    {
        var name = $"card-{photo}-en-0123456789abcdef-0123456789abcdef.jpg";
        photos.Write(-account, name, [1]);
        return name;
    }

    [Fact]
    public void ARestoreWithReplaceDropsTheAccountsDrawnCopiesAndTheirToken()
    {
        Restorer.Import(state, Zip(TestZip.Own().Pictures()), null, tmp);
        long restored;
        using (var con = state.Store.Open(1001))
            restored = (long)con.Scalar("SELECT MIN(id) FROM photos WHERE account_id = $a AND saved IS NOT NULL")!;
        Copy(1001, restored);
        var token = state.Store.CardToken(1001);
        var other = TestZip.Own("\"ems\":1.0,\"gms\":2.0")
            .Gallery("""[{"id":60,"type":2,"url":"https://photos.example/p/d.jpg","thumbnail":"","label":"","animal":""}]""").Media("photos/photos.example_p_d.jpg", TestZip.Jpeg("d"));
        Restorer.Import(state, Zip(other, "again.zip"), null, tmp);  // PreparePictures with replace, then Unpack
        Assert.Empty(photos.List(-1001));
        Assert.NotEqual(token, state.Store.CardToken(1001));
    }

    [Fact]
    public void ARestoreWithReplaceStillSucceedsWhenOnlyTheCardFolderCannotBeSweptAndTheOldCardsAreNoLongerAsked()
    {
        Restorer.Import(state, Zip(TestZip.Own().Pictures()), null, tmp);
        long restored;
        using (var con = state.Store.Open(1001))
            restored = (long)con.Scalar("SELECT MIN(id) FROM photos WHERE account_id = $a AND saved IS NOT NULL")!;
        Copy(1001, restored);
        var token = state.Store.CardToken(1001);
        photos.Fail(nameof(MemoryPhotoStore.DeleteAccount), new IOException("bucket down"));  // the originals are deleted one by one: only the folder sweep calls this
        var other = TestZip.Own("\"ems\":1.0,\"gms\":2.0")
            .Gallery("""[{"id":60,"type":2,"url":"https://photos.example/p/d.jpg","thumbnail":"","label":"","animal":""}]""").Media("photos/photos.example_p_d.jpg", TestZip.Jpeg("d"));
        var result = Restorer.Import(state, Zip(other, "again.zip"), null, tmp);
        Assert.Contains("card copies of account 1001 could not be removed", result.Report);
        Assert.NotEqual(token, state.Store.CardToken(1001));  // changed in the restore's transaction
        Assert.Single(Names(1001), n => n.EndsWith(".jpg"));  // the new picture is in
        photos.Heal(nameof(MemoryPhotoStore.DeleteAccount));
    }

    [Fact]
    public void ARevokeStillGoesThroughWhenOnlyTheCardFolderCannotBeSwept()
    {
        Restorer.Import(state, Zip(TestZip.Own().Pictures()), null, tmp);
        Copy(1001, 1);
        var token = state.Store.CardToken(1001);
        State.Unpacking plan;
        using (var con = state.Store.Open(1001))
        {
            con.Begin();
            plan = state.DropRestoredPictures(con);
            con.Commit();
        }
        photos.Fail(nameof(MemoryPhotoStore.DeleteAccount), new IOException("bucket down"));
        var warning = state.Unpack(1001, null, null, plan);  // what Claims.Revoke calls after its commit
        Assert.Contains("1001", warning);
        Assert.NotEqual(token, state.Store.CardToken(1001));
        Assert.Empty(Names(1001));  // the restored pictures are gone
    }

    [Fact]
    public void AnAdoptionDropsTheCopiesOfBothIdsAndAFailureOfTheSweepIsANoteNotAnException()
    {
        Restorer.Import(state, Zip(TestZip.Own().Pictures()), null, tmp);
        Copy(1001, 1);
        photos.Write(-1002, "card-9-en-0123456789abcdef-0123456789abcdef.jpg", [1]);
        Assert.Null(state.MovePhotos(1001, 1002));
        Assert.Empty(photos.List(-1001));
        Assert.Empty(photos.List(-1002));
        Copy(1001, 1);
        photos.Fail(nameof(MemoryPhotoStore.DeleteAccount), new IOException("bucket down"), skip: photos.Calls(nameof(MemoryPhotoStore.DeleteAccount)), times: 1);
        var note = state.MovePhotos(1001, 1002);
        Assert.Contains("admin card-copies --account 1001", note);  // the move itself went through
        Assert.Single(photos.List(-1001));
    }

    string[] GalleryRows(long account)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT id, photo_type, saved, file FROM photos WHERE account_id = $a ORDER BY id").Select(r => string.Join('|', r))];
    }

    [Fact]
    public void ImportPicturesAfterAStoreFailureFillsTheEmptyEntries()
    {
        var zip = Zip(TestZip.Own().Pictures());
        photos.Fail(nameof(MemoryPhotoStore.Write), new IOException("bucket down"), skip: 1);  // the first gallery picture is stored, no other
        Assert.ThrowsAny<IOException>(() => Restorer.Import(state, zip, null, tmp));
        photos.Heal(nameof(MemoryPhotoStore.Write));
        var rows = GalleryRows(1001);
        Assert.Equal(2, rows.Length);

        var report = Restorer.ImportPictures(state, zip, 1001, tmp).Report;

        Assert.Contains("empty gallery entries filled: 1", report);
        Assert.Equal(rows, GalleryRows(1001));
        Assert.Equal(Sorted(new[] { "a", "b" }.Select(s => Convert.ToHexString(TestZip.Jpeg(s)))), Sorted(Gallery(1001).Select(f => Convert.ToHexString(photos.Read(1001, f)!))));
        var stored = Names(1001);
        Restorer.ImportPictures(state, zip, 1001, tmp);
        Assert.Equal(rows, GalleryRows(1001));
        Assert.Equal(stored, Names(1001));
    }

    /// <summary>What an earlier `import pictures` left after a store failure: the first entry (picture a) and `copies` more of its details, those with no file.</summary>
    void EmptyCopies(long account, int copies)
    {
        using var con = state.Store.Open(account);
        for (var id = 900; id < 900 + copies; id++)
            con.Exec($"INSERT INTO photos (id, account_id, photo_type, saved, ts, file) SELECT {id}, $a, photo_type, saved, ts, '{id}-empty.jpg' FROM photos WHERE account_id = $a ORDER BY id LIMIT 1");
    }

    [Theory]
    [InlineData(false)]  // the picture is stored in the first entry
    [InlineData(true)]   // and stored nowhere
    public void ImportPicturesLeavesNoEmptyEntryAfterOneRunAndARepeatChangesNothing(bool storedNowhere)
    {
        var zip = Zip(TestZip.Own().Pictures());
        Restorer.Import(state, zip, null, tmp);
        var rows = GalleryRows(1001);
        if (storedNowhere) photos.Delete(1001, Gallery(1001)[0]);
        EmptyCopies(1001, storedNowhere ? 1 : 2);
        using (var con = state.Store.Open(1001))
            con.Exec("""INSERT INTO photos (id, account_id, photo_type, saved, ts, file) VALUES (950, $a, 2, '{"label": "other"}', 1, '950-empty.jpg')""");  // details the zip has no entry for

        var report = Restorer.ImportPictures(state, zip, 1001, tmp).Report;

        Assert.Contains($"empty gallery entries removed: {(storedNowhere ? 1 : 2)}", report);
        var after = GalleryRows(1001);
        Assert.Equal(rows, after[..^1]);
        Assert.StartsWith("950|", after[^1]);
        Assert.NotNull(photos.Read(1001, Gallery(1001)[0]));
        var (stored, token) = (Names(1001), state.Store.CardToken(1001));
        for (var run = 2; run <= 3; run++)
        {
            Restorer.ImportPictures(state, zip, 1001, tmp);
            Assert.Equal(after, GalleryRows(1001));
            Assert.Equal(stored, Names(1001));
            Assert.Equal(token, state.Store.CardToken(1001));
        }
    }

    [Fact]
    public void ImportPicturesKeepsEmptyEntriesOfDetailsItLacksAPictureOf()
    {
        // two camera photos with the same details, the second's picture in no zip
        var zip = Zip(TestZip.Own().Gallery("""[{"type":3,"url":"https://photos.example/p/x.jpg"},{"type":3,"url":"https://photos.example/p/a.jpg"}]""")
            .Media("photos/photos.example_p_a.jpg", TestZip.Jpeg("a")));
        Restorer.Import(state, zip, null, tmp);
        EmptyCopies(1001, 1);
        var rows = GalleryRows(1001);

        Restorer.ImportPictures(state, zip, 1001, tmp);

        Assert.Equal(rows, GalleryRows(1001));
    }

    [Fact]
    public void ImportPicturesOfAnotherSaveOnlyAddsAndNamesIt()
    {
        Restorer.Import(state, Zip(TestZip.Own().Pictures()), null, tmp);
        photos.Delete(1001, Gallery(1001)[0]);
        var rows = GalleryRows(1001);

        var report = Restorer.ImportPictures(state, Zip(TestZip.Own(uid: "1002", handle: "other").Pictures(), "other.zip"), 1001, tmp).Report;

        Assert.Contains("user id 1002, name other; no gallery entry was filled or removed", report);
        var after = GalleryRows(1001);
        Assert.Equal(rows, after[..rows.Length]);
        Assert.Equal(rows.Length + 1, after.Length);  // the picture the store lost is added anew
        Assert.Null(photos.Read(1001, Gallery(1001)[0]));
    }

    [Fact]
    public void ImportPicturesOnlyAddsAndAnotherRunAddsNothingMore()
    {
        Restorer.Import(state, Zip(TestZip.Own()), null, tmp);
        var zip = Zip(TestZip.Own().Pictures(), "pictures.zip");
        Assert.Contains("gallery 2", Restorer.ImportPictures(state, zip, 1001, tmp).Report);
        var stored = Names(1001);
        Assert.Equal(5, stored.Length);
        photos.Write(1001, "900-2.jpg", [1]);  // in no zip: stays
        var deletes = photos.Calls("Delete");
        var again = Restorer.ImportPictures(state, zip, 1001, tmp).Report;
        Assert.Contains("gallery 0", again);
        Assert.Contains("2 gallery pictures already in the gallery", again);  // found by reading the stored pictures
        Assert.Equal(deletes, photos.Calls("Delete"));
        Assert.Equal(Sorted([.. stored, "900-2.jpg"]), Names(1001));
        Assert.Equal(2, Gallery(1001).Length);
    }

    [Fact]
    public void ARestoreThatAdoptsAnotherUserIdLeavesNoObjectUnderTheOldIdAndEveryNameUnderTheNewOne()
    {
        var old = state.Store.NextServerId();
        state.CreateAccount(old, "mover");
        photos.Write(old, "9-2.jpg", [1]);
        photos.Write(old, "9-2-thumb.jpg", [2]);
        var path = Zip(TestZip.Own().Pictures());
        Restorer.Apply(state, path, Restorer.Sha256(path), Importer.Read(path, state.Catalogue), old, 1001, "mover", exists: true, backupDatabase: false, tmp, null);
        Assert.Empty(photos.List(old));
        Assert.DoesNotContain(old, photos.Accounts());
        Assert.Equal(Sorted(["9-2.jpg", "9-2-thumb.jpg", .. Gallery(1001), .. KillFiles]), Names(1001));
        Assert.Equal([1], photos.Read(1001, "9-2.jpg"));
    }

    [Fact]
    public void MovingPicturesReplacesASameNameAndRemovesNothingItDidNotCopy()
    {
        photos.Write(5, "1-2.jpg", [1]);
        photos.Write(5, "3-2.jpg", [3]);
        photos.Write(6, "1-2.jpg", [9]);
        photos.Write(6, "2-2.jpg", [2]);
        state.MovePhotos(5, 6);
        Assert.Empty(photos.List(5));
        Assert.Equal([1], photos.Read(6, "1-2.jpg"));
        Assert.Equal(["1-2.jpg", "2-2.jpg", "3-2.jpg"], Names(6));
    }

    [Theory]
    [InlineData("Read")]
    [InlineData("Write")]
    [InlineData("Delete")]
    public void AMoveThatFailsReportsItAndLeavesEveryPictureUnderTheOldId(string failing)
    {
        photos.Write(5, "a.jpg", [1]);
        photos.Write(5, "b.jpg", [2]);
        photos.Fail(failing, new IOException("bucket down"));
        Assert.Throws<IOException>(() => state.MovePhotos(5, 6));
        Assert.Equal(["a.jpg", "b.jpg"], Names(5));  // what was copied is still under both ids; nothing is gone that is not under the new one
        Assert.All(Names(6), n => Assert.Equal(photos.Read(5, n), photos.Read(6, n)));
        Assert.Equal(failing == "Delete" ? ["a.jpg"] : [], Names(6));
    }

    [Fact]
    public void DeletingAnAccountLeavesNoObjectUnderItsPrefixAndTouchesNoOtherAccount()
    {
        var gone = Account("76561190000000301", ("a.jpg", [1]), ("b-thumb.jpg", [2]));
        var kept = Account("76561190000000302", ("a.jpg", [3]));
        new Uploads(state, tmp).Delete(gone);
        Assert.Empty(photos.List(gone));
        Assert.Equal(["a.jpg"], Names(kept));
        Assert.False(state.Store.AccountExists(gone));
    }

    [Fact]
    public void ADeleteThatCannotRemoveTheObjectsFailsAndTheAccountStaysWithItsRows()
    {
        var id = Account("76561190000000303", ("a.jpg", [1]));
        Directory.CreateDirectory(Path.Combine(tmp, "reports", id.ToString()));
        photos.Fail("DeleteAccount", new IOException("bucket down"));
        Assert.Throws<DeleteRefusedException>(() => new Uploads(state, tmp) { Log = _ => { } }.Delete(id));
        Assert.True(state.Store.AccountExists(id));
        Assert.Equal(1, Events(id));
        Assert.Equal(["a.jpg"], Names(id));
        Assert.True(Directory.Exists(Path.Combine(tmp, "reports", id.ToString())));  // nothing else of the account went either
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheEvidenceArchiveOfAHeldOrBannedAccountHoldsEveryPictureAndItsRows(bool held)
    {
        const string Steam = "76561190000000304";
        var id = Account(Steam, ("a.jpg", "picture"u8.ToArray()), ("b-thumb.jpg", [9, 8, 7]));
        Assert.Equal("review", state.AddLocalShot(id, "2026-01-02 1200 - Whitehart Island - Red Deer (123.4).jpg", LocalShotTests.Jpeg()).Kind);
        var shot = state.ShotPath(state.ListShots(null).Single().Id)!;  // on the local disk whatever the photo store
        var shotBytes = File.ReadAllBytes(shot);
        if (held) state.Store.HoldAccount(Steam, "watched");
        else Assert.Equal(200, AdminApi.Ban(state, Steam, "cheating").Status);
        new Uploads(state, tmp) { Alert = _ => { } }.Delete(id);
        using var zip = ZipFile.OpenRead(Assert.Single(Directory.GetFiles(EvidenceDir, "*.zip")));
        Assert.Equal(["photos/a.jpg", "photos/b-thumb.jpg"], Sorted(zip.Entries.Select(e => e.FullName).Where(n => n.StartsWith("photos/", StringComparison.Ordinal))));
        byte[] Entry(string name)
        {
            using var s = zip.GetEntry(name)!.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        Assert.Equal("picture"u8.ToArray(), Entry("photos/a.jpg"));
        Assert.Equal(shotBytes, Entry("shots/" + Path.GetFileName(shot)));
        Assert.False(File.Exists(shot));
        Assert.Equal([9, 8, 7], Entry("photos/b-thumb.jpg"));
        Assert.Single(JsonNode.Parse(Entry("db.json"))!["tables"]!["events"]!["rows"]!.AsArray());
        Assert.Empty(photos.List(id));
        Assert.False(state.Store.AccountExists(id));
    }

    [Fact]
    public void AStoreThatFailsToReadAPictureRefusesTheDeleteAndLeavesTheAccountWhole()
    {
        const string Steam = "76561190000000305";
        var id = Account(Steam, ("a.jpg", [1]), ("b.jpg", [2]));
        state.Store.HoldAccount(Steam, "watched");
        photos.Fail("Read", new IOException("bucket down"));
        var error = Assert.Throws<EvidenceException>(() => new Uploads(state, tmp) { Log = _ => { } }.Delete(id));
        Assert.Contains("bucket down", error.Message);
        Assert.True(state.Store.AccountExists(id));
        Assert.Equal(1, Events(id));
        Assert.Equal(["a.jpg", "b.jpg"], Names(id));
        Assert.Equal(0, photos.Calls("DeleteAccount"));
        Assert.Empty(Directory.GetFiles(EvidenceDir));  // no archive and no `.part` left
    }

    [Fact]
    public void APictureStoreThatCannotDeleteAfterTheArchiveAlertsOnce()
    {
        const string Steam = "76561190000000306";
        var hooked = new Hooked(photos) { BeforeDeleteAccount = (_, _) => throw new IOException("the store is down") };
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Photos = hooked };
        var id = Account(Steam, ("a.jpg", "picture"u8.ToArray()));
        state.Store.HoldAccount(Steam, null);
        var now = 1_000_000.0;
        state.Clock = () => now;
        var alerts = new List<string>();
        for (var i = 0; i < 2; i++, now++)
            Assert.Throws<DeleteRefusedException>(() => new Uploads(state, tmp) { Alert = alerts.Add, Log = _ => { } }.Delete(id));
        Assert.True(state.Store.AccountExists(id));
        Assert.Equal([$"\u26A0\uFE0F **Evidence kept but the account not deleted**\naccount: {id}"], alerts);
    }

    /// <summary>The memory store with hooks: code that runs before or after a call of `DeleteAccount` (the call's number from 1), and a `Read` that can answer for itself.</summary>
    internal sealed class Hooked(MemoryPhotoStore inner) : IPhotoStore
    {
        int deletes;
        public Action<int, long>? BeforeDeleteAccount { get; set; }
        public Action<int, long>? AfterDeleteAccount { get; set; }
        public Func<long, string, byte[]?>? ReadAs { get; set; }
        public Action<long>? BeforeList { get; set; }
        public PhotoInfo? Stat(long account, string name) => inner.Stat(account, name);
        public byte[]? Read(long account, string name) => ReadAs is null ? inner.Read(account, name) : ReadAs(account, name);
        public Action<string>? BeforeWrite { get; set; }
        public bool Write(long account, string name, byte[] bytes, bool overwrite = true)
        {
            BeforeWrite?.Invoke(name);
            return inner.Write(account, name, bytes, overwrite);
        }
        public bool Delete(long account, string name) => inner.Delete(account, name);
        public IReadOnlyList<PhotoInfo> List(long account, string prefix = "")
        {
            BeforeList?.Invoke(account);
            return inner.List(account, prefix);
        }

        public IEnumerable<long> Accounts() => inner.Accounts();

        public int DeleteAccount(long account)
        {
            if (account < 0) return inner.DeleteAccount(account);  // the folder of the drawn card copies (#1962), swept with the account's: not one of the pictures' passes these tests count
            var n = ++deletes;
            BeforeDeleteAccount?.Invoke(n, account);
            var removed = inner.DeleteAccount(account);
            AfterDeleteAccount?.Invoke(n, account);
            return removed;
        }
    }

    Hooked Hook()
    {
        var hooked = new Hooked(photos);
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Photos = hooked };
        return hooked;
    }

    /// <summary>A zip with one stored entry `pic.jpg` of `bytes` whose headers declare `declared` bytes.</summary>
    string LyingZip(byte[] bytes, uint declared)
    {
        var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        using (var e = z.CreateEntry("pic.jpg", CompressionLevel.Fastest).Open())
            e.Write(bytes);
        var zip = ms.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(zip.AsSpan(22), declared);  // the local header
        var central = zip.AsSpan().LastIndexOf(new byte[] { 80, 75, 1, 2 });
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(zip.AsSpan(central + 24), declared);
        var path = Path.Combine(tmp, "lying.zip");
        File.WriteAllBytes(path, zip);
        return path;
    }

    static State.Unpacking Unpacking(string name) => new([(name, "pic.jpg", false)], [], "", false);

    [Fact]
    public void AnEntryWhoseHeaderDeclaresMoreThanItHoldsIsStoredWithItsRealBytes()
    {
        var real = new byte[1000];
        new Random(1).NextBytes(real);
        state.CreateAccount(1001, "unpack");
        state.Unpack(1001, LyingZip(real, 1_800_000_000), null, Unpacking("kills_lie.jpg"));  // a buffer of the declared size would be 1.8 GB
        Assert.Equal(real, photos.Read(1001, "kills_lie.jpg"));
    }

    [Fact]
    public void AnEntryOverTheCapIsRefused()
    {
        state.CreateAccount(1001, "unpack");
        var path = LyingZip(new byte[new Limits().EntryBytes + 1], (uint)new Limits().EntryBytes + 1);
        Assert.Throws<InvalidDataException>(() => state.Unpack(1001, path, null, Unpacking("kills_big.jpg")));
        Assert.Empty(photos.List(1001));
    }

    [Fact]
    public void ADeleteThatStopsHalfWayKeepsTheAccountAndItsRowsAndATryAgainFinishes()
    {
        var hooked = Hook();
        var logs = new List<string>();
        var id = Account("76561190000000306", ("a.jpg", [1]), ("b.jpg", [2]));
        var fail = true;
        hooked.BeforeDeleteAccount = (_, account) =>
        {
            if (!fail) return;
            photos.Delete(account, "a.jpg");  // half of them go, then the store fails
            throw new IOException("bucket down");
        };
        var error = Assert.Throws<DeleteRefusedException>(() => new Uploads(state, tmp) { Log = logs.Add }.Delete(id));
        Assert.Contains("bucket down", error.Message);
        Assert.Contains(logs, l => l.Contains($"account {id}"));
        Assert.True(state.Store.AccountExists(id));
        Assert.Equal(1, Events(id));
        Assert.Equal(["b.jpg"], Names(id));
        fail = false;
        new Uploads(state, tmp).Delete(id);
        Assert.False(state.Store.AccountExists(id));
        Assert.Empty(photos.List(id));
    }

    [Fact]
    public void APictureWrittenBetweenThePictureDeleteAndTheRowDeleteIsRemovedToo()
    {
        var hooked = Hook();
        var id = Account("76561190000000307", ("a.jpg", [1]));
        hooked.AfterDeleteAccount = (n, account) =>
        {
            if (n == 1) photos.Write(account, "late.jpg", [2]);  // an approval lands after the first delete, its row still there
        };
        new Uploads(state, tmp).Delete(id);
        Assert.Empty(photos.List(id));
        Assert.False(state.Store.AccountExists(id));
    }

    [Fact]
    public void AFailureOfTheLastPictureDeleteIsLoggedAndAlertedNotThrownAndTheAlertForTheEvidenceStays()
    {
        const string Steam = "76561190000000308";
        var hooked = Hook();
        var id = Account(Steam, ("a.jpg", [1]));
        state.Store.HoldAccount(Steam, "watched");
        var (alerts, logs) = (new List<string>(), new List<string>());
        hooked.BeforeDeleteAccount = (n, _) =>
        {
            if (n == 2) throw new IOException("bucket down");
        };
        new Uploads(state, tmp) { Alert = alerts.Add, Log = logs.Add }.Delete(id);  // the player is answered "deleted"
        Assert.False(state.Store.AccountExists(id));
        Assert.Contains(alerts, a => a.Contains($"Account {id}") && a.Contains($"photos/{id}/"));
        Assert.Contains(alerts, a => a.Contains("Evidence kept"));
        Assert.Contains(logs, l => l.Contains($"account {id} deleted but its pictures remain"));
    }

    [Fact]
    public void APictureThatIsListedButGoneRefusesTheDeleteAndWritesNoArchive()
    {
        const string Steam = "76561190000000309";
        var hooked = Hook();
        var id = Account(Steam, ("a.jpg", [1]), ("b.jpg", [2]));
        state.Store.HoldAccount(Steam, "watched");
        hooked.ReadAs = (account, name) => name == "b.jpg" ? null : photos.Read(account, name);
        var error = Assert.Throws<EvidenceException>(() => new Uploads(state, tmp) { Log = _ => { } }.Delete(id));
        Assert.Contains("b.jpg", error.Message);
        Assert.True(state.Store.AccountExists(id));
        Assert.Equal(["a.jpg", "b.jpg"], Names(id));
        Assert.Empty(Directory.GetFiles(EvidenceDir));
    }

    [Fact]
    public void ANameTheStoreRefusesIsNotStoredAndNotCountedInTheReport()
    {
        var zip = TestZip.Own().Pictures().Media("kills/bad.tmp", [1]).Media("images/bad.tmp", [2]);
        var report = Restorer.Import(state, Zip(zip), null, tmp).Report;
        Assert.Contains("kill photos and score pages 2, avatar and background pictures 1", report);  // Pictures() has a kill photo, a score page and an image
        Assert.DoesNotContain(Names(1001), n => n.EndsWith(".tmp", StringComparison.Ordinal));
    }

    [Fact]
    public void TheAutomaticShotScreenshotsOfTheAccountAreNotReadToFindWhatItAlreadyHas()
    {
        var path = Zip(TestZip.Own().Pictures());
        Restorer.Import(state, path, null, tmp);
        using (var con = state.Store.Open(1001))
            con.Exec($"INSERT INTO photos (id, account_id, photo_type, file) VALUES (900, $a, {State.SHOT_EVIDENCE}, '900-14.jpg')");
        photos.Write(1001, "900-14.jpg", [1]);
        var reads = photos.Calls("Read");
        state.HashPictures(Importer.Read(path, state.Catalogue), 1001, path, null, replace: true);
        Assert.Equal(reads, photos.Calls("Read"));
    }

    [Fact]
    public void AFailedFirstPictureDeleteLeavesTheReviewShotsOfTheAccountWhole()
    {
        var id = Account("76561190000000310", ("a.jpg", [1]));
        Directory.CreateDirectory(Path.Combine(tmp, "shots"));
        var kept = Path.Combine(tmp, "shots", "ab.jpg");
        File.WriteAllBytes(kept, [1, 2, 3]);
        using (var con = state.Store.Open(id))
            con.Exec("INSERT INTO local_shots (account_id, ts, sha256, name, state, size) VALUES ($a, 1, 'ab', 'x', 'review', 3)");
        photos.Fail("DeleteAccount", new IOException("bucket down"));
        Assert.Throws<DeleteRefusedException>(() => new Uploads(state, tmp) { Log = _ => { } }.Delete(id));
        Assert.True(File.Exists(kept));  // the kept file and the row naming it both stay: the retry finds them
        using var check = state.Store.Open(id);
        Assert.Equal(1L, check.Scalar("SELECT COUNT(*) FROM local_shots WHERE account_id = $a"));
    }

    [Fact]
    public void AFailureOfTheLastSweepAfterALateWriteIsReturnedAndAlerted()
    {
        var hooked = Hook();
        var id = Account("76561190000000311", ("a.jpg", [1]));
        hooked.AfterDeleteAccount = (n, account) =>
        {
            if (n == 1) photos.Write(account, "late.jpg", [2]);
        };
        hooked.BeforeDeleteAccount = (n, _) =>
        {
            if (n == 2) throw new IOException("bucket down");
        };
        var alerts = new List<string>();
        Assert.False(new Uploads(state, tmp) { Alert = alerts.Add, Log = _ => { } }.Delete(id));  // `admin revoke --delete` says so
        Assert.Equal(["late.jpg"], Names(id));
        Assert.Contains(alerts, a => a.Contains($"photos/{id}/"));
        Assert.False(state.Store.AccountExists(id));
    }

    [Fact]
    public void ALocalFolderThatCannotBeDeletedDoesNotSkipTheLastSweep()
    {
        var hooked = Hook();
        var id = Account("76561190000000312", ("a.jpg", [1]));
        hooked.AfterDeleteAccount = (n, account) =>
        {
            if (n == 1) photos.Write(account, "late.jpg", [2]);
        };
        var folder = Directory.CreateDirectory(Path.Combine(tmp, "reports", id.ToString())).FullName;
        File.WriteAllText(Path.Combine(folder, "r.zip"), "r");
        using var open = File.Open(Path.Combine(folder, "r.zip"), FileMode.Open, FileAccess.Read, FileShare.None);  // on Windows the folder cannot go while a file in it is open
        if (!OperatingSystem.IsWindows()) return;  // elsewhere it goes
        Assert.ThrowsAny<IOException>(() => new Uploads(state, tmp) { Log = _ => { } }.Delete(id));
        Assert.Empty(photos.List(id));  // the sweep ran before the local folders
    }

    [Fact]
    public void AnOperatorsRevokeWithAStoreThatCannotListAnswersAStructured500AndChangesNothing()
    {
        Restorer.Import(state, Zip(TestZip.Own().Pictures()), null, tmp);
        var claims = new Claims(state, new Archive(Path.Combine(tmp, "archive.db")), tmp);
        var (deletes, writes) = (photos.Calls("Delete"), photos.Calls("Write"));
        photos.Fail("List", new IOException("bucket down"));
        foreach (var apply in new[] { true, false })
        {
            var done = claims.Revoke(1001, delete: false, force: true, apply, "wrong", new Uploads(state, tmp));
            Assert.Equal((500, false), (done.Status, done.Applied));
            Assert.Contains("1001", done.Message);
            Assert.Contains("bucket down", done.Message);
        }
        Assert.Equal(2, Gallery(1001).Length);
        Assert.Equal((deletes, writes), (photos.Calls("Delete"), photos.Calls("Write")));  // nothing was removed or stored
    }

    [Fact]
    public void AnAdoptionWhoseListingFailsLeavesNoZipUnderTheNewIdAndTheAccountUnchanged()
    {
        var old = state.Store.NextServerId();
        state.CreateAccount(old, "mover");
        var path = Zip(TestZip.Own().Pictures());
        photos.Fail("List", new IOException("bucket down"));
        Assert.ThrowsAny<IOException>(() => Restorer.Apply(state, path, Restorer.Sha256(path), Importer.Read(path, state.Catalogue), old, 1001, "mover", exists: true, backupDatabase: false, tmp, null));
        Assert.False(Directory.Exists(Path.Combine(tmp, "restores", "1001")));  // nothing stranded under an id the account does not have
        Assert.True(state.Store.AccountExists(old));
        Assert.False(state.Store.AccountExists(1001));
    }

    [Fact]
    public void AMoveWhoseListingFailsNamesBothIdsAndTheProblemReportsStillMove()
    {
        var hooked = Hook();
        var old = state.Store.NextServerId();
        state.CreateAccount(old, "mover");
        var reports = Path.Combine(tmp, "reports", old.ToString());
        Directory.CreateDirectory(reports);
        File.WriteAllText(Path.Combine(reports, $"p{old}-1.zip"), "r");
        var lists = 0;
        hooked.BeforeList = account =>
        {
            if (account == old && ++lists == 2) throw new IOException("bucket down");  // the first is the restore's own listing; the second is the move's
        };
        var path = Zip(TestZip.Own().Pictures());
        var error = Assert.ThrowsAny<IOException>(() => Restorer.Apply(state, path, Restorer.Sha256(path), Importer.Read(path, state.Catalogue), old, 1001, "mover", exists: true, backupDatabase: false, tmp, null));
        Assert.Contains($"account {old}", error.Message);
        Assert.Contains("1001", error.Message);
        Assert.Contains("bucket down", error.Message);
        Assert.Contains("is restored", error.Message);  // what the operator reads: the next step
        Assert.Contains("import pictures", error.Message);
        Assert.True(File.Exists(Path.Combine(tmp, "reports", "1001", "p1001-1.zip")));
        Assert.False(Directory.Exists(reports));
    }

    [Fact]
    public void ADeleteAndAnUnpackWaitForTheAccountsPictureLockAndNothingIsLeftForTheGoneAccount()
    {
        var id = Account("76561190000000313", ("a.jpg", [1]));
        var zip = LyingZip([1, 2, 3], 3);
        Task del, unpack;
        lock (state.PhotoLock(id))
        {
            del = Task.Run(() => new Uploads(state, tmp).Delete(id));
            unpack = Task.Run(() => state.Unpack(id, zip, null, Unpacking("kills_late.jpg")));
            Assert.False(del.Wait(300));  // the first picture pass waits for the lock
            Assert.Equal(0, photos.Calls("DeleteAccount"));
        }
        Task.WaitAll(del, unpack);  // the unpack went first and the delete removed it, or the delete went first and the unpack found no account
        Assert.Empty(photos.List(id));
        Assert.False(state.Store.AccountExists(id));
    }

    [Fact]
    public void AMoveTakesTheLocksOfBothIdsLowerFirst()
    {
        var (low, high) = (state.Store.NextServerId(), state.Store.NextServerId());
        photos.Write(high, "a.jpg", [1]);
        Task move;
        lock (state.PhotoLock(low))
        {
            move = Task.Run(() => state.MovePhotos(high, low));
            Assert.False(move.Wait(300));
            Assert.Equal(["a.jpg"], Names(high));
        }
        move.Wait();
        Assert.Equal(["a.jpg"], Names(low));
        Task.Run(() => state.MovePhotos(low, high)).Wait();  // the other direction takes the same two locks in the same order
        Assert.Equal(["a.jpg"], Names(high));
    }
}
