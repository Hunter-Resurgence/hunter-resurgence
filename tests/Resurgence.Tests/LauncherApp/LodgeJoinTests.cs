using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class LodgeJoinTests
{
    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // a synthetic exe: the places below, beside the other patches' places (all below 5100); the jump at 5600 reaches the handler's end at 6000, and the two functions are at 6200 and 6400 with the real starts and tails
    static readonly LodgeJoin Join = new("synthetic", Site: 5600, Back: 6000, Instance: 6200, Push: 6400, Checks: [
        (5585, "E8 93 52 F3 FF 8D 55 20 8B C8 E8 B9 C1 F0 FF E9 8B 01 00 00"),  // the jump's displacement: 6000 - 5605
        (6200, LodgeJoin.Known.Checks[1].Expected),
        (6400, LodgeJoin.Known.Checks[2].Expected),
        (6407, LodgeJoin.Known.Checks[3].Expected),
        (6469, LodgeJoin.Known.Checks[4].Expected),
        (6716, LodgeJoin.Known.Checks[5].Expected),
    ]);

    static FakeGame Game(uint image = Image)
    {
        var game = GooseCallTests.Game(image);
        foreach (var (at, expected) in Join.Checks) H(expected).CopyTo(game.Memory, (int)at);
        return game;
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, 6).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    [Fact]
    public void TheRoutineIsTheExpectedBytesAtAnyBase()
    {
        // push esi; movzx eax, byte [ebp+28]; push eax; push [ebp+24]; push [ebp+20]; push [ebp+16]; call the queue getter; mov esi, eax; call the queue routine; pop esi; jmp the handler's end.
        // Each rel32 is the target minus the end of its instruction at the page. Image 4194304 with the page above it, and image 134217728 with the page below it
        Assert.Equal("560FB6451C50FF7518FF7514FF7510E83CB945FC8BF0E8F5BF45FC5EE9289054FC", Convert.ToHexString(LodgeJoin.Known.Code(4194304, 67108864)));
        Assert.Equal("560FB6451C50FF7518FF7514FF7510E83CB905048BF0E8F5BF05045EE928901404", Convert.ToHexString(LodgeJoin.Known.Code(134217728, 67108864)));
        Assert.Equal(LodgeJoin.Size, LodgeJoin.Known.Code(0, 0).Length);
        Assert.Equal(33, LodgeJoin.Size);
        Assert.Equal(LogLock.Known.ExeSha256, LodgeJoin.Known.ExeSha256);
        Assert.Equal(6, LodgeJoin.Known.Checks.Length);
    }

    [Theory]
    [InlineData(Image, Page)]
    [InlineData(134217728u, Page)]
    [InlineData(Image, 2147483648u)]
    public void TheRoutineCallsAndJumpsToTheCheckedFunctionsAndTheHandlersEnd(uint image, uint page)
    {
        var known = LodgeJoin.Known;
        var code = known.Code(image, page);
        // the three rel32 fields are at 16, 23 and 29, each relative to the byte after its instruction
        Assert.Equal(232, code[15]);
        Assert.Equal(image + known.Instance, unchecked(page + 20 + BitConverter.ToUInt32(code, 16)));
        Assert.Equal(232, code[22]);
        Assert.Equal(image + known.Push, unchecked(page + 27 + BitConverter.ToUInt32(code, 23)));
        Assert.Equal(233, code[28]);
        Assert.Equal(image + known.Back, unchecked(page + 33 + BitConverter.ToUInt32(code, 29)));
    }

    [Fact]
    public void TheRealChecksEndWhereTheJumpIsAndItsOriginalTargetIsTheHandlersEnd()
    {
        var known = LodgeJoin.Known;
        var (at, expected) = known.Checks[0];
        var bytes = H(expected);
        Assert.Equal(known.Site, at + 15);
        Assert.Equal(233, bytes[15]);
        // the jump's own target, from the bytes the first check demands, is where the routine jumps back to
        Assert.Equal(known.Back, unchecked(known.Site + 5 + BitConverter.ToUInt32(bytes, 16)));
        // the functions and the places inside the queue routine are the ones the other checks read
        Assert.Equal(known.Instance, known.Checks[1].At);
        Assert.Equal(known.Push, known.Checks[2].At);
        Assert.Equal(known.Push + 7, known.Checks[3].At);  // after the push of the frame's one relocated address
        Assert.Equal(known.Push + 69, known.Checks[4].At);
        Assert.Equal(known.Push + 316, known.Checks[5].At);
        // the permission is compared as one byte at the fourth argument, and the queue routine removes four arguments
        Assert.Equal(H("80 BC 24 24 01 00 00 00"), H(known.Checks[4].Expected));
        Assert.Equal(16, H(known.Checks[5].Expected)[1]);
    }

    [Fact]
    public void TheRealPatchRunsThroughApplyOnAnImageBuiltFromItsOwnChecks()
    {
        var known = LodgeJoin.Known;
        var memory = new byte[1_500_000];  // past the last checked place
        foreach (var (at, expected) in known.Checks) H(expected).CopyTo(memory, (int)at);
        var game = new FakeGame(Image, memory);
        Assert.Null(known.Apply(game));
        Assert.Equal([Page, Image + known.Site + 1], game.Writes.Select(w => w.Address));
        Assert.Equal(known.Code(Image, Page), game.Writes[0].Bytes);
        Assert.Equal(unchecked(Page - (Image + known.Site + 5)), BitConverter.ToUInt32(game.Writes[1].Bytes));
    }

    [Theory]
    [InlineData(Image)]  // the page above the image
    [InlineData(134217728u)]  // the page below the image
    public void OnTheExpectedBytesTheJumpPointsAtTheRoutineAndOnlyItsDisplacementChanges(uint image)
    {
        var game = Game(image);
        var before = game.Memory.ToArray();
        Assert.Null(Join.Apply(game));
        Assert.Equal([Page, image + 5601], game.Writes.Select(w => w.Address));
        Assert.Equal(Join.Code(image, Page), game.Writes[0].Bytes);
        Assert.Equal(4, game.Writes[1].Bytes.Length);
        Assert.Equal(LodgeJoin.Size, game.Allocated);
        var jump = game.Read(image + 5600, 5)!;
        Assert.Equal(233, jump[0]);
        Assert.Equal(Page, unchecked(image + 5605 + BitConverter.ToUInt32(jump, 1)));
        // nothing but the jump's four bytes changed in the image
        var after = game.Memory;
        for (var i = 0; i < before.Length; i++) if (i is < 5601 or > 5604) Assert.Equal(before[i], after[i]);
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothing(int n, bool last)
    {
        var game = Game();
        var (at, expected) = Join.Checks[n - 1];
        game.Memory[at + (last ? H(expected).Length - 1 : 0)]++;
        Assert.Equal($"check {n} holds other values", Join.Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
    }

    [Theory]
    [MemberData(nameof(CheckNumbers))]
    public void AnUnreadablePlaceIsReportedAndWritesNothing(int n)
    {
        var checks = Join.Checks.ToArray();
        checks[n - 1] = (8190, "00 00 00 00");
        var game = Game();
        Assert.Equal($"check {n} could not be read", (Join with { Checks = checks }).Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
        var unknownImage = new FakeGame(0, new byte[8192]);
        Assert.Equal("the game's memory could not be read", Join.Apply(unknownImage));
        Assert.Empty(unknownImage.Writes);
    }

    [Fact]
    public void ASecondApplicationChangesNothing()
    {
        var game = Game();
        Assert.Null(Join.Apply(game));
        var memory = game.Memory.ToArray();
        Assert.Equal("check 1 holds other values", Join.Apply(game));  // the jump no longer goes where it did
        Assert.Equal(2, game.Writes.Count);
        Assert.Equal(LodgeJoin.Size, game.Allocated);
        Assert.Equal(memory, game.Memory);
    }

    [Fact]
    public void NoMemoryAndAFailedWriteAreReportedAndTheJumpKeepsItsBytes()
    {
        var noPage = Game();
        noPage.CanAllocate = false;
        var noRoutine = Game();
        noRoutine.WritesAllowed = 0;
        var noJump = Game();
        noJump.WritesAllowed = 1;  // the routine is written, the jump is not
        foreach (var (game, why) in new[] { (noPage, "no memory could be allocated in the game"), (noRoutine, "the routine could not be written"), (noJump, "the jump could not be written") })
        {
            var jump = game.Read(Image + 5600, 5);
            Assert.Equal(why, Join.Apply(game));
            Assert.Equal(jump, game.Read(Image + 5600, 5));
        }
        Assert.Empty(noPage.Writes);
        Assert.Empty(noRoutine.Writes);
        Assert.Equal([Page], noJump.Writes.Select(w => w.Address));
    }

    [Fact]
    public void TheOutcomeIsLoggedAndTheLogLockIsIndependent()
    {
        var game = Game();
        var log = new GooseCallTests.Lines();
        Join.ApplyAndLog(game, log);
        Assert.Equal(["The game's lodge join patch is applied"], log.Seen);

        var refused = Game();
        refused.Memory[6716]++;
        log = new GooseCallTests.Lines();
        Join.ApplyAndLog(refused, log);
        Assert.True(Synthetic.ApplyAndResume(refused, log));
        Assert.Empty(refused.Writes.Where(w => w.Address == Image + 5601));
        Assert.Equal(["The game's lodge join patch is not applied, the game starts without it: check 6 holds other values", "The game's log lock is applied"], log.Seen);
    }
}
