using System.Text.RegularExpressions;
using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class RabbitSoundTests
{
    // a synthetic exe: the 20 places below, beside the goose call patch's places and the log lock's table (all below 400); the first is the site; the rest is zero
    static readonly RabbitSound Rabbit = new("synthetic", Site: 1000, Profile: 7000, Checks: [
        (1000, "55 8B EC 83 E4 F8 6A FF 68 @4000 64 A1 00 00 00 00"),
        (1100, "8B F9 89 7C 24 18"),
        (1200, "8B 0A 85 C9"),
        (1300, "8B 01 8B 49 04 3B C1"),
        (1400, "8B 75 08 3B 30 74 0C"),
        (1500, "8B 45 0C 8B 48 04"),
        (1600, "83 C2 14"),
        (1700, "C2 08 00"),
        (1800, "8B 08 8B 44 24 3C"),
        (1900, "8D 70 10 38 5C 24 20"),
        (2000, "8B 80 6C 12 00 00"),
        (2100, "8B 83 6C 12 00 00 8B 40"),
        (2200, "C7 86 B4 00 00 00 @7000"),
        (2300, "8B 86 1C 12 00 00 53"),
        (2400, "8B 44 24 38 8D 50 0C"),
        (2500, "68 @4100"),
        (2600, "8D 4F 0C E8"),
        (4100, "A0 A5 75 A3"),
        (2700, "83 7E 14 10 72 02 8B 36"),
        (2800, "8B 4C 24 28 64 89 0D"),
    ]);

    static byte[] Bytes(string expected, uint image) =>
        Convert.FromHexString(Regex.Replace(expected, @"@(\d+)", m => Convert.ToHexString(Le(image + uint.Parse(m.Groups[1].Value)))).Replace(" ", ""));

    static FakeGame Game(uint image = Image)
    {
        var game = GooseCallTests.Game(image);
        foreach (var (at, expected) in Rabbit.Checks) Bytes(expected, image).CopyTo(game.Memory, (int)at);
        return game;
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, 20).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    [Fact]
    public void TheFunctionIsTheExpectedBytes()
    {
        // at the image base 4194304 and the page 67108864: the return point (site + 6) is 10941574, the compared value is 15103868 and the count is at 67109072 (the last four bytes); the other values do not depend on either
        Assert.Equal("8B4424048B003D8A6B39B2742A3DB6DE25507516F0FF0DD00000047E03C20800C705D000000407000000558BEC83E4F8B886F4A600FFE08B44240885C074568B400485C0744F81387C77E60075478B80C003000085C0743D8B801C12000085C074338B400485C0742C8378201072268B400C"
            + "8138616E696D751B817804616C2E77751281780865726577750981780C6F6C665F749553568B511C3B512073298B3285F6741A8B063B460473138B1885DB7408813B3BB5DCC2740A83C004EBE883C214EBD6895C240C5E5BE95BFFFFFFCC01000000",
            Convert.ToHexString(RabbitSound.Known.Code(4194304, 67108864)));
        Assert.Equal(RabbitSound.Size, RabbitSound.Known.Code(0, 0).Length);
        Assert.Equal(212, RabbitSound.Size);
        Assert.Equal(LogLock.Known.ExeSha256, RabbitSound.Known.ExeSha256);
        Assert.Equal(20, RabbitSound.Known.Checks.Length);
        Assert.Equal(RabbitSound.Known.Site, RabbitSound.Known.Checks[0].At);
    }

    // the places the function's values are derived from: the image base's values from the checked bytes, the count from the page, every branch to the labels found by their bytes
    [Theory]
    [InlineData(4194304u, 67108864u)]
    [InlineData(19070976u, 2097152u)]
    [InlineData(4194304u, 1048576u)]
    [InlineData(19070976u, 49283072u)]
    public void EveryValueFollowsTheImageAndThePageAndEveryBranchLandsOnItsLabel(uint image, uint page)
    {
        var known = RabbitSound.Known;
        var code = known.Code(image, page);
        int At(string hex, int from = 0) { var i = code.AsSpan(from).IndexOf((ReadOnlySpan<byte>)Convert.FromHexString(hex)); Assert.True(i >= 0, hex); return from + i; }
        uint Dword(int at) => BitConverter.ToUInt32(code, at);
        var cell = page + (uint)code.Length - 4;
        var exit = At("558BEC83E4F8B8"); // the game's own first six bytes, the other sounds' way on
        var honk = At("8B442408"); // the rabbit's case
        // the count: the last four bytes, starting at 1 (the first honk plays), in the page and not the image
        Assert.Equal(1u, Dword(code.Length - 4));
        // the goose's case: its count's decrement, the play branch to the reset, the return that removes both arguments, the reset to 7
        var dec = At("F0FF0D");
        Assert.Equal(cell, Dword(dec + 3));
        Assert.Equal(0x7E, code[dec + 7]);
        var play = At("C705");
        Assert.Equal(dec + 9 + code[dec + 8], play);
        // the skip removes both arguments, like the handler's own return (check 8)
        Assert.Equal(RabbitSound.Expect(known.Checks[7].Expected, image), code[(dec + 9)..(dec + 12)]);
        Assert.Equal(cell, Dword(play + 2));
        Assert.Equal(7u, Dword(play + 6));
        Assert.Equal(exit, play + 10); // the reset's last byte is followed by the game's own code
        // the dispatch: the rabbit's honk to its case, every sound but the goose's to the game's own code
        var rabbit = At("3D8A6B39B274");
        Assert.Equal(rabbit + 7 + code[rabbit + 6], honk);
        var goose = At("3DB6DE255075");
        Assert.Equal(goose + 7 + code[goose + 6], exit);
        Assert.True(rabbit < goose && goose + 7 == dec);
        // the way back from the rabbit's case: its two jumps to the game's own code
        var tail = At("81780C6F6C665F74");
        Assert.Equal(exit, tail + 9 + (sbyte)code[tail + 8]);
        var back = code.Length - 10;
        Assert.Equal(0xE9, code[back]);
        Assert.Equal(exit, back + 5 + (int)Dword(back + 1));
        // the image's values: the rest of the game's function after the six bytes, and the value the animal's first field is compared with (from the checked bytes)
        Assert.Equal(image + known.Site + 6, Dword(exit + 7));
        Assert.Equal(RabbitSound.Expect(known.Checks[12].Expected, image)[6..10], code[(At("744F8138") + 4)..][..4]);
        // the rabbit's case does not depend on the page
        Assert.Equal(code[exit..^5], known.Code(image, page + 4096)[exit..^5]);
    }

    [Fact]
    public void TheRealTableRunsThroughApplyOnAnImageBuiltFromItsOwnChecks()
    {
        var known = RabbitSound.Known;
        var memory = new byte[11_000_000]; // past the last checked place
        foreach (var (at, expected) in known.Checks) Bytes(expected, Image).CopyTo(memory, (int)at);
        var game = new FakeGame(Image, memory);
        Assert.Null(known.Apply(game));
        Assert.Equal([Page, Image + known.Site], game.Writes.Select(w => w.Address));
        Assert.Equal(known.Code(Image, Page), game.Writes[0].Bytes);
        Assert.Equal(RabbitSound.Size, game.Allocated);
        Assert.True(game.LastWritable);
    }

    [Theory]
    [InlineData(Image, Page)] // the page above the image
    [InlineData(134217728u, Page)] // the page below the image
    [InlineData(Image, 1048576u)]
    [InlineData(134217728u, 2097152u)]
    public void OnTheExpectedBytesTheSiteJumpsToTheFunctionInAWritablePage(uint image, uint page)
    {
        var game = Game(image);
        game.PageAt = page;
        Assert.Null(Rabbit.Apply(game));
        Assert.Equal([page, image + 1000], game.Writes.Select(w => w.Address));
        Assert.Equal(Rabbit.Code(image, page), game.Writes[0].Bytes);
        Assert.Equal(RabbitSound.Size, game.Allocated);
        Assert.True(game.LastWritable);
        // the count is in the page, where the routine's operands point
        Assert.Equal(Le(1), game.Read(page + RabbitSound.Size - 4, 4));
        var site = game.Read(image + 1000, 6)!;
        Assert.Equal("E9", Convert.ToHexString(site[..1]));
        Assert.Equal(page, unchecked(image + 1005 + BitConverter.ToUInt32(site, 1)));
        Assert.Equal("90", Convert.ToHexString(site[5..]));
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothing(int n, bool last)
    {
        var game = Game();
        var (at, expected) = Rabbit.Checks[n - 1];
        game.Memory[at + (last ? Bytes(expected, Image).Length - 1 : 0)]++;
        Assert.Equal($"check {n} holds other values", Rabbit.Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
    }

    [Theory]
    [MemberData(nameof(CheckNumbers))]
    public void AnUnreadablePlaceIsReportedAndWritesNothing(int n)
    {
        var checks = Rabbit.Checks.ToArray();
        checks[n - 1] = (8190, "00 00 00 00");
        var game = Game();
        Assert.Equal($"check {n} could not be read", (Rabbit with { Checks = checks }).Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
        var unknownImage = new FakeGame(0, new byte[8192]);
        Assert.Equal("the game's memory could not be read", Rabbit.Apply(unknownImage));
        Assert.Empty(unknownImage.Writes);
    }

    [Fact]
    public void NoMemoryAFailedFunctionWriteAndAFailedJumpWriteAreReported()
    {
        var noPage = Game();
        noPage.CanAllocate = false;
        var noWrite = Game();
        noWrite.WritesAllowed = 0;
        foreach (var (game, why) in new[] { (noPage, "no memory could be allocated in the game"), (noWrite, "the sound function could not be written") })
        {
            Assert.Equal(why, Rabbit.Apply(game));
            Assert.Empty(game.Writes);
            Assert.Equal(RabbitSound.Size, game.Allocated);
        }

        var noJump = Game();
        noJump.WritesAllowed = 1;
        var site = noJump.Read(Image + 1000, 6);
        Assert.Equal("the jump to the sound function could not be written", Rabbit.Apply(noJump));
        Assert.Equal([Page], noJump.Writes.Select(w => w.Address));
        Assert.Equal(Rabbit.Code(Image, Page), noJump.Writes[0].Bytes);
        Assert.Equal(site, noJump.Read(Image + 1000, 6));
    }

    // a start applies the patch with no condition (a kit start; the other patches are refused on this image and logged) and resumes the game
    [Fact]
    public void AStartAppliesThePatchWithNoCondition()
    {
        var known = RabbitSound.Known;
        var memory = new byte[11_000_000]; // past the last checked place
        foreach (var (at, expected) in known.Checks) Bytes(expected, Image).CopyTo(memory, (int)at);
        var game = new FakeGame(Image, memory);
        var log = new GooseCallTests.Lines();
        Assert.Equal((true, (string?)null, (bool?)null), GameProcess.Patch(game, null, log));
        Assert.True(game.Resumed);
        Assert.True(game.LastWritable);
        Assert.Equal([Page, Image + known.Site], game.Writes.Select(w => w.Address));
        Assert.Equal(known.Code(Image, Page), game.Writes[0].Bytes);
        Assert.Contains("The game's rabbit sound patch is applied", log.Seen);
    }

    // the places this patch writes (its site) are not checked or written by another patch, and the places it checks are not written by another patch; overlapping reads of other places are not tested
    [Fact]
    public void ItNeverOverlapsAnotherCodePatch()
    {
        var known = RabbitSound.Known;
        var site = SpawnFuelTests.Range(known.Site, 6);
        var mine = known.Checks.Select(c => SpawnFuelTests.Range(c.At, RabbitSound.Expect(c.Expected, Image).Length)).ToArray();
        var others = SpawnFuelTests.CheckedPatches().Where(p => p.Name != nameof(RabbitSound)).ToArray();
        Assert.Contains(others, p => p.Name == nameof(DogAnswer));
        foreach (var (name, _, checks) in others)
            foreach (var (at, expected) in checks)
                Assert.False(SpawnFuelTests.Overlap(site, SpawnFuelTests.Range(at, RabbitSound.Expect(expected, Image).Length)), $"a check of {name} overlaps the site");
        foreach (var (name, place) in SpawnFuelTests.OtherPlaces()) foreach (var check in mine) Assert.False(SpawnFuelTests.Overlap(place, check), $"{name} overlaps a place this patch checks");
        foreach (var (name, other, checks) in others)
        {
            var game = SpawnFuelTests.AppliedOnItsOwnChecks(other, checks, out var why);
            Assert.True(why is null, $"{name} does not apply on an image of its own checks: {why}");
            foreach (var w in game.Writes.Where(w => w.Address >= Image && w.Address - Image < game.Memory.Length))
                foreach (var check in mine) Assert.False(SpawnFuelTests.Overlap(SpawnFuelTests.Range(w.Address - Image, w.Bytes.Length), check), $"{name} writes in a place this patch checks");
        }
    }

    [Fact]
    public void EachOfTheThreePatchesIsAppliedWhenAnotherRefusesAndLogsItsOwnLine()
    {
        uint[][] writes = [[Page, Image + 100], [Page, Image + 1000], [Page, Image + 68]];
        string[] names = ["goose call patch", "rabbit sound patch", "log lock"];
        int[] breaks = [300, 1000, 65]; // the goose call's registration function, the site, the log writer's table
        for (var refused = 0; refused < 3; refused++)
        {
            var game = Game();
            game.Memory[breaks[refused]]++;
            var log = new GooseCallTests.Lines();
            GooseCallTests.Goose.ApplyAndLog(game, log);
            Rabbit.ApplyAndLog(game, log);
            Assert.True(Synthetic.ApplyAndResume(game, log));
            Assert.True(game.Resumed);
            Assert.Equal(writes.Where((_, i) => i != refused).SelectMany(w => w), game.Writes.Select(w => w.Address));
            for (var i = 0; i < 3; i++)
                Assert.StartsWith($"The game's {names[i]} is " + (i == refused ? "not applied, the game starts without it: " : "applied"), log.Seen[i]);
        }
    }
}
