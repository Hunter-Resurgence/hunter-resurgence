using System.Text;
using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class CrashRedirectTests
{
    const string Host = "play.example.org";
    static readonly CrashRedirect Known = CrashRedirect.Known;
    static uint Site(uint image = Image) => image + Known.Site;

    /// <summary>An image with the call's 16 bytes as the known exe has them, the rest zero.</summary>
    static FakeGame Game(FakeGame? game = null)
    {
        game ??= new FakeGame(Image, new byte[1_200_000]);
        Known.Before(game.Image).CopyTo(game.Memory, (int)Known.Site - 10);
        return game;
    }

    [Fact]
    public void ThePageIsTheSpecifiedRoutineAndItsFourTexts()
    {
        var page = Known.Code(4194304, 8126464, Host);
        Assert.Equal("53568B35A8A5D50081EE6021000080BE85210000680F85A90000008D86004200003986862100000F859700000080BEC52100"
            + "00680F858A0000008D86104200003986C62100000F857800000068C9007C00FF1538A1D50085C00F846500000068D6007C00"
            + "50FF1544A1D50085C00F845100000089C383EC08546A406A458D868621000050FFD385C00F8433000000C786C6210000FF00"
            + "7C00C78686210000E5007C008D44240450FF7424046A458D868621000050FFD383C4085E5BFF25A8A5D50083C40831C05E5B"
            + "C3", Convert.ToHexString(page[..201]));
        Assert.Equal($"kernel32.dll\0VirtualProtect\0-redirected-crash-reports\0https://{new string('0', 32)}@{Host}/34\0", Encoding.ASCII.GetString(page[201..]));
        Assert.Equal(316, page.Length);
        // the two pushes and the call the game has before the patch, at that image
        Assert.Equal("68A80DE5006830 37E400FF15A8A5D500".Replace(" ", ""), Convert.ToHexString(Known.Before(4194304)));
        Assert.Equal(LogLock.Known.ExeSha256, Known.ExeSha256);
    }

    [Fact]
    public void OnTheExpectedBytesThePageIsWrittenThenTheCallLast()
    {
        var game = Game();
        Assert.Null(Known.Apply(game, Host, dllsClean: true));
        var code = Known.Code(Image, Page, Host);
        Assert.Equal([Page, Site()], game.Writes.Select(w => w.Address));
        Assert.Equal(code, game.Read(Page, code.Length));
        Assert.Equal(code.Length, game.Allocated);
        var call = game.Read(Site(), 6)!;
        Assert.Equal([232, .. BitConverter.GetBytes(unchecked(Page - (Site() + 5))), 144], call);
    }

    [Theory]
    [InlineData("play.example.dev")]
    [InlineData("localhost")]
    [InlineData("Play.Example.Org")]
    public void ANameTheHostPatchRefusesWritesNothing(string host) => AssertNothing(Game(), g => Known.Apply(g, host, dllsClean: true), "the announced name is not a name the game can be pointed at");

    [Fact]
    public void DllsThatAreNotCleanWriteNothing() => AssertNothing(Game(), g => Known.Apply(g, Host, dllsClean: false), "the DLLs of the crash reporter are not the known ones");

    public static IEnumerable<object[]> EveryByteOfTheCall => Enumerable.Range(0, 16).Select(i => new object[] { i });

    [Theory]
    [MemberData(nameof(EveryByteOfTheCall))]
    public void AnyOtherByteAtTheCallWritesNothing(int at)
    {
        var game = Game();
        game.Memory[Known.Site - 10 + at]++;
        AssertNothing(game, g => Known.Apply(g, Host, dllsClean: true), "the game's code holds other values at the crash reporter's start");
    }

    [Fact]
    public void AnUnreadableGameOrNoPageWritesNothing()
    {
        AssertNothing(new FakeGame(0, new byte[1_200_000]), g => Known.Apply(g, Host, dllsClean: true), "the game's memory could not be read");
        var noPage = Game();
        noPage.CanAllocate = false;
        Assert.Equal("no memory could be allocated in the game", Known.Apply(noPage, Host, dllsClean: true));
        Assert.Empty(noPage.Writes);
    }

    [Fact]
    public void APageThatCannotBeWrittenOrReadsBackOtherwiseLeavesTheCall()
    {
        var noWrite = Game();
        noWrite.WritesAllowed = 0;
        Assert.Equal("the routine could not be written", Known.Apply(noWrite, Host, dllsClean: true));
        Assert.Empty(noWrite.Writes);
        var lost = Game();
        lost.Lost = 0;
        Assert.Equal("the routine reads back otherwise", Known.Apply(lost, Host, dllsClean: true));
        Assert.Equal([Page], lost.Writes.Select(w => w.Address)); // the page alone: no code points at it
    }

    [Fact]
    public void AFailedCallWriteOrReadBackIsLoggedAndTheGameStillStarts()
    {
        var noCall = Game();
        noCall.WritesAllowed = 1;
        Assert.Equal("the call could not be retargeted", Known.Apply(noCall, Host, dllsClean: true));
        var lost = Game();
        lost.Lost = 1;
        Assert.Equal("the call reads back otherwise", Known.Apply(lost, Host, dllsClean: true));
    }

    [Fact]
    public void CleanIsTheSizeAndSha256OfTheFilesName()
    {
        using var dir = new TempDir("crash-redirect-");
        var path = Path.Combine(dir.Path, "a.dll");
        File.WriteAllText(path, "abc");
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("abc"u8));
        var clean = new Dictionary<string, (long Size, string Sha256)> { ["a.dll"] = (3, sha), ["missing.dll"] = (3, sha) };
        Assert.True(CleanDlls.Clean(path, clean));
        Assert.False(CleanDlls.Clean(path)); // not one of the game's
        Assert.False(CleanDlls.Clean(Path.Combine(dir.Path, "missing.dll"), clean));
        File.WriteAllText(path, "abd");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1)); // another write time: not the remembered hash
        Assert.False(CleanDlls.Clean(path, clean));
        var locked = Path.Combine(dir.Path, "b.dll");
        File.WriteAllText(locked, "abc");
        clean["b.dll"] = (3, sha);
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None)) Assert.False(CleanDlls.Clean(locked, clean));
        Assert.True(CleanDlls.Clean(locked, clean));
    }

    static void AssertNothing(FakeGame game, Func<FakeGame, string?> apply, string why)
    {
        Assert.Equal(why, apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
    }
}
