using System.Text;
using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class HostPatchTests
{
    internal const string Canonical = "game.example.test", Direct = "play.example.test";

    // a synthetic exe: the code section from 100 to 500 with five loads and three pushes of the name's address, the name at 600, the rest zero
    static readonly HostPatch Synthetic = new("synthetic", Host: 600, Code: 100, CodeSize: 400, Loads: [(120, 186), (140, 184), (160, 185), (180, 184), (200, 184)], Pushes: [300, 320, 340]);

    static byte[] Le(uint v) => BitConverter.GetBytes(v);

    internal static FakeGame Game(HostPatch patch, uint image = Image, int size = 4096, string canonical = Canonical)
    {
        var memory = new byte[size];
        Encoding.ASCII.GetBytes(canonical).CopyTo(memory, (int)patch.Host);
        var address = Le(image + patch.Host);
        foreach (var (at, opcode) in patch.Loads) ((byte[])[opcode, .. address]).CopyTo(memory, (int)at);
        foreach (var at in patch.Pushes) ((byte[])[106, (byte)canonical.Length, 104, .. address]).CopyTo(memory, (int)at);
        return new(image, memory);
    }

    /// <summary>Every byte of the eight places: the place's number and the offset of the byte.</summary>
    public static IEnumerable<object[]> EveryPlaceByte =>
        Synthetic.Loads.Select(l => (l.At, 5)).Concat(Synthetic.Pushes.Select(p => (p, 7))).SelectMany((s, i) => Enumerable.Range(0, s.Item2).Select(b => new object[] { i, s.Item1 + (uint)b }));

    [Theory]
    [InlineData(Image)]
    [InlineData(134217728u)]
    public void TheNameGoesIntoAPageAndTheEightPlacesPointAtIt(uint image)
    {
        var game = Game(Synthetic, image);
        Assert.Null(Synthetic.Apply(game, Canonical, Direct));
        Assert.Equal(Direct.Length + 1, game.Allocated);
        Assert.Equal([.. Encoding.ASCII.GetBytes(Direct), 0], game.Read(Page, Direct.Length + 1));
        foreach (var (at, opcode) in Synthetic.Loads) Assert.Equal([opcode, .. Le(Page)], game.Read(image + at, 5)!);
        foreach (var at in Synthetic.Pushes) Assert.Equal([106, (byte)Direct.Length, 104, .. Le(Page)], game.Read(image + at, 7));
        Assert.Equal(9, game.Writes.Count);
        Assert.Equal(Encoding.ASCII.GetBytes(Canonical), game.Read(image + 600, Canonical.Length)); // the built-in name itself is never changed
    }

    [Fact]
    public void TheRealPatchRunsThroughApplyOnAnImageBuiltFromItsOwnValues()
    {
        var known = HostPatch.Known;
        Assert.Equal(LogLock.Known.ExeSha256, known.ExeSha256);
        Assert.Equal(5, known.Loads.Length);
        Assert.Equal(3, known.Pushes.Length);
        var game = Game(known, size: 10_800_000);
        Assert.Null(known.Apply(game, Canonical, Direct));
        Assert.Equal(9, game.Writes.Count);
    }

    [Fact]
    public void AnotherBuiltInNameWritesNothing()
    {
        var game = Game(Synthetic);
        game.Memory[605]++;
        AssertRefused(game, Synthetic.Apply(game, Canonical, Direct));
        // the name must end where game_web_host ends
        var longer = Game(Synthetic, canonical: Canonical + "x");
        AssertRefused(longer, Synthetic.Apply(longer, Canonical, Direct));
    }

    [Theory]
    [MemberData(nameof(EveryPlaceByte))]
    public void AnyOtherByteAtAnyOfTheEightPlacesWritesNothing(int place, uint at)
    {
        var game = Game(Synthetic);
        game.Memory[at]++;
        var why = Synthetic.Apply(game, Canonical, Direct);
        AssertRefused(game, why);
        Assert.Contains($"place {place + 1} ", why);
    }

    [Theory]
    [InlineData(184)] // a ninth register load
    [InlineData(186)]
    [InlineData(106)] // a ninth push of the length and the address
    public void ANinthUseOfTheNameWritesNothing(byte opcode)
    {
        var game = Game(Synthetic);
        ((byte[])(opcode == 106 ? [106, (byte)Canonical.Length, 104, .. Le(Image + 600)] : [opcode, .. Le(Image + 600)])).CopyTo(game.Memory, 450);
        AssertRefused(game, Synthetic.Apply(game, Canonical, Direct));
    }

    [Theory]
    [InlineData(450u)] // inside the code section
    [InlineData(101u)] // at its start
    public void TheBareAddressElsewhereIsNoUse(uint at)
    {
        // at some load bases other bytes of the game's code read as the address: only the full patterns count
        var game = Game(Synthetic);
        Le(Image + 600).CopyTo(game.Memory, at);
        Assert.Null(Synthetic.Apply(game, Canonical, Direct));
    }

    [Fact]
    public void AUseOutsideTheCodeSectionDoesNotCountAndAMissingOneRefuses()
    {
        var game = Game(Synthetic);
        Le(Image + 600).CopyTo(game.Memory, 550);
        Assert.Null(Synthetic.Apply(game, Canonical, Direct));
        // the last push outside the section: the scan finds seven
        var seven = Game(Synthetic);
        AssertRefused(seven, (Synthetic with { CodeSize = 240 }).Apply(seven, Canonical, Direct));
    }

    [Theory]
    [InlineData("")]
    [InlineData("dev.example.test")]
    [InlineData("play.devices.test")]
    [InlineData("beta.example.test")]
    [InlineData("Play.example.test")]
    [InlineData("play example.test")]
    [InlineData("play")]
    [InlineData("play.example.test:443")]
    public void ANameThatIsNotAPlainHostWritesNothing(string name)
    {
        var game = Game(Synthetic);
        AssertRefused(game, Synthetic.Apply(game, Canonical, name));
        Assert.False(HostPatch.Valid(name));
    }

    [Fact]
    public void TheNameIsAtMost127Characters()
    {
        var longest = new string('a', 122) + ".test";
        Assert.Equal(127, longest.Length);
        Assert.True(HostPatch.Valid(longest));
        Assert.Null(Synthetic.Apply(Game(Synthetic), Canonical, longest));
        var game = Game(Synthetic);
        AssertRefused(game, Synthetic.Apply(game, Canonical, "a" + longest));
    }

    [Fact]
    public void NoPageOrAnUnreadableGameWritesNothing()
    {
        var noPage = Game(Synthetic);
        noPage.CanAllocate = false;
        Assert.NotNull(Synthetic.Apply(noPage, Canonical, Direct));
        Assert.Empty(noPage.Writes);
        var unknown = new FakeGame(0, new byte[4096]);
        AssertRefused(unknown, Synthetic.Apply(unknown, Canonical, Direct));
    }

    [Theory]
    [InlineData(0)] // the name
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(8)] // the last place
    public void AWriteThatFailsIsAFailure(int writes)
    {
        var game = Game(Synthetic);
        game.WritesAllowed = writes;
        Assert.NotNull(Synthetic.Apply(game, Canonical, Direct));
        Assert.Equal(writes, game.Writes.Count); // nothing after the failure
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(8)]
    public void AReadBackThatDiffersIsAFailure(int lost)
    {
        var game = Game(Synthetic);
        game.Lost = lost;
        Assert.Contains("reads back otherwise", Synthetic.Apply(game, Canonical, Direct));
    }

    static void AssertRefused(FakeGame game, string? why)
    {
        Assert.NotNull(why);
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
    }
}
