using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A heartbeat's tag (<see cref="Attestation.Header"/>) built from the format alone, as the payload builds it.</summary>
internal static class AttestTags
{
    public static string Mint(byte[] secret, byte[] seed, string launch, uint number, byte[] body, uint verdict)
    {
        var key = HMACSHA256.HashData(secret, seed);
        byte[] maskInput = [1, .. Le(number)];
        var mask = BinaryPrimitives.ReadUInt32LittleEndian(HMACSHA256.HashData(key, maskInput));
        byte[] macInput = [2, (byte)launch.Length, .. Encoding.ASCII.GetBytes(launch), .. Le(number), .. SHA256.HashData(body), .. Le(verdict)];
        byte[] tag = [.. Le(number), .. Le(verdict ^ mask), .. HMACSHA256.HashData(key, macInput)[..16]];
        return Convert.ToHexStringLower(tag);
    }

    static byte[] Le(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return bytes;
    }
}

/// <summary>Hunts judged under `report`: whether every heartbeat comes from the hunt's launch (the one its launch reply bound, else the first heartbeat's) and carries a valid tag of it
/// (the first may lack one while it brings nothing to a board), and the verdict the tags carry.</summary>
public class AttestationTests : StateTestBase
{
    const string Launch = "5a17c0de5a17c0de", OtherLaunch = "0b5e55ed0b5e55ed";
    const long Fresh = 30;
    static readonly byte[] Secret = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
    static readonly byte[] Seed = [.. Enumerable.Range(0x40, 16).Select(i => (byte)i)];
    static readonly byte[] OtherSeed = [.. Enumerable.Range(0x60, 16).Select(i => (byte)i)];
    static readonly byte[] Empty = "{\"events\": []}"u8.ToArray();
    static readonly byte[] Other = "{\"events\": [], \"other\": 1}"u8.ToArray();
    const string Harvested = """{"events": [{"event": 3, "individual": 81, "extended_species": 1}]}""";
    const string Scored = """{"events": [{"event": 17, "game_id": 1, "score": 5}]}""";

    static Attestation Report => new(AttestationMode.Report, 1, "test payload"u8.ToArray(), new Dictionary<int, byte[]> { [1] = Secret });

