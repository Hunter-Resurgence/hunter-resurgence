using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.LogLockTests;

namespace Resurgence.Tests.LauncherApp;

public class DecompressionTests
{
    // a synthetic exe: the session's opening from 4000 (its call of the setup at 4015), the setup at 4100, the two imports at 4300 and 4304 with their names at 4400 and 4500, beside the log lock's table at 64; the rest is zero
    static readonly Decompression Synthetic = new("synthetic", Site: 4015, Setup: 4100, Session: 4200, Open: 4204, GetModule: 4300, GetModuleName: 4400, GetProc: 4304, GetProcName: 4500);

    /// <summary><paramref name="game"/> with the places of <paramref name="patch"/> as the known exe holds them while it is suspended.</summary>
    static FakeGame Put(FakeGame game, Decompression patch)
    {
        var image = game.Image;
        void At(uint at, byte[] bytes) => bytes.CopyTo(game.Memory, (int)at);
        At(patch.Site - 15, [.. Convert.FromHexString("FF15"), .. Le(image + patch.Open), 0xA3, .. Le(image + patch.Session), .. Convert.FromHexString("3BC37405E8"), .. Le(patch.Setup - patch.Site - 5)]);
        At(patch.Setup, [0xA1, .. Le(image + patch.Session)]);
        At(patch.GetModule, Le(patch.GetModuleName));
        At(patch.GetModuleName + 2, [.. "GetModuleHandleA\0"u8]);
        At(patch.GetProc, Le(patch.GetProcName));
        At(patch.GetProcName + 2, [.. "GetProcAddress\0"u8]);
        return game;
    }

    static FakeGame Game(uint image = Image) => Put(LogLockTests.Game(image), Synthetic);

    [Theory]
    [InlineData(Image)] // the page above the image
    [InlineData(134217728u)] // the page below the image
    public void OnTheExpectedBytesTheCallOfTheSetupPointsAtTheRoutine(uint image)
    {
        var game = Game(image);
        Assert.Null(Synthetic.Apply(game));
        Assert.Equal([Page, image + 4015], game.Writes.Select(w => w.Address));
        Assert.Equal(Synthetic.Code(image, Page), game.Read(Page, Decompression.Size));
        Assert.Equal(Decompression.Size, game.Allocated);
        var call = game.Read(image + 4015, 5)!;
        Assert.Equal(0xE8, call[0]);
        Assert.Equal(Page, unchecked(image + 4020 + BitConverter.ToUInt32(call, 1)));
    }

    [Theory]
    [InlineData(4000, "other values in the session's opening")] // the call of WinHttpOpen
    [InlineData(4006, "other values in the session's opening")] // the store of the session handle
    [InlineData(4019, "other values in the session's opening")] // the call of the setup
    [InlineData(4103, "other values in the session setup")]
    [InlineData(4301, "other values in the import of GetModuleHandleA")]
    [InlineData(4410, "other values in the name of GetModuleHandleA")]
    [InlineData(4306, "other values in the import of GetProcAddress")]
    [InlineData(4515, "other values in the name of GetProcAddress")] // its ending zero
    public void AnyOtherValueAtACheckedPlaceWritesNothing(int at, string why)
    {
        var game = Game();
        game.Memory[at]++;
        Assert.Equal(why, Synthetic.Apply(game));
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
    }

    [Fact]
    public void AnUnreadableGameNoMemoryOrAFailedWriteIsReportedAndTheCallKeepsItsBytes()
    {
        var noPage = Game();
        noPage.CanAllocate = false;
        var noRoutine = Game();
        noRoutine.WritesAllowed = 0;
        var routineLost = Game();
        routineLost.Lost = 0;
        var noCall = Game();
        noCall.WritesAllowed = 1;
        var callLost = Game();
        callLost.Lost = 1;
        Assert.Equal("the game's memory could not be read", Synthetic.Apply(new FakeGame(0, new byte[8192])));
        foreach (var (game, why) in new[] {
            (new FakeGame(Image, new byte[4010]), "the game's memory could not be read"),
            (noPage, "no memory could be allocated in the game"),
            (noRoutine, "the routine could not be written"),
            (routineLost, "the routine reads back otherwise"),
            (noCall, "the call could not be written"),
            (callLost, "the call reads back otherwise") })
        {
            var call = game.Read(Image + 4015, 5);
            Assert.Equal(why, Synthetic.Apply(game));
            Assert.Equal(call, game.Read(Image + 4015, 5));
        }
    }

    [Fact]
    public void WithTheServersSwitchOffNothingIsReadOrWrittenAndTheLogSaysSo()
    {
        var game = Game();
        var log = new GooseCallTests.Lines();
        Synthetic.ApplyAndLog(game, false, log);
        Assert.Empty(game.Reads);
        Assert.Empty(game.Writes);
        Assert.Equal(0, game.Allocated);
        Assert.Equal(["The game's decompression patch is off (server)"], log.Seen);

        Synthetic.ApplyAndLog(game, true, log);
        Assert.Equal("The game's decompression patch is applied", log.Seen[^1]);
        var other = Game();
        other.Memory[4100]++;
        Synthetic.ApplyAndLog(other, true, log);
        Assert.Equal("The game's decompression patch is not applied, the game starts without it: other values in the session setup", log.Seen[^1]);
    }

    [Fact]
    public void TheRoutineFindsWinHttpSetOptionSetsTheOptionAndJumpsToTheSetupAtAnyBase()
    {
        // push "winhttp.dll"; call [GetModuleHandleA]; test; jz; push "WinHttpSetOption"; push eax; call [GetProcAddress]; test; jz; push 4; push &flags; push 118; push [session]; call eax; jmp setup; filler; 3; the two names
        Assert.Equal("683C000004FF1538A1D50085C07421684800000450FF1544A1D50085C074116A0468380000046A76FF35F0E31801FFD0E9FB47ABFCCCCCCC"
            + "0300000077696E687474702E646C6C0057696E487474705365744F7074696F6E00", Convert.ToHexString(Decompression.Known.Code(4194304, 67108864)));
        Assert.Equal(Decompression.Size, Decompression.Known.Code(0, 0).Length);
        Assert.Equal(Decompression.Known.ExeSha256, LogLock.Known.ExeSha256);
    }
}
