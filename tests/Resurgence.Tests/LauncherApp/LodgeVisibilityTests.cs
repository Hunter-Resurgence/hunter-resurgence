using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class LodgeVisibilityTests
{
    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // an image built from the real checks (the exe's size is past the last one)
    static FakeGame Game(uint image = Image)
    {
        var memory = new byte[3_600_000];
        foreach (var (at, expected) in LodgeVisibility.Known.Checks) H(expected).CopyTo(memory, (int)at);
        return new(image, memory);
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, LodgeVisibility.Known.Checks.Length).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    // the three writes, derived from the checked code: every jump of the new code lands where the old code's own jumps land, or where the old code went on
    [Fact]
    public void TheNewCodeGoesOnWithTheNextPlayerAndTheOldCodesLandingPlaces()
    {
        var known = LodgeVisibility.Known;
        Assert.Equal(LogLock.Known.ExeSha256, known.ExeSha256);
        Assert.Equal(3, known.Writes.Length);
        var (far, farNow) = (known.Writes[0].Site, H(known.Writes[0].Now));
        var (head, headNow) = (known.Writes[1].Site, H(known.Writes[1].Now));
        var (count, countNow) = (known.Writes[2].Site, H(known.Writes[2].Now));
        Assert.Equal(32, farNow.Length);
        byte[] Check(Func<(uint At, string Expected), bool> where) => H(known.Checks.Single(where).Expected);
        var containing = (uint site) => known.Checks.Single(c => c.At <= site && site < c.At + H(c.Expected).Length);

        // the far case reads the player's object from its slot the way the near case does, and stores the call's argument in the near case's slot, as a dword zero
        var nearStart = Check(c => c.Expected.StartsWith("0F 87") && c.Expected.Length == 44);
        Assert.Equal(nearStart[6..8], farNow[..2]);
        var nearStore = Check(c => c.Expected == "88 44 24 18");
        Assert.Equal(0xC7, farNow[2]);
        Assert.Equal(nearStore[1..4], farNow[3..6]);
        Assert.Equal(new byte[4], farNow[6..10]);
        // then a short jump to the shared end, where the loop goes on
        var shared = known.Checks.Single(c => c.Expected.StartsWith("8B 8F")).At;
        Assert.Equal(0xEB, farNow[10]);
        Assert.Equal(shared, far + 12 + (sbyte)farNow[11]);

        // the second part, entered from the walk's jump: a leaving player (the flag the count tests) goes to where the old code's equal-id jump goes (the loop's next player), else the read the walk's jump replaced, then back after it
        var walk = containing(head);
        var walkBytes = H(walk.Expected);
        var counting = containing(count);
        var countingBytes = H(counting.Expected);
        var at = (int)(count - counting.At);
        Assert.Equal(new byte[] { 0x80, 0xB9 }, farNow[12..14]);
        Assert.Equal(countingBytes[(at - 5)..(at - 1)], farNow[14..18]);
        Assert.Equal(0, farNow[18]);
        var equalJump = walk.At + (uint)walkBytes.Length - 6;
        Assert.Equal(0x75, farNow[19]);
        Assert.Equal(equalJump + 6 + BitConverter.ToInt32(walkBytes, walkBytes.Length - 4), far + 21 + (sbyte)farNow[20]);
        Assert.Equal(walkBytes[(int)(head - walk.At)..((int)(head - walk.At) + 6)], farNow[21..27]);
        Assert.Equal(0xE9, farNow[27]);
        Assert.Equal(head + 6, far + 32 + BitConverter.ToInt32(farNow, 28));

        // the walk's jump: six bytes in place (that read), a jump to the second part, a nop
        Assert.Equal(6, headNow.Length);
        Assert.Equal(0xE9, headNow[0]);
        Assert.Equal(far + 12, head + 5 + BitConverter.ToInt32(headNow, 1));
        Assert.Equal(0x90, headNow[5]);

        // the count: the short jump over the counting step is the two bytes replaced by nops
        Assert.Equal(new byte[] { 0x75, 0x01 }, countingBytes[at..(at + 2)]);
        Assert.Equal(new byte[] { 0x90, 0x90 }, countNow);
    }

    [Fact]
    public void OnTheExpectedBytesOnlyTheThreeWritesChangeTheFarCaseFirst()
    {
        var known = LodgeVisibility.Known;
        var game = Game();
        var before = game.Memory.ToArray();
        Assert.Null(known.Apply(game));
        Assert.Equal(known.Writes.Select(w => (Image + w.Site, Convert.ToHexString(H(w.Now)))), game.Writes.Select(w => (w.Address, Convert.ToHexString(w.Bytes))));
        var changed = known.Writes.SelectMany(w => Enumerable.Range((int)w.Site, H(w.Now).Length)).ToHashSet();
        for (var i = 0; i < before.Length; i++)
            if (!changed.Contains(i)) Assert.Equal(before[i], game.Memory[i]);
        // every written byte lies inside a checked place
        foreach (var (site, now) in known.Writes)
            Assert.Contains(known.Checks, c => c.At <= site && site + H(now).Length <= c.At + H(c.Expected).Length);
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothing(int n, bool last)
    {
        var game = Game();
        var (at, expected) = LodgeVisibility.Known.Checks[n - 1];
        game.Memory[at + (last ? H(expected).Length - 1 : 0)]++;
        Assert.Equal($"check {n} holds other values", LodgeVisibility.Known.Apply(game));
        Assert.Empty(game.Writes);
    }

    [Theory]
    [MemberData(nameof(CheckNumbers))]
    public void AnUnreadablePlaceIsReportedAndWritesNothing(int n)
    {
        var checks = LodgeVisibility.Known.Checks.ToArray();
        checks[n - 1] = (3_599_999, "00 00 00 00");
        var game = Game();
        Assert.Equal($"check {n} could not be read", (LodgeVisibility.Known with { Checks = checks }).Apply(game));
        Assert.Empty(game.Writes);
        var unknownImage = new FakeGame(0, new byte[3_600_000]);
        Assert.Equal("the game's memory could not be read", LodgeVisibility.Known.Apply(unknownImage));
        Assert.Empty(unknownImage.Writes);
    }

    [Fact]
    public void ASecondApplicationAndAFailedWriteChangeNothingMore()
    {
        var game = Game();
        Assert.Null(LodgeVisibility.Known.Apply(game));
        var memory = game.Memory.ToArray();
        Assert.Equal("check 3 holds other values", LodgeVisibility.Known.Apply(game));
        Assert.Equal(3, game.Writes.Count);
        Assert.Equal(memory, game.Memory);

        // a refused first write leaves the code as it is; a later refused one leaves the earlier writes, and the log names how many
        var refused = Game();
        refused.WritesAllowed = 0;
        Assert.Equal("the bytes could not be written, nothing was changed", LodgeVisibility.Known.Apply(refused));
        Assert.Empty(refused.Writes);
        foreach (var (allowed, tail) in new[] { (1, "the 1 before it is in place"), (2, "the 2 before it are in place") })
        {
            var half = Game();
            half.WritesAllowed = allowed;
            var log = new GooseCallTests.Lines();
            Assert.False(LodgeVisibility.Known.ApplyAndLog(half, log));
            Assert.Equal($"The game's lodge visibility patch is not applied: the bytes of write {allowed + 1} could not be written; {tail}", log.Seen[0]);
            for (var i = 0; i < allowed; i++)
                Assert.Equal(H(LodgeVisibility.Known.Writes[i].Now), half.Memory[(int)LodgeVisibility.Known.Writes[i].Site..((int)LodgeVisibility.Known.Writes[i].Site + H(LodgeVisibility.Known.Writes[i].Now).Length)]);
        }
    }

    [Fact]
    public void TheOutcomeIsLoggedAndTheLogLockIsIndependent()
    {
        var refused = Game();
        refused.Memory[LodgeVisibility.Known.Checks[5].At]++;
        var log = new GooseCallTests.Lines();
        LodgeVisibility.Known.ApplyAndLog(refused, log);
        Assert.True(Synthetic.ApplyAndResume(refused, log));
        Assert.Empty(refused.Writes.Where(w => LodgeVisibility.Known.Writes.Any(x => w.Address == Image + x.Site)));
        Assert.Equal("The game's lodge visibility patch is not applied: check 6 holds other values", log.Seen[0]);
        Assert.True(refused.Resumed);
    }

    // the lodge join, mark and far patches answer for the join; this one is not among them and touches none of their places
    [Fact]
    public void ItTouchesNoPlaceOfTheOtherLodgePatches()
    {
        var others = LodgeJoin.Known.Checks.Concat(LodgeFlag.Known.Checks).Concat(LodgeFar.Known.Checks).Select(c => (c.At, End: c.At + (uint)H(c.Expected).Length)).ToArray();
        foreach (var (at, expected) in LodgeVisibility.Known.Checks)
            Assert.DoesNotContain(others, o => at < o.End && o.At < at + H(expected).Length);
    }
}
