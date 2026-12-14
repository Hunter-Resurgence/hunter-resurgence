using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class LodgeFlagTests
{
    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // an image built from the real checks (the exe's size is past the last one)
    static FakeGame Game(uint image = Image)
    {
        var memory = new byte[3_600_000];
        foreach (var (at, expected) in LodgeFlag.Known.Checks) H(expected).CopyTo(memory, (int)at);
        return new(image, memory);
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, LodgeFlag.Known.Checks.Length).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    [Fact]
    public void TheNewBytesSetTheMarkFromTheActionsDirectionAndFillTheSameSpace()
    {
        var known = LodgeFlag.Known;
        var was = H(LodgeFlag.Was);
        var now = H(LodgeFlag.Now);
        Assert.Equal(13, was.Length);
        Assert.Equal(was.Length, now.Length);
        // the last check starts with the replaced bytes, at the site
        Assert.Equal(known.Site, known.Checks[^1].At);
        Assert.Equal(was, H(known.Checks[^1].Expected)[..was.Length]);
        Assert.Equal(LogLock.Known.ExeSha256, known.ExeSha256);
        // load the player (mov eax,[eax]); compare the direction byte at 44 bytes after the callback's object (the action's field at 240 less the 196 the callback sits at) with ebx = 0;
        // setnz dl; movzx ecx,dl; push ecx; nop
        Assert.Equal(H("8B 00 38 5E 2C 0F 95 C2 0F B6 CA 51 90"), now);
        Assert.Equal(240 - 196, now[4]);
        // the old code read the mark with setz, the new one the direction with setnz (the byte after the 15 that both start with differs by one)
        Assert.Equal(148, was[7]);
        Assert.Equal(149, now[6]);
    }

    [Fact]
    public void OnTheExpectedBytesOnlyTheThirteenBytesChange()
    {
        var known = LodgeFlag.Known;
        var game = Game();
        var before = game.Memory.ToArray();
        Assert.Null(known.Apply(game));
        var write = Assert.Single(game.Writes);
        Assert.Equal(Image + known.Site, write.Address);
        Assert.Equal(H(LodgeFlag.Now), write.Bytes);
        for (var i = 0; i < before.Length; i++)
            if (i < known.Site || i >= known.Site + 13) Assert.Equal(before[i], game.Memory[i]);
        Assert.Equal(H(LodgeFlag.Now), game.Memory[(int)known.Site..((int)known.Site + 13)]);
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothing(int n, bool last)
    {
        var game = Game();
        var (at, expected) = LodgeFlag.Known.Checks[n - 1];
        game.Memory[at + (last ? H(expected).Length - 1 : 0)]++;
        Assert.Equal($"check {n} holds other values", LodgeFlag.Known.Apply(game));
        Assert.Empty(game.Writes);
    }

    [Theory]
    [MemberData(nameof(CheckNumbers))]
    public void AnUnreadablePlaceIsReportedAndWritesNothing(int n)
    {
        var checks = LodgeFlag.Known.Checks.ToArray();
        checks[n - 1] = (3_599_999, "00 00 00 00");
        var game = Game();
        Assert.Equal($"check {n} could not be read", (LodgeFlag.Known with { Checks = checks }).Apply(game));
        Assert.Empty(game.Writes);
        var unknownImage = new FakeGame(0, new byte[3_600_000]);
        Assert.Equal("the game's memory could not be read", LodgeFlag.Known.Apply(unknownImage));
        Assert.Empty(unknownImage.Writes);
    }

    [Fact]
    public void ASecondApplicationAndAFailedWriteChangeNothing()
    {
        var game = Game();
        Assert.Null(LodgeFlag.Known.Apply(game));
        var memory = game.Memory.ToArray();
        Assert.Equal("check 4 holds other values", LodgeFlag.Known.Apply(game));
        Assert.Single(game.Writes);
        Assert.Equal(memory, game.Memory);

        var refused = Game();
        refused.WritesAllowed = 0;
        Assert.Equal("the bytes could not be written", LodgeFlag.Known.Apply(refused));
        Assert.Equal(H(LodgeFlag.Was), refused.Memory[(int)LodgeFlag.Known.Site..((int)LodgeFlag.Known.Site + 13)]);
    }

    [Fact]
    public void TheOutcomeIsLoggedAndTheLogLockIsIndependent()
    {
        var refused = Game();
        refused.Memory[LodgeFlag.Known.Checks[3].At]++;
        var log = new GooseCallTests.Lines();
        LodgeFlag.Known.ApplyAndLog(refused, log);
        Assert.True(Synthetic.ApplyAndResume(refused, log));
        Assert.Empty(refused.Writes.Where(w => w.Address == Image + LodgeFlag.Known.Site));
        Assert.Equal("The game's lodge mark patch is not applied, the game starts without it: check 4 holds other values", log.Seen[0]);
        Assert.True(refused.Resumed);
    }
}
