using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Win32;
using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

/// <summary>
/// The removal of the old connection setup (docs/launcher.md#removing-the-old-connection-setup) on a temporary hosts file, a temporary certificate store of the current user (removing from it asks nothing),
/// a temporary key in the user's key store and a temporary folder; the administrator prompt and Windows' question about the certificate are fakes the player answers.
/// </summary>
public sealed class LegacyCleanupTests : IDisposable
{
    const string UserLines = "# Copyright\r\n127.0.0.1 localhost\r\n::1 localhost\r\n";
    static readonly TimeSpan Lasted = TimeSpan.FromMinutes(6);

    readonly TempDir tmp = new("legacy-");
    readonly string name = "hunter-resurgence-test-" + Guid.NewGuid().ToString("N");
    readonly Fake place;
    readonly Prefs prefs = new();
    int saves;

    /// <summary>The player's answers: <see cref="AdminYes"/> at the administrator prompt (the elevated copy then removes the block), <see cref="CertificateYes"/> at Windows' question.</summary>
    sealed record Fake(string HostsFile, string Dir, string KeyName, string Store) : LegacyCleanup.Place(HostsFile, Dir, KeyName, Store)
    {
        public bool AdminYes = true, CertificateYes = true, Vanishes;
        /// <summary>Runs when Windows is about to ask.</summary>
        public Action? AtPrompt;
        public int Prompts;

        public override void Elevate()
        {
            Prompts++;
            AtPrompt?.Invoke();
            if (!AdminYes) return;
            File.SetAttributes(HostsFile, FileAttributes.Normal);
            LegacyCleanup.RemoveBlock(HostsFile);
        }

        public override void Untrust()
        {
            AtPrompt?.Invoke();
            if (!CertificateYes) throw new CryptographicException("the player said No");
            base.Untrust();
            if (Vanishes) throw new CryptographicException("Cannot find object or property."); // as seen on real PCs: the certificate is gone, and Windows says so
        }
    }

    public LegacyCleanupTests()
    {
        place = new(Path.Combine(tmp.Path, "hosts"), Path.Combine(tmp.Path, "hunter-resurgence-play"), name, name);
        File.WriteAllText(place.HostsFile, UserLines);
    }

    public void Dispose()
    {
        if (File.Exists(place.HostsFile)) File.SetAttributes(place.HostsFile, FileAttributes.Normal);
        if (CngKey.Exists(name)) using (var k = CngKey.Open(name)) k.Delete();
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\SystemCertificates\" + name, false);
        tmp.Dispose();
    }

    LegacyCleanup Cleanup() => new(prefs, () => saves++, place);

