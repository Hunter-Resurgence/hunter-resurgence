using Bunit;
using Microsoft.JSInterop;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Ui.Modals;

namespace Resurgence.Tests.WebTests;

public sealed class SteamOptionModalTests : UiPageContext
{
    sealed class Steam(SteamOptionInfo info) : ISteamOptionService
    {
        public SteamOptionInfo Info = info;
        public Task<(Result Result, bool Restarted)> Set = Task.FromResult((Result.Success, false));
        public int Sets, NotAgains;
        public Task<SteamOptionInfo> ReadAsync() => Task.FromResult(Info);
        public Task<(Result Result, bool Restarted)> SetAsync() { Sets++; return Set; }
        public Task<bool> DueAsync() => Task.FromResult(true);
        public void NotAgain() => NotAgains++;
    }

    const string Line = "\"C:\\Test\\launcher.exe\" %command%";

    Steam Serve(SteamOptionInfo? info = null)
    {
        var s = new Steam(info ?? new(Line, true, true, null, false, false));
        Services.AddSingleton<ISteamOptionService>(s);
        return s;
    }

    [Fact]
    public void TheDialogExplainsTheChangeAndSettingItShowsTheDoneNotice()
    {
        var steam = Serve();
        var cut = Render<SteamOptionModal>();
        Assert.Equal(T("Steam.Why"), cut.Find("p").TextContent);
        Assert.Equal(3, cut.FindAll(".changes li").Count);
        Assert.Empty(cut.FindAll("#steam-current"));

        cut.Find("#steam-set").Click();

        Assert.Equal(1, steam.Sets);
        Assert.Equal(T("Steam.Done"), cut.Find("#steam-done").TextContent.Trim());
        Assert.DoesNotContain(T("Steam.Restarted"), cut.Find("#steam-done").TextContent);
        Assert.Empty(cut.FindAll("#steam-set"));
    }

    [Fact]
    public void ARestartedSteamIsSaidToo()
    {
        Serve().Set = Task.FromResult((Result.Success, true));
        var cut = Render<SteamOptionModal>();
        cut.Find("#steam-set").Click();
        var done = cut.Find("#steam-done").TextContent;
        Assert.Equal($"{T("Steam.Done")} {T("Steam.Restarted")}", done);
    }

    [Fact]
    public void ARefusalShowsItsMessageAndTheButtonsWorkAgain()
    {
        var steam = Serve();
        var gate = new TaskCompletionSource<(Result, bool)>();
        steam.Set = gate.Task;
        var cut = Render<SteamOptionModal>();

        cut.Find("#steam-set").Click();
        Assert.True(cut.Find("#steam-set").HasAttribute("disabled"));
        Assert.True(cut.Find("#steam-not-now").HasAttribute("disabled"));
        gate.SetResult((Result.Fail("Steam would not close"), false));

        cut.WaitForAssertion(() => Assert.Equal("Steam would not close", cut.Find("p.error").TextContent));
        Assert.False(cut.Find("#steam-set").HasAttribute("disabled"));
    }

    [Fact]
    public void ADifferentCurrentOptionIsShownButOurOwnIsNot()
    {
        var steam = Serve(new(Line, true, true, "-windowed %command%", false, false));
        Assert.Equal(T("Steam.Current", "-windowed %command%"), Render<SteamOptionModal>().Find("#steam-current").TextContent);

        steam.Info = new(Line, true, true, Line, true, false);
        Assert.Empty(Render<SteamOptionModal>().FindAll("#steam-current"));
    }

    [Fact]
    public void CopyInsteadShowsTheLineAndCopyingSendsItToTheClipboard()
    {
        Serve();
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        shell.SetupVoid("copy", _ => true).SetVoidResult();
        var cut = Render<SteamOptionModal>();

        cut.Find("#steam-copy-line").Click();
        Assert.Equal(T("Steam.Help"), cut.Find("p").TextContent);
        Assert.Equal(Line, cut.Find("#steam-line").GetAttribute("value"));
        cut.Find("#steam-copy").Click();

        Assert.Equal(Line, shell.VerifyInvoke("copy").Arguments[0]);
    }

    [Fact]
    public async Task ACopyTheClipboardRefusesLeavesTheLineInTheBox()
    {
        Serve();
        JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js").SetupVoid("copy", _ => true).SetException(new JSException("denied"));
        var cut = Render<SteamOptionModal>();
        cut.Find("#steam-copy-line").Click();

        await cut.Find("#steam-copy").ClickAsync(new());

        Assert.NotEmpty(cut.FindAll("#steam-line"));
        Assert.Empty(cut.FindAll("#steam-done"));
    }

    [Fact]
    public void WithoutAnInstalledLauncherOrAReadableSteamOnlyTheCopyIsOffered()
    {
        var steam = Serve(new(Line, false, false, null, false, false));
        var cut = Render<SteamOptionModal>();
        Assert.Equal(T("Steam.NotInstalled"), cut.Find("p.note").TextContent);
        Assert.Empty(cut.FindAll("#steam-set"));

        steam.Info = new(Line, true, false, null, false, false);
        Assert.Equal(T("Steam.Unreadable"), Render<SteamOptionModal>().Find("p.note").TextContent);
    }

    [Fact]
    public async Task LeavingWithDontAskAgainTickedRemembersIt()
    {
        var steam = Serve();
        Modal.Show<SteamOptionModal>();
        var cut = Render<SteamOptionModal>();
        cut.Find("#steam-never").Change(true);
        cut.Find("#steam-not-now").Click();
        Assert.Null(Modal.Type);
        await DisposeComponentsAsync();
        Assert.Equal(1, steam.NotAgains);
    }

    [Fact]
    public async Task LeavingWithoutTheTickAsksNothingAndSettingClearsTheTick()
    {
        var steam = Serve();
        var cut = Render<SteamOptionModal>();
        cut.Find("#steam-never").Change(true);
        cut.Find("#steam-set").Click();
        await DisposeComponentsAsync();
        Assert.Equal(0, steam.NotAgains);
    }
}
