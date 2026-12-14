using System.Reflection;
using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class FramelessStartTests
{
    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // an image built from the real checks (the exe's size is past the last one)
    static FakeGame Game(uint image = Image)
    {
        var memory = new byte[20_000];
        foreach (var (at, expected) in FramelessStart.Known.Checks) H(expected).CopyTo(memory, (int)at);
        return new(image, memory);
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, FramelessStart.Known.Checks.Length).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    // the style the game passes now (overlapped, with a caption, a system menu and the minimize box: no sizing border, no maximize box) and the one written (popup, no frame)
    const uint Framed = 113901568u, Popup = 2248802304u;

    [Fact]
    public void EachWriteReplacesTheFramedStyleOfACheckedPushWithThePopupStyleAndKeepsTheOtherFlags()
    {
        var known = FramelessStart.Known;
        Assert.Equal(LogLock.Known.ExeSha256, known.ExeSha256);
        Assert.Equal(2, known.Writes.Length);
        foreach (var (site, now) in known.Writes)
        {
            // the check around the site holds the push of the framed style (68, the style) right before it
            var (at, expected) = known.Checks.Single(c => c.At <= site && site + 4 <= c.At + H(c.Expected).Length);
            var was = H(expected);
            var i = (int)(site - at);
            Assert.Equal(104, was[i - 1]);
            Assert.Equal(Framed, BitConverter.ToUInt32(was, i));
            var bytes = H(now);
            Assert.Equal(4, bytes.Length);
            // the same flags without the caption (and with it the border), plus popup
            Assert.Equal((Framed & ~12582912u) | 2147483648u, BitConverter.ToUInt32(bytes));
            Assert.Equal(Popup, BitConverter.ToUInt32(bytes));
        }
    }

    [Fact]
    public void OnTheExpectedBytesOnlyTheTwoStylesChangeAndTheFullScreenBranchIsUntouched()
    {
        var known = FramelessStart.Known;
        var game = Game();
        var before = game.Memory.ToArray();
        Assert.Null(known.Apply(game));
        Assert.Equal(known.Writes.Select(w => Image + w.Site), game.Writes.Select(w => w.Address));
        Assert.All(known.Writes.Zip(game.Writes), p => Assert.Equal(H(p.First.Now), p.Second.Bytes));
        var changed = known.Writes.SelectMany(w => Enumerable.Range((int)w.Site, H(w.Now).Length)).ToHashSet();
        for (var i = 0; i < before.Length; i++)
            if (!changed.Contains(i)) Assert.Equal(before[i], game.Memory[i]);
        // the full-screen branch (the first check) pushes its own style and jumps to after the creation call's style, so it never reaches a written byte
        var branch = known.Checks[0];
        var bytes = H(branch.Expected);
        var target = branch.At + 5 + 5 + BitConverter.ToInt32(bytes, 6);
        Assert.DoesNotContain(changed, c => c >= branch.At && c < branch.At + bytes.Length);
        Assert.Equal(known.Writes[1].Site + 4, target); // right after the creation call's style, which is the only one the branch must not reach
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothing(int n, bool last)
    {
        var game = Game();
        var (at, expected) = FramelessStart.Known.Checks[n - 1];
        game.Memory[at + (last ? H(expected).Length - 1 : 0)]++;
        Assert.Equal($"check {n} holds other values", FramelessStart.Known.Apply(game));
        Assert.Empty(game.Writes);
    }

    [Theory]
    [MemberData(nameof(CheckNumbers))]
    public void AnUnreadablePlaceIsReportedAndWritesNothing(int n)
    {
        var checks = FramelessStart.Known.Checks.ToArray();
        checks[n - 1] = (19_999, "00 00 00 00");
        var game = Game();
        Assert.Equal($"check {n} could not be read", (FramelessStart.Known with { Checks = checks }).Apply(game));
        Assert.Empty(game.Writes);
        var unknownImage = new FakeGame(0, new byte[20_000]);
        Assert.Equal("the game's memory could not be read", FramelessStart.Known.Apply(unknownImage));
        Assert.Empty(unknownImage.Writes);
    }

    [Fact]
    public void ASecondApplicationAndAFailedWriteChangeNothingMore()
    {
        var game = Game();
        Assert.Null(FramelessStart.Known.Apply(game));
        var memory = game.Memory.ToArray();
        Assert.Equal("check 2 holds other values", FramelessStart.Known.Apply(game));
        Assert.Equal(2, game.Writes.Count);
        Assert.Equal(memory, game.Memory);

        // a refused first write leaves both styles framed; a refused second one leaves the first (the log names it)
        var refused = Game();
        refused.WritesAllowed = 0;
        Assert.Equal("the bytes could not be written, nothing was changed", FramelessStart.Known.Apply(refused));
        Assert.All(FramelessStart.Known.Writes, w => Assert.Equal(Framed, BitConverter.ToUInt32(refused.Memory, (int)w.Site)));
        var half = Game();
        half.WritesAllowed = 1;
        var log = new GooseCallTests.Lines();
        FramelessStart.Known.ApplyAndLog(half, log);
        Assert.Contains("the bytes of write 2 could not be written; the 1 before it is in place", log.Seen[0]);
        Assert.Equal(Popup, BitConverter.ToUInt32(half.Memory, (int)FramelessStart.Known.Writes[0].Site));
        Assert.Equal(Framed, BitConverter.ToUInt32(half.Memory, (int)FramelessStart.Known.Writes[1].Site));
    }

    [Fact]
    public void ARefusedPatchIsLoggedAndTheGameStillStarts()
    {
        var refused = Game();
        refused.Memory[FramelessStart.Known.Checks[2].At]++;
        var log = new GooseCallTests.Lines();
        FramelessStart.Known.ApplyAndLog(refused, log);
        Assert.True(Synthetic.ApplyAndResume(refused, log));
        Assert.Empty(refused.Writes.Where(w => FramelessStart.Known.Writes.Any(x => w.Address == Image + x.Site)));
        Assert.StartsWith("The game's frameless start patch is not applied, the window is made borderless after it opens: check 3 holds other values", log.Seen[0]);
        Assert.True(refused.Resumed);
    }

    // no other patch checks a byte this one writes; found by reflection over the launcher's records so a later patch is held to it too
    [Fact]
    public void NoOtherPatchChecksTheBytesThisOneWrites()
    {
        var written = FramelessStart.Known.Writes.SelectMany(w => Enumerable.Range((int)w.Site, H(w.Now).Length)).ToHashSet();
        var others = typeof(FramelessStart).Assembly.GetTypes()
            .Where(t => t != typeof(FramelessStart))
            .Select(t => (t.Name, Known: t.GetField("Known")?.GetValue(null)))
            .Where(x => x.Known?.GetType().GetProperty("Checks")?.GetValue(x.Known) is ValueTuple<uint, string>[])
            .ToList();
        Assert.Contains(others, o => o.Name == nameof(LodgeFar));
        foreach (var (name, known) in others)
            foreach (var (at, expected) in (ValueTuple<uint, string>[])known!.GetType().GetProperty("Checks")!.GetValue(known)!)
                Assert.DoesNotContain(Enumerable.Range((int)at, RabbitSound.Expect(expected, Image).Length), written.Contains);
    }
}