    public AttestationTests()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, attestation: Report);
    }

    /// <summary>The game token of a launch of ME served <paramref name="seed"/> with payload 1.</summary>
    Store.Credential Run(string launch = Launch, byte[]? seed = null)
    {
        state.Store.AddLaunchSeed(ME, launch, seed ?? Seed, 1);
        return Store.Credential.OfToken(state.Store.CreateToken(ME, launch: launch));
    }

    void Hunt() => state.NoteLaunch(ME, "start=101&reserve=2"u8.ToArray());

    static string Tag(uint number, byte[]? body = null, uint verdict = 0, string launch = Launch, byte[]? seed = null) =>
        AttestTags.Mint(Secret, seed ?? Seed, launch, number, body ?? Empty, verdict);

    byte[] Beat(Store.Credential under, string? tag, byte[]? body = null) => state.HeartbeatReply(ME, body ?? Empty, under, tag);

    /// <summary>[attestation, attested, tag_number, verdict_flags, verdict] of ME's latest hunt.</summary>
    JsonArray Judged()
    {
        using var con = state.Store.Open(ME);
        var r = con.Rows("SELECT attestation, attested, tag_number, verdict_flags, verdict FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1").Single();
        return T(r[0] as string, r[1] as long?, r[2] as long?, r[3] as long?, r[4] as long?);
    }

    /// <summary>The launch ME's latest hunt is bound to (null: none yet).</summary>
    string? Bound()
    {
        using var con = state.Store.Open(ME);
        return con.Scalar("SELECT launch FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1") as string;
    }

    long LatestHunt()
    {
        using var con = state.Store.Open(ME);
        return (long)con.Scalar("SELECT MAX(id) FROM expeditions WHERE account_id = $a")!;
    }

    static string Flip(string tag) => tag[..^1] + (tag[^1] == '0' ? '1' : '0');

    [Fact]
    public void TestAHuntWhoseLaterHeartbeatsCarryIncreasingTagsIsAttested()
    {
        var under = Run();
        Hunt();
        Beat(under, null);
        Beat(under, Tag(1));
        Beat(under, Tag(2, Other), Other);
        Beat(under, Tag(5));
        Eq("""["report", 1, 5, 0, 0]""", Judged());
    }

    [Theory]
    [InlineData("""{"events": []}""")]
    [InlineData("""{"events": [{"event": 6, "item": "1", "quantity": 0}]}""")]
    public void TestAFirstHeartbeatThatBringsNothingToABoardNeedsNoTag(string body)
    {
        var under = Run();
        Hunt();
        Beat(under, null, Encoding.UTF8.GetBytes(body));
        Eq("""["report", 1, null, 0, null]""", Judged());
        Beat(under, Tag(1));
        Eq("""["report", 1, 1, 0, 0]""", Judged());
    }

    [Theory]
    [InlineData(Harvested)]
    [InlineData(Scored)]
    public void TestAFirstHeartbeatThatBringsSomethingToABoardNeedsATag(string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var under = Run();
        Hunt();
        Beat(under, null, bytes);
        Eq("""["report", 0, null, 0, null]""", Judged());
        Hunt();
        Beat(under, Tag(1, bytes), bytes);
        Eq("""["report", 1, 1, 0, 0]""", Judged());
    }

    [Fact]
    public void TestAHuntIsBoundToTheLaunchOfItsFirstJudgedHeartbeat()
    {
        var under = Run();
        var other = Run(OtherLaunch, OtherSeed);
        Hunt();
        Assert.Null(Bound());
        Beat(other, null);
        Assert.Equal(OtherLaunch, Bound());
        Beat(other, Tag(1, launch: OtherLaunch, seed: OtherSeed));
        Eq("""["report", 1, 1, 0, 0]""", Judged());
        Assert.Equal(OtherLaunch, Bound());
        Hunt();
        Beat(under, Tag(1));
        Eq("""["report", 1, 1, 0, 0]""", Judged());
        Assert.Equal(Launch, Bound());
    }

    [Fact]
    public void TestAHeartbeatOfAnotherLaunchOfTheAccountUnattestsTheHuntForGoodEvenWithAValidTag()
    {
        var under = Run();
        var other = Run(OtherLaunch, OtherSeed);
        Hunt();
        Beat(under, null);
        Beat(under, Tag(1));
        Beat(other, Tag(2, launch: OtherLaunch, seed: OtherSeed));
        Eq("""["report", 0, 1, 0, 0]""", Judged());
        Assert.Equal(Launch, Bound());
        Beat(under, Tag(9));
        Eq("""["report", 0, 1, 0, 0]""", Judged());
    }

    [Fact]
    public void TestAHuntBoundByItsLaunchReplyIsUnattestedByAFirstHeartbeatOfAnotherLaunch()
    {
        var under = Run();
        var other = Run(OtherLaunch, OtherSeed);
        Hunt();
        state.BindLaunch(ME, Launch);
        Assert.Equal(Launch, Bound());
        Eq("[null, null, null, null, null]", Judged());
        Beat(other, Tag(1, launch: OtherLaunch, seed: OtherSeed));  // a late heartbeat of the game before
        Eq("""["report", 0, null, 0, null]""", Judged());
        Assert.Equal(Launch, Bound());
        Beat(under, Tag(2));
        Eq("""["report", 0, null, 0, null]""", Judged());
    }

    [Fact]
    public void TestAHuntBoundByItsLaunchReplyStaysAttestedWhileItsHeartbeatsCarryTagsOfIt()
    {
        var under = Run();
        Hunt();
        state.BindLaunch(ME, Launch);
        Beat(under, null);
        Beat(under, Tag(1));
        Beat(under, Tag(2));
        Eq("""["report", 1, 2, 0, 0]""", Judged());
        Assert.Equal(Launch, Bound());
    }

    [Fact]
    public void TestBindingAJudgedHuntOrABoundOneChangesNothing()
    {
        Hunt();
        state.HeartbeatReply(ME, Empty);  // under no game token: judged with no launch
        Eq("""["report", 1, null, 0, null]""", Judged());
        state.BindLaunch(ME, Launch);
        Assert.Null(Bound());
        Hunt();
        state.BindLaunch(ME, Launch);
        state.BindLaunch(ME, OtherLaunch);
        Assert.Equal(Launch, Bound());
    }

    [Fact]
    public void TestAHeartbeatThatBringsSomethingToABoardWithoutAHuntOpensAnUnattestedOne()
    {
        state.CreateAccount(Fresh, "fresh");
        state.HeartbeatReply(Fresh, Encoding.UTF8.GetBytes(Harvested));
        using var con = state.Store.Open(Fresh);
        var hunt = con.Rows("SELECT id, attestation, attested FROM expeditions WHERE account_id = $a").Single();
        Eq("""["report", 0]""", T(hunt[1] as string, hunt[2] as long?));
        Assert.Equal((long)hunt[0], (long)con.Scalar("SELECT json_extract(body, '$.expedition_id') FROM harvests WHERE account_id = $a")!);  // the harvest is filed under it
    }

    [Fact]
    public void TestAHeartbeatThatBringsNothingToABoardWithoutAHuntOpensNone()
    {
        state.CreateAccount(Fresh, "fresh");
        state.HeartbeatReply(Fresh, Empty);
        using var con = state.Store.Open(Fresh);
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM expeditions WHERE account_id = $a"));
    }

    [Theory]
    [InlineData(Harvested)]
    [InlineData(Scored)]
    public void TestAHeartbeatThatBringsSomethingToABoardIsJudgedDuringATutorial(string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var under = Run();
        Hunt();
        Beat(under, Tag(1));
        state.NoteTutorial(ME, "tutorial-session", 1);
        Beat(under, Tag(2, bytes), bytes);
        Eq("""["report", 1, 2, 0, 0]""", Judged());
        Beat(under, null, bytes);
        Eq("""["report", 0, 2, 0, 0]""", Judged());
    }

    [Fact]
    public void TestAHeartbeatThatBringsNothingToABoardIsNotJudgedDuringATutorial()
    {
        var under = Run();
        var other = Run(OtherLaunch, OtherSeed);
        Hunt();
        Beat(under, Tag(1, verdict: 0x00010000));
        state.NoteTutorial(ME, "tutorial-session", 1);
        Beat(under, null);
        Beat(under, Flip(Tag(2)));
        Beat(other, Tag(3, launch: OtherLaunch, seed: OtherSeed));
        Eq("""["report", 1, 1, 0, 65536]""", Judged());
        Assert.Equal(Launch, Bound());
        Hunt();
        Beat(under, null);
        Beat(under, null);
        Eq("""["report", 0, null, 0, null]""", Judged());
    }

    [Fact]
    public void TestAHeartbeatOfAnUnattestedHuntChangesNothing()
    {
        var under = Run();
        var other = Run(OtherLaunch, OtherSeed);
        Hunt();
        Beat(under, Tag(1, verdict: 0x00010004));
        Beat(under, Flip(Tag(2)));
        Eq("""["report", 0, 1, 4, 65540]""", Judged());
        Beat(under, Tag(3, verdict: 0x00020008));
        Beat(other, Tag(4, launch: OtherLaunch, seed: OtherSeed, verdict: 0x00020008));
        Eq("""["report", 0, 1, 4, 65540]""", Judged());
        Assert.Equal(Launch, Bound());
        var bytes = Encoding.UTF8.GetBytes(Harvested);
        Hunt();
        Beat(other, null, bytes);
        Eq("""["report", 0, null, 0, null]""", Judged());
        Beat(other, Tag(1, launch: OtherLaunch, seed: OtherSeed, verdict: 0x00020008));
        Beat(under, Tag(2, verdict: 0x00020008));
        Eq("""["report", 0, null, 0, null]""", Judged());
        Assert.Equal(OtherLaunch, Bound());
    }

    [Fact]
    public void TestALaterHeartbeatWithoutATagUnattestsTheHuntForGood()
    {
        var under = Run();
        Hunt();
        Beat(under, Tag(1));
        Beat(under, null);
        Eq("""["report", 0, 1, 0, 0]""", Judged());
        Beat(under, Tag(9));
        Eq("""["report", 0, 1, 0, 0]""", Judged());
    }

    [Fact]
    public void TestATagWithAWrongMacUnattestsTheHuntForGood()
    {
        var under = Run();
        Hunt();
        Beat(under, null);
        Beat(under, Tag(1));
        Beat(under, Flip(Tag(2)));
        Eq("""["report", 0, 1, 0, 0]""", Judged());
        Beat(under, Tag(9));
        Eq("""["report", 0, 1, 0, 0]""", Judged());
    }

    [Fact]
    public void TestAReusedNumberUnattestsTheHuntForGoodEvenWithAValidMac()
    {
        var under = Run();
        Hunt();
        Beat(under, null);
        Beat(under, Tag(1));
        Beat(under, Tag(1, Other), Other);
        Eq("""["report", 0, 1, 0, 0]""", Judged());
        Beat(under, Tag(9));
        Eq("""["report", 0, 1, 0, 0]""", Judged());
    }

    [Fact]
    public void TestATagOfAnotherLaunchOfTheAccountUnattestsTheHuntForGood()
    {
        var under = Run();
        Run(OtherLaunch, OtherSeed);
        Hunt();
        Beat(under, null);
        Beat(under, Tag(1));
        Beat(under, Tag(2, launch: OtherLaunch, seed: OtherSeed));
        Eq("""["report", 0, 1, 0, 0]""", Judged());
        Beat(under, Tag(9));
        Eq("""["report", 0, 1, 0, 0]""", Judged());
    }

    [Fact]
    public void TestTheVerdictKeepsItsFlagsAndItsLastValueAndOnlyAFlaggedHuntIsListed()
    {
        var under = Run();
        Hunt();
        var flagged = LatestHunt();
        Beat(under, null);
        Beat(under, Tag(1, verdict: 0x00030004));
        Eq("""["report", 1, 1, 4, 196612]""", Judged());
        Beat(under, Tag(2, verdict: 0x00010000));
        Eq("""["report", 1, 2, 4, 65536]""", Judged());
        Hunt();
        Beat(under, null);
        Beat(under, Tag(3));
        Eq("""["report", 1, 3, 0, 0]""", Judged());
        var listed = Assert.Single(state.Attestations(ME))!;
        Eq(T(flagged, "report", 1, 4, 65536), T(listed["hunt"], listed["mode"], listed["attested"], listed["flags"], listed["verdict"]));
    }

    [Fact]
    public void TestTheHeartbeatReplyDoesNotDependOnTheTag()
    {
        var under = Run();
        Hunt();
        List<byte[]> tagged = [Beat(under, null), Beat(under, Tag(1, verdict: 0x00030004)), Beat(under, Tag(2, verdict: 0x00030004))];
        Eq("""["report", 1, 2, 4, 196612]""", Judged());
        var other = Path.Combine(tmp, "other");
        Directory.CreateDirectory(other);
        state = new State(Path.Combine(other, "state.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, attestation: Report);
        under = Run();
        Hunt();
        List<byte[]> untagged = [Beat(under, null), Beat(under, null), Beat(under, null)];
        Eq("""["report", 0, null, 0, null]""", Judged());
        for (var i = 0; i < tagged.Count; i++)
        {
            Assert.Equal(untagged[i], tagged[i]);
            var text = Encoding.UTF8.GetString(tagged[i]);
            Assert.DoesNotContain("196612", text);
            Assert.DoesNotContain("30004", text);
        }
    }

    [Fact]
    public void TestAServerWithoutAttestationJudgesNoHunt()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);
        var under = Run();
        Hunt();
        Beat(under, Tag(1));
        Beat(under, null);
        Beat(under, Flip(Tag(2)));
        Beat(under, "not a tag");
        Eq("[null, null, null, null, null]", Judged());
        Assert.Empty(state.Attestations(ME));
    }

    [Fact]
    public void TestTheTagFormatKnownAnswer()
    {
        byte[] secret = [.. Enumerable.Range(0x01, 32).Select(i => (byte)i)];
        byte[] seed = [.. Enumerable.Range(0xA0, 16).Select(i => (byte)i)];
        var body = "{\"events\": []}"u8.ToArray();
        var tag = AttestTags.Mint(secret, seed, "0123456789abcdef", 7, body, 0x00010002);
        Assert.Equal("070000005412242cd64ee3a841ee78a3b047a58aa92fb8d1", tag);
        Assert.Equal<(uint, uint)?>((7u, 0x00010002u), Attestation.Read(secret, seed, "0123456789abcdef", body, tag));
    }
}
