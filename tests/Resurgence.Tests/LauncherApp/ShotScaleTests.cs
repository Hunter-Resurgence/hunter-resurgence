using System.Text.RegularExpressions;
using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;
using static Resurgence.Tests.LauncherApp.SpawnFuelTests;

namespace Resurgence.Tests.LauncherApp;

public class ShotScaleTests
{
    const int ImageSize = 11_000_000;

    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // the first @N operands of a check (offsets from the image base)
    static uint[] Operands(string expected) => Regex.Matches(expected, @"@(\d+)").Select(m => uint.Parse(m.Groups[1].Value)).ToArray();

    // an image built from the real checks (the exe's size is past the last one)
    static FakeGame Game(uint image = Image)
    {
        var memory = new byte[ImageSize];
        foreach (var (at, expected) in ShotScale.Known.Checks) RabbitSound.Expect(expected, image).CopyTo(memory, (int)at);
        return new(image, memory);
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, ShotScale.Known.Checks.Length).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    [Fact]
    public void TheSiteIsTheWindowSizeAddressOfTheLoadAndTheNewAddressIsTheFileSizeTheSurfaceIsMadeFrom()
    {
        var known = ShotScale.Known;
        Assert.Equal(LogLock.Known.ExeSha256, known.ExeSha256);
        // the site is the 4-byte address of the first check's 8-byte load (the opcode before it), and that address is the one the check holds there
        var (at, expected) = known.Checks[0];
        Assert.Equal(H("F3 0F 7E 05"), RabbitSound.Expect(expected, Image)[9..13]);
        Assert.Equal(known.Site, at + 13);
        var window = Operands(expected)[0];
        Assert.Equal(Image + window, BitConverter.ToUInt32(RabbitSound.Expect(expected, Image), 13));
        // the loaded pair is stored on the stack as the texture's width, then its height is read from the next slot, and the second check goes on to the call
        var rest = RabbitSound.Expect(known.Checks[1].Expected, Image);
        Assert.Equal(known.Checks[0].At + RabbitSound.Expect(known.Checks[0].Expected, Image).Length, known.Checks[1].At);
        Assert.Equal(H("66 0F D6 44 24 24 8B 4C 24 28"), rest[Index(rest, H("66 0F D6 44 24 24"))..][..10]);
        Assert.Equal(H("FF D2"), rest[^2..]);
        // the fifth check ends with the call of the scaling copy, after pushing a null source rectangle
        var copy = RabbitSound.Expect(known.Checks[4].Expected, Image);
        Assert.Equal(H("6A 00"), copy[4..6]);
        Assert.Equal(H("E8"), copy[11..12]);
        // the new address is the width the surface's object keeps, and the height is the 4 bytes after it, which the same code keeps
        var ctor = Operands(known.Checks[2].Expected);
        Assert.Equal(known.Source + 4, ctor[0]);
        Assert.Equal(known.Source, ctor[1]);
        // the surface is made from those two kept values
        Assert.Equal(H("8B 56 44"), RabbitSound.Expect(known.Checks[3].Expected, Image)[16..19]);
        Assert.Equal(H("89 56 48"), RabbitSound.Expect(known.Checks[2].Expected, Image)[6..9]);
        Assert.Equal(H("89 46 44"), RabbitSound.Expect(known.Checks[2].Expected, Image)[^3..]);
    }

    static int Index(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle);

