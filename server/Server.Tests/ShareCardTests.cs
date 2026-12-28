using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using SkiaSharp;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The share link of a trophy shot with the owner's harvest card drawn on it (#1962). The player, the kill and the pictures are invented.</summary>
[Collection("CardDraws")]  // takes HarvestCardPainter's process-wide draw turns and counts its waiters: TrophyFeedTests draws cards too
public class ShareCardTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    static readonly Facts Boxed = Fixtures.FactsNotJudgingAmmo("""{"format": 1, "reserves": [{"id": 2, "name": "Test Reserve", "map": [-10000, 4000, -6000, 8000]}]}""");
    Loopback server = null!;
    readonly MemoryPhotoStore memory = new();  // under the name list the server runs with: a test that counts the store's listings sees what a bucket would be asked

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false, facts: Boxed) { Photos = new KnownNamesPhotoStore(memory) };
        state.NoteLaunch(ME, "start=101&reserve=2&oauth_access_token=x"u8.ToArray());
        Hb([O("""{"event": 7, "individual": 81, "species": 1, "gender": 0, "weight_grams": 64350, "texture": 0}"""),
            O("""{"event": 1, "individual": 81, "distance_cms": 8250, "organ1": 17, "organ2": 8388610, "weapon_id": 5, "ammunition_id": 10, "scope_id": 2, "pose": 2, "animal_state": 3, "player_x": -9000, "player_z": 5000, "x": -8000, "z": 6000}"""),
            O("""{"event": 3, "individual": 81, "extended_species": 1, "antlers_seed": 20817, "base_texture": "b.dds", "fur_texture": "", "scale": 0.9, "antlers_score_percentage": 0.25, "trophy_integrity": 91250, "harvest_value": 70250, "wound_time": 4500}""")]);
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override async ValueTask StopServersAsync() => await server.DisposeAsync();

    /// <summary>A plain light-grey 1600 x 900 picture: the card's dark box is easy to find on it.</summary>
    static byte[] Picture()
    {
        using var bitmap = new SKBitmap(1600, 900);
        bitmap.Erase(new SKColor(200, 200, 200));
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(SKEncodedImageFormat.Jpeg, 90).ToArray();
    }

    /// <summary>A photo of the player: a trophy shot of the kill (or, without `kill`, one with none), its file stored as `bytes`.</summary>
    long Photo(byte[] bytes, bool kill = true, bool restored = false)
    {
        using var con = state.Store.Open(ME);
        var id = con.Insert("INSERT INTO photos (account_id, hash, photo_type, ts, kill_id, saved) VALUES ($a, 1, 2, 1, ?, ?)", kill ? 1L : null, restored ? """{"animal": "Test Deer", "label": "1"}""" : null);
        var file = state.PhotoName(ME, id, "2");
        con.Exec("UPDATE photos SET file = ? WHERE account_id = $a AND id = ?", file, id);
        state.Photos.Write(ME, file, bytes);
        return id;
    }

    Task<Reply> Get(string path) => server.SendAsync("GET", "web.test", path, []);

    /// <summary>Asks for the card of <paramref name="link"/> as its route does, without the network: the call has taken its place in the row (or joined the fill it finds) when it returns, while a request comes as late as a loaded PC serves it.</summary>
    Task<State.CardReply> Ask(string link) => state.CardPictureAsync(ME, Path.GetFileName(link));

    /// <summary>The owner's gallery page as the website's route builds it (the fixture's account is the local one, which no handle route lists).</summary>
    JsonArray Rows(string? lang = null) => state.PublicGallery(ME, 1, "https://web.test", ME, lang)["rows"]!.AsArray();

    string? CardLink(long photo, string? lang = null) =>
        Rows(lang).Single(r => (long)r!["id"]! == photo)!["cardShare"] is { } link ? new Uri((string)link!).AbsolutePath : null;

    string[] Copies() => [.. memory.List(-ME, "card-").Select(p => p.Name)];  // the copies are in a folder of their own (State.CardFolder)

    string CardName(long photo, string lang = "en", string settings = "00000000")
    {
        using var con = state.Store.Open(ME);
        var file = (string)con.Scalar("SELECT file FROM photos WHERE account_id = $a AND id = ?", photo)!;
        return $"card-{photo}-" + Convert.ToHexStringLower(HMACSHA256.HashData(state.Store.JwtKey, Encoding.UTF8.GetBytes($"photo-card:{ME}/{file}")))[..32] + $"-{lang}-{settings}.jpg";
    }

    static SKColor PixelAt(byte[] jpeg, int x, int y)
    {
        using var bitmap = SKBitmap.Decode(jpeg);
        return bitmap.GetPixel(x * bitmap.Width / 1600, y * bitmap.Height / 900);
    }

    [Fact]
    public async Task TheCardLinkOpensSignedOutAsTheSamePictureWithTheCardDrawnInAndTheStoredOriginalIsNeverChanged()
    {
        var original = Picture();
        var photo = Photo(original);
        var link = CardLink(photo);
        Assert.Matches($@"\A/photos/{ME}/card-\d+-[0-9a-f]{{32}}-en-[0-9a-f]{{8}}\.jpg\z", link);
        var reply = await Get(link!);
        Assert.Equal(200, reply.Status);
        Assert.Contains(("Content-Type", "image/jpeg"), reply.Headers);
        Assert.Contains(("Cache-Control", "public, max-age=14400"), reply.Headers);
        Assert.InRange(PixelAt(reply.Body, 800, 100).Red, 198, 202);  // the picture is there away from the card
        Assert.True(PixelAt(reply.Body, 60, 8).Red < 120, "the default card, a band across the top, darkens the picture there");
        Assert.Equal(original, state.Photos.Read(ME, Stored(photo)));
    }

    string Stored(long photo)
    {
        using var con = state.Store.Open(ME);
        return (string)con.Scalar("SELECT file FROM photos WHERE account_id = $a AND id = ?", photo)!;
    }

    [Fact]
    public async Task APictureWithNoKillHasNoCardLinkAndItsCardNameIs404()
    {
        var photo = Photo(Picture(), kill: false);
        Assert.Null(CardLink(photo));
        var moved = await Get($"/photos/{ME}/{CardName(photo)}");  // the name only the server can make, were it ever handed out: an old key goes to the current link, which is 404
        Assert.Equal(404, (await Get(moved.Headers.Single(h => h.Name == "Location").Value)).Status);
    }

    [Fact]
    public async Task AWrongNameDeletedPictureBannedOwnerOrDeletedAccountIs404()
    {
        var (gone, kept) = (Photo(Picture()), Photo(Picture()));
        var (goneLink, keptLink) = (CardLink(gone), CardLink(kept));
        Assert.Equal(404, (await Get($"/photos/{ME}/card-{kept}-{new string('0', 32)}-en-00000000.jpg")).Status);  // a valid-looking name nobody was given: the right picture, a MAC nobody made
        Assert.Equal(404, (await Get($"/photos/{ME}/{CardName(kept).Replace($"card-{kept}-", "card-99999-")}")).Status);  // a picture that is not there
        Assert.Equal(404, (await Get($"/photos/{ME}/card-zz.jpg")).Status);
        Assert.Equal(404, (await Get(keptLink!.Replace($"/photos/{ME}/", "/photos/8/"))).Status);  // another account's folder
        Assert.Equal(404, (await Get($"/photos/{ME}/{CardName(kept, lang: "xx")}")).Status);  // a language the server has no texts for
        Assert.Equal(200, (await Get(goneLink!)).Status);
        Assert.True(state.DeletePhoto(ME, gone));
        Assert.Equal(404, (await Get(goneLink!)).Status);
        Assert.Equal(200, (await Get(keptLink)).Status);
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE id = ?", ME);
        Assert.Equal(404, (await Get(keptLink)).Status);
    }

    [Fact]
    public async Task ADeletedAccountsCardLinkIs404AndItsCopiesGoWithIt()
    {
        var link = CardLink(Photo(Picture()));
        Assert.Equal(200, (await Get(link!)).Status);
        Assert.Single(Copies());
        Assert.True(new Uploads(state, tmp).Delete(ME));
        Assert.Equal(404, (await Get(link!)).Status);
        Assert.Empty(Copies());
    }

    [Fact]
    public async Task ACopyIsDrawnOnceAndReusedUntilThePictureIsDeletedAndNeverForAPictureWithoutACard()
    {
        var (photo, other) = (Photo(Picture()), Photo(Picture()));
        var (link, otherLink) = (CardLink(photo), CardLink(other));
        var first = (await Get(link!)).Body;
        var copy = Assert.Single(Copies());
        Assert.Matches($@"\Acard-{photo}-en-[0-9a-f]{{16}}-[0-9a-f]{{1,16}}\.jpg\z", copy);
        Assert.Equal(first, memory.Read(-ME, copy));
        memory.Write(-ME, copy, [1, 2, 3]);  // what is stored is what the next read gets: no second draw
        Assert.Equal([1, 2, 3], (await Get(link!)).Body);
        Assert.Equal(200, (await Get(otherLink!)).Status);
        Assert.Equal(2, Copies().Length);
        Assert.True(state.DeletePhoto(ME, photo));
        Assert.DoesNotContain(Copies(), c => c.StartsWith($"card-{photo}-"));  // only the other picture's copy is left
        Assert.Single(Copies());
        state.DropCardCopies(ME);
        Assert.Empty(Copies());
        Assert.NotNull(state.Photos.Read(ME, Stored(other)));  // the pictures themselves stay
    }

    [Fact]
    public async Task NewCardSettingsGiveANewLinkAndANewCardAndTheOldCopyGoes()
    {
        var photo = Photo(Picture());
        state.Store.SetHarvestCard(ME, HarvestCardSettings.Default with { Place = "free", X = 0, Y = 1, Layout = "column", Size = 0.0195 });
        var link = CardLink(photo);
        var bottomLeft = (await Get(link!)).Body;
        var copy = Assert.Single(Copies());
        state.Store.SetHarvestCard(ME, HarvestCardSettings.Default with { Place = "free", X = 1, Y = 0, Colors = new HarvestCardColors("#ffffff", "#000000", "#ff0000"), Opacity = 1 });
        var changed = CardLink(photo);
        Assert.NotEqual(link, changed);  // a chat that remembers the old link's picture asks again
        var moved = await Get(link!);  // and the old link goes to the new one, never to a card drawn for it
        Assert.Equal(302, moved.Status);
        Assert.Equal(changed, moved.Headers.Single(h => h.Name == "Location").Value);
        Assert.Contains(("Cache-Control", "no-store"), moved.Headers);  // the settings can come back to the old key: nobody keeps the redirect
        var topRight = (await Get(changed!)).Body;
        Assert.True(PixelAt(bottomLeft, 60, 860).Red < 120);
        Assert.InRange(PixelAt(topRight, 60, 860).Red, 198, 202);  // nothing bottom left any more
        Assert.True(PixelAt(topRight, 1560, 40).Red > 240, "the white box, top right");
        Assert.Single(Copies());  // the old copy was retired when the new one was stored
        Assert.DoesNotContain(copy, Copies());
    }

    [Fact]
    public async Task TheLinkCarriesTheLanguageOfTheRequestAndAnUnknownOneIsEnglish()
    {
        var photo = Photo(Picture());
        Assert.Contains("-fr-", CardLink(photo, "fr"));
        Assert.Contains("-pt-BR-", CardLink(photo, "pt_br"));
        Assert.Contains("-en-", CardLink(photo, "xx"));
        Assert.Contains("-en-", CardLink(photo));
    }

    [Fact]
    public async Task APictureTheServerCannotDrawOnIsServedAsItIsAndNothingIsStored()
    {
        var junk = new byte[] { 255, 216, 255, 224, 1, 2, 3 };  // a JPEG's first bytes and nothing it can decode
        var link = CardLink(Photo(junk));
        var reply = await Get(link!);
        Assert.Equal(200, reply.Status);
        Assert.Equal(junk, reply.Body);
        Assert.Contains(("Cache-Control", "no-store"), reply.Headers);  // under the card's name it is not the card: kept by nobody
        Assert.Empty(Copies());
    }

    [Fact]
    public async Task ACardLinkWithAQueryGoesToTheBareLink()
    {
        var link = CardLink(Photo(Picture()));
        var moved = await Get(link + "?n=2");
        Assert.Equal(301, moved.Status);
        Assert.Equal(link, moved.Headers.Single(h => h.Name == "Location").Value);
    }

    [Fact]
    public async Task EachLanguageKeepsItsOwnCopyAndSwitchingBetweenThemDrawsNothingAgain()
    {
        var photo = Photo(Picture());
        var (fr, en) = (CardLink(photo, "fr")!, CardLink(photo)!);
        Assert.Equal(200, (await Get(fr)).Status);
        var frCopy = Assert.Single(Copies());
        memory.Write(-ME, frCopy, [1, 2, 3]);
        Assert.Equal(200, (await Get(en)).Status);
        Assert.Equal(2, Copies().Length);
        Assert.Equal([1, 2, 3], (await Get(fr)).Body);  // the French copy stayed: a walk through the languages redraws nothing
        state.DropCardCopies(ME);
        Assert.Empty(Copies());
    }

    [Fact]
    public async Task AStoredCopyIsNotReadableByItsGuessableNameOnTheGameHost()
    {
        var photo = Photo(Picture());
        Assert.Equal(200, (await Get(CardLink(photo)!)).Status);
        var copy = Assert.Single(Copies());
        Assert.Null(state.PhotoBytes($"/photos/{ME}/{copy}", knownOnly: true));  // the folder of the copies is not the account's own
        Assert.Null(state.PhotoBytes($"/photos/{ME}/{copy}"));
        var named = await server.SendAsync("GET", "gameserver.test", $"/photos/{ME}/{copy}", []);  // the game host answers it as it does a name nobody stored: no picture
        Assert.DoesNotContain(("Content-Type", "image/jpeg"), named.Headers);
        Assert.Equal(404, (await Get($"/photos/{ME}/{copy}")).Status);  // nor on the website's host, signed out or not
    }

    [Fact]
    public async Task ARenameIsANewLinkAndANewCard()
    {
        var photo = Photo(Picture());
        var link = CardLink(photo);
        Assert.Equal(200, (await Get(link!)).Status);
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET handle = 'renamed' WHERE id = ?", ME);
        Assert.NotEqual(link, CardLink(photo));
        Assert.Equal(302, (await Get(link!)).Status);
    }

    /// <summary>The picture's JPEG with its frame header rewritten to another size (the decoder reads that header first).</summary>
    static byte[] Framed(byte[] jpeg, int width, int height)
    {
        var copy = (byte[])jpeg.Clone();
        for (var i = 2; i < copy.Length - 9; i++)
            if (copy[i] == 0xFF && copy[i + 1] is 0xC0 or 0xC2)
            {
                (copy[i + 5], copy[i + 6], copy[i + 7], copy[i + 8]) = ((byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width);
                return copy;
            }
        throw new InvalidOperationException("no frame header");
    }

    [Theory]
    [InlineData(13000, 100)]  // a side over 12000
    [InlineData(9000, 9000)]  // over 50 megapixels
    public async Task APictureOverTheDecodeLimitsIsServedAsItIsAndNothingIsStored(int width, int height)
    {
        var huge = Framed(Picture(), width, height);
        var reply = await Get(CardLink(Photo(huge))!);
        Assert.Equal(200, reply.Status);
        Assert.Equal(huge, reply.Body);
        Assert.Contains(("Cache-Control", "no-store"), reply.Headers);
        Assert.Empty(Copies());
    }

    [Fact]
    public async Task ALargePictureComesOutAtMostTwoThousandAndFortyEightPixelsOnItsLongestSide()
    {
        using var bitmap = new SKBitmap(4096, 2304);
        bitmap.Erase(new SKColor(200, 200, 200));
        using var image = SKImage.FromBitmap(bitmap);
        var reply = await Get(CardLink(Photo(image.Encode(SKEncodedImageFormat.Jpeg, 90).ToArray()))!);
        using var drawn = SKBitmap.Decode(reply.Body);
        Assert.Equal((2048, 1152), (drawn.Width, drawn.Height));
    }

    [Fact]
    public void CyrillicTextIsDrawnWithAFontThatHasItsGlyphs()
    {
        var (latin, cyrillic) = (HarvestCardPainter.Runs("Abc").Single().Face, HarvestCardPainter.Runs("Привет").Single().Face);
        Assert.NotEqual(latin, cyrillic);
        Assert.All("Привет", c => Assert.NotEqual((ushort)0, cyrillic.GetGlyph(c)));
        Assert.Equal(2, HarvestCardPainter.Runs("Abc Привет").Count());
    }

    /// <summary>Wait (for at most 10 s) until `done`.</summary>
    static async Task Until(Func<bool> done)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), "it did not happen");
            await Task.Delay(10);
        }
    }

    /// <summary>Both draw turns taken for the test, given back (and the limits set back) by Dispose.</summary>
    sealed class Turns : IDisposable
    {
        readonly (TimeSpan Wait, int Most) was = (HarvestCardPainter.WaitForADraw, HarvestCardPainter.MaxWaiting);

        public Turns()
        {
            HarvestCardPainter.Draws.Wait();
            HarvestCardPainter.Draws.Wait();
        }

        bool released;

        public void Release()
        {
            if (released) return;
            released = true;
            HarvestCardPainter.Draws.Release(2);
        }

        public void Dispose()
        {
            Release();
            (HarvestCardPainter.WaitForADraw, HarvestCardPainter.MaxWaiting) = was;
        }
    }

    [Fact]
    public async Task ADeleteOfAPictureRemovesItsCopiesOfEveryLanguageAndNoOthersAndAFailedDeleteCanBeTriedAgain()
    {
        var (a, b) = (Photo(Picture()), Photo(Picture()));
        var aLink = CardLink(a, "en")!;
        foreach (var link in new[] { aLink, CardLink(a, "fr")!, CardLink(b, "en")! })
            Assert.Equal(200, (await Get(link)).Status);
        Assert.Equal(3, Copies().Length);
        memory.Fail("Delete", new IOException("bucket down"));
        Assert.Throws<IOException>(() => state.DeletePhoto(ME, a));  // the copies go first: the row is still there
        Assert.Equal(200, (await Get(aLink)).Status);
        memory.Heal("Delete");
        Assert.True(state.DeletePhoto(ME, a));
        Assert.StartsWith($"card-{b}-", Assert.Single(Copies()));
        Assert.Equal(404, (await Get(aLink)).Status);
    }

    [Fact]
    public async Task ACopyThatCouldNotBeDeletedByADropIsNeverServedAndTheSameLinkDrawsAnewUnderTheNewToken()
    {
        var link = CardLink(Photo(Picture()))!;
        Assert.Equal(200, (await Get(link)).Status);
        var old = Assert.Single(Copies());
        memory.Fail("DeleteAccount", new IOException("bucket down"));
        Assert.Throws<IOException>(() => state.DropCardCopies(ME));  // the token is replaced, the old copy is still in the folder
        memory.Heal("DeleteAccount");
        Assert.Equal([old], Copies());
        var reads = memory.Calls("Read");
        memory.Fail("Write", new IOException("bucket down"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Get(link));  // HTTP 500: the old copy is not served: the draw is tried, and fails
        Assert.True(memory.Calls("Read") > reads);
        memory.Heal("Write");
        Assert.Equal(200, (await Get(link)).Status);
        Assert.NotEqual(old, Assert.Single(Copies()));  // the new copy stored under the new token took the old one with it
    }

    [Fact]
    public async Task ADrawWhoseCopyWasBeingWrittenWhenAnotherProcessReplacedTheTokenDeletesItAndAnswers503()
    {
        var link = CardLink(Photo(Picture()))!;
        var gate = memory.Hold("Write");
        var writes = memory.Calls("Write");
        var pending = Get(link);
        await Until(() => memory.Calls("Write") == writes + 1);
        state.Store.RotateCardToken(ME);  // what `admin card-copies` does first, in its own process: the sweep that follows may have listed the folder already
        gate.Set();
        var reply = await pending;
        Assert.Equal(503, reply.Status);
        Assert.Empty(Copies());
    }

    [Fact]
    public async Task ADrawWhoseCopyWasBeingWrittenWhenTheAccountOrThePictureWentDeletesIt()
    {
        var (a, b) = (Photo(Picture()), Photo(Picture()));
        var gate = memory.Hold("Write");
        var writes = memory.Calls("Write");
        var pending = Get(CardLink(a)!);
        await Until(() => memory.Calls("Write") == writes + 1);
        using (var con = state.Store.Open(ME))
            con.Exec("DELETE FROM photos WHERE account_id = $a AND id = ?", a);  // a restore's replace, a delete in another process
        gate.Set();
        Assert.Equal(503, (await pending).Status);
        Assert.Empty(Copies());
        Assert.Equal(200, (await Get(CardLink(b)!)).Status);
    }

    [Fact]
    public void AnAccountOfIdZeroHasNoCardFolderAndNoDropTouchesItsPictures()
    {
        memory.Write(0, "9-2.jpg", [1]);  // an original of account 0 (a backup's user id can be 0)
        Assert.Equal(0, state.DropCardCopies(0));
        Assert.Equal(0, state.DropCardCopies(-5));
        Assert.NotNull(memory.Read(0, "9-2.jpg"));
    }

    [Fact]
    public async Task ChangingTheRenderedInputsOverAndOverKeepsOneCopyAPictureAndLanguage()
    {
        var photo = Photo(Picture());
        var settings = new[] { ("free", 1.0, 0.0), ("free", 1.0, 1.0), ("band", 0.0, 0.0), ("band", 0.0, 1.0), ("free", 0.0, 0.0), ("free", 0.0, 1.0) };
        for (var i = 0; i < 12; i++)
        {
            switch (i % 4)
            {
                case 0: state.Store.SetUsesImperial(ME, i % 8 == 0); break;
                case 1: state.Store.SetTimeZone(ME, $"Etc/GMT+{i}"); break;  // a zone name of the right shape: the list of zones is not bounded by the server
                case 2: state.Store.SetDateFormat(ME, Store.DateFormats[i % 3]); break;
                default: state.Store.SetHarvestCard(ME, HarvestCardSettings.Default with { Place = settings[i / 2 % 6].Item1, X = settings[i / 2 % 6].Item2, Y = settings[i / 2 % 6].Item3 }); break;
            }
            using (var con = state.Store.Open())
                con.Exec("UPDATE accounts SET handle = ? WHERE id = ?", $"renamed{i}", ME);
            Assert.Equal(200, (await Get(CardLink(photo)!)).Status);
            Assert.Single(Copies());  // the copy of the key before went when this one was stored
        }
        Assert.Equal(200, (await Get(CardLink(photo, "fr")!)).Status);
        Assert.Equal(2, Copies().Length);  // one a language
    }

    [Fact]
    public async Task ADrawThatWaitedForItsTurnKeepsTheInputsItsKeyWasMadeFromAndTheLinkOfTheNewInputsDrawsItsOwn()
    {
        var photo = Photo(Picture());
        var old = CardLink(photo)!;
        Task<State.CardReply> pending;
        using (var turns = new Turns())
        {
            pending = Ask(old);
            Assert.Equal(1, HarvestCardPainter.Waiting);
            using (var con = state.Store.Open())
                con.Exec("UPDATE accounts SET handle = 'someone-else' WHERE id = ?", ME);  // while it waits
            turns.Release();
        }
        Assert.Equal(200, (await pending).Status);
        var copy = Assert.Single(Copies());
        Assert.Contains(old.Split('-')[^1][..8], copy);  // named by the key of the inputs it was drawn from: the old handle's
        Assert.Equal(302, (await Get(old)).Status);
        Assert.Equal(200, (await Get(CardLink(photo)!)).Status);
        Assert.Single(Copies());  // the new card replaced it
    }

    [Fact]
    public async Task ARescoreThatCommittedStopsTheOldCardsBeingServedEvenWhenTheSweepFails()
    {
        var link = CardLink(Photo(Picture()))!;
        var first = (await Get(link)).Body;
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE harvests SET body = json_set(body, '$.score', 1.5) WHERE account_id = $a");
        memory.Fail("DeleteAccount", new IOException("bucket down"));
        var done = state.Rescore(ME, dryRun: false);  // the sweep fails after the commit, and so would a stop between the two
        Assert.NotEmpty(done.Single().Harvests);
        memory.Heal("DeleteAccount");
        var old = Assert.Single(Copies());  // the old copy is still in the store...
        var again = await Get(link);
        Assert.Equal(200, again.Status);
        Assert.NotEqual(old, Assert.Single(Copies()));  // ...and was not asked for: the card was drawn anew, and the old copy retired
    }

    [Fact]
    public async Task ACardLinkWithLeadingZerosInTheAccountIs404SignedOut()
    {
        var link = CardLink(Photo(Picture()))!;
        Assert.Equal(404, (await Get(link.Replace($"/photos/{ME}/", $"/photos/0{ME}/"))).Status);
    }

    [Fact]
    public void TheStoreListsTheCardFoldersOfAccountsThatAreNotInTheDatabase()
    {
        memory.Write(-4242, "card-1-en-0123456789abcdef-0.jpg", [1]);
        memory.Write(7777, "1-2.jpg", [1]);
        Assert.Contains(4242, state.Cards.CardFolders());
        Assert.DoesNotContain(7777, state.Cards.CardFolders());
        Assert.Equal(1, state.DropCardCopies(4242));  // an id the database does not know: what `admin card-copies` does for it
        Assert.Empty(memory.List(-4242));
    }

    [Fact]
    public async Task ALinkWithAWrongIdMacOrKeyCostsTheStoreNothing()
    {
        var photo = Photo(Picture());
        var link = CardLink(photo)!;
        var calls = () => new[] { "List", "Read", "Stat", "Write", "Delete" }.Sum(memory.Calls);
        var before = calls();
        for (var i = 0; i < 30; i++)
        {
            var random = RandomNumberGenerator.GetHexString(8, lowercase: true);
            if (link.EndsWith(random + ".jpg", StringComparison.Ordinal)) continue;
            var wrongKey = await Get(link[..^12] + random + ".jpg");
            Assert.Equal(302, wrongKey.Status);
            Assert.Contains(("Cache-Control", "no-store"), wrongKey.Headers);
            var parts = link.Split('-');
            parts[2] = RandomNumberGenerator.GetHexString(32, lowercase: true);
            Assert.Equal(404, (await Get(string.Join('-', parts))).Status);  // the right picture, a MAC nobody made
            parts = link.Split('-');
            parts[1] = (photo + 1000 + i).ToString();
            Assert.Equal(404, (await Get(string.Join('-', parts))).Status);  // a picture that is not there
        }
        Assert.Equal(before, calls());
    }

    [Fact]
    public async Task ARestoredPictureHasACardLinkOnlyWhenASavedHuntHasItsKillAndItsCardIsReadFromItsCopyNotRebuilt()
    {
        var page = Photo(Picture(), kill: false, restored: true);  // the backup saved this kill's score page, and no hunt of it
        var hunt = Photo(Picture(), kill: false, restored: true);
        using (var con = state.Store.Open(ME))
        {
            con.Exec("UPDATE photos SET saved = ? WHERE account_id = $a AND id = ?", """{"kill_id": "900", "animal": "Test Deer", "label": "1"}""", page);
            con.Exec("UPDATE photos SET saved = ? WHERE account_id = $a AND id = ?", """{"kill_id": "901", "animal": "Test Deer", "label": "1"}""", hunt);
            con.Exec("INSERT INTO extras (account_id, path, body) VALUES ($a, 'Public_user_expedition__id=5.json', ?)", """{"expedition": {"id": 5, "reserve": 2}, "kills": [{"id": 901, "speciesName": "Test Deer"}]}""");
        }
        memory.Write(ME, "kills_score_900.html", [1]);
        memory.Write(ME, "kills_score_901.html", [1]);
        Assert.Null(CardLink(page));  // a page alone is no sheet: the plain link only
        var odd = Photo(Picture(), kill: false, restored: true);  // a saved hunt whose entries the card could not use: a string id, a trailing letter, an entry that is no object
        using (var con = state.Store.Open(ME))
        {
            con.Exec("UPDATE photos SET saved = ? WHERE account_id = $a AND id = ?", """{"kill_id": "902", "animal": "Test Deer", "label": "1"}""", odd);
            con.Exec("INSERT INTO extras (account_id, path, body) VALUES ($a, 'Public_user_expedition__id=6.json', ?)", """{"expedition": {"id": 6}, "kills": ["x", 7, null, {"id": "902"}, {"id": "902x"}]}""");
            con.Exec("INSERT INTO extras (account_id, path, body) VALUES ($a, 'Public_user_expedition__id=7.json', ?)", """{"expedition": {"id": 7}, "kills": {"a": {"id": 902}}}""");
        }
        memory.Write(ME, "kills_score_902.html", [1]);
        Assert.Null(CardLink(odd));  // the gallery is still built, and no card is offered
        var link = CardLink(hunt)!;
        Assert.Equal(200, (await Get(link)).Status);
        var (lists, calls) = (memory.Calls("List"), memory.Calls("Read") + memory.Calls("Write") + memory.Calls("Stat"));
        for (var i = 0; i < 20; i++)
            Assert.Equal(200, (await Get(link)).Status);
        Assert.Equal(lists, memory.Calls("List"));
        Assert.Equal(calls + 20, memory.Calls("Read") + memory.Calls("Write") + memory.Calls("Stat"));  // one read of the copy each: no sheet, no original, no listing
    }

    [Fact]
    public async Task SeveralRequestsForOneMissingCopyDrawItOnceAndReadTheOriginalOnce()
    {
        var link = CardLink(Photo(Picture()))!;
        var (reads, writes) = (memory.Calls("Read"), memory.Calls("Write"));
        List<Task<State.CardReply>> asks;
        using (var turns = new Turns())
        {
            asks = [.. Enumerable.Range(0, 6).Select(_ => Ask(link))];
            Assert.Equal(1, HarvestCardPainter.Waiting);  // one fill waits for its turn; the others wait for that fill
            Assert.All(asks, t => Assert.False(t.IsCompleted));
            Assert.Equal(reads + 1, memory.Calls("Read"));  // the one look for the copy, shared by the six: nothing else was read before the turn
            turns.Release();
        }
        var replies = await Task.WhenAll(asks);
        Assert.All(replies, r => Assert.Equal(200, r.Status));
        Assert.All(replies, r => Assert.Equal(replies[0].Body, r.Body));
        Assert.Equal(reads + 2, memory.Calls("Read"));  // the copy (missing, one look for the six) and the original
        Assert.Equal(writes + 1, memory.Calls("Write"));  // the copy
        var late = await Get(link);  // a request after the fill, over the network: the stored copy, read once and not drawn again
        Assert.Equal(200, late.Status);
        Assert.Equal(replies[0].Body, late.Body);
        Assert.Equal((reads + 3, writes + 1), (memory.Calls("Read"), memory.Calls("Write")));
    }

    [Fact]
    public async Task WhenNoTurnIsFreeARequestAnswers503AfterOneLookForItsCopyAndNeverReadsTheOriginalNorWrites()
    {
        var photo = Photo(Picture());
        var links = new[] { "en", "fr", "de", "ru", "es" }.Select(l => CardLink(photo, l)!).ToList();
        var calls = () => new[] { "List", "Stat", "Write", "Delete" }.Sum(memory.Calls);
        var (before, reads) = (calls(), memory.Calls("Read"));
        using (var turns = new Turns())
        {
            HarvestCardPainter.WaitForADraw = TimeSpan.FromMilliseconds(200);
            var late = await Get(links[0]);
            Assert.Equal(503, late.Status);
            Assert.Contains(("Cache-Control", "no-store"), late.Headers);
            Assert.Contains(late.Headers, h => h.Name == "Retry-After");
            HarvestCardPainter.WaitForADraw = TimeSpan.FromMinutes(1);
            HarvestCardPainter.MaxWaiting = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            foreach (var link in links)
                Assert.Equal(503, (await Get(link)).Status);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), "it did not wait for a turn");
            Assert.Equal(before, calls());  // no write, no listing: the refusal came before any of the work
            Assert.Equal(reads + 1 + links.Count, memory.Calls("Read"));  // one look for the copy each, never the original
            Assert.Empty(Copies());
        }
        Assert.Equal(200, (await Get(links[0])).Status);  // the turns are back
        Assert.Single(Copies());
    }

    [Fact]
    public async Task ADrawThatWaitedForItsTurnPublishesNothingAfterTheCopiesWereDroppedAndTheNextRequestDrawsAgain()
    {
        var photo = Photo(Picture());
        var link = CardLink(photo)!;
        Task<Reply> pending;
        using (var turns = new Turns())
        {
            pending = Get(link);
            await Until(() => HarvestCardPainter.Waiting == 1);
            state.DropCardCopies(ME);  // a rescore, a reset or an admin command, while the draw waits
            turns.Release();
        }
        var stale = await pending;
        Assert.Equal(503, stale.Status);
        Assert.Contains(("Cache-Control", "no-store"), stale.Headers);
        Assert.Empty(Copies());
        Assert.Equal(200, (await Get(link)).Status);
        Assert.Single(Copies());
    }

    [Fact]
    public async Task ANameThatStartsWithCardInAnyCaseIsNeverServedOnEitherHost()
    {
        foreach (var name in new[] { "CARD-1-en-0123456789abcdef.jpg", "Card-1-en-0123456789abcdef.jpg" })
        {
            state.Photos.Write(ME, name, Picture());  // a disk store opens a name without regard to case
            Assert.Null(state.PhotoBytes($"/photos/{ME}/{name}", knownOnly: true));
            var game = await server.SendAsync("GET", "gameserver.test", $"/photos/{ME}/{name}", []);
            Assert.DoesNotContain(("Content-Type", "image/jpeg"), game.Headers);
            var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
            Assert.Equal(404, (await server.SendAsync("GET", "web.test", $"/photos/{ME}/{name}", [cookie])).Status);  // even the owner's own session
        }
    }

    [Fact]
    public void TheCardsTextsAreTheKillsFactsInTheOwnersLanguageAndUnits()
    {
        var sheet = state.PublicSheet(ME, 1)!;
        var all = HarvestCardSettings.Default with { Fields = [.. HarvestCardSettings.FieldKeys, "nonsense"], Opacity = 0.6 };
        sheet["when"] = 0;
        // this kill has no score and (here) no harvest time: those fields are left out, and so is a field nobody knows; the labels are the language's
        var fr = state.CardLines(sheet, state.CardInputsOf(ME) with { Settings = all }, "fr");
        Assert.Equal(["Test Deer (Typical) (M)", "Test Rifle / Test Bullet", "82.5 m", "Poumon droit, Omoplate", state.Store.HandleOf(ME)!, "Test Reserve", "64.4 kg"], fr.Select(l => l.Value));
        Assert.Equal(["Espèces", "Arme", "Distance du tir", "Organes touchés", "Chasseur", "Réserve", "Poids"], fr.Select(l => l.Label));
        Assert.Equal(["species", "weapon", "distance", "organs", "shooter", "reserve", "weight"], fr.Select(l => l.Key));

        sheet["hasScore"] = true;
        sheet["score"] = 123.4567;
        sheet["when"] = 1700000500;
        state.Store.SetUsesImperial(ME, true);
        state.Store.SetDateFormat(ME, "dd/MM/yyyy");
        Assert.Equal(["Test Deer (Typical) (M)", "123.4567", "Test Rifle / Test Bullet", "90.2 yd", "Right Lung, Shoulder Blade", state.Store.HandleOf(ME)!, "Test Reserve", "14/11/2023", "141.9 lbs"],
                     state.CardLines(sheet, state.CardInputsOf(ME) with { Settings = all }, "en").Select(l => l.Value));
        state.Store.SetDateFormat(ME, "yyyy-MM-dd");
        state.Store.SetTimeZone(ME, "Asia/Tokyo");  // 22:21 UTC is the next day there; a machine without the IANA zones (Windows with invariant globalization) keeps UTC
        Assert.Equal(TimeZoneInfo.TryFindSystemTimeZoneById("Asia/Tokyo", out _) ? "2023-11-15" : "2023-11-14", state.CardLines(sheet, state.CardInputsOf(ME) with { Settings = HarvestCardSettings.Default with { Fields = ["date"] } }, "en").Single().Value);
    }

    [Fact]
    public void ASpeciesIsTranslatedAndAnOrganWithANumberHasItInItsText()
    {
        var sheet = state.PublicSheet(ME, 1)!;
        // the add-on animals too, under the names the game's catalogue gives them
        Assert.Equal(("Glouton", "Canard mandarin"), (CardTexts.Species("fr", "Wolverine"), CardTexts.Species("fr", "Mandarin Duck")));
        sheet["species"] = "Alpine Ibex";
        ((JsonArray)((JsonObject)((JsonArray)sheet["shotRows"]!)[0]!)["organKeys"]!).Add("animal_organ_spine:3");
        var lines = state.CardLines(sheet, state.CardInputsOf(ME) with { Settings = HarvestCardSettings.Default with { Fields = ["species", "organs"] } }, "fr");
        Assert.Equal("Bouquetin des Alpes (M)", lines[0].Value);
        Assert.EndsWith("Colonne vertébrale 3", lines[1].Value);
    }

    [Fact]
    public void TheReserveLineNamesTheShotsPlaceOnlyWhenTheCardAsks()
    {
        var sheet = state.PublicSheet(ME, 1)!;
        sheet["shotLocation"] = "Test Reserve (1238, 5678)";
        string[] Lines(bool position, params string[] fields) =>
            [.. state.CardLines(sheet, state.CardInputsOf(ME) with { Settings = HarvestCardSettings.Default with { Fields = fields, ReservePosition = position } }, "en").Select(l => l.Value)];

        Assert.Equal(["Test Reserve"], Lines(false, "reserve"));
        Assert.Equal(["Test Reserve (1238, 5678)"], Lines(true, "reserve"));
        Assert.Equal(Lines(false, "species", "weapon"), Lines(true, "species", "weapon"));  // no reserve on the card: the tick does nothing
        sheet["shotLocation"] = "Test Reserve (, )";  // a kill with no position
        Assert.Equal(["Test Reserve"], Lines(false, "reserve"));
        Assert.Equal(["Test Reserve"], Lines(true, "reserve"));
    }

    [Fact]
    public async Task ASaveWithoutTheKeyKeepsThePositionTickAndOffIsTheCardOfBefore()
    {
        var photo = Photo(Picture());
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
        var own = ("X-Requested-With", "XMLHttpRequest");
        async Task<string> Save(HarvestCardSettings card, bool? position)
        {
            var json = card.ToJson();
            Assert.False(json.ContainsKey("reservePosition"));  // what an app that does not know the key sends, and what is kept while it is off
            if (position is { } value) json["reservePosition"] = value;
            var reply = await server.SendAsync("POST", "web.test", "/account/harvest-card", [cookie, own], Encoding.ASCII.GetBytes("card=" + Uri.EscapeDataString(json.ToJsonString())));
            Assert.Equal(200, reply.Status);
            return Encoding.UTF8.GetString(reply.Body);
        }
        var card = HarvestCardSettings.Default with { Fields = ["species", "reserve"] };

        Assert.DoesNotContain("reservePosition", await Save(card, null));
        var off = CardLink(photo)!;
        Assert.Contains("\"reservePosition\": true", await Save(card, true));
        Assert.NotEqual(off, CardLink(photo));
        Assert.Contains("\"reservePosition\": true", await Save(card with { Mark = false }, null));  // an older app's save
        Assert.True(state.Store.HarvestCardOf(ME).ReservePosition);
        Assert.DoesNotContain("reservePosition", await Save(card, false));
        Assert.Equal(off, CardLink(photo));
        Assert.DoesNotContain("reservePosition", await Save(card, null));  // and it does not switch it on again
    }

    [Fact]
    public async Task SavingTheCardDropsTheCopiesOfTheOldOneThroughTheSettingsEndpoint()
    {
        var photo = Photo(Picture());
        Assert.Equal(200, (await Get(CardLink(photo)!)).Status);
        var copy = Assert.Single(Copies());
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
        var own = ("X-Requested-With", "XMLHttpRequest");
        Task<Reply> Post(string form) => server.SendAsync("POST", "web.test", "/account/harvest-card", [cookie, own], Encoding.ASCII.GetBytes(form));
        Assert.Equal(400, (await Post("nonsense=1")).Status);
        Assert.Equal(copy, Assert.Single(Copies()));  // a refused save changes nothing
        var card = HarvestCardSettings.Default with { Place = "band", Layout = "lines" };
        Assert.Equal(200, (await Post("card=" + Uri.EscapeDataString(card.ToJson().ToJsonString()))).Status);
        Assert.Empty(Copies());
        Assert.Equal(200, (await Get(CardLink(photo)!)).Status);
        Assert.Single(Copies());
        Assert.Equal(200, (await Post("reset=1")).Status);  // and so does going back to the default
        Assert.Empty(Copies());
    }

    [Fact]
    public void TheTextsEqualTheWebsitesInEveryLanguage()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "hunter-resurgence.slnx"))) root = Path.GetDirectoryName(root)!;
        var resx = CardTexts.Table.Keys.ToDictionary(lang => lang, lang =>
            System.Xml.Linq.XDocument.Load(Path.Combine(root, "src", "Ui", lang == "en" ? "Strings.resx" : $"Strings.{lang}.resx")).Descendants("data").ToDictionary(d => (string)d.Attribute("name")!, d => (string)d.Element("value")!));
        var english = CardTexts.Table["en"];
        Assert.Equal(19, CardTexts.Table.Count);
        Assert.Equal(resx["en"].Keys.Where(k => k.StartsWith("Term.species.")).Count() + 12 + 9, english.Count);  // every species, the 12 organ texts, the 9 labels
        foreach (var (lang, texts) in CardTexts.Table)
        {
            // each key of the English table has the language's text when its resx has one, and exactly that
            foreach (var key in english.Keys)
                Assert.Equal(resx[lang].GetValueOrDefault(key), texts.GetValueOrDefault(key));
        }
    }

    [Fact]
    public async Task ACardAskedForDuringARestoreOfTheAccountIsAnsweredBusyAndDrawnAfterwards()
    {
        var link = CardLink(Photo(Picture()));
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var restore = new Thread(() =>
        {
            using var one = state.RestoreLock(ME).Enter();
            held.Set();
            release.Wait();
        });
        restore.Start();
        held.Wait(TestContext.Current.CancellationToken);
        try
        {
            Assert.Equal(503, (await Get(link!).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Status);
        }
        finally
        {
            release.Set();
            restore.Join();
        }
        Assert.Equal(200, (await Get(link!)).Status);
    }
}
