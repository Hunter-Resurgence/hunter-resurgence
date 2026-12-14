using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class PredatorSelfTests
{
    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // an image built from the real checks (the exe's size is past the last one)
    static FakeGame Game(uint image = Image)
    {
        var memory = new byte[2_300_000];
        foreach (var (at, expected) in PredatorSelf.Known.Checks) H(expected).CopyTo(memory, (int)at);
        return new(image, memory);
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, PredatorSelf.Known.Checks.Length).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    [Theory]
    // the two jump fields (to the next animal step, and back into the game's code), written out by hand for each image base and page
    [InlineData(4194304u, 67108864u, "A21161FC", "BD1061FC")]
    [InlineData(134217728u, 67108864u, "A2112104", "BD102104")] // the image above the page
    [InlineData(4194304u, 83886080u, "A21161FB", "BD1061FB")]
    [InlineData(4194304u, 268435456u, "A21161F0", "BD1061F0")]
    public void TheRoutineIsTheExpectedBytesAtAnyBase(uint image, uint page, string skip, string back)
    {
        var code = PredatorSelf.Known.Code(image, page);
        Assert.Equal(PredatorSelf.Size, code.Length);
        Assert.Equal("8B04AE518B4C24543B817404000075108B4C244880792E00740659E9" + skip + "5938989C1E0000E9" + back, Convert.ToHexString(code));
    }

    [Fact]
    public void TheRoutineReplaysTheReplacedCodeAndItsShortJumpsLandOnTheReplay()
    {
        var known = PredatorSelf.Known;
        var code = known.Code(0, 0);
        var site = H(known.Checks[2].Expected);
        // the replaced bytes are in the routine: the first part at its start, the rest after the register is restored
        Assert.Equal(site[..3], code[..3]);
        Assert.Equal(site[3..9], code[33..39]);
        // both short jumps that keep the game's behaviour land on the restore that precedes the replayed rest
        Assert.Equal(32, 16 + code[15]);
        Assert.Equal(32, 26 + code[25]);
        Assert.Equal(89, code[32]);
        // the routine ends with the jump back to the game's own jump
        Assert.Equal(233, code[39]);
    }

    [Fact]
    public void TheRealOffsetsAreWhereTheCheckedBytesShowThem()
    {
        var known = PredatorSelf.Known;
        Assert.Equal(LogLock.Known.ExeSha256, known.ExeSha256);
        Assert.Equal(known.Site, known.Checks[2].At);
        // the jump back is the game's own conditional jump, right after the 9 replaced bytes of the checked site
        Assert.Equal(known.Site + 9, known.Back);
        var site = H(known.Checks[2].Expected);
        Assert.Equal(H("0F 85"), site[9..11]);
        // that jump's target, read from the displacement inside the checked bytes, is the step the routine skips to
        Assert.Equal(known.Skip, known.Back + 6 + BitConverter.ToUInt32(site, 11));
        // and that step is the start of the last checked range after its first two bytes
        Assert.Equal(known.Skip, known.Checks[4].At + 2);
    }

    [Theory]
    [InlineData(Image)]
    [InlineData(134217728u)]
    public void OnTheExpectedBytesTheRoutineIsWrittenFirstAndThenTheNineSiteBytesInOneWrite(uint image)
    {
        var known = PredatorSelf.Known;
        var game = Game(image);
        var before = game.Memory.ToArray();
        Assert.Null(known.Apply(game));
        Assert.Equal([Page, image + known.Site], game.Writes.Select(w => w.Address));
        Assert.Equal(PredatorSelf.Size, game.Allocated);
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
        var (at, expected) = PredatorSelf.Known.Checks[n - 1];
        game.Memory[at + (last ? H(expected).Length - 1 : 0)]++;
        Assert.Equal($"check {n} holds other values", PredatorSelf.Known.Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
    }

    [Fact]
    public void AnotherExeAndAnUnreadableImageWriteNothing()
    {
        var other = new FakeGame(Image, new byte[2_300_000]);
        Assert.Equal("check 1 holds other values", PredatorSelf.Known.Apply(other));
        Assert.Empty(other.Writes);
        Assert.Equal(0, other.Allocated);
        var tooShort = new FakeGame(Image, new byte[8192]);
        Assert.Equal("check 1 could not be read", PredatorSelf.Known.Apply(tooShort));
        var unknownImage = new FakeGame(0, new byte[8192]);
        Assert.Equal("the game's memory could not be read", PredatorSelf.Known.Apply(unknownImage));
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
            var site = game.Read(Image + PredatorSelf.Known.Site, 9);
            Assert.Equal(why, PredatorSelf.Known.Apply(game));
            Assert.Equal(site, game.Read(Image + PredatorSelf.Known.Site, 9));
        }
        Assert.Empty(noPage.Writes);
        Assert.Empty(noRoutine.Writes);
        Assert.Equal([Page], noJump.Writes.Select(w => w.Address));
    }

    [Fact]
    public void TheOutcomeIsLogged()
    {
        var log = new GooseCallTests.Lines();
        PredatorSelf.Known.ApplyAndLog(Game(), log);
        Assert.Equal(["The game's own-predator patch is applied"], log.Seen);

        var refused = Game();
        refused.Memory[PredatorSelf.Known.Checks[3].At]++;
        log = new GooseCallTests.Lines();
        PredatorSelf.Known.ApplyAndLog(refused, log);
        Assert.Empty(refused.Writes);
        Assert.Equal(["The game's own-predator patch is not applied, the game starts without it: check 4 holds other values"], log.Seen);
    }
}
