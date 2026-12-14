using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class SpawnFuelTests
{
    const int ImageSize = 11_000_000;

    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // an image built from the real checks (the exe's size is past the last one)
    static FakeGame Game(uint image = Image)
    {
        var memory = new byte[ImageSize];
        foreach (var (at, expected) in SpawnFuel.Known.Checks) RabbitSound.Expect(expected, image).CopyTo(memory, (int)at);
        return new(image, memory);
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, SpawnFuel.Known.Checks.Length).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    [Theory]
    // the absolute field and the call and the two jumps back, written out by hand for each image base and page (a page below the image gives a positive call, a page above it a negative one)
    [InlineData(4194304u, 2097152u, "A1FCDF3801", "CBFC2F00", "0BF52600", "FAF42600")]
    [InlineData(4194304u, 67108864u, "A1FCDF3801", "CBFC4FFC", "0BF546FC", "FAF446FC")]
    [InlineData(134217728u, 67108864u, "A1FCDFF808", "CBFC0F04", "0BF50604", "FAF40604")]
    [InlineData(4194304u, 268435456u, "A1FCDF3801", "CBFC4FF0", "0BF546F0", "FAF446F0")]
    [InlineData(67108864u, 4194304u, "A1FCDFF804", "CBFCCF03", "0BF5C603", "FAF4C603")]
    public void TheRoutineIsTheExpectedBytesAtAnyBaseAndPage(uint image, uint page, string network, string call, string back, string backOld)
    {
        var code = SpawnFuel.Known.Code(image, page);
        Assert.Equal(SpawnFuel.Size, code.Length);
        Assert.Equal(network + "85C07427" + "8B402085C07420" + "8B80A00100003B863C14000075128BC1E8" + call + "888650120000E9" + back + "8A896C010000888E50120000E9" + backOld, Convert.ToHexString(code));
    }

    [Fact]
    public void TheRoutineRelativeFieldsLandOnTheCheckedFunctionAndOnTheCodeAfterTheSiteAtAnyImageAndPage()
    {
        var known = SpawnFuel.Known;
        foreach (var (image, page) in new[] { (Image, Page), (Image, 2097152u), (134217728u, 67108864u), (67108864u, 4194304u), (Image, 3_000_000_000u) })
        {
            var code = known.Code(image, page);
            // the call (at 37, after the move of the item into eax) lands on the total-fuel function the checks pin
            Assert.Equal(H("E8"), code[32..33]);
            Assert.Equal(image + known.Checks[5].At, unchecked(page + 37 + BitConverter.ToUInt32(code, 33)));
            // both ways back land on the code after the 12 bytes
            Assert.Equal(image + known.Back, unchecked(page + 48 + BitConverter.ToUInt32(code, 44)));
            Assert.Equal(image + known.Back, unchecked(page + Size + BitConverter.ToUInt32(code, 61)));
            // the absolute field is the network object's pointer, the same one the checked owner test reads
            Assert.Equal(image + known.Network, BitConverter.ToUInt32(code, 1));
        }
    }

    const int Size = SpawnFuel.Size;

    [Fact]
    public void TheShortJumpsOfTheRoutineAllLandOnTheOldCopyAndTheOldCopyIsTheReplacedBytes()
    {
        var known = SpawnFuel.Known;
        var code = known.Code(Image, Page);
        // each conditional jump (null network, null manager, not the local player's car) ends where the old copy starts, 48 bytes in
        foreach (var jump in new[] { 7, 14, 28 }) Assert.Equal(48, jump + 2 + code[jump + 1]);
        Assert.Equal(H("74"), new[] { code[7] });
        Assert.Equal(H("74"), new[] { code[14] });
        Assert.Equal(H("75"), new[] { code[28] });
        // the old copy is the checked replaced bytes
        Assert.Equal(H(SpawnFuel.Was), code[48..60]);
        Assert.Equal(H(SpawnFuel.Was), H(known.Checks[3].Expected)[..12]);
        Assert.Equal(H("E9"), new[] { code[60] });
    }

    [Fact]
    public void TheRealOffsetsAndRegistersAreWhereTheCheckedBytesShowThem()
    {
        var known = SpawnFuel.Known;
        var code = known.Code(Image, Page);
        var ownerTest = RabbitSound.Expect(known.Checks[13].Expected, Image);
        Assert.Equal(LogLock.Known.ExeSha256, known.ExeSha256);
        // the site is the start of the fourth check, the replaced bytes; the code after them (where the routine returns) is the next instruction of that check
        Assert.Equal(known.Site, known.Checks[3].At);
        Assert.Equal(known.Site + 12, known.Back);
        Assert.Equal(H("85 ED"), H(known.Checks[3].Expected)[12..14]);
        // the total-fuel function and the network object are the checked ones: the function's own check starts there, the refill calls it (the call's target from its bytes), the owner test reads the pointer
        Assert.Equal(known.Calculate, known.Checks[5].At);
        var refill = H(known.Checks[9].Expected);
        Assert.Equal(H("E8"), refill[15..16]);
        Assert.Equal(known.Calculate, known.Checks[9].At + 20 + BitConverter.ToUInt32(refill, 16));
        Assert.Equal("@" + known.Network, known.Checks[13].Expected.Split(' ')[1]);
        Assert.Equal(H("A1"), ownerTest[..1]);
        Assert.Equal(H("A1"), code[..1]);
        // the register moves: the car is in esi (check 1: mov esi,ecx; check 2 reads its owner id and check 3 its item index through it), the item in ecx (check 3 tests it, the replaced copy reads it)
        var start = H(known.Checks[0].Expected);
        Assert.Equal(H("8B F1"), start[^2..]);
        Assert.Equal(6, start[^1] >> 3 & 7);
        var owner = H(known.Checks[1].Expected);
        Assert.Equal(6, owner[1] & 7);
        var was = H(SpawnFuel.Was);
        Assert.Equal(1, was[1] & 7); // movzx-free byte load from [ecx+364]: the item is in ecx
        Assert.Equal(1, was[1] >> 3 & 7); // into cl
        Assert.Equal(H("85 C9"), H(known.Checks[2].Expected)[..2]);
        // the routine: mov eax,ecx (item), the owner id compared with [esi+owner offset] (the same displacement the checks use)
        Assert.Equal(H("8B C1"), code[30..32]);
        Assert.Equal(6, code[23] & 7); // cmp eax,[esi+...]: the car
        Assert.Equal(owner[2..6], code[24..28]);
        Assert.Equal(owner[2..6], ownerTest[^6..^2]);
        // the game's own owner test: manager at 32 and local id at 416, the same displacements as in the routine
        var test = ownerTest;
        var at = test.AsSpan().IndexOf(H("8B 50 20"));
        Assert.True(at > 0);
        Assert.Equal(test[at + 2], code[11]);
        Assert.Equal(test[(at + 5)..(at + 9)], code[18..22]);
        // the gauge store: the same field and the same base register as the replaced store, from al instead of cl
        Assert.Equal(was[8..12], code[39..43]);
        Assert.Equal(was[7] & 7, code[38] & 7);
        Assert.Equal(0, code[38] >> 3 & 7);
        Assert.Equal(1, was[7] >> 3 & 7);
        Assert.Equal(H("88"), code[37..38]);
        Assert.Equal(was[6..7], code[37..38]);
        // the refill stores the same field from al too
        Assert.Equal(H("88 83 50 12 00 00"), refill[20..26]);
        Assert.Equal(was[8..12], refill[22..26]);
        // the clamp constant (the largest gauge value) the function compares with
        Assert.Equal(100, H(known.Checks[6].Expected)[0]);
        Assert.Equal(100, H(known.Checks[10].Expected)[6]);
    }

    [Theory]
    [InlineData(Image, Page)]
    [InlineData(134217728u, 67108864u)] // the image above the page
    [InlineData(Image, 2097152u)] // the page below the image
    public void OnTheExpectedBytesTheRoutineIsWrittenFirstAndThenTheTwelveSiteBytesInOneWrite(uint image, uint page)
    {
        var known = SpawnFuel.Known;
        var game = Game(image);
        game.PageAt = page;
        var before = game.Memory.ToArray();
        Assert.Null(known.Apply(game));
        Assert.Equal([page, image + known.Site], game.Writes.Select(w => w.Address));
        Assert.Equal(SpawnFuel.Size, game.Allocated);
        Assert.Equal(known.Code(image, page), game.Writes[0].Bytes);
        // the site: jmp to the page, then seven filler bytes, ending where the replaced bytes ended
        var jump = game.Writes[1].Bytes;
        Assert.Equal(12, jump.Length);
        Assert.Equal(233, jump[0]);
        Assert.Equal(page, unchecked(image + known.Site + 5 + BitConverter.ToUInt32(jump, 1)));
        Assert.Equal(H("90909090909090"), jump[5..]);
        // nothing but the site's twelve bytes changed in the image
        for (var i = 0; i < before.Length; i++) if (i < known.Site || i >= known.Site + 12) Assert.Equal(before[i], game.Memory[i]);
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothingAtAll(int n, bool last)
    {
        var game = Game();
        var (at, expected) = SpawnFuel.Known.Checks[n - 1];
        game.Memory[at + (last ? RabbitSound.Expect(expected, Image).Length - 1 : 0)]++;
        Assert.Equal($"check {n} holds other values", SpawnFuel.Known.Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
    }

    [Theory]
    [MemberData(nameof(CheckNumbers))]
    public void AnUnreadablePlaceIsReportedAndWritesNothing(int n)
    {
        var checks = SpawnFuel.Known.Checks.ToArray();
        checks[n - 1] = (ImageSize - 1, "00 00 00 00");
        var game = Game();
        Assert.Equal($"check {n} could not be read", (SpawnFuel.Known with { Checks = checks }).Apply(game));
        Assert.Empty(game.Writes);
        var unknownImage = new FakeGame(0, new byte[8192]);
        Assert.Equal("the game's memory could not be read", SpawnFuel.Known.Apply(unknownImage));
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
            Assert.Equal(why, SpawnFuel.Known.Apply(game));
            Assert.Equal(H(SpawnFuel.Was), game.Read(Image + SpawnFuel.Known.Site, 12));
        }
        Assert.Empty(noPage.Writes);
        Assert.Empty(noRoutine.Writes);
        Assert.Equal([Page], noJump.Writes.Select(w => w.Address));

        // a second application finds the jump and writes nothing more
        var twice = Game();
        Assert.Null(SpawnFuel.Known.Apply(twice));
        Assert.Equal("check 4 holds other values", SpawnFuel.Known.Apply(twice));
        Assert.Equal(2, twice.Writes.Count);
    }

    // every code patch of the launcher with a table of checks and its own start-up write: what it writes in the image is not in any place another patch checks, and what the others write is not in any place this one checks
    internal static IEnumerable<(string Name, object Known, (uint At, string Expected)[] Checks)> CheckedPatches() =>
        typeof(SpawnFuel).Assembly.GetTypes()
            .Select(t => (t.Name, Known: t.GetField("Known")?.GetValue(null)))
            .Where(x => x.Known is not null && x.Known.GetType().GetProperty("Checks")?.GetValue(x.Known) is (uint, string)[] && x.Known.GetType().GetMethod("Apply", [typeof(ISuspendedGame)]) is not null)
            .Select(x => (x.Name, x.Known!, (x.Known!.GetType().GetProperty("Checks")!.GetValue(x.Known) as (uint At, string Expected)[])!));

    internal static (uint From, uint To) Range(uint at, int length) => (at, at + (uint)length);

    internal static bool Overlap((uint From, uint To) a, (uint From, uint To) b) => a.From < b.To && b.From < a.To;

    // the places of the other patches that have no table of checks, read and written (the known offsets and their sizes: a call, a jump, a table, a template)
    internal static IEnumerable<(string Name, (uint From, uint To) Place)> OtherPlaces()
    {
        var goose = GooseCall.Known;
        yield return ("GooseCall site", Range(goose.Site, 5));
        yield return ("GooseCall args", Range(goose.Args, 13));
        yield return ("GooseCall push", Range(goose.CategoryPush, 7));
        yield return ("GooseCall register", Range(goose.Register, 12));
        yield return ("CrashRedirect", Range(CrashRedirect.Known.Site - 10, 16));
        yield return ("Decompression", Range(Decompression.Known.Site - 15, 20));
        yield return ("LodgeRecount import", Range(LodgeRecount.Known.Tick, 4));
        yield return ("LodgeRecount import name", Range(LodgeRecount.Known.TickName + 2, 13));
        yield return ("LogLock table", Range(LogLock.Known.Table, 12));
        foreach (var t in KeyBindings.Known.Templates) yield return ("KeyBindings template", Range(t.At, 43 + t.Tail.Length / 2 + 1));
        foreach (var (at, _) in HostPatch.Known.Loads) yield return ("HostPatch load", Range(at, 5));
        foreach (var at in HostPatch.Known.Pushes) yield return ("HostPatch push", Range(at, 2));
    }

    [Fact]
    public void ItNeverOverlapsAnyOtherCodePatchInEitherDirection()
    {
        var known = SpawnFuel.Known;
        var site = Range(known.Site, 12);
        var mine = known.Checks.Select(c => (c.At, Length: RabbitSound.Expect(c.Expected, Image).Length)).Select(c => Range(c.At, c.Length)).ToArray();
        var others = CheckedPatches().Where(p => p.Name != nameof(SpawnFuel)).ToArray();
        // every table-of-checks patch is found (a record moved or renamed would drop out silently otherwise)
        Assert.Equal(["CoatTable", "ConfirmScore", "DogAnswer", "EmptyFetch", "FramelessStart", "HelpHint", "JointGuard", "LodgeFar", "LodgeFlag", "LodgeJoin", "LodgeRecount", "LodgeVisibility", "PelletOrgans", "PredatorSelf", "RabbitSound", "RackDraw", "RemoteKill", "ShotScale", "ShotWeaponName"],
            others.Select(p => p.Name).Order().ToArray());
        foreach (var (name, _, checks) in others)
            foreach (var (at, expected) in checks)
                Assert.False(Overlap(site, Range(at, RabbitSound.Expect(expected, Image).Length)), $"a check of {name} overlaps this patch's site");
        foreach (var (name, place) in OtherPlaces()) Assert.False(Overlap(site, place), $"{name} overlaps this patch's site");

        // what every other patch writes in the image, from its own start-up write on an image of its own checks, is none of this patch's checks
        foreach (var (name, other, checks) in others)
        {
            var game = AppliedOnItsOwnChecks(other, checks, out var why);
            Assert.True(why is null, $"{name} does not apply on an image of its own checks: {why}");
            foreach (var w in game.Writes.Where(w => w.Address >= Image && w.Address - Image < game.Memory.Length))
                foreach (var check in mine) Assert.False(Overlap(Range(w.Address - Image, w.Bytes.Length), check), $"{name} writes in a place this patch checks");
        }
        foreach (var (name, place) in OtherPlaces()) foreach (var check in mine) Assert.False(Overlap(place, check), $"{name} overlaps a place this patch checks");
    }

    // another patch applied on an image made of its own checks
    internal static FakeGame AppliedOnItsOwnChecks(object other, (uint At, string Expected)[] checks, out string? why)
    {
        var memory = new byte[(int)Math.Max(Math.Max(checks.Max(c => c.At + (uint)RabbitSound.Expect(c.Expected, Image).Length), ImageSize), (other as LodgeRecount)?.TickName ?? 0) + 16]; // the remote kill patch also reads the game's code region
        foreach (var (at, expected) in checks) RabbitSound.Expect(expected, Image).CopyTo(memory, (int)at);
        // the lodge recount patch also checks the import of GetTickCount and its name
        if (other is LodgeRecount recount)
        {
            BitConverter.GetBytes(recount.TickName).CopyTo(memory, (int)recount.Tick);
            "GetTickCount\0"u8.ToArray().CopyTo(memory, (int)recount.TickName + 2);
        }
        var game = new FakeGame(Image, memory);
        why = (string?)other.GetType().GetMethod("Apply", [typeof(ISuspendedGame)])!.Invoke(other, [game]);
        return game;
    }

    // a start applies the patch with no condition (a kit start; the other patches are refused on this image and logged) and resumes the game
    [Fact]
    public void AStartAppliesTheSpawnFuelPatchWithNoCondition()
    {
        var known = SpawnFuel.Known;
        var game = Game();
        var log = new GooseCallTests.Lines();
        Assert.Equal((true, (string?)null, (bool?)null), GameProcess.Patch(game, null, log));
        Assert.True(game.Resumed);
        Assert.Equal([Page, Image + known.Site], game.Writes.Select(w => w.Address));
        Assert.Contains("The game's spawn fuel patch is applied", log.Seen);
    }

    [Fact]
    public void TheOutcomeIsLoggedAndTheLogLockIsIndependent()
    {
        var refused = Game();
        refused.Memory[SpawnFuel.Known.Checks[3].At]++;
        var log = new GooseCallTests.Lines();
        SpawnFuel.Known.ApplyAndLog(refused, log);
        Assert.True(Synthetic.ApplyAndResume(refused, log));
        Assert.Empty(refused.Writes.Where(w => w.Address == Image + SpawnFuel.Known.Site));
        Assert.Equal("The game's spawn fuel patch is not applied, the game starts without it: check 4 holds other values", log.Seen[0]);
        Assert.True(refused.Resumed);
    }
}
