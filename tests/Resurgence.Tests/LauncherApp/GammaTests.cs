using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

/// <summary>#1710: the game's gamma ramp on the display while a Borderless or Windowed game is in front; a fake display and a fake window stand in for Windows.</summary>
public sealed class GammaTests : IDisposable
{
    sealed class FakeDisplays : IDisplayRamp
    {
        public readonly Dictionary<string, ushort[]> Ramps = new() { ["D1"] = Own(), ["D2"] = Own() };
        public string Where = "D1"; // the display the game's window is on
        public bool Accept = true; // false: Set is refused
        public bool Ignore; // true: Set says yes and changes nothing
        public bool Unreadable; // Get fails
        public bool Quantize; // the driver rounds a ramp to steps of 64
        public readonly HashSet<string> Refuse = [], Hidden = [], Hdr = [], Unknown = []; // per display: Set refused, Get fails, an HDR output
        public Action<ushort[]>? BeforeSet; // runs before the display changes, with the ramp it is told to take
        public int Sets, SetCalls;
        public int FailReads; // the next so many Gets fail
        public bool HideNext; // every successful Set is followed by one failing Get
        public string? Display(nint window) => Where;
        public bool? AdvancedColor(string display) => Hdr.Contains(display) ? true : Unknown.Contains(display) ? null : false;
        public bool HideAfterSet; // the Get that follows a Set fails once
        public ushort[]? Get(string display) => FailReads > 0 && FailReads-- > 0 ? null : HideAfterSet && !(HideAfterSet = false) ? null : !Unreadable && !Hidden.Contains(display) && Ramps.TryGetValue(display, out var r) ? [.. r] : null;
        public bool Set(string display, ushort[] ramp)
        {
            SetCalls++;
            BeforeSet?.Invoke(ramp);
            if (!Accept || Refuse.Contains(display) || !Ramps.ContainsKey(display)) return false;
            if (Ignore) return true;
            Sets++;
            Ramps[display] = Quantize ? [.. ramp.Select(v => (ushort)(v / 64 * 64))] : [.. ramp];
            HideAfterSet = HideNext;
            return true;
        }
    }

    // the display's own ramp: not a plain gamma curve, so that a restore of the wrong ramp shows
    static ushort[] Own() { var r = Gamma.Ramp(50); r[10] = 9; return r; }

    static GammaSaved? Rec(Prefs p) => p.GammaOriginals?.SingleOrDefault();

    // the launcher's clock: every look at it is Step later
    DateTime clockNow = new(2030, 1, 1);
    TimeSpan clockStep = TimeSpan.FromSeconds(10);
    DateTime Clock() => clockNow += clockStep;

    readonly TempDir tmp = new("gamma-");
    readonly FakeDisplays display = new();
    readonly Prefs prefs = new();
    readonly Gamma gamma;

    public GammaTests() => gamma = new(display, prefs, () => true, clock: Clock);
    public void Dispose() => tmp.Dispose();

    [Fact]
    public void TheRampIsTheGamesOwnForTheSliderValue()
    {
        Assert.Equal(new ushort[] { 0, 85, 12475, 28660, 48962, 65535 }, new[] { 0, 1, 64, 128, 200, 255 }.Select(i => Gamma.Ramp(0)[i])); // gamma 1.2
        Assert.Equal(new ushort[] { 0, 778, 21686, 37758, 53959, 65535 }, new[] { 0, 1, 64, 128, 200, 255 }.Select(i => Gamma.Ramp(100)[i])); // gamma 0.8
        Assert.Equal(Enumerable.Range(0, 256).Select(i => (ushort)(i * 257)), Gamma.Ramp(50).Take(256)); // gamma 1.0: no correction
    }

    [Fact]
    public void EveryRampIsMonotonicTheSameInAllThreeChannelsAndWithinWhatWindowsAccepts()
    {
        for (var value = 0; value <= 100; value++)
        {
            var r = Gamma.Ramp(value);
            Assert.Equal(768, r.Length);
            for (var c = 0; c < 3; c++)
                for (var i = 0; i < 256; i++)
                {
                    Assert.Equal(r[i], r[c * 256 + i]);
                    if (i > 0) Assert.True(r[c * 256 + i] >= r[c * 256 + i - 1], $"value {value}, entry {i}");
                    // SetDeviceGammaRamp refuses a ramp that is more than 32768 away from the linear one at any entry
                    Assert.True(Math.Abs(r[c * 256 + i] - i * 257) < 32768, $"value {value}, entry {i}");
                }
        }
        Assert.True(Gamma.Ramp(0)[128] < Gamma.Ramp(50)[128] && Gamma.Ramp(50)[128] < Gamma.Ramp(100)[128]); // the slider up is brighter
    }

    [Fact]
    public void TheValueIsTheOptionsFilesGammaKeyAndAFileThatCannotBeReadIsNoValue()
    {
        var file = Path.Combine(tmp.Path, "options.bin");
        File.WriteAllText(file, "<value name=\"fake_MasterVolume\" type=\"int\">70</value>\n<value name=\"fake_Gamma\" type=\"int\">80</value>\n<value name=\"fake_Other\" type=\"int\">1</value>\n");
        Assert.Equal(80, Gamma.Read(file));
        File.WriteAllText(file, "<value name=\"fake_Gamma\" type=\"int\">250</value>\n");
        Assert.Equal(100, Gamma.Read(file));
        File.WriteAllText(file, "<value name=\"fake_MasterVolume\" type=\"int\">70</value>\n");
        Assert.Null(Gamma.Read(file));
        Assert.Null(Gamma.Read(Path.Combine(tmp.Path, "missing.bin")));
        Assert.Null(Gamma.Read(null));
    }

