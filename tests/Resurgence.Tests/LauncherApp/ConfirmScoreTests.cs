using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class ConfirmScoreTests
{
    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // an image built from the real checks (the exe's size is past the last one)
    static FakeGame Game(uint image = Image)
    {
        var memory = new byte[1_500_000];
        foreach (var (at, expected) in ConfirmScore.Known.Checks) RabbitSound.Expect(expected, image).CopyTo(memory, (int)at);
        return new(image, memory);
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, ConfirmScore.Known.Checks.Length).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    [Fact]
    public void TheSiteIsTheNumberOfTheCommandTheEndOfLoadQueuesAndTheNewNumberIsTheOneTheGameHandles()
    {
        var known = ConfirmScore.Known;
        var (at, expected) = known.Checks[0];
        // the push of the command's number is the instruction before the queue's address (the byte after it is the push's operand)
        Assert.Equal(known.Site, at + 4);
        Assert.Equal(H(ConfirmScore.Was), new[] { RabbitSound.Expect(expected, Image)[4] });
        Assert.Equal(LogLock.Known.ExeSha256, known.ExeSha256);
        // the dispatch's table: 40 entries (the range check against 39), the command's entry points at its code, the replaced command's entry at the game's default
        var table = uint.Parse(System.Text.RegularExpressions.Regex.Match(known.Checks[1].Expected, @"@(\d+)").Groups[1].Value);
        Assert.Equal(39, RabbitSound.Expect(known.Checks[1].Expected, Image)[2]);
        Assert.Equal(known.Checks[2].At, table + 4 * H(ConfirmScore.Now)[0]);
        Assert.Equal(known.Checks[3].At, table + 4 * H(ConfirmScore.Was)[0]);
        Assert.Equal("@" + known.Checks[4].At, known.Checks[2].Expected);
        // the command's code sets the flag the push of the score tests: the same displacement
        Assert.Equal(H("D6 00 00 00"), H(known.Checks[5].Expected)[2..6]);
        Assert.Equal(H("D6 00 00 00"), H(known.Checks[6].Expected)[4..8]);
    }

    [Theory]
    [InlineData(Image)]
    [InlineData(134217728u)] // the check's table entries and addresses follow the image
    public void OnTheExpectedBytesOnlyTheCommandsNumberChanges(uint image)
    {
        var known = ConfirmScore.Known;
        var game = Game(image);
        var before = game.Memory.ToArray();
        Assert.Null(known.Apply(game));
        Assert.Equal([image + known.Site], game.Writes.Select(w => w.Address));
        Assert.Equal(H("1A"), game.Writes[0].Bytes);
        Assert.Equal(0, game.Allocated);
        for (var i = 0; i < before.Length; i++)
            if (i != known.Site) Assert.Equal(before[i], game.Memory[i]);
        Assert.Equal(H("1A"), new[] { game.Memory[known.Site] });
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothing(int n, bool last)
    {
        var game = Game();
        var (at, expected) = ConfirmScore.Known.Checks[n - 1];
        game.Memory[at + (last ? RabbitSound.Expect(expected, Image).Length - 1 : 0)]++;
        Assert.Equal($"check {n} holds other values", ConfirmScore.Known.Apply(game));
        Assert.Empty(game.Writes);
    }

    [Theory]
    [MemberData(nameof(CheckNumbers))]
    public void AnUnreadablePlaceIsReportedAndWritesNothing(int n)
    {
        var checks = ConfirmScore.Known.Checks.ToArray();
        checks[n - 1] = (2_000_000, "00 00 00 00");
        var game = Game();
        Assert.Equal($"check {n} could not be read", (ConfirmScore.Known with { Checks = checks }).Apply(game));
        Assert.Empty(game.Writes);
        var unknownImage = new FakeGame(0, new byte[8192]);
        Assert.Equal("the game's memory could not be read", ConfirmScore.Known.Apply(unknownImage));
        Assert.Empty(unknownImage.Writes);
    }

    [Fact]
    public void ASecondApplicationChangesNothingAndAFailedWriteIsReported()
    {
        var game = Game();
        Assert.Null(ConfirmScore.Known.Apply(game));
        var memory = game.Memory.ToArray();
        Assert.Equal("check 1 holds other values", ConfirmScore.Known.Apply(game));
        Assert.Single(game.Writes);
        Assert.Equal(memory, game.Memory);

        var refused = Game();
        refused.WritesAllowed = 0;
        Assert.Equal("the command's number could not be written", ConfirmScore.Known.Apply(refused));
        Assert.Equal(H(ConfirmScore.Was), new[] { refused.Memory[ConfirmScore.Known.Site] });
    }

    [Fact]
    public void TheOutcomeIsLoggedAndTheLogLockIsIndependent()
    {
        var refused = Game();
        refused.Memory[ConfirmScore.Known.Checks[6].At]++;
        var log = new GooseCallTests.Lines();
        ConfirmScore.Known.ApplyAndLog(refused, log);
        Assert.True(Synthetic.ApplyAndResume(refused, log));
        Assert.Empty(refused.Writes.Where(w => w.Address == Image + ConfirmScore.Known.Site));
        Assert.Equal("The game's confirm kill score patch is not applied, the game starts without it: check 7 holds other values", log.Seen[0]);
        Assert.True(refused.Resumed);
    }
}
