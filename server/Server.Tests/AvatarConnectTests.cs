using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The `avatar_url` of the connect reply is what the game sends to the other players of a hunt, and their Teams page draws the picture from it (#1162): on a community server it is the website's
/// copy, a link every PC reaches, not the game host's: a player on the hosts file sends a link on the game host, which a viewer on direct mode cannot reach (he saw an empty square). Invented list: 1000000 and 1000002.</summary>
public class AvatarConnectTests : StateTestBase
{
    const string Site = "https://site.test";

    State Make(string? site) => state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false,
        avatars: (JsonArray)JsonNode.Parse("""[{"id": 1000000, "url": "https://avatar.test/256/1000000.png"}, {"id": 1000002, "url": "https://avatar.test/256/1000002.png"}]""")!)
    { AvatarSite = site };

    string Sent(long account) => (string)Reply(state.ConnectReply(account))["account"]!["avatar_url"]!;

    void Import(long account) =>
        File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(Db)!, "photos", account.ToString())).FullName, State.ImportedAvatar), [1]);

    [Fact]
    public void TheImportedPictureAndAListedOneAreTheWebsitesCopiesAndTheStoredLinkStays()
    {
        Make(Site);
        state.CreateAccount(50, "a");
        state.CreateAccount(51, "b");
        Import(50);
        Assert.True(state.SetAvatar(50, null));
        Assert.True(state.SetAvatar(51, 1000002));
        Assert.Equal($"{Site}/photos/50/{State.ImportedAvatar}", Sent(50));
        Assert.Equal($"{Site}/images/avatars/256/1000002.png", Sent(51));
        Assert.Equal($"{BASE}/photos/50/{State.ImportedAvatar}", (string)state.Store.AccountJson(50)["avatar_url"]!);  // stored on the game host: the rewrite and the migrations keep reading it
    }

    [Fact]
    public void WithoutASiteNothingChanges()
    {
        Make(null);
        state.CreateAccount(51, "b");
        Assert.True(state.SetAvatar(51, 1000002));
        Assert.Equal($"{BASE}/media/avatar/256/1000002.png", Sent(51));
    }

    [Fact]
    public void TheWebsitesGameListShowsTheWebsitesPicturesAndTheGamesOwnListKeepsItsLinks()  // #1556
    {
        Make(Site);
        state.CreateAccount(50, "a");
        state.CreateAccount(51, "b");
        Import(50);
        Assert.True(state.SetAvatar(50, null));
        Assert.True(state.SetAvatar(51, 1000002));
        state.HostGame(50, "host-session", "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0&name=Camp&max_players=3"u8.ToArray());
        state.HeartbeatReply(50, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        var game = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        Assert.Null(state.JoinGame(51, Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={game}&loadout_id=0")).Error);
        string[] Avatars(byte[] list) => [.. Reply(list)[0]!["clients"]!.AsArray().Select(c => (string)c!["avatar"]!)];
        Assert.Equal([$"{Site}/photos/50/{State.ImportedAvatar}", $"{Site}/images/avatars/256/1000002.png"], Avatars(state.NetworkListReply(51, website: true)));
        Assert.Equal([$"{BASE}/photos/50/{State.ImportedAvatar}", $"{BASE}/media/avatar/256/1000002.png"], Avatars(state.NetworkListReply()));
    }
}
