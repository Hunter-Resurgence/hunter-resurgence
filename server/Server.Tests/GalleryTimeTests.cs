using System.IO.Compression;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The gallery is ordered by the time of its pictures (`photos.ts`, #1458), an imported picture at its file's date read as UTC, and the start step that fills the time of the pictures that have none. The players and pictures are invented.</summary>
public class GalleryTimeTests : StateTestBase
{
    const long A = 2_000_000_101, B = 2_000_000_102;
    static readonly double Date = new DateTimeOffset(2026, 11, 29, 21, 11, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    public GalleryTimeTests()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);
        state.CreateAccount(A, "alpha", "76561190000000001");
        state.CreateAccount(B, "bravo", "76561190000000002");
    }

    readonly Dictionary<long, long> owner = [];

    static string Imported(string date = "2026-11-29 21:11", string label = "92.8") =>
        $$"""{"imported": true, "animal": "Test Deer", "reserve": "Test Reserve", "date": "{{date}}", "label": "{{label}}"}""";

    /// <summary>A gallery picture (a trophy shot, its file on disk) of the account with this time; `hash`, `taker` and `saved` as the game, the restore and the operator leave them.</summary>
    long Photo(long account, double? ts, string? saved = null, long? hash = null, long? taker = null)
    {
        using var con = state.Store.Open(account);
        var id = con.Insert("INSERT INTO photos (account_id, hash, photo_type, saved, taker, ts) VALUES ($a, ?, 2, ?, ?, ?)", hash, saved, taker, ts);
        con.Exec("UPDATE photos SET file = ? WHERE account_id = $a AND id = ?", $"{id}-2.jpg", id);
        owner[id] = account;
        var dir = Path.Combine(tmp, "photos", account.ToString());
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, $"{id}-2.jpg"), [(byte)id]);
        return id;
    }

    static long[] Ids(JsonArray rows) => [.. rows.Select(r => (long)r!["id"]!)];

    double? Ts(long id)
    {
        using var con = state.Store.Open(owner[id]);
        return con.Scalar("SELECT ts FROM photos WHERE account_id = $a AND id = ?", id) as double?;
    }

    [Fact]
    public void AnImportedPictureSitsAtItsFileDateOnEveryPageOfEveryListAndTheZip()
    {
        var taken = Enumerable.Range(1, 30).Select(i => Photo(A, 100 + i)).ToList();  // ts 101..130, ids 1..30
        var imported = Photo(A, 110.5, Imported());  // the highest id but a date between the taken pictures 10 and 11
        var undated = Photo(A, null);  // no time: last
        long[] order = [.. taken.AsEnumerable().Reverse().Take(20), imported, .. taken.Take(10).Reverse(), undated];

        Assert.Equal(order[..24], Ids(state.PublicGallery(A, 1, "https://web.test", A)["rows"]!.AsArray()));  // the picture is on the first page, three rows into the second half
        Assert.Equal(order[24..], Ids(state.PublicGallery(A, 2, "https://web.test", A)["rows"]!.AsArray()));
        Assert.Equal(order, Ids(JsonNode.Parse(state.GalleryListReply(A, []))!["photos"]!.AsArray()));
        using var zip = new ZipArchive(new MemoryStream(state.GalleryZip(A)));
        Assert.Equal(order.Select(i => $"{i}-2.jpg"), zip.Entries.Select(e => e.FullName));
    }

    [Fact]
    public void ATrophyShotAnotherMemberTookIsOrderedByItsTimeAmongTheOwnPictures()
    {
        var own = Photo(A, 100);
        var theirs = Photo(B, 200, taker: A);  // B's kill, A's game took the picture: in A's gallery, above the older own picture
        var imported = Photo(A, Date, Imported());
        Assert.Equal([imported, theirs, own], Ids(state.PublicGallery(A, 1, "https://web.test", A)["rows"]!.AsArray()));
    }

    /// <summary>#1877: the gallery tab and the zip never list the store, for the own folder or another owner's (a listing of a big folder in the bucket is pages of 1,000 keys, one after another: the tab timed out).</summary>
    [Fact]
    public void TheGalleryTabAndTheZipListNoFolderOfTheStore()
    {
        var memory = new MemoryPhotoStore();
        state = new State(Path.Combine(tmp, "listing.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES) { Photos = memory };
        state.CreateAccount(A, "alpha", "76561190000000001");
        state.CreateAccount(B, "bravo", "76561190000000002");
        var own = Photo(A, 100);
        var theirs = Photo(B, 200, taker: A);  // another owner's folder: listed too before
        memory.Write(A, $"{own}-2.jpg", [1]);
        memory.Write(B, $"{theirs}-2.jpg", [3]);

        Assert.Equal([theirs, own], Ids(state.PublicGallery(A, 1, "https://web.test", A)["rows"]!.AsArray()));
        using (var zip = new ZipArchive(new MemoryStream(state.GalleryZip(A))))
            Assert.Equal([$"{theirs}-2.jpg", $"{own}-2.jpg"], zip.Entries.Select(e => e.FullName));
        Assert.Equal(0, memory.Calls(nameof(IPhotoStore.List)));
    }

    /// <summary>A restored picture's `kill` is its saved kill when the backup saved that kill's score sheet page: the gallery tab finds the pages with one listing of their prefix, not one lookup per picture (64 lookups in the bucket took 8 s).</summary>
    [Fact]
    public void TheGalleryTabFindsTheSavedScorePagesWithOneListingAndNoLookupPerPicture()
    {
        var memory = new MemoryPhotoStore();
        state = new State(Path.Combine(tmp, "pages.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES) { Photos = memory };
        state.CreateAccount(A, "alpha", "76561190000000001");
        for (var i = 1; i <= 10; i++)
            Photo(A, 100 + i, $$"""{"kill_id": "{{700 + i}}", "animal": "Test Deer", "label": "1"}""");  // restored pictures whose kills are not here
        memory.Write(A, "kills_score_703.html", [1]);  // the backup saved one of their pages

        var rows = state.PublicGallery(A, 1, "https://web.test", A)["rows"]!.AsArray();
        Assert.Equal([703L], rows.Select(r => (long?)r!["kill"]).OfType<long>());
        Assert.Equal(0, memory.Calls(nameof(IPhotoStore.Stat)));
        Assert.Equal(1, memory.Calls(nameof(IPhotoStore.List)));
    }

    /// <summary>#1889: the shots the account took of another member's kills are the only rows of his that are built: his restored pictures, which are not shown, cost no listing of his saved score pages.</summary>
    [Fact]
    public void TheGalleryTabListsNoScorePagesOfAnotherMemberWhoseRestoredPicturesAreNotShown()
    {
        var memory = new MemoryPhotoStore();
        state = new State(Path.Combine(tmp, "others.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES) { Photos = memory };
        state.CreateAccount(A, "alpha", "76561190000000001");
        state.CreateAccount(B, "bravo", "76561190000000002");
        var theirs = Photo(B, 200, taker: A);
        Photo(B, 100, """{"kill_id": "701", "animal": "Test Deer", "label": "1"}""");  // restored, its kill not here: would list his pages if built

        Assert.Equal([theirs], Ids(state.PublicGallery(A, 1, "https://web.test", A)["rows"]!.AsArray()));
        Assert.Equal(0, memory.Calls(nameof(IPhotoStore.List)));
    }

    /// <summary>#1889: `Gallery/list` looks for the thumbnails of the page's rows alone, so one page of a big folder costs the same calls as one of a small one, and the thumbnail values stay those of the folder, the other member's too.</summary>
    [Fact]
    public void GalleryListAsksTheStoreForTheThumbnailsOfItsPageOnly()
    {
        var memory = new MemoryPhotoStore();
        state = new State(Path.Combine(tmp, "thumbs.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES) { Photos = memory };
        state.CreateAccount(A, "alpha", "76561190000000001");
        state.CreateAccount(B, "bravo", "76561190000000002");
        var own = Enumerable.Range(1, 40).Select(i => Photo(A, 100 + i)).ToList();
        var theirs = Photo(B, 200, taker: A);
        memory.Write(A, $"{own[^1]}-2-thumb.jpg", [1]);
        memory.Write(B, $"{theirs}-2-thumb.jpg", [1]);

        string[] Thumbnails(string form) => [.. JsonNode.Parse(state.GalleryListReply(A, System.Text.Encoding.UTF8.GetBytes(form))!)!["photos"]!.AsArray().Select(p => Path.GetFileName((string)p!["thumbnail"]!))];

        Assert.Equal([$"{theirs}-2-thumb.jpg", $"{own[^1]}-2-thumb.jpg", $"{own[^2]}-2.jpg"], Thumbnails("limit=3"));
        Assert.Equal((3, 0), (memory.Calls(nameof(IPhotoStore.Stat)), memory.Calls(nameof(IPhotoStore.List))));
        Assert.Empty(Thumbnails("offset=100&limit=24"));  // past the end
        Assert.Equal((3, 0), (memory.Calls(nameof(IPhotoStore.Stat)), memory.Calls(nameof(IPhotoStore.List))));
        Assert.Equal(3, Thumbnails("offset=38").Length);  // no limit, but few rows left: a lookup each, the big folder is not listed
        Assert.Equal((6, 0), (memory.Calls(nameof(IPhotoStore.Stat)), memory.Calls(nameof(IPhotoStore.List))));
        var all = Thumbnails("");  // more rows than a page: each folder of its rows listed once
        Assert.Equal((41, $"{own[^1]}-2-thumb.jpg"), (all.Length, all[1]));
        Assert.Equal((6, 2), (memory.Calls(nameof(IPhotoStore.Stat)), memory.Calls(nameof(IPhotoStore.List))));
    }

    /// <summary>The start step on a database that has the pictures but no time yet: a new server starts on it, a second start changes nothing.</summary>
    [Fact]
    public void TheStartStepSetsTheTimeOfImportedMatchedAndUnmatchedPicturesAndASecondStartChangesNothing()
    {
        var first = Photo(A, null);  // restored-like: no hash, nothing before it: 0
        var matched = Photo(A, null, hash: 77);
        var after = Photo(A, null);  // no event of its own: the time of the nearest lower id
        var lost = Photo(A, null, hash: 88);  // an upload event the log no longer has
        var imported = Photo(A, null, Imported());
        var badDate = Photo(A, null, Imported(date: "no date"));  // the nearest lower id's
        var theirs = Photo(B, null, hash: 99, taker: A);  // the event is in the account whose game took it
        using (var con = state.Store.Open(A))
        {
            con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 4, '{\"hash\": 77}', 4000)");
            con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 4, '{\"hash\": 77}', 4500)");  // the first of equal hashes
            con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 4, '{\"hash\": 99}', 6000)");
            con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 3, '{\"hash\": 88}', 7000)");  // not an upload
        }
        using (var con = state.Store.Open())
            con.Exec("ALTER TABLE photos DROP COLUMN ts");  // a database from before the column

        _ = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);  // a start adds the column and fills it
        Assert.Equal(new double[] { 0, 4000, 4000, 4000, Date, Date, 6000 }, new[] { first, matched, after, lost, imported, badDate, theirs }.Select(i => Ts(i)!.Value));

        using var con2 = state.Store.Open();
        Assert.Equal((0L, 0L), State.FillPhotoTimes(con2));
        Assert.Equal(new double[] { 0, 4000, 4000, 4000, Date, Date, 6000 }, new[] { first, matched, after, lost, imported, badDate, theirs }.Select(i => Ts(i)!.Value));
    }

    [Fact]
    public void TheStepCountsEveryRowItSetsAndTheImportedOnes()
    {
        Photo(A, null, Imported());
        Photo(A, null, Imported(date: "2026-11-30 10:00"));
        Photo(A, null);
        Photo(B, null);
        var done = Photo(B, 7);
        using var con = state.Store.Open();
        Assert.Equal((4L, 2L), State.FillPhotoTimes(con));
        Assert.Equal(7, Ts(done));  // a picture that has its time keeps it
    }
}
