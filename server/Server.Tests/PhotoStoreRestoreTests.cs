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
        Restorer.Import(state, Zip(TestZip.Own().Pictures()), null, tmp);
        using (var con = state.Store.Open(1001))
            con.Exec("INSERT INTO photos (id, account_id, photo_type, file) VALUES (900, $a, 2, '900-2.jpg')");  // a photo taken here
        photos.Write(1001, "900-2.jpg", TestZip.Jpeg("mine"));
        var other = TestZip.Own("\"ems\":1.0,\"gms\":2.0")
            .Gallery("""[{"id":60,"type":2,"url":"https://photos.example/p/d.jpg","thumbnail":"","label":"","animal":""}]""").Media("photos/photos.example_p_d.jpg", TestZip.Jpeg("d"));
        Restorer.Import(state, Zip(other, "again.zip"), null, tmp);
        var restored = Assert.Single(Gallery(1001).Where(f => f != "900-2.jpg"));
        Assert.Equal(Sorted([restored, "900-2.jpg"]), Names(1001));  // no kill page, no image and no picture of the first zip is left
        Assert.Equal(TestZip.Jpeg("d"), photos.Read(1001, restored));
        Assert.Equal(TestZip.Jpeg("mine"), photos.Read(1001, "900-2.jpg"));
        Assert.Null(state.SavedScorePage(1001, 777));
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

    /// <summary>The memory store with hooks: code that runs before or after a call of `DeleteAccount` (the call's number from 1), and a `Read` that can answer for itself.</summary>
    sealed class Hooked(MemoryPhotoStore inner) : IPhotoStore
    {
        int deletes;
        public Action<int, long>? BeforeDeleteAccount { get; set; }
        public Action<int, long>? AfterDeleteAccount { get; set; }
        public Func<long, string, byte[]?>? ReadAs { get; set; }
        public PhotoInfo? Stat(long account, string name) => inner.Stat(account, name);
        public byte[]? Read(long account, string name) => ReadAs is null ? inner.Read(account, name) : ReadAs(account, name);
        public bool Write(long account, string name, byte[] bytes, bool overwrite = true) => inner.Write(account, name, bytes, overwrite);
        public bool Delete(long account, string name) => inner.Delete(account, name);
        public IReadOnlyList<PhotoInfo> List(long account, string prefix = "") => inner.List(account, prefix);
        public IEnumerable<long> Accounts() => inner.Accounts();

        public int DeleteAccount(long account)
        {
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
        state.Unpack(1001, LyingZip(real, 1_800_000_000), null, Unpacking("kills_lie.jpg"));  // a buffer of the declared size would be 1.8 GB
        Assert.Equal(real, photos.Read(1001, "kills_lie.jpg"));
    }

    [Fact]
    public void AnEntryOverTheCapIsRefused()
    {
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
}