    ushort[] Ramp(int value) => Gamma.Ramp(value);

    [Fact]
    public void TheRampIsAppliedInFrontWithTheOriginalKeptAndPutBackWhenTheGameLeavesTheFront()
    {
        var own = display.Ramps["D1"];
        gamma.Tick(7, true, 100);
        Assert.Equal(Ramp(100), display.Ramps["D1"]);
        Assert.Equal(own, display.Ramps["D2"]); // the other display is left alone
        Assert.Equal("D1", Rec(prefs)!.Display);

        gamma.Tick(7, true, 100);
        Assert.Equal(1, display.Sets); // nothing again while it is as wanted

        gamma.Tick(7, false, 100); // Alt+Tab
        Assert.Equal(own, display.Ramps["D1"]);
        Assert.Null(Rec(prefs));

        gamma.Tick(7, true, 100); // and back: the original is the display's own, not our ramp
        Assert.Equal(Ramp(100), display.Ramps["D1"]);
        gamma.Tick(0, true, 100); // the window is gone
        Assert.Equal(own, display.Ramps["D1"]);
    }

    [Fact]
    public void ASliderMovedInGameChangesTheRampAndTheMiddleIsNoCorrection()
    {
        var own = display.Ramps["D1"];
        gamma.Tick(7, true, 0);
        gamma.Tick(7, true, 20);
        Assert.Equal(Ramp(20), display.Ramps["D1"]);
        Assert.Equal(2, display.Sets);
        gamma.Tick(7, true, 20);
        gamma.Tick(7, true, 20);
        Assert.Equal(2, display.Sets); // an unchanged slider changes nothing
        gamma.Tick(7, true, 50);
        Assert.Equal(own, display.Ramps["D1"]);
        Assert.Null(Rec(prefs));
        gamma.Tick(7, true, 30);
        gamma.Tick(7, true, null); // no value at all: no correction either
        Assert.Equal(own, display.Ramps["D1"]);
    }

    [Theory]
    [InlineData(false)] // the display goes back to its own ramp (a driver, Night Light switching off)
    [InlineData(true)] // another program installs its own profile
    public void WhenTheDisplayNoLongerHoldsOurRampTheLauncherLetsGoUntilTheGameLeavesTheFrontAndComesBack(bool thirdRamp)
    {
        var own = display.Ramps["D1"];
        gamma.Tick(7, true, 80);
        var other = thirdRamp ? Gamma.Ramp(10) : own;
        display.Ramps["D1"] = other;
        var sets = display.Sets;
        for (var i = 0; i < 5; i++) gamma.Tick(7, true, 80); // not fought at every tick
        Assert.Equal(sets, display.Sets);
        Assert.Equal(other, display.Ramps["D1"]);
        Assert.Null(Rec(prefs)); // nothing of ours to put back
        gamma.Tick(7, false, 80);
        gamma.Restore();
        Assert.Equal(other, display.Ramps["D1"]); // neither at Alt+Tab nor at the end
        Assert.Equal(sets, display.Sets);

        gamma.Tick(7, true, 80); // back in front: applied again, over what the display holds now
        Assert.Equal(Ramp(80), display.Ramps["D1"]);
        gamma.Restore();
        Assert.Equal(other, display.Ramps["D1"]);
    }

    [Fact]
    public void AWindowOnAnotherDisplayMovesTheRamp()
    {
        var own = display.Ramps["D1"];
        gamma.Tick(7, true, 80);
        display.Where = "D2";
        gamma.Tick(7, true, 80);
        Assert.Equal(own, display.Ramps["D1"]);
        Assert.Equal(Ramp(80), display.Ramps["D2"]);
        Assert.Equal("D2", Rec(prefs)!.Display);
    }

    [Fact]
    public void WithoutAForegroundWindowTheScreenIsReleasedAndAppliedAgainOnlyWhenTheGameIsInFront()
    {
        var own = display.Ramps["D1"];
        gamma.Tick(7, true, 80);
        gamma.Tick(7, false, 80); // the lock screen or a secure desktop: no foreground window is not the game in front
        Assert.Equal(own, display.Ramps["D1"]);
        gamma.Tick(0, false, null);
        Assert.Equal(own, display.Ramps["D1"]);
        gamma.Tick(7, true, 80);
        Assert.Equal(Ramp(80), display.Ramps["D1"]);
    }

