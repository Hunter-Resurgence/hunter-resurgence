using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Replay;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The trophy shots a player sends from the game's folder on the PC (#637): the file's name and picture are checked, a file is the picture of one of the player's own kills with no picture, and everything else is kept for the operator or refused.
/// The players, kills and files are invented: the rabbit and the dog of the test catalogue, in its one reserve.</summary>
public class LocalShotTests : StateTestBase, IAsyncLifetime
{
    const long A = 2_000_000_101, B = 2_000_000_102;
    const string Reserve = "Test Reserve";
    static readonly DateTime Rabbit = new(2026, 11, 29, 17, 52, 1, DateTimeKind.Utc), Dog = new(2026, 11, 29, 20, 10, 40, DateTimeKind.Utc);
    static readonly JsonObject Cfg = new(HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test")))) { ["upload_min_free_bytes"] = 0L };
    /// <summary>The names of the test catalogue's rabbit and dog in other languages (what the locale scripts carry).</summary>
    static readonly SpeciesNames Names = new([("cottontail", "Test Rabbit"), ("cottontail", "Lapin à queue blanche"), ("cottontail", "Minilepre"), ("cottontail", "Кролик"), ("dog", "Chien"), ("mule_deer", "Test Deer"), ("mule_deer", "Cerf mulet"), ("dog", "Machin"), ("cottontail", "Machin")], [(2, "Riserva di Prova"), (2, "Тестовый заповедник"), (3, "Altra Riserva")]);  // the rabbit's code is not the catalogue's (COTTONTAIL_RABBIT); "Machin" is two species
    /// <summary>The catalogue with a non-typical rack for the test deer (a deer has two species in the catalogue and one in the locale scripts).</summary>
    static JsonObject WithDeer(JsonObject app)
    {
        var copy = (JsonObject)app.DeepClone();
        copy["species"]!.AsArray().Add(JsonNode.Parse("""{"id": 101, "name": "Test Deer (Non-Typical)", "define": "MULE_DEER_NON_TYPICAL"}"""));
        return copy;
    }

    const string FrenchRabbit = "Lapin Ã\u00a0 queue blanche";  // `Lapin à queue blanche` as the game's file API writes it on a Western code page
    Loopback server = null!;
    string cookie = "";
    long later, free = long.MaxValue;  // seconds the test lets pass, and the free bytes of the data volume

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, WithDeer(APP), LOCALE, TEXTURES, offline: false) { Clock = () => new DateTimeOffset(Dog.AddHours(2)).ToUnixTimeSeconds() + later, ShotFreeBytes = () => free, LocaleSpecies = Names };
        state.CreateAccount(A, "alpha", "76561190000000001");
        state.CreateAccount(B, "bravo", "76561190000000002");
        server = await Loopback.StartAsync(new Game(Cfg, state, tmp), tmp);
        cookie = state.Store.CreateWebSession(A, TimeSpan.FromDays(1));
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    static byte[] Seg(byte marker, params byte[] body) => [0xFF, marker, (byte)((body.Length + 2) >> 8), (byte)(body.Length + 2), .. body];

    static readonly byte[] GameJfif = [.. "JFIF"u8.ToArray(), 0, 1, 1, 1, 0, 72, 0, 72, 0, 0];

    /// <summary>A picture with what the game's encoder writes (a JFIF 1.1 header at 72 dpi, its two quantization tables, a 4:2:0 frame of the size, four Huffman tables in its order, the scan of three components) around scan data that no decoder
    /// would show; each other argument is one way a picture of another program differs: `before` and `after` are segments put before and after the JFIF header, `trailing` bytes after the end marker.</summary>
    internal static byte[] Jpeg(int width = 1600, int height = 900, byte fill = 1, byte[]? jfif = null, byte[]? luma = null, byte[]? chroma = null, byte[]? components = null, byte[]? before = null, byte[]? after = null,
                       byte[]? trailing = null, byte frame = 0xC0, byte[]? huffmanIds = null)
    {
        var ids = huffmanIds ?? [0x00, 0x10, 0x01, 0x11];
        List<byte> b = [0xFF, 0xD8, .. before ?? []];
        b.AddRange(Seg(0xE0, jfif ?? GameJfif));
        b.AddRange(after ?? []);
        b.AddRange(Seg(0xDB, luma ?? ShotJpeg.Luma));
        b.AddRange(Seg(0xDB, chroma ?? ShotJpeg.Chroma));
        b.AddRange(Seg(frame, [8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, .. components ?? [3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1]]));
        foreach (var id in ids) b.AddRange(Seg(0xC4, [id, 1, .. new byte[15], 0]));  // one code of one bit for the symbol 0
        b.AddRange(Seg(0xDA, 3, 1, 0x00, 2, 0x11, 3, 0x11, 0, 63, 0));
        b.AddRange([fill, 0x34, 0xFF, 0x00, 0x56, 0xFF, 0xD9, .. trailing ?? []]);
        return [.. b];
    }

    /// <summary>The game's file name for a shot taken at `utc` on a PC whose clock is `zoneMinutes` ahead of UTC, `after` later than the kill.</summary>
    static string Name(DateTime utc, string species, int zoneMinutes = 60, string reserve = Reserve, int after = 40) =>
        $"{utc.AddMinutes(zoneMinutes).AddSeconds(after):yyyy-MM-dd HHmm} - {reserve} - {species} (1.0).jpg";

