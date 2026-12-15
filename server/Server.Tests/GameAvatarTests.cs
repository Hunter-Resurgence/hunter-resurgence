using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The thumbnail of the game's look-at-self picture (`photo_type` 9, 242 x 242) becomes the player's avatar (#1782): the in-game picture is a second own picture next to the imported one, the newest replaces the older one
/// at most once in <see cref="State.GameAvatarEvery"/>, `face` and `gender` stay, and `admin avatars --from-game` and `admin avatar reset` act on the stored pictures. Invented list: 1000000, 1000002 (male) and 1000009 (female).</summary>
public class GameAvatarTests : StateTestBase
{
    const long Player = 50;

    public GameAvatarTests()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false,
            avatars: (JsonArray)JsonNode.Parse("""[{"id": 1000000, "url": "https://avatar.test/256/1000000.png", "gender": "m"}, {"id": 1000002, "url": "https://avatar.test/256/1000002.png", "gender": "m"}, {"id": 1000009, "url": "https://avatar.test/256/1000009.png", "gender": "f"}]""")!);
        state.CreateAccount(Player, "a");
        state.NoteLaunch(Player, "start=100&reserve=2"u8.ToArray());
    }

    string Photos(long account) => Path.Combine(tmp, "photos", account.ToString());

    JsonObject AccountOf(long account) => state.Store.AccountJson(account);

    string Url(long account) => (string)AccountOf(account)["avatar_url"]!;

    string[] GameFiles(long account) => Directory.Exists(Photos(account)) ? [.. Directory.GetFiles(Photos(account), "avatar-game-*").Select(f => Path.GetFileName(f)).Order()] : [];

    /// <summary>The game asks for a photo of this type and uploads the picture and then the thumbnail (a 256 x 341 picture, a thumbnail of `size` pixels); the id of the photo.</summary>
    long Take(long account, long hash, long type = 9, int size = 242, bool thumbnail = true, long? as_ = null)
    {
        var update = Reply(state.HeartbeatReply(account, Events(O($$"""{"event": 4, "hash": {{hash}}, "photo_type": {{type}}, "individual": 99}"""))))["updates"]!.AsArray().Single(u => (int)u!["update"]! == 11)!;
        var query = (string)update["url"]!;
        Assert.Equal(200, state.UploadReply(account, new Uri(query).Query.TrimStart('?'), PhotoJpeg(256, 341, (byte)hash)).Status);
        if (thumbnail)
            Assert.Equal(200, state.UploadReply(account, new Uri((string)update["thumb_url"]!).Query.TrimStart('?'), PhotoJpeg(size, size, (byte)hash)).Status);
        return long.Parse(System.Web.HttpUtility.ParseQueryString(new Uri(query).Query)["upload_id"]!);
    }

    static byte[] Thumb(int fill) => PhotoJpeg(242, 242, (byte)fill);

    void Age(long account) => File.SetLastWriteTimeUtc(Directory.GetFiles(Photos(account), "avatar-game-*").Single(), DateTime.UtcNow - State.GameAvatarEvery - TimeSpan.FromMinutes(1));

    void Set(long account, long face, long gender)
    {
        using var con = state.Store.Open();
        con.Exec("UPDATE accounts SET account = json_set(account, '$.face', ?, '$.gender', ?) WHERE id = ?", face, gender, account);
    }

    [Fact]
    public void ALookAtSelfPictureBecomesTheAvatarAndKeepsTheHeadAndTheBody()
    {
        Set(Player, 1000009, 0);
        var photo = Take(Player, 1);
        Assert.Equal($"{BASE}/photos/{Player}/avatar-game-{photo}.jpg", Url(Player));
        Assert.Equal(Thumb(1), File.ReadAllBytes(Path.Combine(Photos(Player), $"avatar-game-{photo}.jpg")));  // the 242 x 242 thumbnail, not the 256 x 341 picture
        Assert.Equal((1000009L, 0L), ((long)AccountOf(Player)["face"]!, (long)AccountOf(Player)["gender"]!));
        var choices = state.AvatarChoices(Player, "https://site.test");
        Assert.Equal($"https://site.test/photos/{Player}/avatar-game-{photo}.jpg", (string)choices["current"]!);
        Assert.Equal((string)choices["current"]!, (string)choices["ingame"]!);
        Assert.NotNull(choices["ingame_ts"]);
        Assert.Null(choices["imported"]);
        Assert.True((bool)choices["own"]!);
        Assert.Equal((string)choices["current"]!, state.AvatarUrl(Player, "https://site.test"));  // what the boards, the profile and the friends show
        var (status, _, shared) = state.WebPhoto($"{Player}/avatar-game-{photo}.jpg", null);  // anyone's, signed out too
        Assert.Equal((200, true), (status, shared));
        state.MigrateAvatars();  // the start-up steps leave the picture's address as it is
        state.MigrateListedAvatarUrls();
        state.MigrateAvatarGenders();
        Assert.Equal($"{BASE}/photos/{Player}/avatar-game-{photo}.jpg", Url(Player));
    }

    [Fact]
    public void TheListedAvatarsAndBothPicturesCanBeChosenAgain()
    {
        File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(Photos(Player)).FullName, State.ImportedAvatar), [1]);
        Assert.False(state.SetAvatar(Player, null, game: true));  // no in-game picture yet
        var photo = Take(Player, 1);
        Assert.True(state.SetAvatar(Player, 1000002));
        Assert.Equal($"{BASE}/media/avatar/256/1000002.png", Url(Player));
        Assert.False((bool)state.AvatarChoices(Player, "https://site.test")["own"]!);
        Assert.True(state.SetAvatar(Player, null, game: true));
        Assert.Equal($"{BASE}/photos/{Player}/avatar-game-{photo}.jpg", Url(Player));
        Assert.True(state.SetAvatar(Player, null));  // the backup's picture is a second choice, not replaced
        Assert.Equal($"{BASE}/photos/{Player}/{State.ImportedAvatar}", Url(Player));
        var choices = state.AvatarChoices(Player, "https://site.test");
        Assert.Equal($"https://site.test/photos/{Player}/{State.ImportedAvatar}", (string)choices["imported"]!);
        Assert.NotEqual((string)choices["imported"]!, (string)choices["ingame"]!);
        Assert.True((bool)choices["own"]!);
    }

    [Fact]
    public void ASecondPictureWithinTheRateLimitLeavesTheAvatarAndALaterOneReplacesTheFirst()
    {
        var first = Take(Player, 1);
        var second = Take(Player, 2);
        Assert.Equal([$"avatar-game-{first}.jpg"], GameFiles(Player));  // stored as a photo, no avatar change
        Assert.Equal($"{BASE}/photos/{Player}/avatar-game-{first}.jpg", Url(Player));
        Assert.True(File.Exists(Path.Combine(Photos(Player), $"{second}-9-{PhotoToken(second)}-thumb.jpg")));
        Age(Player);
        var third = Take(Player, 3);
        Assert.Equal([$"avatar-game-{third}.jpg"], GameFiles(Player));  // the newest replaces the account's own picture
        Assert.Equal($"{BASE}/photos/{Player}/avatar-game-{third}.jpg", Url(Player));
        Assert.Equal(Thumb(3), File.ReadAllBytes(Path.Combine(Photos(Player), $"avatar-game-{third}.jpg")));
    }

    string PhotoToken(long photo) => state.PhotoName(Player, photo, "9").Split('-')[2][..32];

    [Fact]
    public void OnlyTheThumbnailOfALookAtSelfPictureOfThatSizeCounts()
    {
        Take(Player, 1, thumbnail: false);  // the picture alone
        Take(Player, 2, type: 1);  // a camera photo
        Take(Player, 3, size: 256);  // another size
        Assert.Empty(GameFiles(Player));
        Assert.Equal($"{BASE}/media/avatar/256/1000000.png", Url(Player));
        Take(Player, 4);
        Assert.Single(GameFiles(Player));
    }

    [Fact]
    public void ThePictureIsServedToOthersOnlyWhileItIsTheAvatarAndToItsOwnerAlways()
    {
        var photo = Take(Player, 1);
        var name = $"{Player}/avatar-game-{photo}.jpg";
        Assert.NotNull(state.PhotoBytes($"/photos/{name}"));  // the game's host
        Assert.True(state.SetAvatar(Player, 1000002));  // the player switches to a listed avatar
        Assert.Null(state.PhotoBytes($"/photos/{name}"));
        Assert.Equal(401, state.WebPhoto(name, null).Status);
        Assert.Equal(404, state.WebPhoto(name, ME).Status);
        var (owned, file, kept) = state.WebPhoto(name, Player);  // the settings page of the owner
        Assert.Equal((200, false), (owned, kept));
        Assert.NotNull(file);
        Assert.NotNull(state.PhotoBytes($"/photos/{name}", Player));
        Assert.True(state.SetAvatar(Player, null, game: true));  // chosen again: public again
        Assert.NotNull(state.PhotoBytes($"/photos/{name}"));
        var (again, _, open) = state.WebPhoto(name, null);
        Assert.Equal((200, true), (again, open));
    }

    [Fact]
    public void ALateThumbnailOfAnOlderPictureLeavesTheAvatar()
    {
        var older = Take(Player, 1, thumbnail: false);
        var newer = Take(Player, 2);
        Age(Player);
        Assert.Equal(200, state.UploadReply(Player, $"uploadType=resumable&upload_id={older}&part=thumb", Thumb(1)).Status);  // the first photo's thumbnail, retried late
        Assert.Equal([$"avatar-game-{newer}.jpg"], GameFiles(Player));
        Assert.Equal($"{BASE}/photos/{Player}/avatar-game-{newer}.jpg", Url(Player));
    }

    [Fact]
    public void ABannedAccountsPictureIsNotServed()
    {
        var photo = Take(Player, 1);
        var name = $"{Player}/avatar-game-{photo}.jpg";
        Assert.NotNull(state.PhotoBytes($"/photos/{name}"));
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE id = ?", Player);
        Assert.Null(state.PhotoBytes($"/photos/{name}"));  // the game's host
        Assert.Equal(401, state.WebPhoto(name, null).Status);  // the website's: no longer the open link it was
        Assert.Equal(404, state.WebPhoto(name, ME).Status);
    }

    [Fact]
    public void TheBackfillDryRunCountsAndTheApplyTouchesOnlyAListedAvatarOfAnAccountThatIsNotBanned()
    {
        foreach (var id in new long[] { 51, 52, 53, 54 })
        {
            state.CreateAccount(id, $"p{id}");
            state.NoteLaunch(id, "start=100&reserve=2"u8.ToArray());
        }
        long own = Take(Player, 1), listed = Take(51, 2);
        Take(52, 3);
        Take(53, 4, thumbnail: false);  // no thumbnail: no picture
        Take(54, 5);
        // the pictures were adopted as they were taken: set the state a backfill finds, the avatars from before the feature
        foreach (var id in new long[] { Player, 51, 52, 54 })
        {
            Directory.GetFiles(Photos(id), "avatar-game-*").ToList().ForEach(File.Delete);
            state.SetAvatar(id, 1000000);
        }
        Assert.True(state.SetAvatar(51, 1000002));  // a listed avatar the player chose
        File.WriteAllBytes(Path.Combine(Photos(54), State.ImportedAvatar), [1]);
        Assert.True(state.SetAvatar(54, null));  // an imported picture
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE id = ?", 52L);
        const string Counts = "4 took a picture, 1 keep their own picture, 1 banned or locked left alone";
        var dry = state.BackfillGameAvatars(null, apply: false);
        Assert.Equal(["50 a would set the picture of photo " + own, "51 p51 would set the picture of photo " + listed, "would set: 2 account(s) with a listed avatar; " + Counts], dry);
        Assert.Empty(GameFiles(Player));
        Assert.Equal($"{BASE}/media/avatar/256/1000000.png", Url(Player));  // nothing written
        Assert.Equal(["50 a set the picture of photo " + own, "51 p51 set the picture of photo " + listed, "set: 2 account(s) with a listed avatar; " + Counts], state.BackfillGameAvatars(null, apply: true));
        Assert.Equal($"{BASE}/photos/{Player}/avatar-game-{own}.jpg", Url(Player));
        Assert.Equal($"{BASE}/photos/51/avatar-game-{listed}.jpg", Url(51));  // the listed avatar's choice gives way; its head stays
        Assert.Equal(1000002L, (long)AccountOf(51)["face"]!);
        Assert.Equal($"{BASE}/photos/54/{State.ImportedAvatar}", Url(54));  // the imported picture stays
        Assert.Equal($"{BASE}/media/avatar/256/1000000.png", Url(52));
        Assert.Empty(GameFiles(52));
        Assert.Empty(GameFiles(54));
        Assert.Equal(["set: 0 account(s) with a listed avatar; 4 took a picture, 3 keep their own picture, 1 banned or locked left alone"], state.BackfillGameAvatars(null, apply: true));  // a second run changes nothing
        Assert.True(state.SetAvatar(Player, 1000000));  // the player switches back to a listed avatar
        Assert.Equal(["would set: 0 account(s) with a listed avatar; 1 took a picture, 1 keep their own picture, 0 banned or locked left alone"], state.BackfillGameAvatars(Player, apply: false));  // one account only: his choice stays
    }

    [Fact]
    public void AResetGivesTheDefaultAvatarBackAndRemovesThePicturesSoABackfillDoesNotRestoreThem()
    {
        Set(Player, 1000009, 0);
        File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(Photos(Player)).FullName, State.ImportedAvatar), [1]);
        Take(Player, 1);
        Assert.StartsWith($"{Player} a: the default avatar again; 2 own picture(s) and 1 look-at-self photo(s) removed", state.ResetAvatar(Player));
        Assert.Equal($"{BASE}/media/avatar/256/1000000.png", Url(Player));
        Assert.Equal((1000009L, 0L), ((long)AccountOf(Player)["face"]!, (long)AccountOf(Player)["gender"]!));  // the body stays
        var choices = state.AvatarChoices(Player, "https://site.test");
        Assert.Null(choices["imported"]);
        Assert.Null(choices["ingame"]);
        Assert.False(state.SetAvatar(Player, null, game: true));
        Assert.Equal(["avatar-reset"], Directory.GetFiles(Photos(Player)).Select(Path.GetFileName));  // the look-at-self picture and its thumbnail are gone too; the marker stays
        Assert.StartsWith("set: 0 account(s)", state.BackfillGameAvatars(null, apply: true).Last());
    }

    [Fact]
    public void AResetStillWorksWhenAPhotoWasAskedForAndNothingWasUploaded()
    {
        state.HeartbeatReply(Player, Events(O("""{"event": 4, "hash": 1, "photo_type": 9, "individual": 99}""")));  // a row and an upload link, no folder
        Assert.False(Directory.Exists(Photos(Player)));
        Assert.StartsWith($"{Player} a: the default avatar again; 0 own picture(s) and 1 look-at-self photo(s) removed", state.ResetAvatar(Player));
        Assert.Equal(["avatar-reset"], Directory.GetFiles(Photos(Player)).Select(Path.GetFileName));
    }

    [Fact]
    public void ADeletedPhotoWhosePictureNeverArrivedLosesItsThumbnailEvenAfterTheAccountChangedItsId()
    {
        var photo = Take(Player, 1);
        using (var con = state.Store.Open(Player))
            con.Exec("UPDATE photos SET file = NULL WHERE account_id = $a");
        File.Delete(Path.Combine(Photos(Player), state.PhotoName(Player, photo, "9")));
        File.Delete(Path.Combine(Photos(Player), $"avatar-game-{photo}.jpg"));
        var neighbours = new[] { $"{photo}1-9-{new string('a', 32)}-thumb.jpg", $"{photo}-2-{new string('a', 32)}-thumb.jpg" };  // another photo's (id 1x, type 2) files stay
        foreach (var n in neighbours)
            File.WriteAllBytes(Path.Combine(Photos(Player), n), [1]);
        state.CreateAccount(99, "b");
        state.MovePhotos(Player, 99);  // a restore that adopts another user id keeps the names, and their token is the old id's
        using (var con = state.Store.Open(Player))
            con.Exec("UPDATE photos SET account_id = 99 WHERE account_id = $a");
        Assert.True(state.DeletePhoto(99, photo));
        Assert.Equal(neighbours.Order(), Directory.GetFiles(Photos(99)).Select(f => Path.GetFileName(f)).Order());
    }

    [Fact]
    public void AResetAlsoRemovesTheThumbnailOfAPictureThatNeverArrived()
    {
        var photo = Take(Player, 1);
        using (var con = state.Store.Open(Player))
            con.Exec("UPDATE photos SET file = NULL WHERE account_id = $a");  // the picture was refused (daily cap, free space) after the thumbnail was adopted
        File.Delete(Path.Combine(Photos(Player), state.PhotoName(Player, photo, "9")));
        Assert.Contains(Directory.GetFiles(Photos(Player)), f => f.EndsWith("-thumb.jpg"));
        state.ResetAvatar(Player);
        Assert.Equal(["avatar-reset"], Directory.GetFiles(Photos(Player)).Select(Path.GetFileName));
    }
}
