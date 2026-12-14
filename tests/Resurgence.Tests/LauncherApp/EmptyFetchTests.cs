using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class EmptyFetchTests
{
    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // an image built from the real checks (the exe's size is past the last one)
    static FakeGame Game(uint image = Image)
    {
        var memory = new byte[3_800_000];
        foreach (var (at, expected) in EmptyFetch.Known.Checks) H(expected).CopyTo(memory, (int)at);
        return new(image, memory);
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, EmptyFetch.Known.Checks.Length).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    [Theory]
    // the three jump fields (the character function, back to the bird's move, and on to the timer reset), written out by hand for each image base and page
    [InlineData(4194304u, 67108864u, "F3BE65FC", "ED7479FC", "F47479FC")]
    [InlineData(134217728u, 67108864u, "F3BE2504", "ED743904", "F4743904")] // the image above the page
    [InlineData(4194304u, 83886080u, "F3BE65FB", "ED7479FB", "F47479FB")]
    [InlineData(4194304u, 268435456u, "F3BE65F0", "ED7479F0", "F47479F0")]
    public void TheRoutineIsTheExpectedBytesAtAnyBase(uint image, uint page, string character, string back, string skip)
    {
        var code = EmptyFetch.Known.Code(image, page);
        Assert.Equal(EmptyFetch.Size, code.Length);
        Assert.Equal("8B44241C85C0740EE8" + character + "85C07405E9" + back + "E9" + skip, Convert.ToHexString(code));
    }

    [Fact]
    public void TheRoutineReplaysTheReplacedCodeAndItsShortJumpsLandOnTheJumpToTheTimerReset()
    {
        var known = EmptyFetch.Known;
        var code = known.Code(0, 0);
        var site = H(known.Checks[4].Expected);
        // the replaced bytes are in the routine: the load of the bird, and the opcode of the call after the test of it
        Assert.Equal(site[..4], code[..4]);
        Assert.Equal(site[4], code[8]);
        // both short jumps (after the bird and after its character is tested) land on the last jump, the one to the timer reset
        Assert.Equal(22, 8 + code[7]);
        Assert.Equal(22, 17 + code[16]);
        Assert.Equal(233, code[22]);
        // the jump to the bird's move comes just before it
        Assert.Equal(233, code[17]);
    }

    [Fact]
    public void TheRealOffsetsAreWhereTheCheckedBytesShowThem()
    {
        var known = EmptyFetch.Known;
        Assert.Equal(LogLock.Known.ExeSha256, known.ExeSha256);
        var site = H(known.Checks[4].Expected);
        Assert.Equal(known.Site, known.Checks[4].At);
        // the site is the load of the bird, then the call
        Assert.Equal(H("8B 44 24 1C E8"), site[..5]);
        // that call's target, read from the displacement inside the checked bytes, is the function the routine calls, and the function's check starts there
        Assert.Equal(known.Character, known.Site + 9 + BitConverter.ToUInt32(site, 5));
        Assert.Equal(known.Character, known.Checks[5].At);
        // the jump back is the game's own code right after the nine replaced bytes, and the skip is the timer reset after the bird's move; both lie in the checked bytes
        Assert.Equal(known.Site + 9, known.Back);
        Assert.Equal(H("8B 10"), site[9..11]);
        Assert.Equal(known.Site + 21, known.Skip);
        Assert.Equal(H("8B 44 24 24 0F 57 C0"), site[21..28]);
        // the call before the site ends where the site starts
        Assert.Equal(known.Site, known.Checks[3].At + 5);
    }

    [Fact]
    public void TheChecksDoNotCollideWithTheDogAnswerPatchWhichWritesTheSameFunction()
    {
        // the dog answer patch changes the target of one call: the four bytes after its opcode
        var written = (From: DogAnswer.Known.Site + 1, To: DogAnswer.Known.Site + 5);
        foreach (var (at, expected) in EmptyFetch.Known.Checks)
            Assert.False(at < written.To && written.From < at + H(expected).Length);
        foreach (var (at, expected) in DogAnswer.Known.Checks)
            Assert.False(at < EmptyFetch.Known.Site + 9 && EmptyFetch.Known.Site < at + H(expected).Length);
        // and both apply to one image, in the order the start uses
        var game = Game();
        foreach (var (at, expected) in DogAnswer.Known.Checks) H(expected).CopyTo(game.Memory, (int)at);
        Assert.Null(DogAnswer.Known.Apply(game));
        Assert.Null(EmptyFetch.Known.Apply(game));
    }

    [Theory]
    [InlineData(Image)]
    [InlineData(134217728u)]
    public void OnTheExpectedBytesTheRoutineIsWrittenFirstAndThenTheNineSiteBytesInOneWrite(uint image)
    {
        var known = EmptyFetch.Known;
        var game = Game(image);
        var before = game.Memory.ToArray();
        Assert.Null(known.Apply(game));
        Assert.Equal([Page, image + known.Site], game.Writes.Select(w => w.Address));
        Assert.Equal(EmptyFetch.Size, game.Allocated);
        Assert.Equal(known.Code(image, Page), game.Writes[0].Bytes);
        // the site: jmp to the page, then four filler bytes, ending where the replaced instructions ended
        var jump = game.Writes[1].Bytes;
        Assert.Equal(9, jump.Length);
        Assert.Equal(233, jump[0]);
        Assert.Equal(Page, unchecked(image + known.Site + 5 + BitConverter.ToUInt32(jump, 1)));
        Assert.Equal(H("90909090"), jump[5..]);
        // nothing but the site's nine bytes changed in the image
        for (var i = 0; i < before.Length; i++) if (i < known.Site || i >= known.Site + 9) Assert.Equal(before[i], game.Memory[i]);
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothingAtAll(int n, bool last)
    {
        var game = Game();
        var (at, expected) = EmptyFetch.Known.Checks[n - 1];
        game.Memory[at + (last ? H(expected).Length - 1 : 0)]++;
        Assert.Equal($"check {n} holds other values", EmptyFetch.Known.Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
    }

    [Fact]
    public void AnotherExeAndAnUnreadableImageWriteNothing()
    {
        var other = new FakeGame(Image, new byte[3_800_000]);
        Assert.Equal("check 1 holds other values", EmptyFetch.Known.Apply(other));
        Assert.Empty(other.Writes);
        Assert.Equal(0, other.Allocated);
        var tooShort = new FakeGame(Image, new byte[8192]);
        Assert.Equal("check 1 could not be read", EmptyFetch.Known.Apply(tooShort));
        var unknownImage = new FakeGame(0, new byte[8192]);
        Assert.Equal("the game's memory could not be read", EmptyFetch.Known.Apply(unknownImage));
        Assert.Empty(unknownImage.Writes);
    }

    [Fact]
    public void NoMemoryAndAFailedWriteAreReportedAndTheSiteKeepsItsBytes()
    {
        var noPage = Game();
        noPage.CanAllocate = false;
        var noRoutine = Game();
        noRoutine.WritesAllowed = 0;
        var noJump = Game();
        noJump.WritesAllowed = 1; // the routine is written, the site is not
        foreach (var (game, why) in new[] { (noPage, "no memory could be allocated in the game"), (noRoutine, "the routine could not be written"), (noJump, "the jump to the routine could not be written") })
        {
            var site = game.Read(Image + EmptyFetch.Known.Site, 9);
            Assert.Equal(why, EmptyFetch.Known.Apply(game));
            Assert.Equal(site, game.Read(Image + EmptyFetch.Known.Site, 9));
        }
        Assert.Empty(noPage.Writes);
        Assert.Empty(noRoutine.Writes);
        // a failed final write leaves the routine present but not activated
        Assert.Equal([Page], noJump.Writes.Select(w => w.Address));
        Assert.Equal(EmptyFetch.Known.Code(Image, Page), noJump.PageMemory[..EmptyFetch.Size]);
    }

    [Fact]
    public void TheOutcomeIsLogged()
    {
        var log = new GooseCallTests.Lines();
        EmptyFetch.Known.ApplyAndLog(Game(), log);
        Assert.Equal(["The game's empty fetch patch is applied"], log.Seen);

        var refused = Game();
        refused.Memory[EmptyFetch.Known.Checks[3].At]++;
        log = new GooseCallTests.Lines();
        EmptyFetch.Known.ApplyAndLog(refused, log);
        Assert.Empty(refused.Writes);
        Assert.Equal(["The game's empty fetch patch is not applied, the game starts without it: check 4 holds other values"], log.Seen);
    }
}