    /// <summary>A kill made here: its rows as a harvest leaves them (the species' catalogue id, the reserve and the time of the page).</summary>
    void Kill(long account, long id, int species, DateTime at, int reserve = 2, double score = 38.0)
    {
        using var con = state.Store.Open(account);
        con.Exec("INSERT INTO kills (account_id, kill_id, individual, species, harvest) VALUES ($a, ?, ?, ?, ?)", id, id, species, $$"""{"event": 3, "individual": {{id}}, "extended_species": {{species}}}""");
        con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, ?, ?)", id, $$"""{"expedition_id": 1, "reserve_id": {{reserve}}, "species": {{species}}, "score": {{score}}, "timestamp": "{{at:yyyy-MM-dd'T'HH:mm:ss'Z'}}"}""");
    }

    /// <summary>A kill of a hunt a restore saved (`Public_user/expedition` as saved), with the photo link the official host held.</summary>
    void Saved(long account, long id, string species, DateTime at, string photo = "https://photos.example/k/1.jpg")
    {
        using var con = state.Store.Open(account);
        var body = """{"kills": [{"id": ID, "speciesName": "SPECIES", "kill": {"score": 120.5, "confirmTs": TS, "photo": "PHOTO"}, "hits": [], "expedition": [{"id": 9100, "reserve": 2}]}], "expedition": {"id": 9100, "reserve": 2}}"""
            .Replace("ID", id.ToString()).Replace("SPECIES", species).Replace("TS", new DateTimeOffset(at).ToUnixTimeSeconds().ToString()).Replace("PHOTO", photo);
        con.Exec("INSERT INTO extras (account_id, path, body) VALUES ($a, ?, ?)", $"Public_user_expedition__user_id=1__expedition_id={id}.json", body);
    }

    string[] Stored(long account)
    {
        var dir = Path.Combine(tmp, "photos", account.ToString());
        return Directory.Exists(dir) ? Directory.GetFiles(dir) : [];
    }

    JsonArray Gallery(long account) => state.PublicGallery(account, 1, "https://web.test", account)["rows"]!.AsArray();

    (int Status, string Kind) Send(long account, string name, byte[] data)
    {
        var o = state.AddLocalShot(account, name, data);
        return (o.Status, o.Kind);
    }

    static string Kinds(params (int Status, string Kind)[] r) => string.Join(", ", r.Select(x => $"{x.Status} {x.Kind}"));

    [Fact]
    public void TestAFileNameGivesItsLocalMinuteReserveAndAnimalAndNothingElseIsAName()
    {
        var shot = State.ParseShotName("2026-11-29 1852 - Logger's Point - Cottontail Rabbit (38.0).jpg")!;
        Assert.Equal((new DateTime(2026, 11, 29, 18, 52, 0), "Logger's Point", "Cottontail Rabbit", "38.0"), (shot.Local, shot.Reserve, shot.Species, shot.Label));
        var bear = State.ParseShotName("2026-12-04 0005 - Whiterime Ridge - Polar Bear ().jpg")!;
        Assert.Equal(("Polar Bear", ""), (bear.Species, bear.Label));  // no score
        var deer = State.ParseShotName("2026-12-04 1615 - Val-des-Bois - Mule Deer (Non-Typical) (251.3).JPG")!;
        Assert.Equal(("Mule Deer (Non-Typical)", "251.3"), (deer.Species, deer.Label));  // the last brackets are the score
        Assert.Equal("12345678901234567890", State.ParseShotName("2026-12-04 1615 - Val-des-Bois - Mule Deer (12345678901234567890ABCDEFG).jpg")!.Label);  // a score text is capped
        Assert.Equal("12", State.ParseShotName("2026-12-04 1615 - Val-des-Bois - Mule Deer (1\t2\u0007).jpg")!.Label);  // and has no control character
        Assert.Null(State.ParseShotName("2026-11-29 1852 - Logger's Point - Cottontail Rabbit (38.0)_croppedthumbnail.jpg"));
        Assert.Null(State.ParseShotName("2026-13-29 1852 - Logger's Point - Cottontail Rabbit (38.0).jpg"));  // no such day
        Assert.Null(State.ParseShotName("2026-11-29 2560 - Logger's Point - Cottontail Rabbit (38.0).jpg"));  // no such minute
        Assert.Null(State.ParseShotName("2026-11-29 1852 - Logger's Point - Cottontail Rabbit.jpg"));
        Assert.Null(State.ParseShotName("2026-11-29 1852 - Logger's Point - Cottontail Rabbit (38.0).png"));
        Assert.Null(State.ParseShotName("../2026-11-29 1852 - Logger's Point - Cottontail Rabbit (38.0).jpg"));
        Assert.Null(State.ParseShotName(@"2026-11-29 1852 - a\b - Cottontail Rabbit (38.0).jpg"));
        Assert.Null(State.ParseShotName("2026-11-29 1852 - " + new string('x', 200) + " - Rabbit (1).jpg"));
        Assert.Null(State.ParseShotName("261128_161505_001.jpg"));  // a camera photo
    }

    [Theory]
    [InlineData(60, 40, true)]    // central Europe in winter, the picture 40 seconds after the kill
    [InlineData(-300, 0, true)]   // the east coast of North America
    [InlineData(330, 40, true)]   // India
    [InlineData(345, 40, true)]   // Nepal
    [InlineData(0, 600, true)]    // the last minute after the kill
    [InlineData(60, 780, false)]  // more than ten minutes later
    [InlineData(60, -90, true)]   // the kill's own time comes a little after the picture's
    [InlineData(60, -300, false)] // far before it
    [InlineData(75, 40, false)]   // no zone is a quarter of an hour off a whole one (but the three-quarter-hour ones)
    public void TestTheTimeOfAFileFitsAKillUnderAnyRealTimeZoneAndOnlyInTheMinutesAroundIt(int zoneMinutes, int after, bool fits)
    {
        var local = Rabbit.AddMinutes(zoneMinutes).AddSeconds(after);
        local = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0);  // a name has no seconds
        Assert.Equal(fits, State.ShotDelay(local, new DateTimeOffset(Rabbit).ToUnixTimeSeconds()) is not null);
    }

    [Theory]
    [InlineData(1600, 900)]
    [InlineData(1920, 1071)]
    [InlineData(1920, 1080)]
    [InlineData(1024, 768)]
    [InlineData(640, 480)]
    [InlineData(2560, 1440)]
    public void TestAPictureWithWhatTheGamesEncoderWritesAtAGameWindowSizeIsTheGames(int width, int height) =>
        Assert.Null(ShotJpeg.Refuse(Jpeg(width, height)));

    public static TheoryData<string, byte[]> Forged => new()
    {
        { "Exif first, as a camera or a phone writes it", Jpeg(before: Seg(0xE1, [.. "Exif"u8.ToArray(), 0, 0, 1, 2, 3])) },
        { "a comment after the JFIF header", Jpeg(after: Seg(0xFE, "hidden note"u8.ToArray())) },
        { "an Exif segment after the JFIF header", Jpeg(after: Seg(0xE1, [.. "Exif"u8.ToArray(), 0, 0])) },
        { "a restart interval", Jpeg(after: Seg(0xDD, 0, 4)) },
        { "a JFIF 1.2 header", Jpeg(jfif: [.. "JFIF"u8.ToArray(), 0, 1, 2, 1, 0, 72, 0, 72, 0, 0]) },
        { "a JFIF header with no density, as a paint program or a browser writes it", Jpeg(jfif: [.. "JFIF"u8.ToArray(), 0, 1, 1, 0, 0, 1, 0, 1, 0, 0]) },
        { "a JFIF header with a thumbnail", Jpeg(jfif: [.. "JFIF"u8.ToArray(), 0, 1, 1, 1, 0, 72, 0, 72, 1, 1, 1, 2, 3]) },
        { "another quality: the luma table", Jpeg(luma: [.. ShotJpeg.Luma[..1], 2, .. ShotJpeg.Luma[2..]]) },
        { "another quality: the chroma table", Jpeg(chroma: [.. ShotJpeg.Chroma[..5], 99, .. ShotJpeg.Chroma[6..]]) },
        { "samples 4:4:4", Jpeg(components: [3, 1, 0x11, 0, 2, 0x11, 1, 3, 0x11, 1]) },
        { "samples 4:2:2", Jpeg(components: [3, 1, 0x21, 0, 2, 0x11, 1, 3, 0x11, 1]) },
        { "one component", Jpeg(components: [1, 1, 0x11, 0]) },
        { "tables in other slots", Jpeg(components: [3, 1, 0x22, 0, 2, 0x11, 0, 3, 0x11, 0]) },
        { "a progressive frame", Jpeg(frame: 0xC2) },
        { "an extended sequential frame", Jpeg(frame: 0xC1) },
        { "Huffman tables in another order", Jpeg(huffmanIds: [0x00, 0x01, 0x10, 0x11]) },
        { "bytes after the end marker", Jpeg(trailing: "PAYLOAD"u8.ToArray()) },
        { "a thumbnail's size", Jpeg(242, 242) },
        { "too small a window", Jpeg(320, 180) },
        { "too wide a window", Jpeg(7681, 1080) },
        { "a banner", Jpeg(1920, 384) },
        { "a portrait", Jpeg(900, 1600) },
        { "a PNG", [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 0, 0, 0, 13] },
        { "a web page", Encoding.ASCII.GetBytes("<html><script>alert(1)</script></html>") },
        { "an empty file", [] },
        { "no end marker", Jpeg()[..^2] },
        { "cut in a segment", Jpeg()[..40] },
        { "a marker inside the scan", Jpeg().Select((x, i) => i == Jpeg().Length - 7 ? (byte)0xFF : x).ToArray() },
    };

    [Theory]
    [MemberData(nameof(Forged))]
    public void TestAPictureThatIsNotTheGamesIsRefused(string why, byte[] picture)
    {
        Assert.NotNull(ShotJpeg.Refuse(picture));
        Kill(A, 1, 17, Rabbit);
        Assert.Equal((400, "invalid"), Send(A, Name(Rabbit, "Test Rabbit"), picture));
        Assert.Empty(Stored(A));
        Assert.Empty(state.ListShots(null));
        _ = why;
    }

    [Fact]
    public void TestTheQuantizationTablesAreOneIdAndSixtyFourValuesEach()
    {
        Assert.Equal((65, 0, 65, 1), (ShotJpeg.Luma.Length, ShotJpeg.Luma[0], ShotJpeg.Chroma.Length, ShotJpeg.Chroma[0]));
        Assert.Equal([0, 8, 6, 6, 7, 6, 5, 8, 7, 7, 7, 9, 9, 8, 10, 12], ShotJpeg.Luma[..16]);  // the encoder's quality 75
        Assert.Equal([1, 9, 9, 9, 12, 11, 12, 24, 13, 13, 24, 50, 33, 28, 33, 50], ShotJpeg.Chroma[..16]);
    }

    [Fact]
    public void TestTheHuffmanTablesLengthsMustAddUp()
    {
        var picture = Jpeg();
        var at = Array.IndexOf(picture, (byte)0xC4) + 4;  // the first table's first count
        picture[at] += 1;
        Assert.NotNull(ShotJpeg.Refuse(picture));
    }

    /// <summary>The newest kept row's id, and the proposed kill of a row (null: none).</summary>
    long LastRow() => state.ListShots(null).Last().Id;

    static long? Proposed(State.ShotRow row) => row.Proposed?.Kill;

    string? Approve(long? kill = null) => state.AttachShot(LastRow(), kill, false);

    [Fact]
    public void TestAnApprovedFileIsWrittenToThePhotoStoreWhileTheReviewQueueStaysOnTheLocalDisk()
    {
        var memory = new MemoryPhotoStore();
        state = new State(Path.Combine(tmp, "store.db"), Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, WithDeer(APP), LOCALE, TEXTURES, offline: false)
        {
            Clock = () => new DateTimeOffset(Dog.AddHours(2)).ToUnixTimeSeconds(), ShotFreeBytes = () => free, LocaleSpecies = Names, Photos = memory,
        };
        state.CreateAccount(A, "alpha", "76561190000000001");
        Kill(A, 1, 17, Rabbit);
        var data = Jpeg(fill: 7);
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), data));
        var kept = Assert.Single(state.ListShots(null)).Path!;
        Assert.Equal(data, File.ReadAllBytes(kept));  // the queue is a file of the data folder
        Assert.Empty(memory.List(A));

        memory.Fail("Write", new IOException("the store is down"));
        Assert.Throws<IOException>(() => Approve());
        Assert.Single(state.ListShots(null));  // still waiting: the record did not change, no picture row
        using (var con = state.Store.Open(A))
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM photos WHERE account_id = $a"));
    }

    [Fact]
    public async Task TestWhileAnApprovalsObjectIsBeingWrittenAnotherAccountsHeartbeatIsNotBlocked()
    {
        var memory = new MemoryPhotoStore();
        state = new State(Path.Combine(tmp, "store.db"), Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, WithDeer(APP), LOCALE, TEXTURES, offline: false)
        {
            Clock = () => new DateTimeOffset(Dog.AddHours(2)).ToUnixTimeSeconds(), ShotFreeBytes = () => free, LocaleSpecies = Names, Photos = memory,
        };
        state.CreateAccount(A, "alpha", "76561190000000001");
        state.CreateAccount(B, "bravo", "76561190000000002");
        Kill(A, 1, 17, Rabbit);
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 7)));
        var gate = memory.Hold("Write");
        var approval = Task.Run(() => Approve());
        SpinWait.SpinUntil(() => memory.Calls("Write") == 1, TimeSpan.FromSeconds(30));
        var heartbeat = Task.Run(() => state.HeartbeatReply(B, Events(O("""{"event": 4, "hash": 5, "photo_type": 2, "individual": 97}"""))));
        Assert.True(heartbeat.Wait(TimeSpan.FromSeconds(30)), "the heartbeat waited for the write lock held by the approval");
        gate.Set();
        Assert.Null(await approval);
        Assert.Single(Gallery(A));
    }

    [Fact]
    public void TestAnApprovalThatFindsTheKillPicturedMeanwhileDeletesItsObjectAndAFailedWriteLeavesNothing()
    {
        var memory = new MemoryPhotoStore();
        state = new State(Path.Combine(tmp, "store.db"), Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, WithDeer(APP), LOCALE, TEXTURES, offline: false)
        {
            Clock = () => new DateTimeOffset(Dog.AddHours(2)).ToUnixTimeSeconds(), ShotFreeBytes = () => free, LocaleSpecies = Names, Photos = memory,
        };
        state.CreateAccount(A, "alpha", "76561190000000001");
        Kill(A, 1, 17, Rabbit);
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 7)));
        // the kill gets a picture (a restored one) between the operator's look and the approval
        using (var con = state.Store.Open(A))
            con.Exec("INSERT INTO photos (id, account_id, photo_type, kill_id, file, ts) VALUES (900, $a, 2, 1, 'x.jpg', 1)");
        Assert.Contains("has a picture already", state.AttachShot(LastRow(), 1, false));
        Assert.Empty(memory.List(A));  // the object written for it was deleted again
    }

    [Fact]
    public async Task TestAnApprovalWhoseAccountIsDeletedWhileItsObjectIsWrittenFailsWhenTheObjectCannotBeDeleted()
    {
        var memory = new MemoryPhotoStore();
        state = new State(Path.Combine(tmp, "store.db"), Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, WithDeer(APP), LOCALE, TEXTURES, offline: false)
        {
            Clock = () => new DateTimeOffset(Dog.AddHours(2)).ToUnixTimeSeconds(), ShotFreeBytes = () => free, LocaleSpecies = Names, Photos = memory,
        };
        state.CreateAccount(A, "alpha", "76561190000000001");
        Kill(A, 1, 17, Rabbit);
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 7)));
        var row = LastRow();
        var gate = memory.Hold("Write");
        memory.Fail("Delete", new IOException("the store cannot delete"));
        var approval = Task.Run(() => state.AttachShot(row, 1, false));
        SpinWait.SpinUntil(() => memory.Calls("Write") == 1, TimeSpan.FromSeconds(30));
        state.Store.DeleteAccount(A);  // its rows go while the object is written
        var erased = Task.Run(() => { lock (state.PhotoLock(A)) memory.DeleteAccount(A); });  // and then the deletion's pass over its pictures (#1858), which waits for the approval
        Task.WaitAny(erased, Task.Delay(500));
        gate.Set();
        await Assert.ThrowsAsync<IOException>(() => approval);  // the object of a deleted account that cannot be deleted is an error, never a refusal
        await erased;
        Assert.Empty(memory.List(A));  // the pass removes what the approval could not
    }

    [Fact]
    public void TestTheRoomKeptForGamePicturesIsNotTakenFromTheVolumeWhenTheyGoToAnotherStore()
    {
        state = new State(Path.Combine(tmp, "store.db"), Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, WithDeer(APP), LOCALE, TEXTURES, offline: false)
        {
            Clock = () => new DateTimeOffset(Dog.AddHours(2)).ToUnixTimeSeconds(), ShotFreeBytes = () => free, LocaleSpecies = Names, Photos = new MemoryPhotoStore(),
        };
        state.CreateAccount(A, "alpha", "76561190000000001");
        var update = JsonNode.Parse(state.HeartbeatReply(A, Events(O("""{"event": 4, "hash": 1, "photo_type": 2, "individual": 97}"""))))!["updates"]!.AsArray().Single(u => (int)u!["update"]! == 11)!;
        Assert.Equal(200, state.UploadReply(A, new Uri((string)update["thumb_url"]!).Query.TrimStart('?'), PhotoJpeg(160, 90, 2)).Status);  // a thumbnail first: its picture's room is reserved
        var picture = Jpeg(fill: 5);
        free = State.ShotMinFreeBytes + picture.Length;  // room for this file and not for a game picture on top
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), picture));
    }

    [Fact]
    public void TestAnApprovedFileIsAnObjectOfThePhotoStoreAndItsKeptFileGoes()
    {
        var memory = new MemoryPhotoStore();
        state = new State(Path.Combine(tmp, "store.db"), Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, WithDeer(APP), LOCALE, TEXTURES, offline: false)
        {
            Clock = () => new DateTimeOffset(Dog.AddHours(2)).ToUnixTimeSeconds(), ShotFreeBytes = () => free, LocaleSpecies = Names, Photos = memory,
        };
        state.CreateAccount(A, "alpha", "76561190000000001");
        Kill(A, 1, 17, Rabbit);
        var data = Jpeg(fill: 7);
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), data));
        var kept = Assert.Single(state.ListShots(null)).Path!;
        Assert.Null(Approve());
        string file;
        using (var con = state.Store.Open(A))
            file = (string)con.Scalar("SELECT file FROM photos WHERE account_id = $a")!;
        Assert.Equal(data, memory.Read(A, file));
        Assert.False(File.Exists(kept));
        Assert.Empty(Stored(A));  // nothing in the local photos folder
    }

    [Fact]
    public void TestAFileWaitsForAnApprovalWithItsKillProposedAndShowsOnlyOnceAnOperatorApprovedIt()
    {
        Kill(A, 1, 17, Rabbit);
        Kill(A, 2, 0, Dog);
        var data = Jpeg(fill: 7);
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), data));
        Assert.Empty(Gallery(A));  // nothing is shown, nothing is stored with the photos
        Assert.Empty(Stored(A));
        var row = Assert.Single(state.ListShots(null));
        Assert.Equal((1L, "Test Rabbit", "Test Reserve", new DateTimeOffset(Rabbit).ToUnixTimeSeconds(), "38", false), (row.Proposed!.Kill, row.Proposed.Animal, row.Proposed.Reserve, row.Proposed.Time, row.Proposed.Score, row.Proposed.HasPicture));
        Assert.Equal(data, File.ReadAllBytes(row.Path!));  // kept as it came
        Assert.Equal((200, "already"), Send(A, Name(Rabbit, "Test Rabbit"), data));
        Assert.Equal((200, "review"), Send(A, Name(Dog, "Test Dog", zoneMinutes: -300), Jpeg(fill: 9)));
        Assert.Equal([1L, 2L], state.ListShots(null).Select(r => Proposed(r)!.Value));

        Assert.Null(state.AttachShot(row.Id, null, false));  // the proposal
        var shown = Assert.Single(Gallery(A))!;
        Assert.Equal(("Test Rabbit", 1L), ((string?)shown["animal"], (long?)shown["kill"]));
        Assert.StartsWith($"https://web.test/photos/{A}/display-", (string)shown["url"]!);
        Assert.Equal(data, File.ReadAllBytes(Assert.Single(Stored(A))));
        Assert.False(File.Exists(row.Path));  // the kept file went
        Assert.Equal((200, "has_picture"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 8)));  // the kill has its picture now: nothing is kept
        Assert.Single(state.ListShots(null));
        Assert.Null(Approve());
        Assert.Equal(2, Gallery(A).Count);
    }

    [Fact]
    public void TestOnlyAFileThatFitsExactlyOneKillOfThePlayerGetsAProposalAndAnyOtherIsKeptWithout()
    {
        Kill(A, 1, 17, Rabbit);
        Kill(B, 1, 17, Rabbit);  // another player's kill of the same animal and time is not the player's
        Assert.Equal("200 review, 200 review, 200 review, 200 review", Kinds(
            Send(A, Name(Rabbit, "Test Dog"), Jpeg(fill: 1)),                          // another animal
            Send(A, Name(Rabbit, "Test Rabbit", reserve: "Elsewhere"), Jpeg(fill: 2)),  // another reserve
            Send(A, Name(Rabbit.AddMinutes(30), "Test Rabbit"), Jpeg(fill: 3)),        // half an hour later: no zone makes it the kill's
            Send(A, Name(Rabbit.AddDays(1), "Test Rabbit"), Jpeg(fill: 4))));          // another day
        var kept = state.ListShots(null);
        Assert.Equal(4, kept.Count);
        Assert.All(kept, r => Assert.Equal((A, "review", null), (r.Account, r.State, Proposed(r))));
        Assert.Equal(4, Directory.GetFiles(Path.Combine(tmp, "shots")).Length);
        Assert.Empty(Gallery(A));
        Assert.Contains("no kill is proposed", state.AttachShot(kept[0].Id, null, false));  // an operator names the kill, whatever the name says
        Assert.Null(state.AttachShot(kept[0].Id, 1, false));
        Assert.Single(Gallery(A));
        using (var con = state.Store.Open(A))
            Assert.Equal((double)state.Clock(), con.Scalar("SELECT ts FROM photos WHERE account_id = $a AND kill_id = 1"));  // a picture approved for a kill is ordered by the approval
        Assert.Equal((200, "review"), Send(B, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 5)));
        Assert.Equal(1L, Proposed(state.ListShots(B).Single()));  // B's own kill
    }

    [Fact]
    public void TestTwoKillsThatFitGiveNoProposalUntilOnlyOneIsLeftWithoutAPictureAndNoneLeftKeepsNothing()
    {
        Kill(A, 1, 17, Rabbit);
        Kill(A, 2, 17, Rabbit.AddSeconds(-60));
        Kill(A, 3, 17, Rabbit.AddMinutes(30));  // too far: not a candidate
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 1)));
        Assert.Null(Proposed(state.ListShots(null).Single()));  // the nearer kill is not picked: it fits two
        Assert.Null(Approve(1));
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 2)));
        Assert.Equal(2L, Proposed(state.ListShots(null).Single()));  // kill 1 has a picture now: kill 2 is the one left
        Assert.Null(Approve());
        Assert.Equal((200, "has_picture"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 3)));  // both have one
        Assert.Empty(state.ListShots(null));
        Assert.Equal(2, Gallery(A).Count);
    }

    [Fact]
    public void TestAKillOfARestoredHuntTakesTheApprovedPictureAndKeepsItsLinkInTheSavedHunt()
    {
        Saved(A, 777, "Test Rabbit", Rabbit);
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg()));
        Assert.Equal(777L, Proposed(state.ListShots(null).Single()));
        Assert.StartsWith("https://photos.example", (string)Assert.Single(JsonNode.Parse(state.ExpeditionReply(A, "{}"u8.ToArray()))!["kills"]!.AsArray())!["kill"]!["photo"]!);  // not before the approval
        Assert.Null(Approve());
        var kill = Assert.Single(JsonNode.Parse(state.ExpeditionReply(A, "{}"u8.ToArray()))!["kills"]!.AsArray())!;
        Assert.Contains($"/photos/{A}/", (string)kill["kill"]!["photo"]!);  // the saved link of the official host is replaced by the stored picture
        var row = Assert.Single(Gallery(A))!;
        Assert.Equal(("Test Rabbit", "120.5"), ((string?)row["animal"], (string?)row["label"]));
        Assert.Equal((200, "has_picture"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 5)));
        // a restored kill whose backup brought its own kill photo has a picture already
        Saved(A, 778, "Test Dog", Dog, photo: "https://photos.example/k/778.jpg");
        Directory.CreateDirectory(Path.Combine(tmp, "photos", A.ToString()));
        File.WriteAllBytes(Path.Combine(tmp, "photos", A.ToString(), "kills_photos.example_k_778.jpg"), Jpeg());
        Assert.Equal((200, "has_picture"), Send(A, Name(Dog, "Test Dog"), Jpeg(fill: 6)));
    }

    [Fact]
    public void TestAnAccountWithNoKillDataKeepsEveryFileWithoutAProposal()
    {
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg()));
        Assert.Null(Proposed(state.ListShots(null).Single()));
        Assert.Empty(Gallery(A));
        Assert.Equal((200, "already"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg()));
    }

    [Fact]
    public void TestAFileTheNameOrThePictureRefusesIsNotKept()
    {
        Kill(A, 1, 17, Rabbit);
        Assert.Equal("400 invalid, 400 invalid, 400 invalid, 400 invalid", Kinds(
            Send(A, "holiday.jpg", Jpeg()),
            Send(A, Name(Rabbit, "Test Rabbit"), Encoding.ASCII.GetBytes("<html>")),
            Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(width: 100)),
            Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(frame: 0xC2))));
        Assert.Equal((413, "too_large"), Send(A, Name(Rabbit, "Test Rabbit"), new byte[State.ShotMaxBytes + 1]));
        Assert.Empty(Stored(A));
        Assert.Empty(state.ListShots(null));
    }

    [Fact]
    public void TestAnAccountSendsAtMostFiftyFilesADayAndHasAtMostAHundredWaitingForTheOperator()
    {
        for (var i = 0; i < State.ShotsPerDay; i++)
            Assert.Equal(400, state.AddLocalShot(A, "x.jpg", []).Status);
        Assert.Equal((429, "limit"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg()));
        var sent = 0;
        while (sent < State.ShotReviewMax)
        {
            for (var day = 0; day < State.ShotsPerDay && sent < State.ShotReviewMax; day++, sent++)
                Assert.Equal((200, "review"), Send(B, Name(Rabbit, "Test Rabbit"), Jpeg(fill: (byte)(sent + 1))));  // another account's day is its own
            if (sent < State.ShotReviewMax) Assert.Equal((429, "limit"), Send(B, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 200)));  // the day is used up
            later += 86_401;  // the next day
        }
        Assert.Equal((429, "full"), Send(B, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 200)));
        Assert.Equal(State.ShotReviewMax, state.ListShots(B).Count);
    }

    [ThreadStatic] static bool onShotThread;

    [Fact]
    public void TestAShotRefusedForRoomWhileAGameUploadHoldsTheWriteLockNeitherDeadlocksNorStoresAnything()
    {
        using (var con = state.Store.Open(A))
            con.Exec("INSERT INTO photos (id, account_id, photo_type, ts) VALUES (1, $a, 2, 1)");
        // the upload's room check is slow, inside its transaction; the shot finds no room (its own thread says so) once it gets the write lock
        state.ShotFreeBytes = () =>
        {
            if (onShotThread) return State.ShotMinFreeBytes;
            Thread.Sleep(400);
            return long.MaxValue;
        };
        var upload = Task.Run(() => state.UploadReply(A, "uploadType=resumable&upload_id=1", PhotoJpeg()).Status);
        Thread.Sleep(100);
        var shot = Task.Run(() =>
        {
            onShotThread = true;
            return Send(A, Name(Rabbit, "Test Rabbit"), Jpeg());
        });
        Assert.True(Task.WaitAll([upload, shot], TimeSpan.FromSeconds(30)), "the upload and the shot did not both finish");
        Assert.Equal(200, upload.Result);
        Assert.Equal((503, "paused"), shot.Result);
        Assert.Empty(state.ListShots(null));
        Assert.False(Directory.Exists(Path.Combine(tmp, "shots")));
    }

    [Fact]
    public void TestNothingIsTakenWhileTheDataVolumeIsNearlyFull()
    {
        free = State.ShotMinFreeBytes + 100;  // 100 bytes more than the least: a file of the size of the picture does not fit
        var picture = Jpeg();
        Assert.Equal((503, "paused"), Send(A, Name(Rabbit, "Test Rabbit"), picture));
        Assert.Empty(state.ListShots(null));
        Assert.False(Directory.Exists(Path.Combine(tmp, "shots")));
        free = State.ShotMinFreeBytes + picture.Length;
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), picture));
    }

    [Fact]
    public void TestTheOperatorApprovesRejectsAndTheSameBytesAreRefusedAfterARejection()
    {
        var at = Rabbit.AddHours(5).AddMinutes(20);  // 20 minutes off the kill under every zone: Rabbit's name is no name of it
        Kill(A, 9, 17, at);
        var wrong = Name(Rabbit, "Test Rabbit");
        Assert.Equal((200, "review"), Send(A, wrong, Jpeg(fill: 1)));
        Assert.Equal((200, "review"), Send(A, wrong, Jpeg(fill: 2)));
        var kept = state.ListShots(null);
        Assert.Equal(2, kept.Count);
        Assert.StartsWith("account " + A + " has no kill 5", state.AttachShot(kept[0].Id, 5, false)!);
        Assert.Null(state.AttachShot(kept[0].Id, 9, false));  // whatever the name says
        Assert.Contains("has a picture already", state.AttachShot(kept[1].Id, 9, false));
        Assert.Single(Gallery(A));
        Assert.Single(state.ListShots(null));  // the first is approved now
        Assert.Equal(2, state.ListShots(A).Count);
        Assert.True(File.Exists(state.ShotPath(kept[1].Id)));
        Assert.Null(state.RemoveShot(kept[1].Id));
        Assert.Null(state.ShotPath(kept[1].Id));
        Assert.Equal((400, "invalid"), Send(A, wrong, Jpeg(fill: 2)));  // rejected: not again
        Assert.Null(state.RemoveShot(kept[0].Id));  // the approved one goes from the gallery too
        Assert.Empty(Gallery(A));
        Assert.Empty(Stored(A));
        Assert.NotNull(state.RemoveShot(kept[0].Id));
        Assert.Empty(Directory.GetFiles(Path.Combine(tmp, "shots")));
        // a player who deleted the picture of a kill sends it again, and it waits for an approval again
        Assert.Equal((200, "review"), Send(A, Name(at, "Test Rabbit"), Jpeg(fill: 3)));
        Assert.Null(Approve());
        Assert.True(state.DeletePhoto(A, (long)Assert.Single(Gallery(A))!["id"]!));
        Assert.Equal((200, "review"), Send(A, Name(at, "Test Rabbit"), Jpeg(fill: 3)));
    }

    [Fact]
    public void TestTheListIsScriptableWithTheKeptFilesPathTheProposedKillAndTheCommandsThatDecideIt()
    {
        Kill(A, 1, 17, Rabbit);
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 1)));
        Assert.Equal((200, "review"), Send(A, Name(Dog, "Test Dog"), Jpeg(fill: 2)));  // fits no kill
        var list = State.ShotsJson(state.ListShots(null));
        var first = (JsonObject)list[0]!;
        Assert.Equal(("review", A, "alpha"), ((string?)first["state"], (long?)first["account"], (string?)first["handle"]));
        Assert.True(File.Exists((string?)first["path"]));
        Assert.Equal(("Test Rabbit", "Test Reserve", "2026-11-29 17:52:01Z", 1L), ((string?)first["proposed"]!["animal"], (string?)first["proposed"]!["reserve"], (string?)first["proposed"]!["time"], (long?)first["proposed"]!["kill"]));
        Assert.Equal(($"shots {first["id"]} approve", $"shots {first["id"]} reject", $"shots {first["id"]} approve --gallery"), ((string?)first["approve"], (string?)first["reject"], (string?)first["approveGallery"]));
        var second = (JsonObject)list[1]!;
        Assert.Null(second["proposed"]);
        Assert.Null(second["approve"]);  // no proposal: an operator names the kill (`approve <kill id>`)
        Assert.Equal($"shots {second["id"]} reject", (string?)second["reject"]);
    }

    [Fact]
    public void TestTheKeptFilesGoWithTheAccount()
    {
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 1)));
        Assert.Equal((200, "review"), Send(B, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 1)));  // the same picture: one file
        Assert.Single(Directory.GetFiles(Path.Combine(tmp, "shots")));
        new Uploads(state, tmp).Delete(A);
        Assert.Single(Directory.GetFiles(Path.Combine(tmp, "shots")));  // B still has it
        Assert.Single(state.ListShots(null));
        new Uploads(state, tmp).Delete(B);
        Assert.Empty(Directory.GetFiles(Path.Combine(tmp, "shots")));
    }

    async Task<(Reply Reply, JsonNode Body)> Post(string name, byte[] body, string? session = null, bool own = true)
    {
        (string, string)[] headers = [("Content-Type", "image/jpeg"), .. own ? [("X-Requested-With", "XMLHttpRequest")] : Array.Empty<(string, string)>(), ("Cookie", "hr_session=" + (session ?? cookie))];
        var reply = await server.SendAsync("POST", "web.test", "/account/shots?name=" + Uri.EscapeDataString(name), headers, body);
        return (reply, JsonNode.Parse(reply.Body)!);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TestTheRouteTakesOneFileForTheSignedInPlayerFromOurOwnPagesOnlyAndKeepsItForAnApproval()
    {
        Kill(A, 1, 17, Rabbit);
        var name = Name(Rabbit, "Test Rabbit");
        var (reply, body) = await Post(name, Jpeg());
        Assert.Equal((200, "review"), (reply.Status, (string?)body["status"]));
        var again = await Post(name, Jpeg());
        Assert.Equal((200, "already"), (again.Reply.Status, (string?)again.Body["status"]));
        Assert.Equal(400, (await Post(name, Jpeg(fill: 5), own: false)).Reply.Status);  // not from a page of ours
        Assert.Equal(401, (await Post(name, Jpeg(fill: 5), session: "nope")).Reply.Status);
        Assert.Equal(413, (await Post(name, new byte[State.ShotMaxBytes + 1])).Reply.Status);
        Assert.Equal("invalid", (string?)(await Post("holiday.jpg", Jpeg(fill: 5))).Body["status"]);
        Assert.Empty(Stored(A));
        Assert.Single(state.ListShots(null));
        free = 0;
        Assert.Equal((503, "paused"), ((await Post(name, Jpeg(fill: 6))).Reply.Status, (string?)(await Post(name, Jpeg(fill: 6))).Body["status"]));  // before the body is read
    }

    [Fact]
    public void TestAFileIsKeptForReviewOnlyWhenNoDeleteHoldsTheAccount()
    {
        Kill(A, 1, 17, Rabbit);
        (int, string?) sent = default;
        var sender = new Thread(() => sent = Send(A, Name(Rabbit, "Test Rabbit"), Jpeg()));
        lock (state.PhotoLock(A))  // as a delete of the account does
        {
            sender.Start();
            Assert.False(sender.Join(TimeSpan.FromMilliseconds(500)));
            Assert.Empty(state.ListShots(null));
        }
        Assert.True(sender.Join(TimeSpan.FromSeconds(30)));
        Assert.Equal((200, "review"), sent);
    }

    [Fact]
    public void TestAPhotoIdTheNewestDeletedPhotoLeavesIsNotReusedAndAShotsRecordStillNamesNoPictureOfAnother()
    {
        Kill(A, 1, 17, Rabbit);
        Kill(A, 2, 0, Dog);
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 1)));
        var rowOfFirst = LastRow();
        Assert.Null(Approve());
        var photo = (long)Assert.Single(Gallery(A))!["id"]!;
        Assert.True(state.DeletePhoto(A, photo));  // the newest photo: its id is never the next one's (#1573)
        Assert.Equal((200, "review"), Send(A, Name(Dog, "Test Dog", zoneMinutes: -300), Jpeg(fill: 2)));
        Assert.Null(Approve());
        Assert.True((long)Assert.Single(Gallery(A))!["id"]! > photo);  // the other kill's picture took a new id

        Assert.Contains("gone already", state.RemoveShot(rowOfFirst));  // the stale record: it deletes nothing of the picture that came after
        Assert.Single(Gallery(A));
        Assert.Single(Stored(A));
        Assert.Equal((200, "has_picture"), Send(A, Name(Dog.AddMinutes(1), "Test Dog", zoneMinutes: -300), Jpeg(fill: 3)));
    }

    [Fact]
    public void TestAResentShotWhoseFirstPictureWasDeletedIsNotAlreadyAndWaitsForItsKillAgain()
    {
        Kill(A, 1, 17, Rabbit);
        Kill(A, 2, 0, Dog);
        var first = Jpeg(fill: 1);
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), first));
        Assert.Null(Approve());
        Assert.True(state.DeletePhoto(A, (long)Assert.Single(Gallery(A))!["id"]!));
        Assert.Equal((200, "review"), Send(A, Name(Dog, "Test Dog", zoneMinutes: -300), Jpeg(fill: 2)));
        Assert.Null(Approve());
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), first));  // not "already": its picture is gone
        Assert.Null(Approve());
        Assert.Equal(2, Gallery(A).Count);
        Assert.Equal(2, Stored(A).Length);
    }

    [Fact]
    public void TestAfterARestoreTheProposalsAreMadeAgainAndNothingIsAttached()
    {
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 1)));
        Assert.Equal((200, "review"), Send(A, Name(Dog, "Test Dog"), Jpeg(fill: 2)));  // fits nothing now and nothing later
        Assert.All(state.ListShots(null), r => Assert.Null(Proposed(r)));
        Kill(A, 1, 17, Rabbit);
        state.RematchShots(A);
        var rows = state.ListShots(null);
        Assert.Equal([1L, (long?)null], rows.Select(Proposed));
        Assert.Empty(Gallery(A));  // only an operator approves
        Assert.Empty(Stored(A));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(tmp, "shots")).Length);
        Kill(A, 4, 17, Rabbit.AddSeconds(30));  // a second kill that fits: the proposal goes
        state.RematchShots(A);
        Assert.Null(Proposed(state.ListShots(null)[0]));
    }

    [Fact]
    public void TestARestoreBringsTheKillsAndTheShotsKeptBeforeItGetTheirProposalButNoPicture()
    {
        state.CreateAccount(1001, "restored");
        var killAt = DateTimeOffset.FromUnixTimeSeconds(1700000600).UtcDateTime;  // kill 778 of TestZip.Pictures: no picture in its zip; kill 777 is 100 seconds before it, and the file is named nine minutes after 778 (over ten after 777: it fits only 778)
        Assert.Equal((200, "review"), Send(1001, Name(killAt.AddMinutes(9), "Test Deer", after: 0), Jpeg(fill: 4)));
        Assert.Null(Proposed(state.ListShots(1001).Single()));
        Restorer.Import(state, TestZip.Own().Pictures().Write(tmp, "backup.zip"), null, tmp);
        Assert.Equal(778L, Proposed(state.ListShots(null).Single()));
        Assert.DoesNotContain(state.PublicGallery(1001, 1, "https://web.test", 1001)["rows"]!.AsArray(), r => (string?)r!["label"] == "80");
        Assert.Null(state.AttachShot(state.ListShots(null).Single().Id, null, false));
        Assert.Contains(state.PublicGallery(1001, 1, "https://web.test", 1001)["rows"]!.AsArray(), r => (string?)r!["label"] == "80");  // kill 778's, score 80
    }

    [Fact]
    public void TestAFailureWhileMakingTheProposalsAgainIsLoggedAndNeverThrows()
    {
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 1)));
        using (var all = state.Store.Open())
            all.Script("DROP TABLE local_shots");  // the proposals cannot be written
        state.RematchShots(A);  // after a committed restore: nothing here may fail it
    }

    [Fact]
    public void TestRejectingWhenTheShotsFolderIsGoneDoesNotThrowAndAnAccountGoneAnswersInvalid()
    {
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg()));
        Directory.Delete(Path.Combine(tmp, "shots"), true);  // the folder is gone (a restore of the volume, a clean-up)
        Assert.Null(state.RemoveShot(state.ListShots(A).Single().Id));
        Assert.Equal((200, "review"), Send(B, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 6)));
        Directory.Delete(Path.Combine(tmp, "shots"), true);
        new Uploads(state, tmp).Delete(B);  // and an account delete finds nothing to delete either
        Assert.Empty(state.ListShots(null));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TestTheRouteAsksTheDaysLimitBeforeItReadsTheBodyAndTakesTwoFilesAtOnce()
    {
        for (var i = 0; i < State.ShotsPerDay; i++) Assert.Equal(400, state.AddLocalShot(A, "x.jpg", []).Status);
        var (limited, body) = await Post("anything.jpg", Jpeg());
        Assert.Equal((429, "limit"), (limited.Status, (string?)body["status"]));
        Assert.True(state.EnterShot(B));
        Assert.True(state.EnterShot(B));
        Assert.False(state.EnterShot(B));  // a third at once
        state.LeaveShot(B);
        Assert.True(state.EnterShot(B));
        state.LeaveShot(B);
        state.LeaveShot(B);
        Assert.True(state.EnterShot(B));
    }

    [Fact]
    public void TestAFileNameKeepsNoFormatCharacterThatCouldReorderOrHideWhatTheOperatorReads()
    {
        var name = Name(Rabbit, "Test Rabbit").Replace("Test", "\u202ETest\u200B");  // a right-to-left override and a zero-width space
        Kill(A, 1, 17, Rabbit);
        Assert.Equal((200, "review"), Send(A, name, Jpeg(fill: 1)));
        var row = state.ListShots(null).Single();
        Assert.Equal(Name(Rabbit, "Test Rabbit"), row.Name);
        Assert.Equal(1L, Proposed(row));  // the marks did not change what the name says
    }

    [Fact]
    public void TestAnAccountDeletedBeforeItsFileIsKeptAnswersInvalidAndStoresNothing()
    {
        new Uploads(state, tmp).Delete(B);
        Assert.Equal((404, "invalid"), Send(B, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 7)));
        Assert.Empty(state.ListShots(null));
        Assert.False(Directory.Exists(Path.Combine(tmp, "shots")) && Directory.GetFiles(Path.Combine(tmp, "shots")).Length > 0);
    }

    [Fact]
    public void TestTheRecordsMoveWithAnAccountThatAdoptsAnotherUserIdAndGoWithADeletedAccount()
    {
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 1)));
        using (var con = state.Store.Open(A))
        {
            con.Begin();
            Restorer.Adopt(con, A, 99);
            con.Commit();
        }
        Assert.Equal(99L, state.ListShots(null).Single().Account);
        state.Store.DeleteAccount(99);
        Assert.Empty(state.ListShots(null));
        using var all = state.Store.Open();
        Assert.Equal(0L, all.Scalar("SELECT COUNT(*) FROM local_shots"));  // no row is left that an account no longer owns
    }

    [Fact]
    public void TestTheTableHasNoForeignKeySoAnOlderServerThatDoesNotKnowItCanStillGiveAnAccountAnotherId()
    {
        using var con = state.Store.Open();
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM pragma_foreign_key_list('local_shots')"));
    }

    [Fact]
    public void TestAFileWhoseBytesAreAStoredPhotoOfTheAccountHasAPictureWhateverItsNameAndRecordSay()
    {
        Kill(A, 1, 17, Rabbit);
        Kill(A, 2, 17, Rabbit.AddSeconds(-60));  // the name fits two kills: no proposal
        var data = Jpeg(fill: 1);
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), data));
        Assert.Null(Approve(1));
        using (var all = state.Store.Open())
            all.Exec("DELETE FROM local_shots");  // the record is gone (the picture came back with a restore): only the bytes tell
        Assert.Equal((200, "has_picture"), Send(A, Name(Rabbit, "Test Rabbit"), data));
        Assert.Empty(state.ListShots(null));
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 2)));  // another picture of the same name is a new file
    }

    [Fact]
    public void TestTheListNamesEveryKillAFileFitsSoAnApprovalByHandIsInformed()
    {
        Kill(A, 1, 17, Rabbit);
        Kill(A, 2, 17, Rabbit.AddSeconds(-60));
        Kill(A, 3, 17, Rabbit.AddMinutes(20));  // no zone makes it a candidate
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 1)));
        Assert.Null(Approve(1));
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 2)));
        var row = (JsonObject)State.ShotsJson(state.ListShots(null))[0]!;
        var fits = row["candidates"]!.AsArray().Select(c => ((long?)c!["kill"], (string?)c["animal"], (string?)c["reserve"], (bool?)c["hasPicture"])).OrderBy(c => c.Item1).ToArray();
        Assert.Equal([((long?)1, "Test Rabbit", "Test Reserve", (bool?)true), (2, "Test Rabbit", "Test Reserve", false)], fits);
        Assert.Equal(2L, (long?)row["proposed"]!["kill"]);  // the only fitting kill without a picture; the candidates still list both
        Assert.Equal("2026-11-29 17:51:01Z", (string?)row["candidates"]![1]!["time"]);
    }

    string? ApproveGallery() => state.AttachShot(LastRow(), null, true);

    /// <summary>Everything a gallery picture must never change: the stored statistics and ranks, the hunterscore, the boards of the account's kills and how many kills and harvests it has (recounted first, as a hunt's close does).</summary>
    string Counted()
    {
        state.RecountHunterscores();
        using var con = state.Store.Open(A);
        return string.Join("|", Convert.ToHexString(state.RanksReply(A)), state.Store.Rank(A), string.Join(",", state.Store.Board(null, 0, 10)), Convert.ToHexString(state.BoardsAllReply(false, "https://web.test", A)),
                           Convert.ToHexString(state.BoardsAllReply(true, "https://web.test", A)), state.PublicRanks(A).ToJsonString(), con.Scalar("SELECT COUNT(*) FROM kills WHERE account_id = $a"), con.Scalar("SELECT COUNT(*) FROM harvests WHERE account_id = $a"));
    }

    [Fact]
    public void TestAKeptFileIsApprovedToTheGalleryAsAnImportedPictureOfNoKillThatNothingCounts()
    {
        Kill(A, 1, 17, Rabbit);
        var data = Jpeg(fill: 7);
        var name = Name(Dog, "Test Dog").Replace("(1.0)", "(251.3)");
        Assert.Equal((200, "review"), Send(A, name, data));
        Assert.Empty(Gallery(A));  // nothing is public before the approval
        Assert.Empty(Stored(A));
        var row = state.ListShots(null).Single();
        Assert.NotNull(state.AttachShot(row.Id, 1, true));  // the gallery and a kill id together
        Assert.Empty(Gallery(A));
        Assert.Equal(row.Id, state.ListShots(null).Single().Id);
        var before = Counted();

        Assert.Null(state.AttachShot(row.Id, null, true));
        var shown = Assert.Single(Gallery(A))!;
        Assert.Equal(("Test Dog", "", true, Reserve, "2026-11-29 21:11"), ((string?)shown["animal"], (string?)shown["label"], (bool?)shown["imported"], (string?)shown["reserve"], (string?)shown["date"]));
        Assert.Null(shown["kill"]);
        using (var con = state.Store.Open(A))
            Assert.Equal((double)new DateTimeOffset(2026, 11, 29, 21, 11, 0, TimeSpan.Zero).ToUnixTimeSeconds(), con.Scalar("SELECT ts FROM photos WHERE account_id = $a AND saved IS NOT NULL"));  // at its file's date, read as UTC
        Assert.Equal(data, File.ReadAllBytes(Assert.Single(Stored(A))));
        Assert.False(File.Exists(row.Path));  // the kept file went
        using (var con = state.Store.Open(A))
            Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM photos WHERE account_id = $a AND photo_type = 2 AND kill_id IS NULL AND json_extract(saved, '$.kill_id') IS NULL AND json_extract(saved, '$.imported') = 1"));
        Assert.Equal(before, Counted());
        Assert.Equal(1, new System.IO.Compression.ZipArchive(new MemoryStream(state.GalleryZip(A))).Entries.Count);  // the player's download has it
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 8)));  // no kill shows a picture because of it: the kill is still waiting for one
        Assert.Equal(1L, Proposed(state.ListShots(null).Single()));
        var done = state.ListShots(A).First();
        Assert.Equal(("attached", true), (done.State, done.Imported));
        Assert.True((bool?)((JsonObject)State.ShotsJson([done])[0]!)["imported"]);
    }

    [Fact]
    public void TestNoKillAndNoProposalSaysTheGalleryOptionExistsAndTheListGivesItsCommand()
    {
        Assert.Equal((200, "review"), Send(A, Name(Dog, "Test Dog"), Jpeg()));
        var id = LastRow();
        Assert.Equal("no kill is proposed for it: say which kill it is the picture of, or use --gallery to put it in the player's gallery as an imported picture", state.AttachShot(id, null, false));
        var kept = (JsonObject)State.ShotsJson(state.ListShots(null))[0]!;
        Assert.Null(kept["approve"]);
        Assert.Equal($"shots {id} approve --gallery", (string?)kept["approveGallery"]);
        Assert.Null(kept["imported"]);
        Assert.Null(state.AttachShot(id, null, true));
        var attached = (JsonObject)State.ShotsJson(state.ListShots(A))[0]!;
        Assert.True((bool?)attached["imported"]);
        Assert.Null(attached["approveGallery"]);
        // the picture of a kill is not an imported one
        Kill(A, 1, 17, Rabbit);
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit"), Jpeg(fill: 2)));
        Assert.Null(Approve());
        Assert.Equal([true, false], state.ListShots(A).Select(r => r.Imported));
        // the file's number is not a score (#1475): the imported row sends none, the kill's row keeps its score
        Assert.Equal([("", true), ("38", false)], Gallery(A).Select(r => ((string?)r!["label"], r["imported"] is not null)).OrderBy(x => x.Item1));
    }

    [Fact]
    public void TestRejectingAKeptFileRefusesTheSameBytesAgainButRejectingAnImportedPictureLetsThePlayerSendItAgain()
    {
        byte[] kept = Jpeg(fill: 1), approved = Jpeg(fill: 2);
        Assert.Equal((200, "review"), Send(A, Name(Dog, "Test Dog"), kept));
        Assert.Null(state.RemoveShot(LastRow()));
        Assert.Equal((400, "invalid"), Send(A, Name(Dog, "Test Dog"), kept));
        Assert.Equal((200, "review"), Send(A, Name(Dog, "Test Dog"), approved));
        var row = LastRow();
        Assert.Null(ApproveGallery());
        Assert.Single(Gallery(A));
        Assert.Null(state.RemoveShot(row));  // the picture leaves the gallery
        Assert.Contains("gone already", state.RemoveShot(row));  // a second reject changes nothing: the row is not `removed`, the file can be sent again
        Assert.Empty(Gallery(A));
        Assert.Empty(Stored(A));
        Assert.Equal((200, "review"), Send(A, Name(Dog, "Test Dog"), approved));  // an imported picture's record goes with it: the file is reviewed again
        Assert.Single(Directory.GetFiles(Path.Combine(tmp, "shots")));
        Assert.Equal(["removed", "review"], state.ListShots(A).Select(r => r.State));  // the imported picture's old record is gone
        Assert.Null(ApproveGallery());
        Assert.Single(Gallery(A));
        Assert.Equal((400, "invalid"), Send(A, Name(Dog, "Test Dog"), kept));  // a file rejected while kept stays refused
    }

    [Fact]
    public void TestAnIdListReadsOneIdACommaListAndRangesAndRefusesTheRest()
    {
        Assert.Equal([5L], State.ParseShotIds("5")!);
        Assert.Equal([226L, 227, 228, 230, 240, 241], State.ParseShotIds("226-228,230,240-241")!);
        Assert.Equal(10000, State.ParseShotIds("1-10000")!.Length);
        foreach (var bad in new[] { "", "a", "1,", ",1", "1-", "-1", "1--2", "1-2-3", "-5", "+5", " 5", "5-3", "1-10001", "1-9000,1-1001", "9223372036854775806-9223372036854775807,0-9999", "99999999999999999999" })
            Assert.Null(State.ParseShotIds(bad));
    }

    [Fact]
    public void TestSeveralShotsAreApprovedInOneCallAndOneThatIsNoLongerWaitingIsRefusedWithoutStoppingTheOthers()
    {
        for (byte fill = 1; fill <= 4; fill++)
            Assert.Equal((200, "review"), Send(A, Name(Dog, "Test Dog"), Jpeg(fill: fill)));
        var rows = state.ListShots(null).Select(r => r.Id).ToArray();
        Assert.Null(state.AttachShot(rows[2], null, true));  // one of them is approved already
        var report = new List<string>();
        var refused = state.ReviewShots(State.ParseShotIds($"{rows[0]}-{rows[^1]}")!, approve: true, null, gallery: true, (id, why) => report.Add($"{id}: {why ?? "done"}"));
        Assert.Equal(1, refused);
        Assert.Equal([$"{rows[0]}: done", $"{rows[1]}: done", $"{rows[2]}: no file waits for review as {rows[2]}", $"{rows[3]}: done"], report);
        Assert.Equal(4, Gallery(A).Count);
        Assert.Empty(state.ListShots(null).Where(r => r.State == "review"));
        // a reject goes the same way: the picture of the one rejected before is refused, the others leave the gallery
        Assert.Null(state.RemoveShot(rows[1]));
        report.Clear();
        Assert.Equal(1, state.ReviewShots(rows, approve: false, null, gallery: false, (id, why) => report.Add($"{id}: {why is null}")));
        Assert.Equal([$"{rows[0]}: True", $"{rows[1]}: False", $"{rows[2]}: True", $"{rows[3]}: True"], report);
        Assert.Empty(Gallery(A));
    }

    [Fact]
    public void TestAGalleryApprovedPictureIsNotAttachedToTheKillALaterRestoreBrings()
    {
        var name = Name(Rabbit, "Test Rabbit");
        Assert.Equal((200, "review"), Send(A, name, Jpeg(fill: 1)));
        Assert.Null(ApproveGallery());
        Saved(A, 777, "Test Rabbit", Rabbit);  // the restore brings the kill the picture is named for
        state.RematchShots(A);
        Assert.StartsWith("https://photos.example", (string)Assert.Single(JsonNode.Parse(state.ExpeditionReply(A, "{}"u8.ToArray()))!["kills"]!.AsArray())!["kill"]!["photo"]!);  // the kill shows no picture of ours
        var row = Assert.Single(Gallery(A))!;
        Assert.True((bool?)row["imported"]);
        Assert.Null(row["kill"]);
        Assert.Equal((200, "review"), Send(A, name, Jpeg(fill: 2)));  // another file of the name is proposed for the kill, which has no picture
        Assert.Equal(777L, Proposed(state.ListShots(null).Single()));
    }

    [Fact]
    public void TestApprovingTheSameFileTwiceAtOnceMakesOnePictureAndRefusesTheOthers()
    {
        Assert.Equal((200, "review"), Send(A, Name(Dog, "Test Dog"), Jpeg()));
        var id = LastRow();
        var results = Enumerable.Range(0, 6).AsParallel().WithDegreeOfParallelism(6).Select(_ => state.AttachShot(id, null, true)).ToList();
        Assert.Equal(1, results.Count(r => r is null));
        Assert.All(results.Where(r => r is not null), r => Assert.True(r!.Contains("no file waits") || r.Contains("meanwhile") || r.Contains("gone"), r));  // read after the winner committed, lost at the update, or found its file gone
        Assert.Single(Gallery(A));
        Assert.Single(Stored(A));
    }

    [Fact]
    public void TestAnUploadOfTheSameFileBetweenTheCheckAndTheDeleteKeepsTheUploadApprovable()
    {
        var (name, data) = (Name(Dog, "Test Dog"), Jpeg(fill: 5));
        Assert.Equal((200, "review"), Send(A, name, data));
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));
        var blocked = false;
        // at the moment between the check and the delete another connection (as the other process's) tries to take the write lock without waiting, to insert the row of an upload of the same picture and write its file:
        // it must be refused. Were the lock not held it would get in, and the delete that follows would remove the file that upload relies on.
        state.ShotBeforeDelete = () =>
        {
            state.ShotBeforeDelete = null;
            using var other = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Db};Pooling=False;Default Timeout=1");  // waits a second at most for the lock (0 would wait for ever)
            other.Open();
            using var cmd = other.CreateCommand();
            try
            {
                cmd.CommandText = "BEGIN IMMEDIATE; INSERT INTO local_shots (account_id, ts, sha256, name, state, size) VALUES (" + B + ", 1, '" + sha + "', 'x', 'review', 1); COMMIT";
                cmd.ExecuteNonQuery();
                File.WriteAllBytes(Path.Combine(tmp, "shots", sha + ".jpg"), data);
            }
            catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteErrorCode == 5) { blocked = true; }  // SQLITE_BUSY
        };
        Assert.Null(state.AttachShot(LastRow(), null, true));
        Assert.True(blocked, "the upload got in between the check and the delete");
        Assert.Equal((200, "review"), Send(B, name, data));  // it comes once the delete is done, and writes its file again
        var second = LastRow();
        Assert.True(File.Exists(state.ShotPath(second)), "the upload's kept file is gone");
        Assert.Null(state.AttachShot(second, null, true));
        Assert.Single(Gallery(B));
    }

    [Fact]
    public void TestAFailedDeleteAfterAnApprovalIsLoggedAndTheBatchGoesOn()
    {
        for (byte fill = 1; fill <= 3; fill++)
            Assert.Equal((200, "review"), Send(A, Name(Dog, "Test Dog"), Jpeg(fill: fill)));
        var ids = state.ListShots(null).Select(r => r.Id).ToArray();
        List<string> log = [];
        state.ShotLog = log.Add;
        state.ShotBeforeDelete = () => throw new IOException("in use");  // every delete fails
        var report = new List<string>();
        Assert.Equal(0, state.ReviewShots(ids, approve: true, null, gallery: true, (id, why) => report.Add($"{id}: {why ?? "done"}")));
        Assert.Equal(ids.Select(id => $"{id}: done").ToArray(), report);
        Assert.Equal(3, Gallery(A).Count);  // the approvals are saved
        Assert.Equal(3, log.Count(l => l.Contains("is not cleaned up: in use")));
    }

    [Fact]
    public void TestAnAccountErasureThatCannotDeleteAKeptFileFailsAndCanBeTriedAgain()
    {
        Assert.Equal((200, "review"), Send(A, Name(Dog, "Test Dog"), Jpeg(fill: 6)));
        state.ShotBeforeDelete = () => throw new IOException("in use");
        Assert.Throws<IOException>(() => state.DropShotFiles(A));
        state.ShotBeforeDelete = null;
        var path = state.ShotPath(LastRow())!;
        Assert.True(File.Exists(path));  // the file and its record stay
        state.DropShotFiles(A);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void TestANameTheGameWroteAsUtf8ReadAsWindows1252IsRepairedAndACorrectOneIsNot()
    {
        Assert.Equal("Élan", State.RepairShotName("Ã‰lan"));
        Assert.Equal("Lapin à queue blanche", State.RepairShotName(FrenchRabbit));
        Assert.Equal("Á", State.RepairShotName("Ã\u0081"));  // a byte Windows-1252 leaves undefined
        Assert.Equal("í", State.CleanShotName("Ã\u00ad"));  // a soft hyphen is a format character: repaired before the cleaning removes it
        foreach (var right in new[] { "Élan", "Cervo Rosso", "Пума", "Lapin à queue blanche", "Mule Deer (Typical)", "" })
            Assert.Equal(right, State.RepairShotName(right));
        Assert.Equal("2026-11-29 1852 - Logger's Point - Élan (38.0).jpg", State.CleanShotName("2026-11-29 1852 - Logger's Point - Ã‰lan (38.0).jpg"));
    }

    [Fact]
    public void TestAFileNamedInFrenchItalianOrRussianIsProposedForTheKillOfThatAnimal()
    {
        Kill(A, 1, 17, Rabbit);
        Assert.Equal(Kinds((200, "review"), (200, "review"), (200, "review")),
                     Kinds(Send(A, Name(Rabbit, FrenchRabbit), Jpeg(fill: 1)), Send(A, Name(Rabbit, "Minilepre"), Jpeg(fill: 2)), Send(A, Name(Rabbit, "Кролик"), Jpeg(fill: 3))));
        Assert.Equal([1L, 1L, 1L], state.ListShots(null).Select(Proposed));
        Assert.EndsWith("Lapin à queue blanche (1.0).jpg", state.ListShots(null)[0].Name);  // stored repaired
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Chien"), Jpeg(fill: 4)));  // another species: no kill
        Assert.Null(Proposed(state.ListShots(null).Last()));
    }

    [Fact]
    public void TestAnImportedPictureStoresTheSpeciesAndTheGalleryShowsItsEnglishName()
    {
        Assert.Equal((200, "review"), Send(A, Name(Dog, "Chien"), Jpeg()));
        Assert.Null(ApproveGallery());
        Assert.Equal("Test Dog", (string?)Assert.Single(Gallery(A))!["animal"]);  // the website translates the English name into the page's language
        using var con = state.Store.Open(A);
        Assert.Equal(("Chien", "dog"), ((string?)con.Scalar("SELECT json_extract(saved, '$.animal') FROM photos WHERE account_id = $a"), (string?)con.Scalar("SELECT json_extract(saved, '$.species') FROM photos WHERE account_id = $a")));
    }

    [Fact]
    public void TestRepairingTheStoredNamesListsThenWritesOnlyWithApplyAndASecondRunChangesNothing()
    {
        Kill(A, 1, 17, Rabbit);
        Assert.Equal((200, "review"), Send(A, Name(Dog, "Chien"), Jpeg(fill: 1)));
        Assert.Null(ApproveGallery());
        var garbled = Name(Rabbit, FrenchRabbit);
        using (var con = state.Store.Open(A))
        {
            con.Exec("UPDATE photos SET saved = json_remove(json_set(saved, '$.animal', ?), '$.species') WHERE account_id = $a", FrenchRabbit);  // an imported picture of before the repair
            con.Exec("INSERT INTO local_shots (account_id, ts, sha256, name, state, size) VALUES ($a, 1, 'aa', ?, 'review', 3)", garbled);  // and a kept file
        }
        string Db1() { using var con = state.Store.Open(A); return string.Join("|", con.Rows("SELECT name, proposed FROM local_shots ORDER BY id").Select(r => $"{r[0]}/{r[1]}")) + string.Join("|", con.Rows("SELECT saved FROM photos WHERE account_id = $a").Select(r => r[0])); }
        var before = Db1();

        var dry = state.RepairShotNames(false, out var skipped);
        Assert.Equal(0, skipped);
        Assert.Equal(["""{"shots":1,"photos":1,"skipped":0,"applied":false}"""], dry[^1..]);
        Assert.Equal(dry, state.RepairShotNames(false, out _));  // the same list again
        Assert.Equal(before, Db1());  // nothing written
        Assert.Contains("\"to\":\"" + Name(Rabbit, "Lapin à queue blanche") + "\"", dry[0]);
        Assert.Contains("\"proposed\":{\"from\":null,\"to\":1}", dry[0]);

        var applied = state.RepairShotNames(true, out skipped);
        Assert.Equal((0, dry.Count), (skipped, applied.Count));
        Assert.Equal(["""{"shots":1,"photos":1,"skipped":0,"applied":true}"""], applied[^1..]);
        using (var con = state.Store.Open(A))
        {
            Assert.Equal((Name(Rabbit, "Lapin à queue blanche"), 1L), ((string)con.Rows("SELECT name, proposed FROM local_shots WHERE sha256 = 'aa'")[0][0], (long)con.Rows("SELECT name, proposed FROM local_shots WHERE sha256 = 'aa'")[0][1]));
            Assert.Equal(("Lapin à queue blanche", "cottontail"), ((string?)con.Scalar("SELECT json_extract(saved, '$.animal') FROM photos WHERE account_id = $a"), (string?)con.Scalar("SELECT json_extract(saved, '$.species') FROM photos WHERE account_id = $a")));
        }
        Assert.Equal(["""{"shots":0,"photos":0,"skipped":0,"applied":true}"""], state.RepairShotNames(true, out _));
        Assert.Equal("Test Rabbit", (string?)Assert.Single(Gallery(A))!["animal"]);
    }

    [Fact]
    public void TestTheSpeciesNamesAreReadFromTheMirrorsLocaleScripts()
    {
        var locale = Path.Combine(tmp, "web.test", "static", "app", "9.9.9", "locale");
        Directory.CreateDirectory(locale);
        File.WriteAllText(Path.Combine(locale, "fr_fr.js"), "hunterSetLocale({\n\"animal_name_moose\": \"\\u00c9lan\",\n\"hun_species_red_deer\": \"Cerf \\u00e9laphe\",\n\"hun_reserve_1\": \"Logger's Point\",\n\"hun_reserve_2\": \"R\\u00e9serve de Logger\",\n\"hun_reserve_text\": \"Reserve:\",\n\"gohunting_tab_gohunting\": \"Chasser\"\n});\n");
        File.WriteAllText(Path.Combine(locale, "bad.js"), "not a script");
        var log = new StringWriter();
        var names = SpeciesNames.Load(tmp, "WEB.test", log);
        Assert.Equal(("moose", "red_deer", null), (names.Define("élan"), names.Define("cerfélaphe"), names.Define("chasser")));
        Assert.Equal([2L], names.ReserveIds("logger'spoint".Replace("'", "")));  // hun_reserve_1 is the server's reserve 2
        Assert.Equal((1, 2, 2, 1), (names.Scripts, names.Species, names.Reserves, names.ReserveIds("réservedelogger").Count()));
        Assert.Empty(names.ReserveIds("hun_reserve_text"));
        Assert.Contains("bad.js is not read", log.ToString());
        Assert.Same(SpeciesNames.None, SpeciesNames.Load(tmp, "nothing.test"));
    }

    [Fact]
    public void TestAStoredNameIsRepairedLikeANewOneNoHiddenCharacterComesBack()
    {
        Assert.Equal("Élan", State.RepairStoredName("Ã‰lan"));
        Assert.Equal("Ab", State.RepairStoredName("Aâ€®b"));  // U+202E, the right-to-left override, once read back: removed as a new name's is
        Assert.Equal("Aâ€b", State.RepairStoredName("Aâ€b"));  // not a sequence the bytes make: as it is
        Assert.Equal("Caída", State.RepairStoredName("CaÃ\u00adda"));  // `í` is `Ã` and a soft hyphen: read back before the cleaning removes it
        Assert.Equal("CaÃda", State.RepairStoredName("CaÃda"));  // a soft hyphen the old cleaning dropped is not restored: it cannot be told from a real name (SÃO)
        Assert.Equal("SÃO PAULO", State.RepairStoredName("SÃO PAULO"));
        Assert.Equal("Â€x", State.RepairStoredName("Â€x"));  // it would read as U+0080, a control character no file name has: left alone
        foreach (var right in new[] { "Élan", "Cervo Rosso", "Пума", "Cerf" }) Assert.Equal(right, State.RepairStoredName(right));
    }

    [Fact]
    public void TestRepairingStoredRowsNeverMakesAKeptNameFailParsing()
    {
        string Garble(string animal) => $"2026-11-29 1852 - {Reserve} - {animal} (1.0).jpg";
        using (var con = state.Store.Open(A))
        {
            con.Exec("INSERT INTO local_shots (account_id, ts, sha256, name, state, size) VALUES ($a, 1, 'c1', ?, 'review', 3)", Garble("Â€x"));
            con.Exec("INSERT INTO local_shots (account_id, ts, sha256, name, state, size) VALUES ($a, 2, 'c2', ?, 'review', 3)", Garble("Aâ€®b"));
            con.Exec("INSERT INTO local_shots (account_id, ts, sha256, name, state, size) VALUES ($a, 3, 'c3', ?, 'review', 3)", Garble("CaÃ\u00adda"));
        }
        var lines = state.RepairShotNames(true, out var skipped);
        Assert.Equal(0, skipped);
        using (var con = state.Store.Open(A))
            Assert.Equal([Garble("Â€x"), Garble("Ab"), Garble("Caída")], con.Rows("SELECT name FROM local_shots WHERE account_id = $a ORDER BY id").Select(r => (string)r[0]));
        Assert.All(state.ListShots(null), r => Assert.NotNull(State.ParseShotName(r.Name)));
        Assert.DoesNotContain("\u202e", string.Concat(state.ListShots(null).Select(r => r.Name)));
        Assert.Equal(["""{"shots":0,"photos":0,"skipped":0,"applied":true}"""], state.RepairShotNames(true, out _));
        Assert.Equal(2, lines.Count - 1);
    }

    [Fact]
    public void TestAHiddenCharacterOfAnImportedPicturesStoredTextIsRemovedByTheRepairToo()
    {
        Assert.Equal((200, "review"), Send(A, Name(Dog, "Chien"), Jpeg()));
        Assert.Null(ApproveGallery());
        using (var con = state.Store.Open(A))
            con.Exec("UPDATE photos SET saved = json_set(saved, '$.reserve', ?, '$.animal', ?) WHERE account_id = $a", "Aâ€®b", "Â€x");
        var line = JsonNode.Parse(state.RepairShotNames(true, out _)[0])!;
        Assert.Equal("Ab", (string?)line["reserve"]!["to"]);  // no right-to-left override in the public text
        Assert.Null(line["animal"]);  // U+0080 would be a control character: left as stored
        using var check = state.Store.Open(A);
        Assert.Equal(("Ab", "Â€x"), ((string?)check.Scalar("SELECT json_extract(saved, '$.reserve') FROM photos WHERE account_id = $a"), (string?)check.Scalar("SELECT json_extract(saved, '$.animal') FROM photos WHERE account_id = $a")));
    }

    [Fact]
    public void TestAHuntersDeerHasNoSpeciesNameForTheGalleryAndItsFileFitsBothRacks()
    {
        Kill(A, 1, 1, Rabbit);    // the typical rack
        Kill(A, 2, 101, Rabbit);  // the non-typical rack
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Cerf mulet"), Jpeg(fill: 1)));
        var kept = state.ListShots(null).Single();
        Assert.Equal([1L, 2L], kept.Candidates.Select(c => c.Kill).Order());
        Assert.Null(Proposed(kept));  // both racks fit; none is proposed alone
        Assert.Null(state.AttachShot(kept.Id, null, true));
        using var con = state.Store.Open(A);
        Assert.Equal("mule_deer", (string?)con.Scalar("SELECT json_extract(saved, '$.species') FROM photos WHERE account_id = $a"));
        Assert.Equal("Cerf mulet", (string?)Assert.Single(Gallery(A))!["animal"]);  // two catalogue species: the uploader's text as stored, not a name the pages would translate
    }

    [Fact]
    public void TestANameTwoSpeciesShareStoresNoSpeciesAndFitsTheKillsOfBoth()
    {
        Kill(A, 1, 17, Rabbit);
        Kill(A, 2, 0, Rabbit);
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Machin"), Jpeg(fill: 1)));
        var kept = state.ListShots(null).Single();
        Assert.Equal([1L, 2L], kept.Candidates.Select(c => c.Kill).Order());
        Assert.Null(Proposed(kept));
        Assert.Null(state.AttachShot(kept.Id, null, true));
        using var con = state.Store.Open(A);
        Assert.Equal(DBNull.Value, con.Scalar("SELECT json_extract(saved, '$.species') FROM photos WHERE account_id = $a"));
        Assert.Equal("Machin", (string?)Assert.Single(Gallery(A))!["animal"]);
    }

    [Fact]
    public void TestAKillMatchesAFileByItsCatalogueCodeOrByTheCodeTheLocaleScriptsGiveItsName()
    {
        Kill(A, 1, 17, Rabbit);  // the catalogue's code is COTTONTAIL_RABBIT, the locale scripts' `cottontail` (its English name "Test Rabbit" is in them)
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Minilepre"), Jpeg(fill: 1)));
        Assert.Equal(1L, Proposed(state.ListShots(null).Single()));
        Assert.Contains("Test Wolf", state.SpeciesWithoutLocaleName());  // a catalogue species no script names is listed (the start logs them)
        Assert.DoesNotContain("Test Rabbit", state.SpeciesWithoutLocaleName());
    }

    [Fact]
    public void TestARowThatChangesBetweenTheListAndTheWriteIsSkippedAndNothingIsWrittenToIt()
    {
        Kill(A, 1, 17, Rabbit);
        using (var con = state.Store.Open(A))
            con.Exec("INSERT INTO local_shots (account_id, ts, sha256, name, state, size) VALUES ($a, 1, 'aa', ?, 'review', 3)", Name(Rabbit, FrenchRabbit));
        var judged = state.RepairShotNames(false, out _);
        Assert.Equal("""{"shots":1,"photos":0,"skipped":0,"applied":false}""", judged[^1]);
        state.ShotRepairBeforeWrite = () => { using var con = state.Store.Open(A); con.Exec("UPDATE local_shots SET state = 'removed' WHERE account_id = $a AND sha256 = 'aa'"); };  // a reject by the live server
        var lines = state.RepairShotNames(true, out var skipped);
        Assert.Equal(1, skipped);
        Assert.Equal("""{"shots":0,"photos":0,"skipped":1,"applied":true}""", lines[^1]);
        Assert.Contains("\"skipped\"", lines[0]);
        using var check = state.Store.Open(A);
        Assert.Equal((Name(Rabbit, FrenchRabbit), "removed", DBNull.Value), ((string)check.Rows("SELECT name, state, proposed FROM local_shots WHERE sha256 = 'aa'")[0][0], (string)check.Rows("SELECT name, state, proposed FROM local_shots WHERE sha256 = 'aa'")[0][1], check.Rows("SELECT proposed FROM local_shots WHERE sha256 = 'aa'")[0][0]));
    }

    [Fact]
    public void TestAFileNamedInItalianOrRussianWithItsReserveInThatLanguageIsProposedForTheKill()
    {
        Kill(A, 1, 17, Rabbit);  // the test reserve is the server's reserve 2
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Minilepre", reserve: "Riserva di Prova"), Jpeg(fill: 1)));
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Кролик", reserve: "Тестовый заповедник"), Jpeg(fill: 2)));
        Assert.Equal((200, "review"), Send(A, Name(Rabbit, "Test Rabbit", reserve: "Altra Riserva"), Jpeg(fill: 3)));  // another reserve (3): no kill
        Assert.Equal([1L, 1L, null], state.ListShots(null).Select(Proposed));
    }

    static string Garbled(string text, int codePage) => System.Text.CodePagesEncodingProvider.Instance.GetEncoding(codePage)!.GetString(System.Text.Encoding.UTF8.GetBytes(text));

    [Fact]
    public void TestANameTheGameWroteOnACyrillicOrCentralEuropeanCodePageIsRepairedAndACorrectOneIsNot()
    {
        foreach (var (right, page) in new[] { ("Дикий кабан", 1251), ("Тестовый заповедник", 1251), ("Żubr łąkowy", 1250), ("Łoś szlachetny", 1250), ("Şahin", 1254), ("Élan", 1252) })
        {
            var garbled = Garbled(right, page);
            Assert.NotEqual(right, garbled);
            Assert.Equal(right, State.RepairShotName(garbled));
            Assert.Equal(right, State.RepairStoredName(garbled));
        }
        foreach (var right in new[] { "Дикий кабан", "Żubr łąkowy", "Cerf élaphe", "Cervo Rosso", "Şahin", "Fagiano", "Wild Boar", "Р", "" })
            Assert.Equal(right, State.RepairShotName(right));
        Assert.Equal("РДѕ€", State.RepairShotName("РДѕ€"));  // encodes in no code page as UTF-8 text: as it is
    }

    [Fact]
    public void TestAFileWithARussianGarbledNameIsProposedForTheKillAndTheAdminRepairDoesTheSameForAStoredOne()
    {
        Kill(A, 1, 17, Rabbit);
        var garbled = Name(Rabbit, Garbled("Кролик", 1251));
        Assert.Equal((200, "review"), Send(A, garbled, Jpeg(fill: 1)));
        Assert.Equal(1L, Proposed(state.ListShots(null).Single()));
        Assert.Equal(Name(Rabbit, "Кролик"), state.ListShots(null).Single().Name);

        using (var con = state.Store.Open(A))  // a file stored before the repair, with no proposed kill
            con.Exec("INSERT INTO local_shots (account_id, ts, sha256, name, state, size) VALUES ($a, 1, 'bb', ?, 'review', 3)", garbled);
        var dry = state.RepairShotNames(false, out _);
        Assert.Equal(2, dry.Count);
        Assert.Contains("\"to\":\"" + Name(Rabbit, "Кролик") + "\"", dry[0], StringComparison.Ordinal);
        Assert.Contains("\"proposed\":{\"from\":null,\"to\":1}", dry[0]);
        Assert.Equal(dry, state.RepairShotNames(false, out _));
        using (var con = state.Store.Open(A))
            Assert.Equal(garbled, (string)con.Scalar("SELECT name FROM local_shots WHERE sha256 = 'bb'")!);  // the dry run wrote nothing
        Assert.Equal(dry.Count, state.RepairShotNames(true, out _).Count);
        Assert.Equal(["""{"shots":0,"photos":0,"skipped":0,"applied":true}"""], state.RepairShotNames(true, out _));
        Assert.Equal(["""{"shots":0,"photos":0,"skipped":0,"applied":false}"""], state.RepairShotNames(false, out _));
        Assert.Equal([1L, 1L], state.ListShots(null).Select(Proposed));
    }

    [Fact]
    public void TestTheAdminRepairFixesAnImportedPictureGarbledInCyrillicAndGivesItItsSpecies()
    {
        Assert.Equal((200, "review"), Send(A, Name(Dog, "Chien"), Jpeg(fill: 1)));
        Assert.Null(ApproveGallery());
        using (var con = state.Store.Open(A))
            con.Exec("UPDATE photos SET saved = json_remove(json_set(saved, '$.animal', ?, '$.reserve', ?), '$.species') WHERE account_id = $a", Garbled("Кролик", 1251), Garbled("Тестовый заповедник", 1251));
        var dry = state.RepairShotNames(false, out _);
        Assert.Equal(["""{"shots":0,"photos":1,"skipped":0,"applied":false}"""], dry[^1..]);
        Assert.Equal(dry, state.RepairShotNames(true, out _).Select(l => l.Replace("\"applied\":true", "\"applied\":false")).ToList());
        using (var con = state.Store.Open(A))
            Assert.Equal(("Кролик", "Тестовый заповедник", "cottontail"), ((string?)con.Scalar("SELECT json_extract(saved, '$.animal') FROM photos WHERE account_id = $a"), (string?)con.Scalar("SELECT json_extract(saved, '$.reserve') FROM photos WHERE account_id = $a"), (string?)con.Scalar("SELECT json_extract(saved, '$.species') FROM photos WHERE account_id = $a")));
        Assert.Equal(["""{"shots":0,"photos":0,"skipped":0,"applied":true}"""], state.RepairShotNames(true, out _));
    }

    [Fact]
    public void TestAnUploadWhoseGarbleHoldsAControlCharacterIsAcceptedAndRepaired()
    {
        foreach (var (right, page, fill) in new[] { ("Łoś", 1250, (byte)1), ("Иволга", 1251, (byte)2) })
            Assert.Equal((200, "review"), Send(A, Name(Rabbit, Garbled(right, page)), Jpeg(fill: fill)));
        Assert.Equal([Name(Rabbit, "Łoś"), Name(Rabbit, "Иволга")], state.ListShots(null).Select(r => r.Name));
    }

    [Fact]
    public async Task TestAShotSentDuringARestoreOfTheAccountIsAnsweredBusyAtOnce()
    {
        Kill(A, 1, 17, Rabbit);
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var restore = new Thread(() =>
        {
            using var one = state.RestoreLock(A).Enter();
            held.Set();
            release.Wait();
        });
        restore.Start();
        held.Wait(TestContext.Current.CancellationToken);
        try
        {
            var (reply, body) = await Post(Name(Rabbit, "Test Rabbit"), Jpeg()).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.Equal((429, "busy"), (reply.Status, (string?)body["status"]));
        }
        finally
        {
            release.Set();
            restore.Join();
        }
        Assert.Equal(200, (await Post(Name(Rabbit, "Test Rabbit"), Jpeg())).Reply.Status);
    }
}
