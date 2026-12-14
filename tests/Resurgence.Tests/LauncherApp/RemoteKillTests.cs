using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class RemoteKillTests
{
    // a synthetic exe: the guest's call at 4016 reaches the kill's handling at 5000, the host's call at 4129 the state change at 5300, the host's byte is at 6000; the functions' bytes are the real ones; the rest is zero
    static readonly RemoteKill Remote = new("synthetic", Code: 0, CodeSize: 8192, GuestSite: 4016, HostSite: 4129, HostFlag: 6000, IsRemote: 5100, SetOwner: 5200, Kill: 5000, SetState: 5300, Checks: [
        (4000, "0F B6 55 18 8D 4D 1C 51 8B 4B 04 52 51 50 8B C6 E8 D3 03 00 00"),
        (4100, "8B 0E 8B 91 88 12 00 00 83 7A 08 0B 74 14 C0 E0 04 0F B6 D0 0F B6 44 24 0C 0B D0 8B C1 E8 8E 04 00 00"),
        (5000, RemoteKill.Known.Checks[2].Expected),
        (5100, RemoteKill.Known.Checks[3].Expected),
        (5200, RemoteKill.Known.Checks[4].Expected),
        (5250, RemoteKill.Known.Checks[5].Expected),
        (5400, "80 3D @6000 00 74 24 F3 0F 10 8E A8 00 00 00"),
        (5300, RemoteKill.Known.Checks[7].Expected),
    ]);

    static FakeGame Game(uint image = Image) => Built(Remote, image, 8192);

    static FakeGame Built(RemoteKill patch, uint image, int size)
    {
        var game = new FakeGame(image, new byte[size]);
        foreach (var (at, expected) in patch.Checks) RabbitSound.Expect(expected, image).CopyTo(game.Memory, (int)at);
        return game;
    }

    static uint Target(byte[] bytes, int at, uint address) => unchecked(address + (uint)at + 5 + BitConverter.ToUInt32(bytes, at + 1));

    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => Enumerable.Range(1, 8).SelectMany(n => new[] { false, true }.Select(last => new object[] { n, last }));

    [Fact]
    public void TheRoutinesAreTheSpecifiedBytesForAnyImageAndPage()
    {
        // the guest's routine (41 bytes), a filler, the host's (32 bytes): image 4194304 with the page above it, image 134217728 with the page below it
        Assert.Equal("803DA7D1030100751B508BC8E8AF3865F084C0750E8B0C246A00FF742410E87D3C65F058E967B365F0" + "CCCCCCCCCCCCCC"
            + "803DA7D103010074128B888812000083790807750683FA0B7401C3E920A165F0", Convert.ToHexString(RemoteKill.Known.Routines(4194304, 268435456)));
        Assert.Equal("803DA7D1C30800751B508BC8E8AF38250484C0750E8B0C246A00FF742410E87D3C250458E967B32504" + "CCCCCCCCCCCCCC"
            + "803DA7D1C3080074128B888812000083790807750683FA0B7401C3E920A12504", Convert.ToHexString(RemoteKill.Known.Routines(134217728, 67108864)));
        Assert.Equal(RemoteKill.Size, RemoteKill.Known.Routines(0, 0).Length);
        Assert.Equal((48, 80), (RemoteKill.HostAt, RemoteKill.Size));
        Assert.Equal(LogLock.Known.ExeSha256, RemoteKill.Known.ExeSha256);
        Assert.Equal(8, RemoteKill.Known.Checks.Length);
    }

    [Fact]
    public void TheRealChecksEndWhereTheCallsAreAndTheirTargetsAreTheCheckedFunctions()
    {
        var known = RemoteKill.Known;
        var (guest, host) = (H(known.Checks[0].Expected), H(known.Checks[1].Expected));
        Assert.Equal(known.GuestSite, known.Checks[0].At + 16);
        Assert.Equal(known.HostSite, known.Checks[1].At + 29);
        Assert.Equal((232, 232), (guest[16], host[29]));
        // each call's own target, from the bytes the checks demand, is the function a later check reads and the routine jumps to
        Assert.Equal(known.Kill, Target(guest, 16, known.Checks[0].At));
        Assert.Equal(known.SetState, Target(host, 29, known.Checks[1].At));
        Assert.Equal([known.Kill, known.IsRemote, known.SetOwner, known.SetState], new[] { 2, 3, 4, 7 }.Select(i => known.Checks[i].At));
        Assert.Contains($"@{known.HostFlag} ", known.Checks[6].Expected);
        Assert.All(known.Checks, c => Assert.InRange(c.At, known.Code, known.Code + known.CodeSize - 40));
    }

    [Fact]
    public void TheRealPatchRunsThroughApplyOnAnImageBuiltFromItsOwnChecks()
    {
        var known = RemoteKill.Known;
        var game = Built(known, Image, (int)(known.Code + known.CodeSize));
        Assert.Null(known.Apply(game));
        Assert.Equal([Page, Image + known.HostSite + 1, Image + known.GuestSite + 1], game.Writes.Select(w => w.Address));
        Assert.Equal(known.Routines(Image, Page), game.Writes[0].Bytes);
    }

    [Theory]
    [InlineData(Image)] // the page above the image
    [InlineData(134217728u)] // the page below the image
    public void OnTheExpectedBytesTheTwoCallsPointAtTheRoutinesAndOnlyTheirTargetsChange(uint image)
    {
        var game = Game(image);
        var before = game.Memory.ToArray();
        Assert.Null(Remote.Apply(game));
        // the routines first, then the host's call, then the guest's
        Assert.Equal([Page, image + 4130, image + 4017], game.Writes.Select(w => w.Address));
        Assert.Equal(Remote.Routines(image, Page), game.Writes[0].Bytes);
        Assert.Equal(RemoteKill.Size, game.Allocated);
        Assert.Equal(Page, Target(game.Read(image + 4016, 5)!, 0, image + 4016));
        Assert.Equal(Page + RemoteKill.HostAt, Target(game.Read(image + 4129, 5)!, 0, image + 4129));
        // every call and jump of the routines lands on its function, and both read the host's byte
        var code = game.Writes[0].Bytes;
        Assert.Equal([image + 5100, image + 5200, image + 5000, image + 5300], new[] { 12, 30, 36, 75 }.Select(at => Target(code, at, Page)));
        Assert.Equal(image + 6000, BitConverter.ToUInt32(code, 2));
        Assert.Equal(image + 6000, BitConverter.ToUInt32(code, 50));
        // nothing but the two calls' four bytes changed in the image
        var after = game.Memory;
        for (var i = 0; i < before.Length; i++) if (i is < 4017 or > 4020 and (< 4130 or > 4133)) Assert.Equal(before[i], after[i]);
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothing(int n, bool last)
    {
        var game = Game();
        var (at, expected) = Remote.Checks[n - 1];
        game.Memory[at + (last ? RabbitSound.Expect(expected, Image).Length - 1 : 0)]++;
        var memory = game.Memory.ToArray();
        Assert.Equal($"check {n} holds other values", Remote.Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
        Assert.Equal(memory, game.Memory);
    }

    [Theory]
    [InlineData(1, 7000)]
    [InlineData(2, 7100)]
    public void ACallFoundASecondTimeInTheCodeWritesNothing(int n, int copy)
    {
        var game = Game();
        H(Remote.Checks[n - 1].Expected).CopyTo(game.Memory, copy);
        var memory = game.Memory.ToArray();
        Assert.Equal($"check {n} is found 2 times in the game's code, not once", Remote.Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
        Assert.Equal(memory, game.Memory);
    }

    [Fact]
    public void ACallOutsideTheCodeWritesNothing()
    {
        var game = Game();
        Assert.Equal("check 1 is found 0 times in the game's code, not once", (Remote with { Code = 4021, CodeSize = 8192 - 4021 }).Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
    }

    [Fact]
    public void AnUnreadablePlaceOrCodeIsReportedAndWritesNothing()
    {
        var checks = Remote.Checks.ToArray();
        checks[1] = (8190, "00 00 00 00");
        foreach (var (patch, game, why) in new[] {
            (Remote with { Checks = checks }, Game(), "check 2 could not be read"),
            (Remote with { CodeSize = 8193 }, Game(), "the game's code could not be read"),
            (Remote, new FakeGame(0, new byte[8192]), "the game's memory could not be read") })
        {
            Assert.Equal(why, patch.Apply(game));
            Assert.Empty(game.Writes);
            Assert.Equal(0, game.Allocated);
        }
    }

    [Fact]
    public void ASecondApplicationChangesNothing()
    {
        var game = Game();
        Assert.Null(Remote.Apply(game));
        var memory = game.Memory.ToArray();
        Assert.Equal("check 1 holds other values", Remote.Apply(game));
        Assert.Equal(3, game.Writes.Count);
        Assert.Equal(memory, game.Memory);
    }

    [Fact]
    public void NoMemoryAndAFailedWriteAreReportedAndTheGuestsCallKeepsItsBytes()
    {
        var noPage = Game();
        noPage.CanAllocate = false;
        foreach (var (game, allowed, why, hostCall) in new[] {
            (noPage, int.MaxValue, "no memory could be allocated in the game", false),
            (Game(), 0, "the routines could not be written", false),
            (Game(), 1, "the host's call could not be written", false),
            // the host's call alone only keeps a dead animal dead on the host
            (Game(), 2, "the guest's call could not be written (the host's is)", true) })
        {
            game.WritesAllowed = allowed;
            var (guest, host) = (game.Read(Image + 4016, 5), game.Read(Image + 4129, 5));
            Assert.Equal(why, Remote.Apply(game));
            Assert.Equal(guest, game.Read(Image + 4016, 5));
            Assert.Equal(!hostCall, host!.SequenceEqual(game.Read(Image + 4129, 5)!));
        }
    }

    [Fact]
    public void TheOutcomeIsLogged()
    {
        var log = new GooseCallTests.Lines();
        Remote.ApplyAndLog(Game(), log);
        var refused = Game();
        refused.Memory[5300]++;
        Remote.ApplyAndLog(refused, log);
        Assert.Equal(["The game's remote kill patch is applied", "The game's remote kill patch is not applied, the game starts without it: check 8 holds other values"], log.Seen);
    }

    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));
}
