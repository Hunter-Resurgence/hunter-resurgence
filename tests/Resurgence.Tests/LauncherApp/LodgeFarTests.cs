using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class LodgeFarTests
{
    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // an image built from the real checks (the exe's size is past the last one)
    static FakeGame Game(uint image = Image)
    {
        var memory = new byte[3_600_000];
        foreach (var (at, expected) in LodgeFar.Known.Checks) H(expected).CopyTo(memory, (int)at);
        return new(image, memory);
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, LodgeFar.Known.Checks.Length).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    [Fact]
    public void EachWriteTurnsItsConditionalJumpIntoOneToTheSameTarget()
    {
        var known = LodgeFar.Known;
        Assert.Equal(LogLock.Known.ExeSha256, known.ExeSha256);
        Assert.Equal(2, known.Writes.Length);
        foreach (var (site, now) in known.Writes)
        {
            // a check starts at each site with the jump that is replaced
            var was = H(known.Checks.Single(c => c.At == site).Expected);
            var bytes = H(now);
            // was: jbe short (118, 8-bit distance) or jbe near (15 134, 32-bit distance); now: jmp short (235) or jmp near (233) one byte shorter, then a nop
            var (wasEnd, nowEnd, wasTarget, nowTarget) = was[0] == 118
                ? (2, 2, 2 + (sbyte)was[1], 2 + (sbyte)bytes[1])
                : (6, 5, 6 + BitConverter.ToInt32(was, 2), 5 + BitConverter.ToInt32(bytes, 1));
            Assert.Equal(was[0] == 118 ? 235 : 233, bytes[0]);
            Assert.Equal(wasTarget, nowTarget);
            Assert.Equal(wasEnd, bytes.Length);
            Assert.All(bytes[nowEnd..], b => Assert.Equal(144, b));
        }
        // each new jump lands where the record's checks expect the code to go on: the leave's on the instruction after the unloading call (the check there is 7 bytes of load and call, then the next instruction), the entry's where both ways meet
        var leave = known.Writes[0];
        Assert.Equal(known.Checks.Single(c => c.At == 3428430).At + 7, leave.Site + 2 + (sbyte)H(leave.Now)[1]);
        var entry = known.Writes[1];
        Assert.Equal(known.Checks.Single(c => c.At == 3429830).At, entry.Site + 5 + BitConverter.ToInt32(H(entry.Now), 1));
    }

    [Fact]
    public void OnTheExpectedBytesOnlyTheTwoJumpsChangeTheLeaveFirst()
    {
        var known = LodgeFar.Known;
        var game = Game();
        var before = game.Memory.ToArray();
        Assert.Null(known.Apply(game));
        Assert.Equal(known.Writes.Select(w => (Image + w.Site, H(w.Now))), game.Writes.Select(w => (w.Address, w.Bytes)), new WriteComparer());
        var changed = known.Writes.SelectMany(w => Enumerable.Range((int)w.Site, H(w.Now).Length)).ToHashSet();
        for (var i = 0; i < before.Length; i++)
            if (!changed.Contains(i)) Assert.Equal(before[i], game.Memory[i]);
    }

    sealed class WriteComparer : IEqualityComparer<(uint, byte[])>
    {
        public bool Equals((uint, byte[]) a, (uint, byte[]) b) => a.Item1 == b.Item1 && a.Item2.SequenceEqual(b.Item2);
        public int GetHashCode((uint, byte[]) w) => (int)w.Item1;
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothing(int n, bool last)
    {
        var game = Game();
        var (at, expected) = LodgeFar.Known.Checks[n - 1];
        game.Memory[at + (last ? H(expected).Length - 1 : 0)]++;
        Assert.Equal($"check {n} holds other values", LodgeFar.Known.Apply(game));
        Assert.Empty(game.Writes);
    }

    [Theory]
    [MemberData(nameof(CheckNumbers))]
    public void AnUnreadablePlaceIsReportedAndWritesNothing(int n)
    {
        var checks = LodgeFar.Known.Checks.ToArray();
        checks[n - 1] = (3_599_999, "00 00 00 00");
        var game = Game();
        Assert.Equal($"check {n} could not be read", (LodgeFar.Known with { Checks = checks }).Apply(game));
        Assert.Empty(game.Writes);
        var unknownImage = new FakeGame(0, new byte[3_600_000]);
        Assert.Equal("the game's memory could not be read", LodgeFar.Known.Apply(unknownImage));
        Assert.Empty(unknownImage.Writes);
    }

    [Fact]
    public void ASecondApplicationAndAFailedWriteChangeNothingMore()
    {
        var game = Game();
        Assert.Null(LodgeFar.Known.Apply(game));
        var memory = game.Memory.ToArray();
        Assert.Equal("check 2 holds other values", LodgeFar.Known.Apply(game));
        Assert.Equal(2, game.Writes.Count);
        Assert.Equal(memory, game.Memory);

        // a refused first write leaves both jumps; a refused second one leaves the entry's (the leave's alone only skips the unloading)
        var refused = Game();
        refused.WritesAllowed = 0;
        Assert.Equal("the bytes could not be written, nothing was changed", LodgeFar.Known.Apply(refused));
        Assert.Equal(H("0F 86 BD 00 00 00"), refused.Memory[3429635..3429641]);
        Assert.Equal(H("76 0D"), refused.Memory[3428422..3428424]);
        var half = Game();
        half.WritesAllowed = 1;
        // the log names what is in place: the way out is applied while the way in is not
        var log = new GooseCallTests.Lines();
        Assert.False(LodgeFar.Known.ApplyAndLog(half, log));
        Assert.Equal("The game's far lodge patch is not applied: the bytes of write 2 could not be written; the 1 before it (the way out) is in place", log.Seen[0]);
        Assert.Equal(H("EB 0D"), half.Memory[3428422..3428424]);
        Assert.Equal(H("0F 86 BD 00 00 00"), half.Memory[3429635..3429641]);
    }

    [Fact]
    public void TheOutcomeIsLoggedAndTheLogLockIsIndependent()
    {
        var refused = Game();
        refused.Memory[LodgeFar.Known.Checks[5].At]++;
        var log = new GooseCallTests.Lines();
        LodgeFar.Known.ApplyAndLog(refused, log);
        Assert.True(Synthetic.ApplyAndResume(refused, log));
        Assert.Empty(refused.Writes.Where(w => LodgeFar.Known.Writes.Any(x => w.Address == Image + x.Site)));
        Assert.Equal("The game's far lodge patch is not applied: check 6 holds other values", log.Seen[0]);
        Assert.True(refused.Resumed);
    }
}
