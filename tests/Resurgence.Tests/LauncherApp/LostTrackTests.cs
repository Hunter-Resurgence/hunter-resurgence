using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class LostTrackTests
{
    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // an image built from the real checks (the exe's size is past the last one)
    static FakeGame Game(uint image = Image)
    {
        var memory = new byte[2_700_000];
        foreach (var (at, expected) in LostTrack.Known.Checks) H(expected).CopyTo(memory, (int)at);
        return new(image, memory);
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, LostTrack.Known.Checks.Length).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    [Fact]
    public void TheNoOpReplacesTheMarkClearAndTheJumpLandsWhereBothExitsOfTheRemovalLand()
    {
        var known = LostTrack.Known;
        Assert.Equal(LogLock.Known.ExeSha256, known.ExeSha256);
        Assert.Equal(2, known.Writes.Length);
        var (nopSite, nop) = known.Writes[0];
        var (jumpSite, jump) = known.Writes[1];
        // the no-op covers the whole "and dword [esi+8], -2" (131 102 8 254) a check starts with, and nothing after it
        var clear = H(known.Checks.Single(c => c.At == nopSite).Expected);
        Assert.Equal(H("83 66 08 FE"), clear[..4]);
        Assert.Equal(H("0F 1F 40 00"), H(nop));
        // the jump covers the read and the compare (3 + 2 bytes) a check starts with, so the next instruction (the removal's first exit) stays whole
        var removal = H(known.Checks.Single(c => c.At == jumpSite).Expected);
        Assert.Equal(H("8B 4E 04 3B CB"), removal[..5]);
        var bytes = H(jump);
        Assert.Equal(233, bytes[0]);
        Assert.Equal(5, bytes.Length);
        var target = jumpSite + 5 + BitConverter.ToInt32(bytes, 1);
        // the removal's two exits: the near "je" (15 132) right after the compare, and the near "jmp" (233) that ends it
        Assert.Equal(H("0F 84"), removal[5..7]);
        Assert.Equal(target, jumpSite + 11 + BitConverter.ToInt32(removal, 7));
        Assert.Equal(233, removal[^5]);
        Assert.Equal(target, jumpSite + (uint)removal.Length + BitConverter.ToInt32(removal, removal.Length - 4));
        // and a check sits where they lead
        Assert.Contains(known.Checks, c => c.At == target);
    }

    [Fact]
    public void OnTheExpectedBytesOnlyTheTwoWritesChangeTheNoOpFirst()
    {
        var known = LostTrack.Known;
        var game = Game();
        var before = game.Memory.ToArray();
        Assert.Null(known.Apply(game));
        Assert.Equal(known.Writes.Select(w => Image + w.Site), game.Writes.Select(w => w.Address));
        Assert.Equal(known.Writes.Select(w => H(w.Now)), game.Writes.Select(w => w.Bytes));
        var changed = known.Writes.SelectMany(w => Enumerable.Range((int)w.Site, H(w.Now).Length)).ToHashSet();
        for (var i = 0; i < before.Length; i++)
            if (!changed.Contains(i)) Assert.Equal(before[i], game.Memory[i]);
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothing(int n, bool last)
    {
        var game = Game();
        var (at, expected) = LostTrack.Known.Checks[n - 1];
        game.Memory[at + (last ? H(expected).Length - 1 : 0)]++;
        Assert.Equal($"check {n} holds other values", LostTrack.Known.Apply(game));
        Assert.Empty(game.Writes);
    }

    [Theory]
    [MemberData(nameof(CheckNumbers))]
    public void AnUnreadablePlaceIsReportedAndWritesNothing(int n)
    {
        var checks = LostTrack.Known.Checks.ToArray();
        checks[n - 1] = (2_699_999, "00 00 00 00");
        var game = Game();
        Assert.Equal($"check {n} could not be read", (LostTrack.Known with { Checks = checks }).Apply(game));
        Assert.Empty(game.Writes);
        var unknownImage = new FakeGame(0, new byte[2_700_000]);
        Assert.Equal("the game's memory could not be read", LostTrack.Known.Apply(unknownImage));
        Assert.Empty(unknownImage.Writes);
    }

    [Fact]
    public void ASecondApplicationAndAFailedWriteChangeNothingMore()
    {
        var game = Game();
        Assert.Null(LostTrack.Known.Apply(game));
        var memory = game.Memory.ToArray();
        Assert.Equal("check 2 holds other values", LostTrack.Known.Apply(game));
        Assert.Equal(2, game.Writes.Count);
        Assert.Equal(memory, game.Memory);

        var (nopSite, _) = LostTrack.Known.Writes[0];
        var (jumpSite, _) = LostTrack.Known.Writes[1];
        // a refused first write changes nothing; a refused second one leaves the no-op alone (never the jump alone)
        var refused = Game();
        refused.WritesAllowed = 0;
        Assert.Equal("the bytes could not be written, nothing was changed", LostTrack.Known.Apply(refused));
        Assert.Equal(H("83 66 08 FE"), refused.Memory[(int)nopSite..(int)(nopSite + 4)]);
        var half = Game();
        half.WritesAllowed = 1;
        var log = new GooseCallTests.Lines();
        LostTrack.Known.ApplyAndLog(half, log);
        Assert.Equal("The game's lost track patch is not applied, the game starts without it: the bytes of write 2 could not be written; the no-op before it is in place", log.Seen[0]);
        Assert.Equal(H("0F 1F 40 00"), half.Memory[(int)nopSite..(int)(nopSite + 4)]);
        Assert.Equal(H("8B 4E 04 3B CB"), half.Memory[(int)jumpSite..(int)(jumpSite + 5)]);
    }

    // a start applies the patch with no condition (a kit start; the other patches are refused on this image and logged) and resumes the game
    [Fact]
    public void AStartAppliesTheLostTrackPatchWithNoCondition()
    {
        var game = Game();
        var log = new GooseCallTests.Lines();
        Assert.Equal((true, (string?)null, (bool?)null), GameProcess.Patch(game, null, log));
        Assert.True(game.Resumed);
        foreach (var (site, now) in LostTrack.Known.Writes)
            Assert.Contains(game.Writes, w => w.Address == Image + site && w.Bytes.SequenceEqual(H(now)));
        Assert.Contains("The game's lost track patch is applied", log.Seen);
    }

    [Fact]
    public void TheOutcomeIsLoggedAndTheLogLockIsIndependent()
    {
        var refused = Game();
        refused.Memory[LostTrack.Known.Checks[3].At]++;
        var log = new GooseCallTests.Lines();
        LostTrack.Known.ApplyAndLog(refused, log);
        Assert.True(Synthetic.ApplyAndResume(refused, log));
        Assert.Empty(refused.Writes.Where(w => LostTrack.Known.Writes.Any(x => w.Address == Image + x.Site)));
        Assert.Equal("The game's lost track patch is not applied, the game starts without it: check 4 holds other values", log.Seen[0]);
        Assert.True(refused.Resumed);
    }

    // no other patch checks a byte this one writes; found by reflection over the launcher's records so a later patch is held to it too
    [Fact]
    public void NoOtherPatchChecksTheBytesThisOneWrites()
    {
        var written = LostTrack.Known.Writes.SelectMany(w => Enumerable.Range((int)w.Site, H(w.Now).Length)).ToHashSet();
        var others = typeof(LostTrack).Assembly.GetTypes()
            .Where(t => t != typeof(LostTrack))
            .Select(t => (t.Name, Known: t.GetField("Known")?.GetValue(null)))
            .Where(x => x.Known?.GetType().GetProperty("Checks")?.GetValue(x.Known) is ValueTuple<uint, string>[])
            .ToList();
        Assert.Contains(others, o => o.Name == nameof(SpawnFuel));
        foreach (var (name, known) in others)
            foreach (var (at, expected) in (ValueTuple<uint, string>[])known!.GetType().GetProperty("Checks")!.GetValue(known)!)
                Assert.DoesNotContain(Enumerable.Range((int)at, RabbitSound.Expect(expected, Image).Length), written.Contains);
    }
}
