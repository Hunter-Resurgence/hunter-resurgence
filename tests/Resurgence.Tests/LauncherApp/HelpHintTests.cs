using System.Text;
using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class HelpHintTests
{
    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // a synthetic exe with the three checked places at offsets 7300, 7500 and 7700, clear of the other patches' places; the site is the first byte of the lookup, as in the real exe
    static readonly HelpHint Hint = new("synthetic", Site: 7300, Back: 7307, Assign: 7500, Checks: [
        (7300, HelpHint.Known.Checks[0].Expected),
        (7500, HelpHint.Known.Checks[1].Expected),
        (7700, HelpHint.Known.Checks[2].Expected),
    ]);

    static FakeGame Game(uint image = Image)
    {
        var game = LogLockTests.Game(image);
        foreach (var (at, expected) in Hint.Checks) H(expected).CopyTo(game.Memory, (int)at);
        return game;
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, 3).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    [Fact]
    public void TheRoutineIsTheExpectedBytesAtAnyBase()
    {
        // the routine (118 bytes) and its two filler bytes, then the table at 120 (the pointers 160, 199, 257, 304, 346 from the page; the lengths 38, 57, 46, 41, 57). Image 4194304 and image 134217728, the page at 67108864 in both
        const string table = "A000000426000000" + "C700000439000000" + "010100042E000000" + "3001000429000000" + "5A01000439000000";
        Assert.Equal("817C2404194532100F855C000000FF742408FF742408E84F00000084C074488B4C24088BD18379141072028B110FB61233C080FA5474184080FA4474124080FA4E740C4080FA4174064080FAD07513FF34C57C000004FF34C578000004E86E7440FCB001C20800C208005153558B6C2414E92131AAFCCCCC" + table,
            Convert.ToHexString(HelpHint.Known.Code(4194304, 67108864)[..160]));
        Assert.Equal("817C2404194532100F855C000000FF742408FF742408E84F00000084C074488B4C24088BD18379141072028B110FB61233C080FA5474184080FA4474124080FA4E740C4080FA4174064080FAD07513FF34C57C000004FF34C578000004E86E740004B001C20800C208005153558B6C2414E921316A04CCCC" + table,
            Convert.ToHexString(HelpHint.Known.Code(134217728, 67108864)[..160]));
        Assert.Equal(HelpHint.Size, HelpHint.Known.Code(0, 0).Length);
    }

    [Fact]
    public void TheFiveTextsAreInThePageEachEndingWithAZeroByteAndTheTableNamesThem()
    {
        var code = HelpHint.Known.Code(Image, Page);
        Assert.Equal(["Toggle {[SETTING_MAKE_SOUND]} for help", "Drücken Sie {[SETTING_MAKE_SOUND]}, um Hilfe zu erhalten", "Naciśnij {[SETTING_MAKE_SOUND]} w celu pomocy", "Aperte {[SETTING_MAKE_SOUND]} para ajuda.", "Для помощи нажмите {[SETTING_MAKE_SOUND]}"], HelpHint.Texts);
        // the first byte of each: the byte the routine tests (T, D, N, A, and the Cyrillic text's first byte)
        Assert.Equal([(byte)84, 68, 78, 65, 208], HelpHint.Texts.Select(t => Encoding.UTF8.GetBytes(t)[0]));
        Assert.Equal([38, 57, 46, 41, 57], HelpHint.Texts.Select(t => Encoding.UTF8.GetByteCount(t)));
        var at = HelpHint.Strings;
        for (var i = 0; i < 5; i++)
        {
            var bytes = Encoding.UTF8.GetBytes(HelpHint.Texts[i]);
            Assert.Equal(Page + (uint)at, BitConverter.ToUInt32(code, HelpHint.Table + 8 * i));
            Assert.Equal(bytes.Length, BitConverter.ToInt32(code, HelpHint.Table + 8 * i + 4));
            Assert.Equal(bytes, code[at..(at + bytes.Length)]);
            Assert.Equal(0, code[at + bytes.Length]);
            at += bytes.Length + 1;
        }
        Assert.Equal(code.Length, at);
    }

    [Fact]
    public void TheRealOffsetsAreWhereTheCheckedBytesShowThem()
    {
        var known = HelpHint.Known;
        var routine = known.Code(0, 0);
        Assert.Equal(known.Site, known.Checks[0].At);
        Assert.Equal(known.Assign, known.Checks[1].At);
        Assert.Equal(known.Site + 7, known.Back);
        // the site's 7 bytes are the original's first instructions, which the routine runs itself (at 106) before it jumps back
        Assert.Equal(H(known.Checks[0].Expected)[..7], routine[106..113]);
        // the caller: mov eax, ebp; call with the relative target 120 from the call's end, which is the site
        Assert.Equal(known.Site, known.Checks[2].At + 2 + 5 + 120);
    }

    [Fact]
    public void TheRealPatchRunsThroughApplyOnAnImageBuiltFromItsOwnChecks()
    {
        var known = HelpHint.Known;
        var memory = new byte[7_000_000]; // past the last checked place
        foreach (var (at, expected) in known.Checks) H(expected).CopyTo(memory, (int)at);
        var game = new FakeGame(Image, memory);
        Assert.Null(known.Apply(game));
        Assert.Equal([Page, Image + known.Site], game.Writes.Select(w => w.Address));
        Assert.Equal(known.Code(Image, Page), game.Writes[0].Bytes);
        Assert.Equal(HelpHint.Size, game.Allocated);
        // a jump to the page, then two filler bytes
        var jump = game.Writes[1].Bytes;
        Assert.Equal(233, jump[0]);
        Assert.Equal(Page, unchecked(Image + known.Site + 5 + BitConverter.ToUInt32(jump, 1)));
        Assert.Equal(H("9090"), jump[5..]);
    }

    [Theory]
    [InlineData(Image)] // the page above the image
    [InlineData(134217728u)] // the page below the image
    public void OnTheExpectedBytesTheSiteJumpsToTheRoutineAndTheRoutineJumpsAndCallsWhereTheSpecificationSays(uint image)
    {
        var game = Game(image);
        var before = game.Memory.ToArray();
        Assert.Null(Hint.Apply(game));
        // the page in one write, then the site
        Assert.Equal([Page, image + 7300], game.Writes.Select(w => w.Address));
        Assert.Equal(HelpHint.Size, game.Allocated);
        var code = game.Writes[0].Bytes;
        Assert.Equal(Hint.Code(image, Page), code);
        Assert.Equal(HelpHint.Size, code.Length);

        // the site reads jmp, the page, and two filler bytes
        var site = game.Read(image + 7300, 7)!;
        Assert.Equal(game.Writes[1].Bytes, site);
        Assert.Equal(233, site[0]);
        Assert.Equal(Page, unchecked(image + 7300 + 5 + BitConverter.ToUInt32(site, 1)));
        Assert.Equal(H("9090"), site[5..]);

        // the jne (offset 8) and the call (offset 22) land on the original's first bytes (106); the jz (offset 29) on the return false (103); the jne after the last first-byte test (offset 77) on the return true (98)
        Assert.Equal([(byte)15, 133], code[8..10]);
        Assert.Equal(Page + 106, unchecked(Page + 14 + BitConverter.ToUInt32(code, 10)));
        Assert.Equal(232, code[22]);
        Assert.Equal(Page + 106, unchecked(Page + 27 + BitConverter.ToUInt32(code, 23)));
        Assert.Equal(Page + 103, Page + 31 + (uint)code[30]);
        Assert.Equal(Page + 98, Page + 79 + (uint)code[78]);
        // the two pushes through the table (the length at table + 4, the address at table, each indexed by eax * 8), then the call of the string assignment (offset 93)
        Assert.Equal(Page + HelpHint.Table + 4, BitConverter.ToUInt32(code, 82));
        Assert.Equal(Page + HelpHint.Table, BitConverter.ToUInt32(code, 89));
        Assert.Equal(232, code[93]);
        Assert.Equal(image + 7500, unchecked(Page + 98 + BitConverter.ToUInt32(code, 94)));
        // the jump back (offset 113) lands after the site's 7 bytes
        Assert.Equal(233, code[113]);
        Assert.Equal(image + 7307, unchecked(Page + 118 + BitConverter.ToUInt32(code, 114)));

        // nothing but the site's 7 bytes changed in the image
        var after = game.Memory;
        for (var i = 0; i < before.Length; i++) if (i is < 7300 or > 7306) Assert.Equal(before[i], after[i]);
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothingAtAll(int n, bool last)
    {
        var game = Game();
        var (at, expected) = Hint.Checks[n - 1];
        game.Memory[at + (last ? H(expected).Length - 1 : 0)]++;
        Assert.Equal($"check {n} holds other values", Hint.Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
    }

    [Fact]
    public void AnotherExeWritesNothing()
    {
        var other = new FakeGame(Image, new byte[8192]);
        Assert.Equal("check 1 holds other values", Hint.Apply(other));
        Assert.Empty(other.Writes);
        Assert.Equal(0, other.Allocated);
    }

    [Theory]
    [MemberData(nameof(CheckNumbers))]
    public void AnUnreadablePlaceIsReportedAndWritesNothing(int n)
    {
        var checks = Hint.Checks.ToArray();
        checks[n - 1] = (8190, "00 00 00 00");
        var game = Game();
        Assert.Equal($"check {n} could not be read", (Hint with { Checks = checks }).Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
        var unknownImage = new FakeGame(0, new byte[8192]);
        Assert.Equal("the game's memory could not be read", Hint.Apply(unknownImage));
        Assert.Empty(unknownImage.Writes);
    }

    [Fact]
    public void ASecondApplicationChangesNothing()
    {
        var game = Game();
        Assert.Null(Hint.Apply(game));
        var memory = game.Memory.ToArray();
        Assert.Equal("check 1 holds other values", Hint.Apply(game));
        Assert.Equal(2, game.Writes.Count);
        Assert.Equal(HelpHint.Size, game.Allocated);
        Assert.Equal(memory, game.Memory);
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
            var site = game.Read(Image + 7300, 7);
            Assert.Equal(why, Hint.Apply(game));
            Assert.Equal(site, game.Read(Image + 7300, 7));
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
        Hint.ApplyAndLog(game, log);
        Assert.Equal(["The game's help hint patch is applied"], log.Seen);

        var refused = Game();
        refused.Memory[7500]++;
        log = new GooseCallTests.Lines();
        Hint.ApplyAndLog(refused, log);
        Assert.True(Synthetic.ApplyAndResume(refused, log));
        Assert.Empty(refused.Writes.Where(w => w.Address == Image + 7300));
        Assert.Equal(["The game's help hint patch is not applied, the game starts without it: check 2 holds other values", "The game's log lock is applied"], log.Seen);
    }
}
