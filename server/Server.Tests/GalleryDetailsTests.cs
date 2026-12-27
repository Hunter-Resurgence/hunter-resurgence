using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A gallery photo's time and map position (#2573): its owner sees them, anyone else only after he switched them on, and nothing unknown is made up. The players and pictures are invented.</summary>
public class GalleryDetailsTests : StateTestBase, IAsyncLifetime
{
    const long Owner = 8, Other = 9;
    const long Taken = 1_796_133_780;
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    static readonly (string, string) OwnPage = ("X-Requested-With", "XMLHttpRequest");
    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        state.CreateAccount(Owner, "second");
        state.CreateAccount(Other, "third");
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override async ValueTask StopServersAsync() => await server.DisposeAsync();

    /// <summary>A trophy shot taken here (its upload request stored), of the kill <paramref name="kill"/> with that harvest body when given.</summary>
    long Photo(long hash, long? kill = null, string? harvest = null, string? saved = null)
    {
        using var con = state.Store.Open(Owner);
        var id = con.Insert("INSERT INTO photos (account_id, hash, photo_type, kill_id, saved, ts) VALUES ($a, ?, 2, ?, ?, ?)", hash, kill, saved, (double)Taken);
        con.Exec("UPDATE photos SET file = ? WHERE account_id = $a AND id = ?", state.PhotoName(Owner, id, "2"), id);
        if (saved is null)
            con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 4, ?, ?)", $$"""{"event":4,"hash":{{hash}}}""", (double)Taken);
        if (harvest is not null)
            con.Exec("INSERT INTO kills (account_id, kill_id, individual, species, harvest) VALUES ($a, ?, 1, 1, ?)", kill, harvest);
        return id;
    }

    (string, string) Cookie(long account) => ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(account, TimeSpan.FromHours(1))}");

    async Task<JsonNode> Row(long viewer, long photo)
    {
        var reply = await server.SendAsync("GET", "web.test", "/hunters/second/gallery", [Cookie(viewer)]);
        return JsonNode.Parse(reply.Body)!["rows"]!.AsArray().Single(r => (long)r!["id"]! == photo)!;
    }

    async Task Switch(string value)
    {
        var reply = await server.SendAsync("POST", "web.test", "/account/settings", [Cookie(Owner), OwnPage], Encoding.ASCII.GetBytes("photo_details=" + value));
        Assert.Equal(200, reply.Status);
    }

    static (long?, long?, long?) Details(JsonNode row) => ((long?)row["taken"], (long?)row["x"], (long?)row["y"]);

    [Fact]
    public async Task OthersSeeTimeAndPositionOnlyWhileTheOwnerHasThemSwitchedOn()
    {
        var photo = Photo(1, 701, """{"player_x":1200,"player_y":3,"player_z":-450}""");
        var all = (Taken, 1200L, -450L);

        var mine = await Row(Owner, photo);
        Assert.Equal(all, Details(mine));
        Assert.False((bool)mine["detailsShared"]!);
        var theirs = await Row(Other, photo);
        Assert.Equal((null, null, null), Details(theirs));
        Assert.Null(theirs["detailsShared"]);

        await Switch("1");
        Assert.True((bool)(await Row(Owner, photo))["detailsShared"]!);
        Assert.Equal(all, Details(await Row(Other, photo)));

        await Switch("0");
        Assert.Equal(all, Details(await Row(Owner, photo)));
        Assert.Equal((null, null, null), Details(await Row(Other, photo)));
    }

    [Fact]
    public async Task AShotTakenOfAnotherMembersKillFollowsItsOwnersSwitchOnThePageAndInTheZip()
    {
        // the kill and the picture are the owner's, the other member's game took it: it is in both galleries, and its upload request in the taker's events
        long photo;
        using (var con = state.Store.Open(Owner))
        {
            photo = con.Insert("INSERT INTO photos (account_id, hash, photo_type, kill_id, taker, ts) VALUES ($a, 5, 2, 701, ?, ?)", Other, (double)Taken);
            con.Exec("UPDATE photos SET file = ? WHERE account_id = $a AND id = ?", state.PhotoName(Owner, photo, "2"), photo);
            con.Exec("INSERT INTO kills (account_id, kill_id, individual, species, harvest) VALUES ($a, 701, 1, 1, ?)", """{"player_x":1200,"player_z":-450}""");
        }
        using (var con = state.Store.Open(Other))
            con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 4, ?, ?)", """{"event":4,"hash":5}""", (double)Taken);
        var dir = Path.Combine(tmp, "photos", Owner.ToString());
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, state.PhotoName(Owner, photo, "2")), [255, 216, 255]);
        async Task<JsonNode> Taker() => JsonNode.Parse((await server.SendAsync("GET", "web.test", "/hunters/third/gallery", [Cookie(Other)])).Body)!["rows"]!.AsArray().Single()!;
        DateTime ZipDate()
        {
            using var zip = new ZipArchive(new MemoryStream(state.GalleryZip(Other)));
            return zip.Entries.Single().LastWriteTime.DateTime;
        }
        var taken = DateTimeOffset.FromUnixTimeSeconds(Taken).ToLocalTime().DateTime;

        Assert.Equal((null, null, null), Details(await Taker()));
        Assert.NotEqual(taken.Date, ZipDate().Date);

        await Switch("1");
        Assert.Equal((Taken, 1200L, -450L), Details(await Taker()));
        Assert.Equal(taken.Date, ZipDate().Date);
    }

    [Fact]
    public async Task ASignedOutVisitorGetsNoGallery()
    {
        Photo(1, 701, """{"player_x":1200,"player_z":-450}""");
        await Switch("1");

        var reply = await server.SendAsync("GET", "web.test", "/hunters/second/gallery", []);

        Assert.Equal(401, reply.Status);
        Assert.DoesNotContain("1200", Encoding.UTF8.GetString(reply.Body));
    }

    [Fact]
    public async Task WhatIsNotStoredIsLeftOut()
    {
        var noHarvest = Photo(1);
        var noPosition = Photo(2, 702, """{"harvest_value":1}""");
        var restored = Photo(3, saved: """{"animal":"Test Deer","label":"1"}""");  // its ts is only the order of the list
        await Switch("1");

        foreach (var viewer in new[] { Owner, Other })
        {
            var row = await Row(viewer, noHarvest);
            Assert.Null(row["kill"]);
            Assert.Equal((Taken, null, null), Details(row));
            Assert.Equal((Taken, null, null), Details(await Row(viewer, noPosition)));
            Assert.Equal((null, null, null), Details(await Row(viewer, restored)));
        }
    }

    [Fact]
    public async Task TheFileDateOfAnImportedPictureFollowsTheSameSwitch()
    {
        var photo = Photo(1, saved: """{"imported":true,"animal":"Test Deer","reserve":"Test Reserve","date":"2026-11-29 21:11"}""");

        Assert.Equal("2026-11-29 21:11", (string?)(await Row(Owner, photo))["date"]);
        Assert.Null((await Row(Other, photo))["date"]);
        Assert.DoesNotContain("2026-11-29", Encoding.UTF8.GetString(state.GalleryListReply(Other, Encoding.ASCII.GetBytes($"user_id={Owner}"))!));

        await Switch("1");
        Assert.Equal("2026-11-29 21:11", (string?)(await Row(Other, photo))["date"]);
    }
}
