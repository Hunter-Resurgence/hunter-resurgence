using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class LodgeRecountTests
{
    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // an image built from the real checks and the import's two places (the exe's size is past the last one)
    static FakeGame Game(uint image = Image)
    {
        var known = LodgeRecount.Known;
        var memory = new byte[11_900_000];
        foreach (var (at, expected) in known.Checks) H(expected).CopyTo(memory, (int)at);
        BitConverter.GetBytes(known.TickName).CopyTo(memory, (int)known.Tick);
        "GetTickCount\0"u8.ToArray().CopyTo(memory, (int)known.TickName + 2);
        return new(image, memory);
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, LodgeRecount.Known.Checks.Length).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    [Theory]
    // the fields that depend on the image base and the page, written out by hand: the import's address, the stamp's address (five times), the two jumps back into the game
    [InlineData(4194304u, 67108864u, "58A1D500", "60000004", "534C45FC", "444C45FC")]
    [InlineData(134217728u, 67108864u, "58A19508", "60000004", "534C0504", "444C0504")] // the image above the page
    [InlineData(4194304u, 83886080u, "58A1D500", "60000005", "534C45FB", "444C45FB")]
    [InlineData(4194304u, 268435456u, "58A1D500", "60000010", "534C45F0", "444C45F0")]
    public void TheRoutineIsTheExpectedBytesAtAnyBase(uint image, uint page, string tick, string cell, string back, string idleBack)
    {
        var code = LodgeRecount.Known.Code(image, page);
        Assert.Equal(LodgeRecount.Size, code.Length);
        Assert.Equal(("80BEAA00000000 7446 505152 FF15" + tick + "833D" + cell + "00 7507 A3" + cell + "EB1E 2B05" + cell + "3D88130000 7211 C705" + cell
            + "00000000 C686AA00000000 5A5958 80BEAA00000000 E9" + back + "C705" + cell + "00000000 E9" + idleBack + "CCCC 00000000").Replace(" ", ""), Convert.ToHexString(code));
    }

    [Fact]
    public void TheShortJumpsLandWhereTheRoutineIsLaidOut()
    {
        var code = LodgeRecount.Known.Code(0, 0);
        // not counting: je to the reset; no stamp yet: jne to the time test; the stamp is written: jmp to the end; time not up: jb to the end
        Assert.Equal(0x74, code[7]);
        Assert.Equal(79, 9 + code[8]);
        Assert.Equal(0x75, code[25]);
        Assert.Equal(34, 27 + code[26]);
        Assert.Equal(0xEB, code[32]);
        Assert.Equal(64, 34 + code[33]);
        Assert.Equal(0x72, code[45]);
        Assert.Equal(64, 47 + code[46]);
        // the end restores the three registers (pop edx, ecx, eax), the reset is the instruction after the first jump back
        Assert.Equal(H("5A5958"), code[64..67]);
        Assert.Equal(233, code[74]);
        Assert.Equal(H("C705"), code[79..81]);
        Assert.Equal(233, code[89]);
        // the stamp is the page's last word, aligned, and the routine's own bytes end before it
        Assert.Equal(LodgeRecount.Cell, 94 + 2);
        Assert.Equal(LodgeRecount.Size, LodgeRecount.Cell + 4);
        Assert.Equal(H("CCCC"), code[94..96]);
        // the time test compares with the limit, in milliseconds
        Assert.Equal(LodgeRecount.Limit, BitConverter.ToInt32(code, 41));
        Assert.Equal(5000, LodgeRecount.Limit);
    }

    [Fact]
    public void TheRealOffsetsAreWhereTheCheckedBytesShowThem()
    {
        var known = LodgeRecount.Known;
        Assert.Equal(LogLock.Known.ExeSha256, known.ExeSha256);
        // the site is the test of the byte, 2 bytes into the second check, and what the routine replays at its start and end
        var second = H(known.Checks[1].Expected);
        Assert.Equal(known.Site, known.Checks[1].At + 2);
        var replaced = second[2..9];
        var code = known.Code(0, 0);
        Assert.Equal(replaced, code[..7]);
        Assert.Equal(replaced, code[67..74]);
        // the game goes on 7 bytes later, at the instructions that do not touch the flags, up to its jump that refuses
        Assert.Equal(known.Site + 7, known.Back);
        Assert.Equal(H("0F 85"), second[^6..^4]);
        // that jump lands on the refusal that the third place sets (after the instruction that sets the byte)
        Assert.Equal(known.Checks[3].At + 7, known.Checks[1].At + second.Length + BitConverter.ToInt32(second, second.Length - 4));
        // the byte is at the same offset (170) in the test, in the place that sets it and in the handler that clears it
        Assert.Equal(170, BitConverter.ToInt32(second, 4));
        Assert.Equal(170, BitConverter.ToInt32(H(known.Checks[3].Expected), 2));
        Assert.Equal(170, BitConverter.ToInt32(H(known.Checks[4].Expected), 18));
        // the routine's own test uses it too
        Assert.Equal(170, BitConverter.ToInt32(code, 2));
    }

    [Fact]
    public void ItNeverOverlapsAnotherLodgePatch()
    {
        var known = LodgeRecount.Known;
        var mine = (From: known.Site, To: known.Site + 7);
        (uint From, uint To)[] others = [(LodgeJoin.Known.Site + 1, LodgeJoin.Known.Site + 5), (LodgeFlag.Known.Site, LodgeFlag.Known.Site + 13),
            .. LodgeFar.Known.Writes.Select(w => (w.Site, w.Site + (uint)H(w.Now).Length))];
        foreach (var other in others) Assert.True(mine.To <= other.From || other.To <= mine.From);
    }

    [Theory]
    [InlineData(Image)]
    [InlineData(134217728u)]
    public void OnTheExpectedBytesTheRoutineIsWrittenFirstAndThenTheSevenSiteBytesInOneWrite(uint image)
    {
        var known = LodgeRecount.Known;
        var game = Game(image);
        var before = game.Memory.ToArray();
        Assert.Null(known.Apply(game));
        Assert.Equal([Page, image + known.Site], game.Writes.Select(w => w.Address));
        Assert.Equal(LodgeRecount.Size, game.Allocated);
        // the stamp is in the page, which must be writable
        Assert.True(game.LastWritable);
        Assert.Equal(known.Code(image, Page), game.Writes[0].Bytes);
        // the site: jmp to the page, then two filler bytes, ending where the replaced test ended
        var jump = game.Writes[1].Bytes;
        Assert.Equal(7, jump.Length);
        Assert.Equal(233, jump[0]);
        Assert.Equal(Page, unchecked(image + known.Site + 5 + BitConverter.ToUInt32(jump, 1)));
        Assert.Equal(H("9090"), jump[5..]);
        // nothing but the site's seven bytes changed in the image
        for (var i = 0; i < before.Length; i++) if (i < known.Site || i >= known.Site + 7) Assert.Equal(before[i], game.Memory[i]);
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothingAtAll(int n, bool last)
    {
        var game = Game();
        var (at, expected) = LodgeRecount.Known.Checks[n - 1];
        game.Memory[at + (last ? H(expected).Length - 1 : 0)]++;
        Assert.Equal($"check {n} holds other values", LodgeRecount.Known.Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
    }

    [Fact]
    public void AnotherImportInTheSlotOrAnotherNameWritesNothingAtAll()
    {
        var known = LodgeRecount.Known;
        var slot = Game();
        slot.Memory[known.Tick]++;
        Assert.Equal("other values in the import of GetTickCount", known.Apply(slot));
        var name = Game();
        name.Memory[known.TickName + 2 + 11]++;
        Assert.Equal("other values in the name of GetTickCount", known.Apply(name));
        foreach (var game in new[] { slot, name })
        {
            Assert.Empty(game.Writes);
            Assert.Equal(0, game.Allocated);
        }
    }

    [Fact]
    public void AnotherExeAndAnUnreadableImageWriteNothing()
    {
        var other = new FakeGame(Image, new byte[11_900_000]);
        Assert.Equal("check 1 holds other values", LodgeRecount.Known.Apply(other));
        Assert.Empty(other.Writes);
        Assert.Equal(0, other.Allocated);
        var tooShort = new FakeGame(Image, new byte[8192]);
        Assert.Equal("check 1 could not be read", LodgeRecount.Known.Apply(tooShort));
        var unknownImage = new FakeGame(0, new byte[8192]);
        Assert.Equal("the game's memory could not be read", LodgeRecount.Known.Apply(unknownImage));
        Assert.Empty(unknownImage.Writes);
    }

    [Fact]
    public void NoMemoryAndAFailedOrLostWriteAreReportedAndTheSiteKeepsItsBytes()
    {
        var noPage = Game();
        noPage.CanAllocate = false;
        var noRoutine = Game();
        noRoutine.WritesAllowed = 0;
        var lost = Game();
        lost.Lost = 0; // the routine's write reports success but does not land
        var noJump = Game();
        noJump.WritesAllowed = 1; // the routine is written, the site is not
        foreach (var (game, why) in new[] { (noPage, "no memory could be allocated in the game"), (noRoutine, "the routine could not be written"), (lost, "the routine reads back otherwise"), (noJump, "the jump to the routine could not be written") })
        {
            var site = game.Read(Image + LodgeRecount.Known.Site, 7);
            Assert.Equal(why, LodgeRecount.Known.Apply(game));
            Assert.Equal(site, game.Read(Image + LodgeRecount.Known.Site, 7));
        }
        Assert.Empty(noPage.Writes);
        Assert.Empty(noRoutine.Writes);
        Assert.Equal([Page], noJump.Writes.Select(w => w.Address));
    }

    [Fact]
    public void TheOutcomeIsLogged()
    {
        var log = new GooseCallTests.Lines();
        LodgeRecount.Known.ApplyAndLog(Game(), log);
        Assert.Equal(["The game's lodge recount patch is applied"], log.Seen);

        var refused = Game();
        refused.Memory[LodgeRecount.Known.Checks[3].At]++;
        log = new GooseCallTests.Lines();
        LodgeRecount.Known.ApplyAndLog(refused, log);
        Assert.Empty(refused.Writes);
        Assert.Equal(["The game's lodge recount patch is not applied, the game starts without it: check 4 holds other values"], log.Seen);
    }
}
