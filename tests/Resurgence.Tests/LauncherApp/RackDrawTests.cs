using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class RackDrawTests
{
    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // an image built from the real checks (the exe's size is past the last one)
    static FakeGame Game(uint image = Image)
    {
        var memory = new byte[3_000_000];
        foreach (var (at, expected) in RackDraw.Known.Checks) H(expected).CopyTo(memory, (int)at);
        return new(image, memory);
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, RackDraw.Known.Checks.Length).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    [Theory]
    // the jump field (back into the game's code), written out by hand for each image base and page
    [InlineData(4194304u, 67108864u, "603F63FC")]
    [InlineData(4194304u, 83886080u, "603F63FB")]
    [InlineData(4194304u, 268435456u, "603F63F0")]
    [InlineData(134217728u, 67108864u, "603F2304")] // the image above the page
    [InlineData(134217728u, 16777216u, "603F2307")]
    public void TheRoutineIsTheExpectedBytesAtAnyBase(uint image, uint page, string back)
    {
        var code = RackDraw.Known.Code(image, page);
        Assert.Equal(RackDraw.Size, code.Length);
        Assert.Equal("8B442434C680E805000000" + "05B8050000E9" + back, Convert.ToHexString(code));
    }

    [Fact]
    public void TheRoutineReplaysTheReplacedCodeAndClearsTheFlagAtTheSumOfTheCheckedDistances()
    {
        var known = RackDraw.Known;
        var code = known.Code(0, 0);
        var site = H(known.Checks[1].Expected);
        // the nine replaced bytes are in the routine: the first instruction at its start, the second after the cleared byte
        Assert.Equal(site[..4], code[..4]);
        Assert.Equal(site[4..9], code[11..16]);
        // the cleared byte is at the species record (the stack slot of the replaced code) plus the sum of three distances that the checked bytes show:
        // the generator's offset (the replaced add), the distribution's offset in it (the draw function), the flag's offset in the distribution (the pair maker)
        var generator = BitConverter.ToInt32(site, 5);
        var distribution = H(known.Checks[2].Expected)[7];
        var flag = H(known.Checks[3].Expected)[3];
        Assert.Equal(H("C680"), code[4..6]);
        Assert.Equal(generator + distribution + flag, BitConverter.ToInt32(code, 6));
        Assert.Equal(0, code[10]);
        // the pair maker's other two flag accesses use the same distance
        Assert.Equal(flag, H(known.Checks[4].Expected)[2]);
        Assert.Equal(flag, H(known.Checks[4].Expected)[8]);
        // the species record is read from the stack slot that the first check shows too
        Assert.Equal(site[3], H(known.Checks[0].Expected)[3]);
        // the routine ends with the jump back
        Assert.Equal(233, code[16]);
    }

    [Fact]
    public void TheRealOffsetsAreWhereTheCheckedBytesShowThem()
    {
        var known = RackDraw.Known;
        Assert.Equal(LogLock.Known.ExeSha256, known.ExeSha256);
        Assert.Equal(known.Site, known.Checks[1].At);
        // the game's code goes on right after the 9 replaced bytes of the checked site
        Assert.Equal(known.Site + 9, known.Back);
    }

    [Fact]
    public void TheFiveCheckedPlacesAreOneChainOfCallsAndJumps()
    {
        var checks = RackDraw.Known.Checks.Select(c => (c.At, Bytes: H(c.Expected))).ToArray();
        // the call after the replaced bytes (check 2) lands on the start of the function that check 3 shows: the 15 bytes before it are that function's start
        Assert.Equal(232, checks[1].Bytes[15]);
        Assert.Equal(checks[2].At - 15, checks[1].At + 20 + BitConverter.ToUInt32(checks[1].Bytes, 16));
        // the call inside that function (check 3) lands on the start of check 4
        Assert.Equal(232, checks[2].Bytes[14]);
        Assert.Equal(checks[3].At, checks[2].At + 19 + BitConverter.ToUInt32(checks[2].Bytes, 15));
        // the short jump in check 4 lands on the instruction of check 5 that clears the flag
        Assert.Equal(117, checks[3].Bytes[5]);
        Assert.Equal(checks[4].At + 6, checks[3].At + 7 + checks[3].Bytes[6]);
        Assert.Equal(H("C6 47 28 00"), checks[4].Bytes[6..10]);
    }

    [Theory]
    [InlineData(Image)]
    [InlineData(134217728u)]
    public void OnTheExpectedBytesTheRoutineIsWrittenFirstAndThenTheNineSiteBytesInOneWrite(uint image)
    {
        var known = RackDraw.Known;
        var game = Game(image);
        var before = game.Memory.ToArray();
        Assert.Null(known.Apply(game));
        Assert.Equal([Page, image + known.Site], game.Writes.Select(w => w.Address));
        Assert.Equal(RackDraw.Size, game.Allocated);
        Assert.Equal(known.Code(image, Page), game.Writes[0].Bytes);
        // the site: jmp to the page, then four filler bytes, ending where the replaced instructions ended
        var jump = game.Writes[1].Bytes;
        Assert.Equal(9, jump.Length);
        Assert.Equal(233, jump[0]);
        Assert.Equal(Page, unchecked(image + known.Site + 5 + BitConverter.ToUInt32(jump, 1)));
        Assert.Equal(H("90909090"), jump[5..]);
        // nothing but the site's nine bytes changed in the image
        for (var i = 0; i < before.Length; i++) if (i < known.Site || i >= known.Site + 9) Assert.Equal(before[i], game.Memory[i]);
        // the routine's jump lands where the site's nine bytes end
        Assert.Equal(image + known.Back, unchecked(Page + RackDraw.Size + BitConverter.ToUInt32(game.PageMemory, RackDraw.Size - 4)));
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothingAtAll(int n, bool last)
    {
        var game = Game();
        var (at, expected) = RackDraw.Known.Checks[n - 1];
        game.Memory[at + (last ? H(expected).Length - 1 : 0)]++;
        Assert.Equal($"check {n} holds other values", RackDraw.Known.Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
    }

    [Fact]
    public void AnotherExeAndAnUnreadableImageWriteNothing()
    {
        var other = new FakeGame(Image, new byte[3_000_000]);
        Assert.Equal("check 1 holds other values", RackDraw.Known.Apply(other));
        Assert.Empty(other.Writes);
        Assert.Equal(0, other.Allocated);
        var tooShort = new FakeGame(Image, new byte[8192]);
        Assert.Equal("check 1 could not be read", RackDraw.Known.Apply(tooShort));
        Assert.Empty(tooShort.Writes);
        Assert.Equal(0, tooShort.Allocated);
        var unknownImage = new FakeGame(0, new byte[8192]);
        Assert.Equal("the game's memory could not be read", RackDraw.Known.Apply(unknownImage));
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
            var site = game.Read(Image + RackDraw.Known.Site, 9);
            Assert.Equal(why, RackDraw.Known.Apply(game));
            Assert.Equal(site, game.Read(Image + RackDraw.Known.Site, 9));
        }
        Assert.Empty(noPage.Writes);
        Assert.Empty(noRoutine.Writes);
        // a failed final write leaves the routine present in the page but not activated: the game's bytes at the site are unchanged
        Assert.Equal([Page], noJump.Writes.Select(w => w.Address));
        Assert.Equal(RackDraw.Known.Code(Image, Page), noJump.PageMemory[..RackDraw.Size]);
        Assert.Equal(H("8B 44 24 34 05 B8 05 00 00"), noJump.Read(Image + RackDraw.Known.Site, 9));
    }

    [Fact]
    public void TheOutcomeIsLogged()
    {
        var log = new GooseCallTests.Lines();
        RackDraw.Known.ApplyAndLog(Game(), log);
        Assert.Equal(["The game's antler build patch is applied"], log.Seen);

        var refused = Game();
        refused.Memory[RackDraw.Known.Checks[3].At]++;
        log = new GooseCallTests.Lines();
        RackDraw.Known.ApplyAndLog(refused, log);
        Assert.Empty(refused.Writes);
        Assert.Equal(["The game's antler build patch is not applied, the game starts without it: check 4 holds other values"], log.Seen);
    }
}
