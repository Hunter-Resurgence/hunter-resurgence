using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class ShotWeaponNameTests
{
    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // an image built from the real checks (the exe's size is past the last one)
    static FakeGame Game(uint image = Image)
    {
        var memory = new byte[11_000_000];
        foreach (var (at, expected) in ShotWeaponName.Known.Checks) RabbitSound.Expect(expected, image).CopyTo(memory, (int)at);
        return new(image, memory);
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, ShotWeaponName.Known.Checks.Length).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    // the routine without its two image- and page-dependent fields: the bytes before the first, and those between the two
    const string Head = "535657 8BF0 8BF9 57 8BCE 8B06 FF5008 8B0D";
    const string Middle = "85C9 7435 8B99CC000000 8BD3 8B4B04 80794D00 7510 39410C 7D05 8B4908 EBF0 8BD1 8B09 EBEA 3BD3 7410 3B420C 750B 837A2400 7405 8D4214 EB08 57 8BCE 8B06 FF5040 5F 5E 5B E9";

    [Theory]
    [InlineData(4194304u, 83886080u)]
    [InlineData(134217728u, 134152192u)] // the image above the page
    [InlineData(4194304u, 268435456u)]
    [InlineData(134217728u, 67108864u)]
    public void TheRoutineIsTheExpectedBytesAndItsTwoFieldsComeFromTheCheckedInputAtAnyBase(uint image, uint page)
    {
        var known = ShotWeaponName.Known;
        var code = known.Code(image, page);
        Assert.Equal(ShotWeaponName.Size, code.Length);
        Assert.Equal(H(Head), code[..17]);
        Assert.Equal(H(Middle), code[21..90]);
        // the pointer to the item texts is the one the checked getter reads, relocated to this image
        Assert.Equal(RabbitSound.Expect(known.Checks[5].Expected, image)[1..5], code[17..21]);
        // the jump back ends the routine and lands on the first byte after the checked replaced bytes
        var (at, expected) = known.Checks[0];
        var line = H(expected);
        var after = at + (uint)(IndexOf(line, H(known.Checks[^1].Expected)) + known.Checks[^1].Expected.Replace(" ", "").Length / 2);
        Assert.Equal(image + after, unchecked(page + (uint)ShotWeaponName.Size + BitConverter.ToUInt32(code, 90)));
    }

    static int IndexOf(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle);

    [Fact]
    public void TheRealOffsetsAreWhereTheCheckedBytesShowThem()
    {
        var known = ShotWeaponName.Known;
        Assert.Equal(LogLock.Known.ExeSha256, known.ExeSha256);
        var (at, expected) = known.Checks[0];
        var line = H(expected);
        // the site is the call of the item name through the list's table, the jump back is the store of its result right after it; both lie in the first check
        Assert.Equal(H("8B 10 8B 52 40 51 8B C8 FF D2"), line[(int)(known.Site - at)..][..10]);
        Assert.Equal(H("89 44 24 18"), line[(int)(known.Back - at)..]);
        Assert.Equal(known.Site + 10, known.Back);
        // the last check repeats the replaced bytes
        Assert.Equal(known.Site, known.Checks[^1].At);
        Assert.Equal(H("8B 10 8B 52 40 51 8B C8 FF D2"), H(known.Checks[^1].Expected));
        // the pointer to the item texts is the one the checked getter and the game's own lookup read
        var texts = RabbitSound.Expect("@" + known.ItemTexts, Image);
        Assert.Equal(texts, RabbitSound.Expect(known.Checks[5].Expected, Image)[1..5]);
        Assert.Equal(texts, RabbitSound.Expect(known.Checks[14].Expected, Image)[2..6]);
        // and the routine reads it
        Assert.Equal(texts, known.Code(Image, Page)[17..21]);
    }

    [Fact]
    public void NoOtherPatchChecksOrWritesTheBytesThisOneReplaces()
    {
        var known = ShotWeaponName.Known;
        var site = (From: known.Site, To: known.Site + 10);
        bool Hits(uint at, int length) => at < site.To && site.From < at + length;
        // the places the other patches check, and the places they write (the lengths are those of the bytes each one writes)
        var checks = new (string Name, (uint At, string Expected)[] Checks)[]
        {
            (nameof(RabbitSound), RabbitSound.Known.Checks), (nameof(CoatTable), CoatTable.Known.Checks), (nameof(DogAnswer), DogAnswer.Known.Checks), (nameof(LodgeJoin), LodgeJoin.Known.Checks),
            (nameof(RemoteKill), RemoteKill.Known.Checks), (nameof(JointGuard), JointGuard.Known.Checks), (nameof(HelpHint), HelpHint.Known.Checks), (nameof(ConfirmScore), ConfirmScore.Known.Checks),
            (nameof(PredatorSelf), PredatorSelf.Known.Checks), (nameof(EmptyFetch), EmptyFetch.Known.Checks), (nameof(RackDraw), RackDraw.Known.Checks), (nameof(PelletOrgans), PelletOrgans.Known.Checks),
            (nameof(LodgeFlag), LodgeFlag.Known.Checks), (nameof(LodgeFar), LodgeFar.Known.Checks), (nameof(LodgeVisibility), LodgeVisibility.Known.Checks), (nameof(LodgeRecount), LodgeRecount.Known.Checks),
            (nameof(SpawnFuel), SpawnFuel.Known.Checks),
        };
        foreach (var (name, list) in checks)
            foreach (var (at, expected) in list)
                Assert.False(Hits(at, RabbitSound.Expect(expected, Image).Length), $"{name} checks it");
        var writes = new List<(string Name, uint At, int Length)>
        {
            (nameof(GooseCall), GooseCall.Known.Site, 5), (nameof(RabbitSound), RabbitSound.Known.Site, 6),
            (nameof(CoatTable), CoatTable.Known.Lookup, 5), (nameof(CoatTable), CoatTable.Known.Layer, 5),
            (nameof(DogAnswer), DogAnswer.Known.Site + 1, 4), (nameof(LodgeJoin), LodgeJoin.Known.Site + 1, 4),
            (nameof(RemoteKill), RemoteKill.Known.GuestSite + 1, 4), (nameof(RemoteKill), RemoteKill.Known.HostSite + 1, 4),
            (nameof(JointGuard), JointGuard.Known.Site, 7), (nameof(JointGuard), JointGuard.Known.RemoveSite, 5),
            (nameof(HelpHint), HelpHint.Known.Site, 7), (nameof(ConfirmScore), ConfirmScore.Known.Site, H(ConfirmScore.Now).Length),
            (nameof(PredatorSelf), PredatorSelf.Known.Site, 9), (nameof(EmptyFetch), EmptyFetch.Known.Site, 9), (nameof(RackDraw), RackDraw.Known.Site, 9),
            (nameof(PelletOrgans), PelletOrgans.Known.Site, 8), (nameof(LodgeFlag), LodgeFlag.Known.Site, H(LodgeFlag.Now).Length),
            (nameof(LodgeRecount), LodgeRecount.Known.Site, 7), (nameof(SpawnFuel), SpawnFuel.Known.Site, 12), (nameof(CrashRedirect), CrashRedirect.Known.Site, 6), (nameof(Decompression), Decompression.Known.Site, 5),
        };
        writes.AddRange(LodgeFar.Known.Writes.Select(w => (nameof(LodgeFar), w.Site, H(w.Now).Length)));
        writes.AddRange(LodgeVisibility.Known.Writes.Select(w => (nameof(LodgeVisibility), w.Site, H(w.Now).Length)));
        writes.AddRange(HostPatch.Known.Loads.Select(l => (nameof(HostPatch), l.At, 5)));
        writes.AddRange(HostPatch.Known.Pushes.Select(p => (nameof(HostPatch), p, 7)));
        foreach (var (name, at, length) in writes)
            Assert.False(Hits(at, length), $"{name} writes it");
        // and this patch's checked places are not written by another one
        foreach (var (at, expected) in known.Checks)
            foreach (var (name, written, length) in writes)
                Assert.False(at < written + length && written < at + RabbitSound.Expect(expected, Image).Length, $"{name} writes a place this patch checks");
    }

    [Theory]
    [InlineData(Image)]
    [InlineData(134217728u)]
    public void OnTheExpectedBytesTheRoutineIsWrittenFirstAndThenTheTenSiteBytesInOneWrite(uint image)
    {
        var known = ShotWeaponName.Known;
        var game = Game(image);
        var before = game.Memory.ToArray();
        Assert.Null(known.Apply(game));
        Assert.Equal([Page, image + known.Site], game.Writes.Select(w => w.Address));
        Assert.Equal(ShotWeaponName.Size, game.Allocated);
        Assert.Equal(known.Code(image, Page), game.Writes[0].Bytes);
        // the site: jmp to the page, then five filler bytes, ending where the replaced instructions ended
        var jump = game.Writes[1].Bytes;
        Assert.Equal(10, jump.Length);
        Assert.Equal(233, jump[0]);
        Assert.Equal(Page, unchecked(image + known.Site + 5 + BitConverter.ToUInt32(jump, 1)));
        Assert.Equal(H("9090909090"), jump[5..]);
        // nothing but the site's ten bytes changed in the image
        for (var i = 0; i < before.Length; i++) if (i < known.Site || i >= known.Site + 10) Assert.Equal(before[i], game.Memory[i]);
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothingAtAll(int n, bool last)
    {
        var game = Game();
        var (at, expected) = ShotWeaponName.Known.Checks[n - 1];
        var changed = at + (last ? RabbitSound.Expect(expected, Image).Length - 1 : 0);
        game.Memory[changed]++;
        // the first check that covers the byte reports it (the last check repeats bytes the first one holds)
        var first = 1 + Array.FindIndex(ShotWeaponName.Known.Checks, c => c.At <= changed && changed < c.At + RabbitSound.Expect(c.Expected, Image).Length);
        Assert.Equal($"check {first} holds other values", ShotWeaponName.Known.Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
    }

    [Fact]
    public void AnImageBuiltForAnotherBaseIsRefused()
    {
        // the checked absolute values are those of the image base the game reports: bytes for another base hold other values
        var game = new FakeGame(134217728u, Game().Memory);
        Assert.Equal("check 3 holds other values", ShotWeaponName.Known.Apply(game));
        Assert.Empty(game.Writes);
    }

    [Fact]
    public void AnotherExeAndAnUnreadableImageWriteNothing()
    {
        var other = new FakeGame(Image, new byte[11_000_000]);
        Assert.Equal("check 1 holds other values", ShotWeaponName.Known.Apply(other));
        Assert.Empty(other.Writes);
        Assert.Equal(0, other.Allocated);
        var tooShort = new FakeGame(Image, new byte[8192]);
        Assert.Equal("check 1 could not be read", ShotWeaponName.Known.Apply(tooShort));
        var unknownImage = new FakeGame(0, new byte[8192]);
        Assert.Equal("the game's memory could not be read", ShotWeaponName.Known.Apply(unknownImage));
        Assert.Empty(unknownImage.Writes);
    }

    [Fact]
    public void NoMemoryAndAFailedWriteAreReportedAndTheSiteKeepsItsBytes()
    {
        var noPage = Game();
        noPage.CanAllocate = false;
        var noRoutine = Game();
        noRoutine.WritesAllowed = 0;
        var noJump = Game();
        noJump.WritesAllowed = 1; // the routine is written, the site is not
        foreach (var (game, why) in new[] { (noPage, "no memory could be allocated in the game"), (noRoutine, "the routine could not be written"), (noJump, "the jump to the routine could not be written") })
        {
            var site = game.Read(Image + ShotWeaponName.Known.Site, 10);
            Assert.Equal(why, ShotWeaponName.Known.Apply(game));
            Assert.Equal(site, game.Read(Image + ShotWeaponName.Known.Site, 10));
        }
        Assert.Empty(noPage.Writes);
        Assert.Empty(noRoutine.Writes);
        // a failed final write leaves the routine present but not activated
        Assert.Equal([Page], noJump.Writes.Select(w => w.Address));
        Assert.Equal(ShotWeaponName.Known.Code(Image, Page), noJump.PageMemory[..ShotWeaponName.Size]);
    }

    [Fact]
    public void TheOutcomeIsLogged()
    {
        var log = new GooseCallTests.Lines();
        ShotWeaponName.Known.ApplyAndLog(Game(), log);
        Assert.Equal(["The game's shot weapon name patch is applied"], log.Seen);

        var refused = Game();
        refused.Memory[ShotWeaponName.Known.Checks[3].At]++;
        log = new GooseCallTests.Lines();
        ShotWeaponName.Known.ApplyAndLog(refused, log);
        Assert.Empty(refused.Writes);
        Assert.Equal(["The game's shot weapon name patch is not applied, the game starts without it: check 4 holds other values"], log.Seen);
    }
}
