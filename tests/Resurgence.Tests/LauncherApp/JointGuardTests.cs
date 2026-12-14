using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class JointGuardTests
{
    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // a synthetic exe: the three places below, beside the other patches' places (all in 6000..7100, above theirs); each site is 54 bytes into its place, as in the real ones
    static readonly JointGuard Guard = new("synthetic", Site: 6054, Back: 6061, Skip: 6043, RemoveSite: 6454, RemoveBack: 6459, RemoveSkip: 6440, Checks: [
        (6000, JointGuard.Known.Checks[0].Expected),
        (7000, JointGuard.Known.Checks[1].Expected),
        (6400, JointGuard.Known.Checks[2].Expected),
        (6500, JointGuard.Known.Checks[3].Expected),
        (6600, JointGuard.Known.Checks[4].Expected),
    ]);

    static FakeGame Game(uint image = Image)
    {
        var game = LogLockTests.Game(image);
        foreach (var (at, expected) in Guard.Checks) H(expected).CopyTo(game.Memory, (int)at);
        return game;
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, 5).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    [Fact]
    public void TheRoutinesAreTheExpectedBytesAtAnyBase()
    {
        // the add routine (41 bytes), the filler to byte 64, and the remove routine (22 bytes). Image 4194304 with the page above it, and image 134217728 with the page below it
        Assert.Equal("8B7424188B461485C0740539580875148B461885C0740539580875088B4E0CE9296DB2FCE9126DB2FC" + new string('C', 46) + "578B7C2418837F08007405E94B6EB2FC5FE9326EB2FC", Convert.ToHexString(JointGuard.Known.Code(4194304, 67108864)));
        Assert.Equal("8B7424188B461485C0740539580875148B461885C0740539580875088B4E0CE9296D7204E9126D7204" + new string('C', 46) + "578B7C2418837F08007405E94B6E72045FE9326E7204", Convert.ToHexString(JointGuard.Known.Code(134217728, 67108864)));
        Assert.Equal(JointGuard.Size, JointGuard.Known.Code(0, 0).Length);
    }

    [Fact]
    public void TheRealOffsetsAreWhereTheCheckedBytesShowThem()
    {
        var known = JointGuard.Known;
        var routines = known.Code(0, 0);
        var (at, expected) = known.Checks[0];
        var bytes = H(expected);
        Assert.Equal(known.Site, at + 54);
        // the add site's 7 bytes are the two instructions the add routine runs itself (the first at its start, the second before its jump back)
        Assert.Equal(bytes[54..58], routines[..4]);
        Assert.Equal(bytes[58..61], routines[28..31]);
        // the function's own exit: xor eax, eax, then the pops and the return that removes the argument
        Assert.Equal(H("33 C0 5F 5E 5B 83 C4 08 C2 04 00"), bytes[(int)(known.Skip - at)..][..11]);

        // the remove site's 5 bytes are the two instructions the remove routine runs itself, and its exit answers false (mov eax, [esp+16]; mov byte [eax], 0) before the pops and the return
        (at, expected) = known.Checks[2];
        bytes = H(expected);
        Assert.Equal(known.RemoveSite, at + 54);
        Assert.Equal(bytes[54..59], routines[JointGuard.RemoveAt..][..5]);
        Assert.Equal(H("8B 44 24 10 C6 00 00 5E 83 C4 08 C2 08 00"), bytes[(int)(known.RemoveSkip - at)..][..14]);
    }

    [Fact]
    public void TheRealPatchRunsThroughApplyOnAnImageBuiltFromItsOwnChecks()
    {
        var known = JointGuard.Known;
        var memory = new byte[7_700_000]; // past the last checked place
        foreach (var (at, expected) in known.Checks) H(expected).CopyTo(memory, (int)at);
        var game = new FakeGame(Image, memory);
        Assert.Null(known.Apply(game));
        Assert.Equal([Page, Image + known.RemoveSite, Image + known.Site], game.Writes.Select(w => w.Address));
        Assert.Equal(known.Code(Image, Page), game.Writes[0].Bytes);
        Assert.Equal("E9A5914D03", Convert.ToHexString(game.Writes[1].Bytes));
        Assert.Equal("E9B5924D039090", Convert.ToHexString(game.Writes[2].Bytes));
    }

    [Theory]
    [InlineData(Image)] // the page above the image
    [InlineData(134217728u)] // the page below the image
    public void OnTheExpectedBytesTheSitesJumpToTheRoutinesAndTheRoutinesJumpBackAndToTheExits(uint image)
    {
        var game = Game(image);
        var before = game.Memory.ToArray();
        Assert.Null(Guard.Apply(game));
        // the routines in one write, then the remove site, then the add site
        Assert.Equal([Page, image + 6454, image + 6054], game.Writes.Select(w => w.Address));
        Assert.Equal(JointGuard.Size, game.Allocated);
        var code = game.Writes[0].Bytes;
        Assert.Equal(Guard.Code(image, Page), code);
        Assert.Equal(JointGuard.Size, code.Length);

        // the add site reads jmp, the page, and two filler bytes
        var site = game.Read(image + 6054, 7)!;
        Assert.Equal(game.Writes[2].Bytes, site);
        Assert.Equal(233, site[0]);
        Assert.Equal(Page, unchecked(image + 6054 + 5 + BitConverter.ToUInt32(site, 1)));
        Assert.Equal(H("9090"), site[5..]);
        // the add routine's first jump (from offset 31) lands after the add site, the second (from offset 36) on the add exit
        Assert.Equal(233, code[31]);
        Assert.Equal(image + 6061, unchecked(Page + 36 + BitConverter.ToUInt32(code, 32)));
        Assert.Equal(233, code[36]);
        Assert.Equal(image + 6043, unchecked(Page + 41 + BitConverter.ToUInt32(code, 37)));

        // the remove site reads jmp and the remove routine, at the page's byte 64
        var remove = game.Read(image + 6454, 5)!;
        Assert.Equal(game.Writes[1].Bytes, remove);
        Assert.Equal(233, remove[0]);
        Assert.Equal(Page + 64, unchecked(image + 6454 + 5 + BitConverter.ToUInt32(remove, 1)));
        // the remove routine's first jump (from byte 75) lands after the remove site, the second (from byte 81) on the remove exit
        Assert.Equal(233, code[75]);
        Assert.Equal(image + 6459, unchecked(Page + 80 + BitConverter.ToUInt32(code, 76)));
        Assert.Equal(233, code[81]);
        Assert.Equal(image + 6440, unchecked(Page + 86 + BitConverter.ToUInt32(code, 82)));

        // nothing but the two sites' bytes changed in the image
        var after = game.Memory;
        for (var i = 0; i < before.Length; i++) if (i is not (>= 6054 and <= 6060) and not (>= 6454 and <= 6458)) Assert.Equal(before[i], after[i]);
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothingAtAll(int n, bool last)
    {
        var game = Game();
        var (at, expected) = Guard.Checks[n - 1];
        game.Memory[at + (last ? H(expected).Length - 1 : 0)]++;
        Assert.Equal($"check {n} holds other values", Guard.Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
    }

    [Fact]
    public void AnyOtherByteAtASiteOrAnExitWritesNothing()
    {
        foreach (var (at, n) in new[] { (6054, 1), (6060, 1), (6043, 1), (6454, 3), (6458, 3), (6440, 3) })
        {
            var game = Game();
            game.Memory[at]++;
            Assert.Equal($"check {n} holds other values", Guard.Apply(game));
            Assert.Empty(game.Writes);
            Assert.Equal(0, game.Allocated);
        }
    }

    [Fact]
    public void AnotherExeWritesNothing()
    {
        var other = new FakeGame(Image, new byte[8192]);
        Assert.Equal("check 1 holds other values", Guard.Apply(other));
        Assert.Empty(other.Writes);
        Assert.Equal(0, other.Allocated);
    }

    [Theory]
    [MemberData(nameof(CheckNumbers))]
    public void AnUnreadablePlaceIsReportedAndWritesNothing(int n)
    {
        var checks = Guard.Checks.ToArray();
        checks[n - 1] = (8190, "00 00 00 00");
        var game = Game();
        Assert.Equal($"check {n} could not be read", (Guard with { Checks = checks }).Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
        var unknownImage = new FakeGame(0, new byte[8192]);
        Assert.Equal("the game's memory could not be read", Guard.Apply(unknownImage));
        Assert.Empty(unknownImage.Writes);
    }

    [Fact]
    public void ASecondApplicationChangesNothing()
    {
        var game = Game();
        Assert.Null(Guard.Apply(game));
        var memory = game.Memory.ToArray();
        Assert.Equal("check 1 holds other values", Guard.Apply(game));
        Assert.Equal(3, game.Writes.Count);
        Assert.Equal(JointGuard.Size, game.Allocated);
        Assert.Equal(memory, game.Memory);
    }

    [Fact]
    public void NoMemoryAndAFailedWriteAreReportedAndTheSitesKeepTheirBytesBeforeTheFailure()
    {
        var noPage = Game();
        noPage.CanAllocate = false;
        var noRoutines = Game();
        noRoutines.WritesAllowed = 0;
        var noRemove = Game();
        noRemove.WritesAllowed = 1; // the routines are written, the remove site is not: the add site is not tried
        var noAdd = Game();
        noAdd.WritesAllowed = 2; // the routines and the remove site are written, the add site is not
        foreach (var (game, why) in new[] { (noPage, "no memory could be allocated in the game"), (noRoutines, "the routines could not be written"), (noRemove, "the remove jump could not be written"), (noAdd, "the add jump could not be written, so the guard is not in force; the remove jump is written and changes nothing") })
        {
            var (add, remove) = (game.Read(Image + 6054, 7), game.Read(Image + 6454, 5));
            Assert.Equal(why, Guard.Apply(game));
            Assert.Equal(add, game.Read(Image + 6054, 7)); // the add site never changes on a failure
            if (game != noAdd) Assert.Equal(remove, game.Read(Image + 6454, 5));
        }
        Assert.Empty(noPage.Writes);
        Assert.Empty(noRoutines.Writes);
        Assert.Equal([Page], noRemove.Writes.Select(w => w.Address));
        // the remove site is the first of the two: a failed add site leaves it patched, which alone changes nothing that works
        Assert.Equal([Page, Image + 6454], noAdd.Writes.Select(w => w.Address));
        Assert.Equal(233, noAdd.Read(Image + 6454, 1)![0]);
    }

    [Fact]
    public void TheOutcomeIsLoggedAndTheLogLockIsIndependent()
    {
        var game = Game();
        var log = new GooseCallTests.Lines();
        Guard.ApplyAndLog(game, log);
        Assert.Equal(["The game's joint guard is applied"], log.Seen);

        var refused = Game();
        refused.Memory[7000]++;
        log = new GooseCallTests.Lines();
        Guard.ApplyAndLog(refused, log);
        Assert.True(Synthetic.ApplyAndResume(refused, log));
        Assert.Empty(refused.Writes.Where(w => w.Address == Image + 6054 || w.Address == Image + 6454));
        Assert.Equal(["The game's joint guard is not applied, the game starts without it: check 2 holds other values", "The game's log lock is applied"], log.Seen);
    }
}