    [Fact]
    public void TheDisplayIsNotTouchedWhenTheOriginalCannotBeSavedAndKeptWhenItWasSaved()
    {
        var path = Path.Combine(tmp.Path, "launcher.json");
        Directory.CreateDirectory(path); // a save over a folder fails, as a launcher.json that cannot be written does
        bool Save()
        {
            try { prefs.Save(path); return true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
        var g = new Gamma(display, prefs, Save);
        var own = display.Ramps["D1"];
        for (var i = 0; i < 3; i++) g.Tick(7, true, 80);
        Assert.Equal(0, display.SetCalls);
        Assert.Null(Rec(prefs));

        g.Tick(7, false, 80); // out of front and back in front, with the file writable now
        Directory.Delete(path);
        g.Tick(7, true, 80);
        Assert.Equal(Ramp(80), display.Ramps["D1"]);

        // the launcher is killed: a fresh read of launcher.json holds the original, and the next one puts it back
        var next = Prefs.Load(path);
        new Gamma(display, next, () => true).Restore();
        Assert.Equal(own, display.Ramps["D1"]);
    }

    [Fact]
    public void ARestoreThatDoesNotTakeKeepsTheOriginalAndNeverTakesTheTintedRampForIt()
    {
        var own = display.Ramps["D1"];
        gamma.Tick(7, true, 80);
        var original = Rec(prefs);

        display.Accept = false;
        gamma.Tick(7, false, 80); // Alt+Tab, and the display refuses the restore
        Assert.Equal(Ramp(80), display.Ramps["D1"]);
        Assert.Equal(original, Rec(prefs));
        gamma.Tick(7, true, 80); // back in front: the record is still the original
        Assert.Equal(original, Rec(prefs));

        display.Accept = true;
        gamma.Tick(7, false, 80);
        Assert.Equal(own, display.Ramps["D1"]);
        Assert.Null(Rec(prefs));
    }

    [Fact]
    public void ARestoreThatWindowsAcceptsAndIgnoresIsNotTakenForDone()
    {
        var own = display.Ramps["D1"];
        gamma.Tick(7, true, 80);
        display.Ignore = true;
        gamma.Restore();
        Assert.NotNull(Rec(prefs));
        Assert.Equal(Ramp(80), display.Ramps["D1"]);
        display.Ignore = false;
        gamma.Restore();
        Assert.Equal(own, display.Ramps["D1"]);
        Assert.Null(Rec(prefs));
    }

    [Fact]
    public void AWindowThatMovesToAnotherDisplayIsNotHeldByTheFirstDisplaysOutstandingRestore()
    {
        var own = display.Ramps["D1"];
        gamma.Tick(7, true, 80);
        display.Refuse.Add("D1");
        display.Where = "D2";
        gamma.Tick(7, true, 80);
        Assert.Equal(Ramp(80), display.Ramps["D2"]); // D2 is applied at once
        Assert.Equal(["D1", "D2"], prefs.GammaOriginals!.Select(r => r!.Display).Order().ToArray());
        gamma.Restore(); // the run ends: D2 is back, D1 refuses and keeps its record
        Assert.Equal(Own(), display.Ramps["D2"]);
        Assert.Equal("D1", Rec(prefs)!.Display);
        display.Refuse.Clear();
        gamma.Restore();
        Assert.Equal(own, display.Ramps["D1"]);
        Assert.Null(Rec(prefs));
    }

    [Fact]
    public void AfterTheLauncherClosesNoTickSetsTheRampAgain()
    {
        var own = display.Ramps["D1"];
        gamma.Tick(7, true, 80);
        gamma.Stop();
        Assert.Equal(own, display.Ramps["D1"]);
        gamma.Tick(7, true, 80); // a worker that had looked at the foreground before the close
        Assert.Equal(own, display.Ramps["D1"]);
        Assert.Null(Rec(prefs));
    }

    [Fact]
    public void ARampLeftByALauncherThatWasKilledIsPutBackAtTheNextStartOnlyWhileItIsStillThere()
    {
        var own = display.Ramps["D1"];
        gamma.Tick(7, true, 100);
        // the launcher is killed here: its launcher.json has the record, the display has the tinted ramp
        var left = Rec(prefs);
        new Gamma(display, new Prefs { GammaOriginals = [left] }, () => true).Restore();
        Assert.Equal(own, display.Ramps["D1"]);

        // the display was recalibrated while the launcher was down: that ramp is not ours to change
        var third = Gamma.Ramp(10);
        display.Ramps["D1"] = third;
        var next = new Prefs { GammaOriginals = [left] };
        var sets = display.Sets;
        new Gamma(display, next, () => true).Restore();
        Assert.Equal(third, display.Ramps["D1"]);
        Assert.Equal(sets, display.Sets);
        Assert.Null(Rec(next));

        // reset by Windows to its own meanwhile: nothing to write, and nothing left over
        display.Ramps["D1"] = own;
        next = new Prefs { GammaOriginals = [left] };
        new Gamma(display, next, () => true).Restore();
        Assert.Equal(sets, display.Sets);
        Assert.Null(Rec(next));
    }

    [Theory]
    [InlineData("{\"gamma_originals\":[null]}")]
    [InlineData("{\"gamma_originals\":[{}]}")]
    [InlineData("{\"gamma_originals\":[{\"display\":\"D1\"}]}")]
    [InlineData("{\"gamma_originals\":[{\"display\":\"D1\",\"ramp\":\"AAAA\",\"applied\":\"AAAA\"}]}")]
    [InlineData("{\"gamma_originals\":[{\"display\":\"D1\",\"ramp\":null,\"applied\":\"x\"}]}")]
    public void AMalformedRecordInLauncherJsonIsDroppedWithoutTouchingTheDisplayOrFailingTheStart(string json)
    {
        var path = Path.Combine(tmp.Path, "launcher.json");
        File.WriteAllText(path, json);
        var loaded = Prefs.Load(path);
        Assert.NotNull(loaded.GammaOriginals); // the key is read, so the record below is what was loaded
        new Gamma(display, loaded, () => true).Restore();
        Assert.Empty(loaded.GammaOriginals?.OfType<GammaSaved>() ?? []);
        Assert.Equal(0, display.SetCalls);
    }

    [Fact]
    public void ARecordWithoutADisplayNameIsDroppedEvenWithValidRamps()
    {
        var own = display.Ramps["D1"];
        gamma.Tick(7, true, 100);
        var good = Rec(prefs)!;
        var loaded = new Prefs { GammaOriginals = [good with { Display = null! }] };
        new Gamma(display, loaded, () => true).Restore();
        Assert.Null(Rec(loaded));
        Assert.Equal(Ramp(100), display.Ramps["D1"]);
        Assert.NotEqual(own, display.Ramps["D1"]);
    }

    [Theory]
    [InlineData(false)] // Windows refuses the second ramp
    [InlineData(true)] // it says yes and changes nothing
    public void ARefusedOrIgnoredSliderChangeKeepsTheOriginalAndTheScreensPreGameCalibrationComesBack(bool ignore)
    {
        var own = display.Ramps["D1"];
        gamma.Tick(7, true, 80);
        display.Accept = ignore;
        display.Ignore = ignore;
        for (var i = 0; i < 3; i++) gamma.Tick(7, true, 20); // the screen shows 80 still, and 20 is not claimed
        Assert.Equal(Ramp(80), display.Ramps["D1"]);
        Assert.NotNull(Rec(prefs));
        display.Accept = true;
        display.Ignore = false;
        gamma.Tick(7, false, 20); // Alt+Tab
        Assert.Equal(own, display.Ramps["D1"]);
        Assert.Null(Rec(prefs));
        gamma.Tick(7, true, 20); // back: 20 is applied now
        Assert.Equal(Ramp(20), display.Ramps["D1"]);
    }

    [Fact]
    public void ARefusedSliderChangeThenGameExitRestoresThePreGameRamp()
    {
        var own = display.Ramps["D1"];
        gamma.Tick(7, true, 80);
        display.Accept = false;
        gamma.Tick(7, true, 20);
        display.Accept = true;
        gamma.Restore();
        Assert.Equal(own, display.Ramps["D1"]);
    }

    // the display and launcher.json are captured on both sides of every change of the display; a start after a kill at either point puts the pre-game ramp back
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // a driver that rounds the ramp it is given
    public void ALauncherKilledOnEitherSideOfAnyChangeIsUndoneByTheNextStart(bool quantize)
    {
        var path = Path.Combine(tmp.Path, "launcher.json");
        display.Quantize = quantize;
        var g = new Gamma(display, prefs, () => { prefs.Save(path); return true; });
        var own = display.Ramps["D1"];
        var points = new List<(string Disk, ushort[] Screen)>();
        display.BeforeSet = ramp =>
        {
            var disk = File.ReadAllText(path); // the journal, written before the display changes
            points.Add((disk, display.Ramps["D1"])); // killed just before the change
            points.Add((disk, quantize ? [.. ramp.Select(v => (ushort)(v / 64 * 64))] : ramp)); // killed just after it, before the record was finished
        };
        g.Tick(7, true, 80);
        points.Add((File.ReadAllText(path), display.Ramps["D1"])); // killed after the change and its save
        g.Tick(7, true, 20);
        points.Add((File.ReadAllText(path), display.Ramps["D1"]));
        Assert.Equal(6, points.Count);
        for (var i = 0; i < points.Count; i++)
        {
            var d = new FakeDisplays { Quantize = quantize };
            d.Ramps["D1"] = points[i].Screen;
            var next = Path.Combine(tmp.Path, $"next{i}.json");
            File.WriteAllText(next, points[i].Disk);
            new Gamma(d, Prefs.Load(next), () => true).Restore();
            Assert.True(own.Zip(d.Ramps["D1"]).All(p => Math.Abs(p.First - p.Second) < 64), $"killed at point {i}"); // a rounding driver gives back the rounded original
        }
    }

    [Fact]
    public void ALauncherKilledBetweenTheSetAndTheCommitOfASliderChangeIsUndone()
    {
        // the disk holds the journal written before the set (the old ramp installed, the new one pending); the display already shows the new one
        var path = Path.Combine(tmp.Path, "launcher.json");
        var g = new Gamma(display, prefs, () => { prefs.Save(path); return true; });
        var own = display.Ramps["D1"];
        g.Tick(7, true, 80);
        Prefs? disk = null;
        display.BeforeSet = _ => disk = Prefs.Load(path);
        g.Tick(7, true, 20);
        Assert.Equal(Ramp(80), Gamma_Decode(Rec(disk)!.Applied)); // what was installed
        Assert.Equal(Ramp(20), Gamma_Decode(Rec(disk).Pending!)); // what is about to be
        var d = new FakeDisplays();
        d.Ramps["D1"] = Ramp(20);
        new Gamma(d, disk, () => true).Restore();
        Assert.Equal(own, d.Ramps["D1"]);
    }

    static ushort[] Gamma_Decode(string text) => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(Convert.FromBase64String(text)).ToArray();

    [Fact]
    public void ASliderChangeThatCannotBeJournaledDoesNotChangeTheDisplay()
    {
        var ok = true;
        var g = new Gamma(display, prefs, () => ok);
        g.Tick(7, true, 80);
        var record = Rec(prefs);
        var sets = display.SetCalls;
        ok = false;
        g.Tick(7, true, 20);
        Assert.Equal(sets, display.SetCalls);
        Assert.Equal(Ramp(80), display.Ramps["D1"]);
        Assert.Equal(record, Rec(prefs)); // still the record of what is on the display
        ok = true;
        g.Tick(7, false, 20);
        Assert.Equal(Own(), display.Ramps["D1"]);
    }

    [Fact]
    public void AnUnreadableDisplayIsNotRestoredAndTheRecordWaitsForItUntilItCanBeRead()
    {
        var own = display.Ramps["D1"];
        gamma.Tick(7, true, 80);
        display.Hidden.Add("D1");
        gamma.Tick(7, false, 80); // Alt+Tab with D1 unreadable
        Assert.NotNull(Rec(prefs));
        Assert.Equal(Ramp(80), display.Ramps["D1"]);
        gamma.Tick(7, true, 80); // back: the tinted ramp is never taken for the original
        display.Hidden.Clear();
        Assert.Equal(own, Gamma_Decode(Rec(prefs)!.Ramp));
        gamma.Tick(7, false, 80);
        Assert.Equal(own, display.Ramps["D1"]);
        Assert.Null(Rec(prefs));
    }

    [Fact]
    public void ADisplayThatIsUnreadableWhileTheWindowMovesToAnotherIsRestoredAsSoonAsItCanBeRead()
    {
        var own = display.Ramps["D1"];
        gamma.Tick(7, true, 80);
        display.Hidden.Add("D1");
        display.Where = "D2";
        gamma.Tick(7, true, 80);
        Assert.Equal(Ramp(80), display.Ramps["D2"]);
        Assert.Equal(Ramp(80), display.Ramps["D1"]);
        display.Hidden.Clear();
        gamma.Tick(7, true, 80); // the retry at a later tick, while the game stays in front on D2
        Assert.Equal(own, display.Ramps["D1"]);
        Assert.Equal("D2", Rec(prefs)!.Display);
    }

    [Fact]
    public void AnUnpluggedTintedMonitorKeepsItsRecordAcrossRestartsWithoutBlockingTheOthers()
    {
        var path = Path.Combine(tmp.Path, "launcher.json");
        var d1Own = display.Ramps["D1"];
        var g = new Gamma(display, prefs, () => { prefs.Save(path); return true; }, clock: Clock);
        g.Tick(7, true, 80);
        display.Hidden.Add("D1"); // unplugged while tinted; the launcher is closed and started again
        for (var run = 0; run < 2; run++)
        {
            var loaded = Prefs.Load(path);
            var next = new Gamma(display, loaded, () => { loaded.Save(path); return true; }, clock: Clock);
            next.Restore(); // the start: D1 cannot be read, its record stays
            display.Where = "D2";
            next.Tick(7, true, 80);
            Assert.Equal(Ramp(80), display.Ramps["D2"]); // the laptop screen is not blocked
            next.Tick(7, false, 80);
            Assert.Equal(Own(), display.Ramps["D2"]); // and gets its own back
            Assert.Equal("D1", Prefs.Load(path).GammaOriginals!.Single()!.Display);
        }
        display.Hidden.Clear(); // D1 returns
        var back = Prefs.Load(path);
        new Gamma(display, back, () => true, clock: Clock).Restore();
        Assert.Equal(d1Own, display.Ramps["D1"]);
        Assert.Null(Rec(back));
    }

    [Fact]
    public void ARestoreThatFailedAtGameExitIsTriedAgainWhileTheLauncherStaysOpen()
    {
        var own = display.Ramps["D1"];
        var w = new FakeWindow();
        var checks = 0;
        var task = Gamma.KeepAsync(w, gamma, () => 80, 42, () =>
        {
            if (checks == 2) display.FailReads = 2; // the first reads after the game ended fail
            return ++checks < 3;
        }, TimeSpan.Zero, TimeSpan.FromSeconds(30));
        task.Wait(TimeSpan.FromSeconds(10));
        Assert.True(task.IsCompletedSuccessfully);
        Assert.Equal(own, display.Ramps["D1"]);
        Assert.Null(Rec(prefs));
    }

    [Fact]
    public async Task TheDesktopHasItsColoursBackWithinATenthOfASecondWhileTheOptionsFileIsReadOnceASecond()
    {
        var start = new DateTime(2030, 1, 1);
        var now = start;
        var g = new Gamma(display, prefs, () => true, clock: () => now);
        var w = new FakeWindow();
        var own = display.Ramps["D1"];
        var reads = 0;
        List<(double At, bool Tinted)> seen = []; // at every pause: what the display holds since the look before it
        await Gamma.KeepAsync(w, g, () => { reads++; return 80; }, 42, () => now - start < TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1), wait: pause =>
        {
            seen.Add(((now - start).TotalMilliseconds, !display.Ramps["D1"].SequenceEqual(own)));
            now += pause;
            var t = (now - start).TotalMilliseconds;
            w.Front = t is < 1050 or >= 2050; // the player leaves the game just after a look and comes back
            return Task.CompletedTask;
        });
        Assert.Equal(3, reads);
        Assert.Equal(5, w.Finds); // 30 looks: the game's window is looked for once a second and at the two changes of the front window only
        Assert.Equal(1100, seen.First(s => s.At > 1050 && !s.Tinted).At); // the display's own ramp is back at the next look
        Assert.Equal(2100, seen.First(s => s.At > 2050 && s.Tinted).At); // and the game's at the next look after the return
        Assert.Equal(own, display.Ramps["D1"]);
    }

    [Fact]
    public void ANewGameTakesOverFromThePreviousRunsRetriesAndEndOfRunRestore()
    {
        var a = gamma.Begin();
        gamma.Tick(7, true, 80);
        display.Accept = false;
        gamma.Restore(a); // run A ends and its restore fails: the record is kept for retries
        Assert.NotNull(Rec(prefs));
        display.Accept = true;

        var b = gamma.Begin(); // a new game within the 2 minutes (after undocking, say)
        gamma.Tick(7, true, 80);
        Assert.Equal(Ramp(80), display.Ramps["D1"]);
        var sets = display.SetCalls;
        Assert.False(gamma.Retry(a)); // A's worker no longer undoes B's tint, however often it asks
        gamma.Restore(a); // nor does a late end of run A
        Assert.Equal(Ramp(80), display.Ramps["D1"]);
        Assert.Equal(sets, display.SetCalls);

        gamma.Restore(b);
        Assert.Equal(Own(), display.Ramps["D1"]);
        Assert.Null(Rec(prefs));
    }

    [Fact]
    public void AnExclusiveGameTouchesNothingWhileItRunsAndOutstandingRecordsAreTriedAgainAfterItEnds()
    {
        var own = display.Ramps["D1"];
        gamma.Tick(7, true, 80);
        display.Hidden.Add("D1"); // the tinted external monitor is gone when the next game starts and ends
        gamma.Restore();
        Assert.NotNull(Rec(prefs));
        var w = new FakeWindow();
        var checks = 0;
        var sets = display.SetCalls;
        var task = Gamma.KeepAsync(w, gamma, () => 80, 42, () =>
        {
            if (checks == 2) { Assert.Equal(sets, display.SetCalls); display.Hidden.Clear(); } // nothing was written while the exclusive game ran; the monitor is back at its end
            return ++checks < 3;
        }, TimeSpan.Zero, TimeSpan.FromSeconds(30), gamma.Begin(), windowed: false);
        task.Wait(TimeSpan.FromSeconds(10));
        Assert.True(task.IsCompletedSuccessfully);
        Assert.Equal(own, display.Ramps["D1"]);
        Assert.Null(Rec(prefs));
    }

    [Fact]
    public async Task ARestoreThatFailsAtTheLaunchersStartIsTriedAgain()
    {
        gamma.Tick(7, true, 80); // the launcher is killed with the ramp applied
        var next = new Gamma(display, prefs, () => true, null, Clock);
        display.Hidden.Add("D1");
        clockStep = TimeSpan.FromSeconds(1);
        var recovering = next.RecoverAsync(TimeSpan.FromMilliseconds(1));
        Assert.NotNull(Rec(prefs)); // the first try could not read the display
        display.Hidden.Clear();
        await recovering.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(Rec(prefs));
        Assert.Equal(Own(), display.Ramps["D1"]);
    }

    [Fact]
    public void AResetToLinearOnACalibratedDisplayIsNotTakenForASliderNearTheMiddle()
    {
        display.Ramps["D1"] = Gamma.Ramp(80); // the display's colour profile
        var linear = Gamma.Ramp(50);
        gamma.Tick(7, true, 51); // within the rounding tolerance of linear
        display.Ramps["D1"] = [.. linear];
        var calls = display.SetCalls;
        gamma.Tick(7, true, 51);
        gamma.Restore();
        Assert.Equal(calls, display.SetCalls);
        Assert.Equal(linear, display.Ramps["D1"]);
        Assert.Null(Rec(prefs));
    }

    // a driver that reads the launcher's committed ramp back a little differently later on
    void ReadsOneOff() => display.Ramps["D1"] = [.. display.Ramps["D1"].Select(v => (ushort)Math.Max(v - 1, 0))];

    [Theory]
    [InlineData("game exit")]
    [InlineData("Alt+Tab")]
    [InlineData("Alt+Tab, back, exit")]
    [InlineData("launcher killed")]
    public void ACommittedRampThatLaterReadsBackOneOffIsStillPutBack(string then)
    {
        gamma.Tick(7, true, 100);
        ReadsOneOff();
        switch (then)
        {
            case "game exit": gamma.Restore(); break;
            case "Alt+Tab": gamma.Tick(7, false, 100); break;
            case "launcher killed": new Gamma(display, prefs, () => true, clock: Clock).Restore(); break;
            default:
                gamma.Tick(7, false, 100);
                gamma.Tick(7, true, 100);
                ReadsOneOff();
                gamma.Restore();
                break;
        }
        Assert.Equal(Own(), display.Ramps["D1"]);
        Assert.Null(Rec(prefs));
    }

    [Fact]
    public void ARampThatReadsBackOneOffIsNotWrittenAgainAtEveryLook()
    {
        gamma.Tick(7, true, 100);
        ReadsOneOff();
        var calls = display.SetCalls;
        for (var i = 0; i < 20; i++) gamma.Tick(7, true, 100);
        Assert.Equal(calls, display.SetCalls);
        gamma.Restore();
        Assert.Equal(Own(), display.Ramps["D1"]);
    }

    [Fact]
    public void ASliderMovedBackAfterASetWhoseReadBackFailedIsSetAgain()
    {
        gamma.Tick(7, true, 80);
        display.HideNext = true;
        gamma.Tick(7, true, 20); // the display takes the ramp, but it cannot be read back: the slider value 20 is not claimed
        display.HideNext = false;
        Assert.Equal(Gamma.Ramp(20), display.Ramps["D1"]);
        gamma.Tick(7, true, 80);
        Assert.Equal(Gamma.Ramp(80), display.Ramps["D1"]);
        gamma.Restore();
        Assert.Equal(Own(), display.Ramps["D1"]);
    }

    [Fact]
    public void TheLogSaysWhenARampIsSetAndWhenItIsPutBack()
    {
        var log = new LogLines();
        var g = new Gamma(display, prefs, () => true, log, Clock);
        g.Tick(7, true, 80);
        g.Tick(7, false, 80);
        Assert.Contains(log.Seen, l => l.Contains("Gamma ramp for the slider value 80 set on D1"));
        Assert.Contains(log.Seen, l => l.Contains("Gamma ramp of D1 put back"));
    }

    [Fact]
    public void ARestoreThatFailsInGameIsTriedAgainOnLaterTicksAtABoundedRateAndNotEverySecond()
    {
        gamma.Tick(7, true, 80);
        display.Hidden.Add("D1");
        clockStep = TimeSpan.FromSeconds(1);
        for (var i = 0; i < 30; i++) gamma.Tick(7, false, 80); // Alt+Tab with the display unreadable: no give-up, a probe every few seconds
        display.Hidden.Clear();
        for (var i = 0; i < 8 && Rec(prefs) is not null; i++) gamma.Tick(7, false, 80); // it works again: back within a few ticks
        Assert.Null(Rec(prefs));
        Assert.Equal(Own(), display.Ramps["D1"]);

        gamma.Tick(7, true, 80);
        display.Accept = false;
        var calls = display.SetCalls;
        for (var i = 0; i < 30; i++) gamma.Tick(7, false, 80);
        Assert.InRange(display.SetCalls - calls, 2, 12);
    }

    [Fact]
    public void ASliderThatIsNearTheDisplaysOwnRampIsStillRestoredWhenItIsExactlyOurs()
    {
        var linear = Enumerable.Range(0, 3).SelectMany(_ => Enumerable.Range(0, 256).Select(i => (ushort)(i * 257))).ToArray();
        display.Ramps["D1"] = linear;
        gamma.Tick(7, true, 51);
        Assert.Equal(Ramp(51), display.Ramps["D1"]);
        Assert.True(Ramp(51).Zip(linear).Max(p => Math.Abs(p.First - p.Second)) is > 0 and < 256); // inside the rounding tolerance
        var record = Rec(prefs);

        var d = new FakeDisplays();
        d.Ramps["D1"] = Ramp(51);
        var next = new Prefs { GammaOriginals = [record] };
        new Gamma(d, next, () => true).Restore(); // a fresh start
        Assert.Equal(linear, d.Ramps["D1"]);
        Assert.Null(Rec(next));

        gamma.Tick(7, false, 51); // Alt+Tab
        Assert.Equal(linear, display.Ramps["D1"]);
        Assert.Null(Rec(prefs));
        gamma.Tick(7, true, 51);
        Assert.Equal(linear, Gamma_Decode(Rec(prefs)!.Ramp)); // the original is still the linear ramp, never slider 51's
    }

    [Fact]
    public void ASecondChangeAfterASetWhoseReadBackFailedJournalsTheObservedRampAndIsUndoneAtEveryPoint()
    {
        var path = Path.Combine(tmp.Path, "launcher.json");
        var g = new Gamma(display, prefs, () => { prefs.Save(path); return true; });
        var own = display.Ramps["D1"];
        display.HideNext = true;
        g.Tick(7, true, 80); // set, and the read back fails: pending 80, applied still the original
        display.HideNext = false;
        var points = new List<(string Disk, ushort[] Screen)>();
        display.BeforeSet = ramp =>
        {
            var disk = File.ReadAllText(path);
            points.Add((disk, display.Ramps["D1"]));
            points.Add((disk, ramp));
        };
        g.Tick(7, true, 20);
        points.Add((File.ReadAllText(path), display.Ramps["D1"]));
        Assert.Equal(Ramp(20), display.Ramps["D1"]);
        Assert.Equal(Ramp(20), Gamma_Decode(Rec(prefs)!.Applied));
        Assert.Equal(3, points.Count);
        for (var i = 0; i < points.Count; i++)
        {
            var d = new FakeDisplays();
            d.Ramps["D1"] = points[i].Screen;
            var next = Path.Combine(tmp.Path, $"next{i}.json");
            File.WriteAllText(next, points[i].Disk);
            var loaded = Prefs.Load(next);
            new Gamma(d, loaded, () => true).Restore();
            Assert.Equal(own, d.Ramps["D1"]);
            Assert.Null(Rec(loaded));
        }
    }

    [Fact]
    public void AnIgnoredSliderChangeLeavesTheJournalAtThePreviousRampAndHoldsTheDisplay()
    {
        gamma.Tick(7, true, 80);
        display.Ignore = true;
        gamma.Tick(7, true, 20);
        var record = Rec(prefs)!;
        Assert.Equal(Ramp(80), Gamma_Decode(record.Applied)); // the journal as written: 80 on the display, 20 pending
        Assert.Equal(Ramp(20), Gamma_Decode(record.Pending!));
        var calls = display.SetCalls;
        gamma.Tick(7, true, 20);
        gamma.Tick(7, true, 20);
        Assert.Equal(calls, display.SetCalls); // not claimed as 20 and not tried every second
        Assert.Equal(record, Rec(prefs));
    }

    [Fact]
    public void AnOutputThatBecomesHdrIsNotWrittenToAndKeepsItsRecordUntilItIsSdrAgain()
    {
        var own = display.Ramps["D1"];
        gamma.Tick(7, true, 80);
        display.Hdr.Add("D1");
        var sets = display.SetCalls;
        gamma.Tick(7, true, 20); // a slider change on an HDR output
        gamma.Tick(7, false, 20); // and the release
        Assert.Equal(sets, display.SetCalls);
        Assert.NotNull(Rec(prefs));
        Assert.Equal(Ramp(80), display.Ramps["D1"]);

        // a start with the record outstanding on an HDR output, and on one Windows does not answer for
        var left = Rec(prefs);
        foreach (var unknown in new[] { false, true })
        {
            var d = new FakeDisplays();
            d.Ramps["D1"] = Ramp(80);
            (unknown ? d.Unknown : d.Hdr).Add("D1");
            var next = new Prefs { GammaOriginals = [left] };
            new Gamma(d, next, () => true).Restore();
            Assert.Equal(0, d.SetCalls);
            Assert.NotNull(Rec(next));
        }

        display.Hdr.Clear();
        gamma.Restore();
        Assert.Equal(own, display.Ramps["D1"]);
        Assert.Null(Rec(prefs));
    }

    [Fact]
    public void ADisplayWindowsDoesNotAnswerForIsNotTintedAtAll()
    {
        display.Unknown.Add("D1");
        gamma.Tick(7, true, 80);
        Assert.Equal(0, display.SetCalls);
        Assert.Null(Rec(prefs));
    }

    [Fact]
    public void ARefusalOnOneDisplayIsNotCarriedToAnotherDisplayOrTheNextRun()
    {
        display.Refuse.Add("D1");
        gamma.Tick(7, true, 80);
        gamma.Tick(7, true, 80);
        Assert.Equal(1, display.SetCalls); // not tried every second
        display.Where = "D2"; // the window moves on without the game losing the front
        gamma.Tick(7, true, 80);
        Assert.Equal(Ramp(80), display.Ramps["D2"]);

        gamma.Restore(); // the run ends
        display.Where = "D1";
        display.Refuse.Clear();
        gamma.Tick(7, true, 80); // the next run, the game never lost the front: D1 is tried again
        Assert.Equal(Ramp(80), display.Ramps["D1"]);
    }

    [Fact]
    public void ARecordThatWindowsResolvedItselfIsDroppedAndTheNextTintStartsClean()
    {
        gamma.Tick(7, true, 80);
        display.Accept = false;
        for (var i = 0; i < 3; i++) gamma.Tick(7, false, 80);
        display.Accept = true;
        display.Ramps["D1"] = Own(); // Windows reset it by itself
        gamma.Tick(7, false, 80);
        Assert.Null(Rec(prefs));
        gamma.Tick(7, true, 80);
        Assert.Equal(Ramp(80), display.Ramps["D1"]);
    }

    [Fact]
    public void AnHdrOutputIsNotTouchedAndAnotherOneIs()
    {
        display.Hdr.Add("D1");
        for (var i = 0; i < 3; i++) gamma.Tick(7, true, 80);
        Assert.Equal(0, display.SetCalls);
        Assert.Null(Rec(prefs));
        display.Where = "D2";
        gamma.Tick(7, true, 80);
        Assert.Equal(Ramp(80), display.Ramps["D2"]);
    }

    [Fact]
    public void TheEnvSaveReportsItsOwnResultNotAFlagAnotherSaveSets()
    {
        var path = Path.Combine(tmp.Path, "launcher.json");
        Directory.CreateDirectory(path); // a save over a folder fails
        var env = new LauncherEnv(path);
        Assert.False(env.TrySave());
        Assert.True(env.SaveFailed);
        Directory.Delete(path);
        Assert.True(env.TrySave());
        Assert.False(env.SaveFailed);
        Assert.True(File.Exists(path));
    }

    sealed class FakeWindow : IGameWindow
    {
        public nint Window = 7;
        public bool? Front = true; // null: no foreground window
        public readonly Queue<bool?> Answers = new(); // given before Front, one per question
        public int Finds;
        public nint Find(int pid) { Finds++; return pid == 42 ? Window : 0; }
        // the window in front: the game's, another, or none
        public bool? Foreground(nint window, out nint front)
        {
            var answer = Answers.TryDequeue(out var next) ? next : Front;
            front = answer switch { true => Window, false => 99, _ => 0 };
            return answer;
        }
        public bool Framed(nint window) => false;
        public bool Covers(nint window) => false;
        public void Unframe(nint window, bool resize) { }
        public void Background(nint window, nint front) { }
        public void Fullscreen(nint window) { }
    }

    [Fact]
    public async Task TheLoopAppliesWhileTheGameRunsAndRestoresWhenItEnds()
    {
        var own = display.Ramps["D1"];
        var w = new FakeWindow();
        var checks = 0;
        var seen = new List<bool>();
        await Gamma.KeepAsync(w, gamma, () => 100, 42, () =>
        {
            seen.Add(display.Ramps["D1"].AsSpan().SequenceEqual(Ramp(100)));
            return ++checks < 4;
        }, TimeSpan.Zero);
        Assert.Equal([false, true, true, true], seen); // applied at the first look, from the second check on
        Assert.Equal(own, display.Ramps["D1"]); // the game ended: back
        Assert.Null(Rec(prefs));
    }

    [Fact]
    public async Task ALockScreenInTheLoopReleasesTheScreenAndTheGameInFrontAppliesAgain()
    {
        var w = new FakeWindow();
        var checks = 0;
        var seen = new List<bool>();
        await Gamma.KeepAsync(w, gamma, () => 100, 42, () =>
        {
            seen.Add(display.Ramps["D1"].AsSpan().SequenceEqual(Ramp(100)));
            if (checks == 1) w.Front = null;
            if (checks == 2) w.Front = true;
            return ++checks < 5;
        }, TimeSpan.Zero);
        Assert.Equal([false, true, false, true, true], seen);
    }

    [Fact]
    public async Task AWindowThatComesBackWhileTheLoopReadsTheWindowListIsSeenAtTheNextLook()
    {
        var w = new FakeWindow();
        // the game is in front when the look starts, another window once the list is read, the game again from then on
        w.Answers.Enqueue(true);
        w.Answers.Enqueue(false);
        var checks = 0;
        var seen = new List<bool>();
        await Gamma.KeepAsync(w, gamma, () => 100, 42, () =>
        {
            seen.Add(display.Ramps["D1"].AsSpan().SequenceEqual(Ramp(100)));
            return ++checks < 3;
        }, TimeSpan.FromSeconds(1), wait: _ => Task.CompletedTask);
        Assert.Equal([false, false, true], seen); // the second look, long before the step is over
    }

    [Fact]
    public async Task ASliderValueThatCannotBeReadForAMomentKeepsTheLastOne()
    {
        var w = new FakeWindow();
        var checks = 0;
        var reads = new int?[] { 100, null, null };
        var seen = new List<bool>();
        await Gamma.KeepAsync(w, gamma, () => reads[Math.Max(checks - 1, 0)], 42, () =>
        {
            seen.Add(display.Ramps["D1"].AsSpan().SequenceEqual(Ramp(100)));
            return ++checks < 3;
        }, TimeSpan.Zero);
        Assert.Equal([false, true, true], seen);
    }
}
