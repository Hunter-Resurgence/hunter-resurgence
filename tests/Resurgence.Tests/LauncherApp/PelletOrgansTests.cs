using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class PelletOrgansTests
{
    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));
    static uint U(byte[] bytes, int at) => BitConverter.ToUInt32(bytes, at);

    // an image built from the real checks (the exe's size is past the last one)
    static FakeGame Game(uint image = Image)
    {
        var memory = new byte[3_000_000];
        foreach (var (at, expected) in PelletOrgans.Known.Checks) H(expected).CopyTo(memory, (int)at);
        return new(image, memory);
    }

    public static IEnumerable<object[]> CheckNumbers => Enumerable.Range(1, PelletOrgans.Known.Checks.Length).Select(n => new object[] { n });
    public static IEnumerable<object[]> EveryCheckFirstAndLastByte => CheckNumbers.SelectMany(n => new[] { false, true }.Select(last => new[] { n[0], last }));

    [Theory]
    // the call field (to the game's vector append) and the jump field (back into the game's code), written out by hand for each image base and page
    [InlineData(4194304u, 67108864u, "B65A6CFC", "1E2E65FC")]
    [InlineData(134217728u, 67108864u, "B65A2C04", "1E2E2504")] // the image above the page
    [InlineData(4194304u, 83886080u, "B65A6CFB", "1E2E65FB")]
    [InlineData(4194304u, 268435456u, "B65A6CF0", "1E2E65F0")]
    public void TheRoutineIsTheExpectedBytesAtAnyBase(uint image, uint page, string call, string back)
    {
        var code = PelletOrgans.Known.Code(image, page);
        Assert.Equal(PelletOrgans.Size, code.Length);
        Assert.Equal("8D441114F30F1100" + "60" + "8DB88C000000" + "8BB424" + "84010000" + "3BB424" + "88010000" + "7320" + "8B06" + "8B0F" + "8B5704" + "3BCA" + "7309" + "3901" + "740C" + "83C104" + "EBF3" + "8BC6E8" + call + "83C604" + "EBD7" + "61E9" + back, Convert.ToHexString(code));
    }

    [Fact]
    public void TheRoutineReplaysTheReplacedCodeAndItsShortJumpsLandWhereTheyShould()
    {
        var known = PelletOrgans.Known;
        var code = known.Code(0, 0);
        var block = H(known.Checks[1].Expected);
        // the eight replaced bytes (the damage slot of the record, then the store) are the routine's start
        Assert.Equal(block[(int)(known.Site - known.Checks[1].At)..][..8], code[..8]);
        // the loop over the pellet's ids: the outer test leaves at the register restore, the inner test at the append, a found id at the step to the next id, and both loops continue at their tests
        Assert.Equal(63, 31 + (sbyte)code[30]);
        Assert.Equal(51, 42 + (sbyte)code[41]);
        Assert.Equal(58, 46 + (sbyte)code[45]);
        Assert.Equal(38, 51 + (sbyte)code[50]);
        Assert.Equal(22, 63 + (sbyte)code[62]);
        Assert.Equal(97, code[63]); // popad
        Assert.Equal(233, code[64]); // jmp back
        Assert.Equal(96, code[8]); // pushad
    }

    [Fact]
    public void TheRealOffsetsAndDisplacementsAreWhereTheCheckedBytesShowThem()
    {
        var known = PelletOrgans.Known;
        Assert.Equal(LogLock.Known.ExeSha256, known.ExeSha256);
        var block = H(known.Checks[1].Expected);
        var site = (int)(known.Site - known.Checks[1].At);
        // the replaced bytes are inside the checked block, and the game's code after them is where the routine returns to
        Assert.Equal(H("8D 44 11 14 F3 0F 11 00"), block[site..(site + 8)]);
        Assert.Equal(known.Site + 8, known.Back);
        Assert.Equal(H("C6 84 24 58 02 00 00 00"), block[(site + 8)..(site + 16)]);
        // the append: the game's own call of it (the call's end plus its displacement) and the check of the whole function lie at the offset the routine calls
        var call = H(known.Checks[4].Expected);
        Assert.Equal(known.Push, known.Checks[4].At + 19 + U(call, 15));
        Assert.Equal(known.Push, known.Checks[5].At);
        // a record's organ ids start at the displacement the Confirm kill screen reads; the routine reaches them from the damage slot (where the replaced lea leaves eax), so its displacement is the difference
        var record = H(known.Checks[3].Expected);
        var first = U(record, 10);
        var damage = block[site + 3];
        var code = known.Code(0, 0);
        Assert.Equal(first, U(record, 17));
        Assert.Equal(first - damage, U(code, 11));
        // the record's last id lies right after its first: the routine reads it 4 bytes after the pointer it reads the first from
        Assert.Equal(first + 4, U(record, 3));
        Assert.Equal(4, code[37]);
        // the pellet's ids: first and last in the shot function's frame, plus the 32 bytes the routine pushed
        var pellet = H(known.Checks[2].Expected);
        Assert.Equal(U(pellet, 10) + 32, U(code, 18));
        Assert.Equal(U(pellet, 3) + 32, U(code, 25));
        // the pellet is a hit record like the others: its copy's displacement in the frame plus the organ id list's offset in a record is the slot of its first id
        Assert.Equal(U(pellet, 10), U(H(known.Checks[0].Expected), 3) + first);
    }

    [Theory]
    [InlineData(Image)]
    [InlineData(134217728u)]
    public void OnTheExpectedBytesTheRoutineIsWrittenFirstAndThenTheEightSiteBytesInOneWrite(uint image)
    {
        var known = PelletOrgans.Known;
        var game = Game(image);
        var before = game.Memory.ToArray();
        Assert.Null(known.Apply(game));
        Assert.Equal([Page, image + known.Site], game.Writes.Select(w => w.Address));
        Assert.Equal(PelletOrgans.Size, game.Allocated);
        Assert.Equal(known.Code(image, Page), game.Writes[0].Bytes);
        // the site: jmp to the page, then three filler bytes, ending where the replaced instructions ended
        var jump = game.Writes[1].Bytes;
        Assert.Equal(8, jump.Length);
        Assert.Equal(233, jump[0]);
        Assert.Equal(Page, unchecked(image + known.Site + 5 + U(jump, 1)));
        Assert.Equal(H("909090"), jump[5..]);
        // nothing but the site's eight bytes changed in the image
        for (var i = 0; i < before.Length; i++) if (i < known.Site || i >= known.Site + 8) Assert.Equal(before[i], game.Memory[i]);
        // the routine's jump back lands on the game's code after the eight bytes
        Assert.Equal(image + known.Back, unchecked(Page + PelletOrgans.Size + U(game.PageMemory, PelletOrgans.Size - 4)));
        // and its call lands on the game's vector append
        Assert.Equal(image + known.Push, unchecked(Page + 58 + U(game.PageMemory, 54)));
    }

    [Theory]
    [MemberData(nameof(EveryCheckFirstAndLastByte))]
    public void AnyOtherValueInAnyOfTheCheckedPlacesWritesNothingAtAll(int n, bool last)
    {
        var game = Game();
        var (at, expected) = PelletOrgans.Known.Checks[n - 1];
        game.Memory[at + (last ? H(expected).Length - 1 : 0)]++;
        Assert.Equal($"check {n} holds other values", PelletOrgans.Known.Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
    }

    [Fact]
    public void AnotherExeAndAnUnreadableImageWriteNothing()
    {
        var other = new FakeGame(Image, new byte[3_000_000]);
        Assert.Equal("check 1 holds other values", PelletOrgans.Known.Apply(other));
        Assert.Empty(other.Writes);
        Assert.Equal(0, other.Allocated);
        var tooShort = new FakeGame(Image, new byte[8192]);
        Assert.Equal("check 1 could not be read", PelletOrgans.Known.Apply(tooShort));
        var unknownImage = new FakeGame(0, new byte[8192]);
        Assert.Equal("the game's memory could not be read", PelletOrgans.Known.Apply(unknownImage));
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
            var site = game.Read(Image + PelletOrgans.Known.Site, 8);
            Assert.Equal(why, PelletOrgans.Known.Apply(game));
            Assert.Equal(site, game.Read(Image + PelletOrgans.Known.Site, 8));
        }
        Assert.Empty(noPage.Writes);
        Assert.Empty(noRoutine.Writes);
        // a failed final write leaves the routine present but not activated: the game still runs its own two instructions
        Assert.Equal([Page], noJump.Writes.Select(w => w.Address));
        Assert.Equal(PelletOrgans.Known.Code(Image, Page), noJump.PageMemory[..PelletOrgans.Size]);
        Assert.Equal(H("8D 44 11 14 F3 0F 11 00"), noJump.Read(Image + PelletOrgans.Known.Site, 8));
    }

    [Fact]
    public void TheOutcomeIsLogged()
    {
        var log = new GooseCallTests.Lines();
        PelletOrgans.Known.ApplyAndLog(Game(), log);
        Assert.Equal(["The game's pellet organ patch is applied"], log.Seen);

        var refused = Game();
        refused.Memory[PelletOrgans.Known.Checks[3].At]++;
        log = new GooseCallTests.Lines();
        PelletOrgans.Known.ApplyAndLog(refused, log);
        Assert.Empty(refused.Writes);
        Assert.Equal(["The game's pellet organ patch is not applied, the game starts without it: check 4 holds other values"], log.Seen);
    }
}