    [Theory]
    [InlineData(Image)]
    [InlineData(134217728u)] // the new address follows the image
    public void OnTheExpectedBytesOnlyTheFourAddressBytesChange(uint image)
    {
        var known = ShotScale.Known;
        var game = Game(image);
        var before = game.Memory.ToArray();
        Assert.Null(known.Apply(game));
        Assert.Equal([image + known.Site], game.Writes.Select(w => w.Address));
        Assert.Equal(BitConverter.GetBytes(image + known.Source), game.Writes[0].Bytes);
        Assert.Equal(0, game.Allocated);
        var site = (int)known.Site;
        Assert.True(before.AsSpan(0, site).SequenceEqual(game.Memory.AsSpan(0, site)));
        Assert.True(before.AsSpan(site + 4).SequenceEqual(game.Memory.AsSpan(site + 4)));
        // the written address is the one the checked code of the surface's object loads the file's width from
        var width = BitConverter.ToUInt32(RabbitSound.Expect(known.Checks[2].Expected, image), 10);
        Assert.Equal(width, BitConverter.ToUInt32(game.Memory, (int)known.Site));
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothing(int n, bool last)
    {
        var game = Game();
        var (at, expected) = ShotScale.Known.Checks[n - 1];
        game.Memory[at + (last ? RabbitSound.Expect(expected, Image).Length - 1 : 0)]++;
        Assert.Equal($"check {n} holds other values", ShotScale.Known.Apply(game));
        Assert.Empty(game.Writes);
    }

    [Theory]
    [MemberData(nameof(CheckNumbers))]
    public void AnUnreadablePlaceIsReportedAndWritesNothing(int n)
    {
        var checks = ShotScale.Known.Checks.ToArray();
        checks[n - 1] = (2_000_000_000, "00 00 00 00");
        var game = Game();
        Assert.Equal($"check {n} could not be read", (ShotScale.Known with { Checks = checks }).Apply(game));
        Assert.Empty(game.Writes);
        var unknownImage = new FakeGame(0, new byte[8192]);
        Assert.Equal("the game's memory could not be read", ShotScale.Known.Apply(unknownImage));
        Assert.Empty(unknownImage.Writes);
    }

    [Fact]
    public void ASecondApplicationChangesNothingAndAFailedWriteIsReported()
    {
        var game = Game();
        Assert.Null(ShotScale.Known.Apply(game));
        var memory = game.Memory.ToArray();
        Assert.Equal("check 1 holds other values", ShotScale.Known.Apply(game));
        Assert.Single(game.Writes);
        Assert.Equal(memory, game.Memory);

        var refused = Game();
        refused.WritesAllowed = 0;
        Assert.Equal("the address could not be written", ShotScale.Known.Apply(refused));
        Assert.Equal(Game().Memory[(int)ShotScale.Known.Site..][..4], refused.Memory[(int)ShotScale.Known.Site..][..4]);
    }

    // the place this patch writes is not checked or written by another patch, and the places it checks are not written by another
    [Fact]
    public void ItNeverOverlapsAnotherCodePatch()
    {
        var known = ShotScale.Known;
        var site = Range(known.Site, 4);
        var mine = known.Checks.Select(c => Range(c.At, RabbitSound.Expect(c.Expected, Image).Length)).ToArray();
        var others = CheckedPatches().Where(p => p.Name != nameof(ShotScale)).ToArray();
        Assert.Contains(others, p => p.Name == nameof(SpawnFuel));
        foreach (var (name, _, checks) in others)
            foreach (var (at, expected) in checks)
                Assert.False(Overlap(site, Range(at, RabbitSound.Expect(expected, Image).Length)), $"a check of {name} overlaps this patch's site");
        foreach (var (name, place) in OtherPlaces()) Assert.False(Overlap(site, place), $"{name} overlaps this patch's site");

        foreach (var (name, other, checks) in others)
        {
            var game = AppliedOnItsOwnChecks(other, checks, out var why);
            Assert.True(why is null, $"{name} does not apply on an image of its own checks: {why}");
            foreach (var w in game.Writes.Where(w => w.Address >= Image && w.Address - Image < game.Memory.Length))
                foreach (var check in mine) Assert.False(Overlap(Range(w.Address - Image, w.Bytes.Length), check), $"{name} writes in a place this patch checks");
        }
        foreach (var (name, place) in OtherPlaces()) foreach (var check in mine) Assert.False(Overlap(place, check), $"{name} overlaps a place this patch checks");
    }

    // a start applies the patch with no condition (a kit start; the other patches are refused on this image and logged) and resumes the game
    [Fact]
    public void AStartAppliesTheScreenshotSizePatchWithNoCondition()
    {
        var game = Game();
        var log = new GooseCallTests.Lines();
        Assert.Equal((true, (string?)null, (bool?)null), GameProcess.Patch(game, null, log));
        Assert.True(game.Resumed);
        Assert.Contains(game.Writes, w => w.Address == Image + ShotScale.Known.Site && w.Bytes.SequenceEqual(BitConverter.GetBytes(Image + ShotScale.Known.Source)));
        Assert.Contains("The game's screenshot size patch is applied", log.Seen);
    }

    [Fact]
    public void TheOutcomeIsLoggedAndTheLogLockIsIndependent()
    {
        var refused = Game();
        refused.Memory[ShotScale.Known.Checks[3].At]++;
        var log = new GooseCallTests.Lines();
        ShotScale.Known.ApplyAndLog(refused, log);
        Assert.True(Synthetic.ApplyAndResume(refused, log));
        Assert.Empty(refused.Writes.Where(w => w.Address == Image + ShotScale.Known.Site));
        Assert.Equal("The game's screenshot size patch is not applied, the game starts without it: check 4 holds other values", log.Seen[0]);
        Assert.True(refused.Resumed);
    }
}