    /// <summary>What the old setup left at <paramref name="p"/>: the hosts block after the player's lines, the authority, the certificate's key and its folder.</summary>
    internal static void Plant(LegacyCleanup.Place p)
    {
        File.AppendAllText(p.HostsFile, LegacyCleanup.Begin + "\r\n127.0.0.1 api.example.test\r\n127.0.0.1 web.example.test\r\n" + LegacyCleanup.End + "\r\n", Encoding.Latin1);
        using (var rsa = RSA.Create(2048))
        using (var ca = new CertificateRequest(LegacyCleanup.CaSubject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)))
        using (var store = p.Open())
        using (var pub = X509CertificateLoader.LoadCertificate(ca.RawData))
            store.Add(pub);
        CngKey.Create(CngAlgorithm.Rsa, p.KeyName, new CngKeyCreationParameters { ExportPolicy = CngExportPolicies.None }).Dispose();
        Files.Touch(Path.Combine(p.Dir, "leaf.cer"));
    }

    void Plant() => Plant(place);

    [Fact]
    public void WithoutRemnantsThereIsNothingToDo()
    {
        var c = Cleanup();
        Assert.Empty(c.Found);
        Assert.False(c.Due("direct", Lasted));
        var r = LegacyCleanup.Remove(place);
        Assert.Empty(r.Removed);
        Assert.Empty(r.Refused);
        Assert.Equal(UserLines, File.ReadAllText(place.HostsFile));
        Assert.Equal(0, place.Prompts);
    }

    [Fact]
    public void ItRunsOnlyAfterADirectSessionOverFiveMinutes()
    {
        Plant();
        var c = Cleanup();
        Assert.Equal(["hosts", "ca", "leaf"], c.Found);
        Assert.False(c.Due("direct", TimeSpan.FromMinutes(4)));
        Assert.False(c.Due("direct", DirectMode.Lasting));
        Assert.False(c.Due(null, Lasted)); // a game the launcher did not start proves nothing
        Assert.True(c.Due("direct", Lasted));
    }

    [Fact]
    public async Task RemoveTakesEveryPartAndLeavesTheHostsFileAsItWas()
    {
        Plant();
        File.SetAttributes(place.HostsFile, FileAttributes.ReadOnly); // as the real one: only the elevated copy may write it
        var c = Cleanup();
        var r = await c.RemoveAsync();
        Assert.Equal(["ca", "hosts", "leaf"], r.Removed.Order());
        Assert.Empty(r.Refused);
        Assert.Equal(1, place.Prompts);
        Assert.Equal(UserLines, File.ReadAllText(place.HostsFile));
        Assert.False(CngKey.Exists(name));
        Assert.False(Directory.Exists(place.Dir));
        Assert.Empty(LegacyCleanup.Find(place));
        Assert.Empty(c.Found); // Settings' item goes
        Assert.True(saves > 0);
        Assert.True(prefs.OldSetupCleanup!.Done);
        Assert.Equal(["ca", "hosts", "leaf"], prefs.OldSetupCleanup.Removed!.Order());
        Assert.Empty(prefs.OldSetupCleanup.Refused!);
        Assert.False(c.Due("direct", Lasted));
    }

    [Fact]
    public async Task ARefusedAdministratorPromptLeavesTheHostsBlockAndIsRecorded()
    {
        Plant();
        File.SetAttributes(place.HostsFile, FileAttributes.ReadOnly);
        place.AdminYes = false;
        var c = Cleanup();
        var r = await c.RemoveAsync();
        Assert.Equal(["hosts"], r.Refused);
        Assert.Equal(["ca", "leaf"], r.Removed.Order());
        Assert.True(LegacyCleanup.HasBlock(LegacyCleanup.ReadHosts(place.HostsFile)));
        Assert.True(prefs.OldSetupCleanup!.Done);
        Assert.Equal(["hosts"], prefs.OldSetupCleanup.Refused!);
        Assert.Equal(["hosts"], c.Found); // Settings still offers it
        Assert.False(c.Due("direct", Lasted)); // never asked again by itself
    }

    [Fact]
    public async Task ARefusedWindowsQuestionLeavesTheAuthorityAndIsRecorded()
    {
        Plant();
        place.CertificateYes = false;
        var r = await Cleanup().RemoveAsync();
        Assert.Equal(["ca"], r.Refused);
        Assert.Equal(["hosts", "leaf"], r.Removed.Order());
        Assert.Equal(["ca"], LegacyCleanup.Find(place));
        Assert.Equal(["ca"], prefs.OldSetupCleanup!.Refused!);
        Assert.Equal(0, place.Prompts); // a hosts file the launcher may write needs no administrator
    }

    // launcher.log: the start and each part with its result, so a problem report shows what happened
    [Fact]
    public void EachPartIsLoggedWithItsResult()
    {
        Plant();
        place.CertificateYes = false;
        var log = new LogLines();
        LegacyCleanup.Remove(place, log);
        Assert.Equal(["Removing the old connection setup: found hosts, ca, leaf", "Old connection setup, hosts: removed", "Old connection setup, leaf: removed",
            "Old connection setup, ca: not removed (CryptographicException: the player said No)"], log.Seen.Order().OrderBy(l => l.StartsWith("Removing") ? 0 : 1).ThenBy(l => l.Contains(", hosts") ? 0 : l.Contains(", leaf") ? 1 : 2));
    }

    [Fact]
    public async Task AnAuthorityThatIsAlreadyGoneCountsAsRemoved()
    {
        Plant();
        place.Vanishes = true;
        var r = await Cleanup().RemoveAsync();
        Assert.Equal(["ca", "hosts", "leaf"], r.Removed.Order());
        Assert.Empty(r.Refused);
        Assert.Empty(LegacyCleanup.Find(place));
        Assert.Empty(prefs.OldSetupCleanup!.Refused!);
    }

    [Fact]
    public async Task RefusingBothPromptsLeavesBothPartsAndItIsNeverAskedAgainByItself()
    {
        Plant();
        File.SetAttributes(place.HostsFile, FileAttributes.ReadOnly);
        place.AdminYes = place.CertificateYes = false;
        var c = Cleanup();
        Assert.True(c.Due("direct", Lasted));
        var r = await c.RemoveAsync();
        Assert.Equal(["ca", "hosts"], r.Refused.Order());
        Assert.Equal(["leaf"], r.Removed);
        Assert.Equal(["ca", "hosts"], c.Found.Order()); // Settings still has them
        Assert.False(c.Due("direct", Lasted));
        Assert.False(Cleanup().Due("direct", Lasted)); // nor after a restart
    }

    // a launcher closed in the middle (at the first Windows prompt) has the marker already: the next session does not run it again by itself
    [Fact]
    public async Task TheMarkerIsOnDiskBeforeTheFirstPromptSoAnInterruptedRemovalNeverRunsAgain()
    {
        Plant();
        File.SetAttributes(place.HostsFile, FileAttributes.ReadOnly);
        var file = Path.Combine(tmp.Path, "launcher.json");
        var c = new LegacyCleanup(prefs, () => prefs.Save(file), place);
        OldSetupCleanup? atPrompt = null;
        place.AtPrompt = () => atPrompt ??= Prefs.Load(file).OldSetupCleanup;
        Assert.True(c.Due("direct", Lasted));
        await c.RemoveAsync();
        Assert.True(atPrompt!.Done);
        Assert.Null(atPrompt.Removed);
        var restarted = new LegacyCleanup(Prefs.Load(file), () => { }, new Fake(place.HostsFile, place.Dir, name, name));
        Assert.False(restarted.Due("direct", Lasted));
    }

    // Settings' Remove now while the automatic removal waits at Windows' prompt joins it: Windows is asked once
    [Fact]
    public async Task ARemovalThatIsStillRunningIsSharedNotStartedTwice()
    {
        Plant();
        File.SetAttributes(place.HostsFile, FileAttributes.ReadOnly);
        using var release = new ManualResetEventSlim();
        place.AtPrompt = () => release.Wait();
        var c = Cleanup();
        var first = c.RemoveAsync();
        Assert.True(SpinWait.SpinUntil(() => place.Prompts == 1, TimeSpan.FromSeconds(10)));
        var second = c.RemoveAsync();
        Assert.Same(first, second);
        release.Set();
        Assert.Equal(["ca", "hosts", "leaf"], (await second).Removed.Order());
        Assert.Equal(1, place.Prompts);
        // a later run (Settings after a refusal) starts anew
        var again = c.RemoveAsync();
        Assert.NotSame(first, again);
        await again;
    }

    [Fact]
    public void TheMarkerStopsEverything()
    {
        Plant();
        prefs.OldSetupCleanup = new(Done: true);
        Assert.False(Cleanup().Due("direct", Lasted));
    }

    [Fact]
    public void TheMarkerIsKeptInLauncherJson()
    {
        var file = Path.Combine(tmp.Path, "launcher.json");
        new Prefs { OldSetupCleanup = new(true, ["leaf", "hosts"], ["ca"]) }.Save(file);
        Assert.Contains("\"old_setup_cleanup\"", File.ReadAllText(file));
        var back = Prefs.Load(file).OldSetupCleanup!;
        Assert.True(back.Done);
        Assert.Equal(["leaf", "hosts"], back.Removed!);
        Assert.Equal(["ca"], back.Refused!);
    }

    // only exactly `--hosts off` reaches the elevated hosts edit; every other command line (Steam passes the game's path, Velopack its own flags) starts the launcher
    [Theory]
    [InlineData(true, "--hosts", "off")]
    [InlineData(false, "--hosts", "on")]
    [InlineData(false)]
    [InlineData(false, "--hosts")]
    [InlineData(false, "--hosts", "off", "on")]
    [InlineData(false, "--HOSTS", "off")]
    [InlineData(false, "hosts", "off")]
    [InlineData(false, "C:\\game\\client.exe")]
    public void OnlyHostsOffIsTheElevatedCopy(bool off, params string[] args) => Assert.Equal(off, LegacyCleanup.IsHostsOff(args));

    [Theory]
    [InlineData("127.0.0.1 localhost\r\n::1 localhost\r\n")]
    [InlineData("127.0.0.1 localhost\n10.0.0.2 nas\n")]
    [InlineData("")]
    public void TheBlockGoesAndEveryOtherLineStays(string original)
    {
        var nl = original.Contains("\r\n") || original.Length == 0 ? "\r\n" : "\n";
        Assert.Equal(original, LegacyCleanup.WithoutBlock(original + LegacyCleanup.Begin + nl + "127.0.0.1 api.example.test" + nl + LegacyCleanup.End + nl));
        Assert.Equal(original, LegacyCleanup.WithoutBlock(original));
    }

    [Fact]
    public void ABlockAfterALastLineWithoutNewlineGivesTheLineBackAsItWas() =>
        Assert.Equal("127.0.0.1 localhost", LegacyCleanup.WithoutBlock("127.0.0.1 localhost\r\n" + LegacyCleanup.Begin + "\r\n127.0.0.1 api.example.test\r\n" + LegacyCleanup.End));

    [Fact]
    public void APlayersLineInsideTheBlockStays() =>
        Assert.Equal("1.1.1.1 before\r\n# mine\r\n2.2.2.2 after\r\n",
            LegacyCleanup.WithoutBlock("1.1.1.1 before\r\n" + LegacyCleanup.Begin + "\r\n127.0.0.1 api.example.test\r\n# mine\r\n" + LegacyCleanup.End + "\r\n2.2.2.2 after\r\n"));

    // a block that lost its end line: the player's later 127.0.0.1 lines are not the kit's
    [Fact]
    public void ABlockWithoutItsEndStopsAtTheFirstLineThatIsNotTheKits() =>
        Assert.Equal("# user\r\n# mine\r\n127.0.0.1 localhost\r\n", LegacyCleanup.WithoutBlock("# user\r\n" + LegacyCleanup.Begin + "\r\n127.0.0.1 a.example.test\r\n# mine\r\n127.0.0.1 localhost\r\n"));

    [Fact]
    public void TheFileKeepsABomAndBytesThatAreNotUtf8()
    {
        byte[] original = [239, 187, 191, .. "# caf"u8, 233, .. "\r\n127.0.0.1 localhost\r\n"u8]; // a UTF-8 BOM, and one byte that is not UTF-8
        File.WriteAllBytes(place.HostsFile, [.. original, .. Encoding.Latin1.GetBytes(LegacyCleanup.Begin + "\r\n127.0.0.1 api.example.test\r\n" + LegacyCleanup.End + "\r\n")]);
        LegacyCleanup.RemoveBlock(place.HostsFile);
        Assert.Equal(original, File.ReadAllBytes(place.HostsFile));
    }
}
