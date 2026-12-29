using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Resurgence.Services;

namespace Resurgence.Launcher;

/// <summary>The Win32 side of the gamma ramp; a test uses a fake. A ramp is 3 x 256 entries: red, green, blue.</summary>
public interface IDisplayRamp
{
    /// <summary>The name of the display (monitor) the window is on; null when Windows does not say.</summary>
    string? Display(nint window);
    /// <summary>The display's ramp now; null when it cannot be read.</summary>
    ushort[]? Get(string display);
    /// <summary>Sets the display's ramp; false when Windows refuses it or the display is gone.</summary>
    bool Set(string display, ushort[] ramp);
    /// <summary>Whether the display is an HDR output (advanced colour on): Windows documents <c>SetDeviceGammaRamp</c> as undefined there, so a ramp is written only to a display that says false. Null: Windows does not say.</summary>
    bool? AdvancedColor(string display);
}

/// <summary>What launcher.json keeps while the game's ramp is applied (<see cref="Prefs.GammaOriginals"/>): the display, the ramp it had (<see cref="Ramp"/>), the ramp the launcher last installed and read back (<see cref="Applied"/>)
/// and, while a change is under way, the ramp it is about to install (<see cref="Pending"/>: written before the display is changed), each ramp as base64 of 1536 bytes. A record with a missing or malformed part is dropped when it is read (<see cref="Gamma.Restore"/>).</summary>
public sealed record GammaSaved(string Display, string Ramp, string Applied, string? Pending = null);

/// <summary>
/// #1710: the game applies its Gamma slider only as a Direct3D 9 gamma ramp, which Windows ignores for a window; so while a Borderless or Windowed game runs and is in front, the launcher sets the same ramp
/// on the display the game's window is on (GDI <c>SetDeviceGammaRamp</c>) and puts the display's own ramp back when the game is not in front (also when no window is in front: the lock screen), has ended, or the launcher closes.
/// Every change of the display is journaled first in launcher.json (<see cref="GammaSaved"/>: the original, what is installed, what is about to be): when that cannot be written the display is not changed, and a launcher killed on either side
/// of a change is undone by the next start, which puts the original back while the display holds (exactly, or within <see cref="Tolerance"/> and nearer to it than to the original: a driver may round a ramp) the installed or the pending ramp, and leaves a ramp something else installed alone.
/// A record is deleted only once the display reads back the original; a display that cannot be read, is HDR or not known to be none, or that refused or ignored the restore, keeps it. No write goes to an HDR output or one not known to be SDR. Fullscreen (Exclusive) is the game's own:
/// the launcher does not start here for it (<see cref="GameFiles.StartsWindowed"/>). A display that refuses or ignores a ramp, or whose ramp something else changed, is left alone until the game leaves the front (or moves to another display).
/// ponytail: a colour-temperature tool that sets its ramp at the same moment as the launcher wins or loses by timing.
/// </summary>
public sealed class Gamma(IDisplayRamp ramps, Prefs prefs, Func<bool> save, ILogger? log = null, Func<DateTime>? clock = null)
{
    /// <summary>The slider value that is no correction (gamma 1.0): the display is left alone, so a colour profile survives a game that has the slider in the middle.</summary>
    const int Neutral = 50;
    const int RampBytes = 3 * 256 * 2;
    /// <summary>The wait between tries of a restore that did not take (a display that cannot be read, an HDR output, a refusal).</summary>
    static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(5);
    /// <summary>How often a windowed game's window is looked at (#2245): the desktop shows around it, so the display's own ramp must be back as soon as the player leaves it.</summary>
    static readonly TimeSpan LookEvery = TimeSpan.FromMilliseconds(100);
    /// <summary>How long after the game has ended a restore that did not take is tried again.</summary>
    static readonly TimeSpan AfterExit = TimeSpan.FromMinutes(2);
    /// <summary>How far an entry may be from a ramp the launcher set and still be a driver-rounded copy of it (<see cref="Classify"/>).</summary>
    const int Tolerance = 256;
    static readonly ushort[] Linear = Ramp(Neutral);

    /// <summary>The key of the game's options file: <c>&lt;value name="&lt;Product&gt;_Gamma" type="int"&gt;0 to 100&lt;/value&gt;</c>.</summary>
    static readonly Regex Key = new("""<value name="[^"]*_Gamma" type="int">(\d+)</value>""");

    readonly object gate = new();
    bool stopped, warned;
    int run; // the latest game run (Begin)
    string? active; // the display the caches below belong to
    readonly Dictionary<string, DateTime> retryAt = []; // per record: not tried before
    readonly HashSet<string> logged = [];
    DateTime Now => (clock ?? (() => DateTime.UtcNow))();
    string? held; // the display that refused, ignored or cannot give its ramp, or is HDR: left alone until the game leaves the front
    (int Value, ushort[] Ramp)? made; // the ramp of the last slider value seen
    (string Key, ushort[] Ramp)? own; // the decoded original of the active record, keyed by its text
    ushort[]? installed; // what the display held after the launcher's last set
    int? installedValue;

    /// <summary>The slider value (0 to 100) of the options file; null when the file or the key is missing or the file cannot be read now (the game is writing it).</summary>
    public static int? Read(string? optionsFile)
    {
        if (optionsFile is null) return null;
        try { return Key.Match(System.Text.Encoding.Latin1.GetString(FileSwap.ReadAll(optionsFile))) is { Success: true } m && int.TryParse(m.Groups[1].ValueSpan, out var v) ? Math.Min(v, 100) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The ramp for the slider value: gamma = 1.2 - 0.4 * value / 100 (the game's own mapping, 1.2 at 0 down to 0.8 at 100), the same for red, green and blue.</summary>
    public static ushort[] Ramp(int value)
    {
        var gamma = 1.2 - 0.4 * value / 100;
        var ramp = new ushort[3 * 256];
        for (var i = 0; i < 256; i++) ramp[i] = ramp[256 + i] = ramp[512 + i] = (ushort)Math.Round(65535 * Math.Pow(i / 255.0, gamma), MidpointRounding.AwayFromZero);
        return ramp;
    }

    static string Encode(ushort[] ramp) => Convert.ToBase64String(MemoryMarshal.AsBytes(ramp.AsSpan()));

    static ushort[]? Decode(string? text)
    {
        var bytes = new byte[RampBytes];
        return text is not null && Convert.TryFromBase64String(text, bytes, out var n) && n == RampBytes ? MemoryMarshal.Cast<byte, ushort>(bytes.AsSpan()).ToArray() : null;
    }

    enum Owner { Ours, Original, Foreign }

    static int Dist(ushort[] a, ushort[]? b)
    {
        if (b is null || a.Length != b.Length) return int.MaxValue;
        var d = 0;
        for (var i = 0; i < a.Length; i++) d = Math.Max(d, Math.Abs(a[i] - b[i]));
        return d;
    }

    /// <summary>Whose ramp the display holds: exact matches decide first (a ramp near the original can still be exactly ours, as at slider 51). An exactly linear ramp is then a reset: it holds no tint, so there is nothing to undo.
    /// Any other ramp may be a driver's copy of ours, also one that reads a little differently later on, and is ours when it is at least as close to what the launcher installed (or was about to install) as to the original.</summary>
    static Owner Classify(ushort[] now, ushort[] original, ushort[]? applied, ushort[]? pending)
    {
        var o = Dist(now, original);
        var u = Math.Min(Dist(now, applied), Dist(now, pending));
        if (o == 0) return Owner.Original;
        if (u == 0) return Owner.Ours;
        if (Dist(now, Linear) == 0) return Owner.Foreign;
        if (Math.Min(o, u) > Tolerance) return Owner.Foreign;
        return u <= o ? Owner.Ours : Owner.Original;
    }

    /// <summary>The display is confirmed not to be an HDR output: every write to a display needs it (unknown counts as not safe).</summary>
    bool Safe(string display) => ramps.AdvancedColor(display) == false;

    ushort[]? Own(GammaSaved rec)
    {
        if (own is { } o && ReferenceEquals(o.Key, rec.Ramp)) return o.Ramp;
        var d = Decode(rec.Ramp);
        own = d is null ? null : (rec.Ramp, d);
        return d;
    }

    // the records, one per display: a record of a display that is not there waits for it and holds no other display
    List<GammaSaved> Records() => prefs.GammaOriginals?.OfType<GammaSaved>().ToList() ?? [];
    GammaSaved? Record(string display) => Records().FirstOrDefault(r => r.Display == display);
    void Put(GammaSaved rec) => prefs.GammaOriginals = [.. Records().Where(r => r.Display != rec.Display), rec];
    void Remove(string display) => prefs.GammaOriginals = Records().Where(r => (r.Display ?? "") != display) is var rest && rest.Any() ? [.. rest] : null;

    /// <summary>
    /// One look at the game: <paramref name="window"/> is its window (0 for none), <paramref name="foreground"/> whether it is in front (a lock screen or secure desktop is not), <paramref name="value"/> the slider value
    /// (null: unknown). The ramp is applied while the window is in front on its display and the value is not <see cref="Neutral"/>, and the display's own is put back otherwise or when the window moved to another display.
    /// Records of other displays that are still outstanding are tried again (<see cref="RetryEvery"/>); they never keep this display from being applied.
    /// </summary>
    public void Tick(nint window, bool foreground, int? value)
    {
        lock (gate)
        {
            if (stopped) return;
            var display = foreground && window != 0 && value is not (null or Neutral) ? ramps.Display(window) : null;
            if (display is null) held = null;
            foreach (var r in Records())
                if (r.Display != display) TryRestore(r, false);
            if (display is null || held == display) return;
            if (active != display) (active, installed, installedValue, own) = (display, null, null, null);
            if (made is not { } m || m.Value != value) made = m = (value!.Value, Ramp(value.Value));
            if (Record(display) is not { } saved)
            {
                if (!Safe(display)) { Hold(display, "it is an HDR output, or Windows does not say"); return; }
                if (ramps.Get(display) is not { } original) { Hold(display, "its ramp cannot be read"); return; }
                saved = new(display, Encode(original), Encode(original));
                own = (saved.Ramp, original);
                installed = original;
                Install(display, original, m.Ramp, saved, true, value.Value);
                return;
            }
            if (Own(saved) is not { } orig) { TryRestore(saved, true); return; } // a damaged record: dropped
            installed ??= Decode(saved.Applied);
            if (ramps.Get(display) is not { } now) { Hold(display, "its ramp cannot be read"); return; }
            if (installedValue == value && installed is not null && now.AsSpan().SequenceEqual(installed)) return;
            if (Classify(now, orig, Decode(saved.Applied), Decode(saved.Pending)) != Owner.Ours)
            {
                // the display no longer holds what was installed (another program, a driver, Windows): let go until the game leaves the front and comes back, never fight it
                Drop(display);
                Hold(display, "the display no longer holds the ramp that was installed");
            }
            // still ours and the slider has not moved: a driver that reads it back a little differently is not written to at every look
            else if (installedValue == value && saved.Pending is null) return;
            else if (!Safe(display)) Hold(display, "it is an HDR output, or Windows does not say"); // the record stays: the ramp is still ours to undo
            else Install(display, now, m.Ramp, saved, false, value!.Value); // the slider moved, or a driver reset it to the display's own ramp
        }
    }

    /// <summary>Changes the display, which holds <paramref name="now"/> (what was just read: ours or the original), to <paramref name="want"/>. The record is written first with <paramref name="now"/> as the ramp that is installed
    /// and <paramref name="want"/> as the pending one, so a launcher killed on either side of the change finds the display at one of the two; the display is not changed when that write fails. A refusal, or an acceptance that
    /// changed nothing holds the display (the record stays as journaled).</summary>
    void Install(string display, ushort[] now, ushort[] want, GammaSaved rec, bool first, int value)
    {
        var journal = rec with { Applied = Encode(now), Pending = Encode(want) };
        Put(journal);
        if (!save())
        {
            if (first) Remove(display); else Put(rec);
            Hold(display, "launcher.json cannot be written");
            return;
        }
        var set = ramps.Set(display, want);
        var after = set ? ramps.Get(display) : null;
        if (!set || after is not null && after.AsSpan().SequenceEqual(now) && !want.AsSpan().SequenceEqual(now))
        {
            Hold(display, set ? "it ignored the ramp" : "Windows refused the ramp"); // the journal stays as written: the display holds its ramp from before, which a restore recognises
            return;
        }
        // a ramp that cannot be read back is not claimed: the record keeps its pending ramp, and the next look sets it again
        if (after is null) return;
        log?.LogInformation("Gamma ramp for the slider value {Value} set on {Display}", value, display);
        installed = after;
        installedValue = value;
        Put(journal with { Applied = Encode(after), Pending = null });
        save(); // a launcher killed before this one is undone by the pending ramp
    }

    void Hold(string display, string why)
    {
        held = display;
        if (!warned) { warned = true; log?.LogWarning("The game's gamma ramp is not applied on {Display}: {Why}", display, why); }
    }

    void Drop(string display)
    {
        Remove(display);
        retryAt.Remove(display);
        logged.Remove(display);
        if (active == display) (installed, installedValue, own) = (null, null, null);
        save();
    }

    /// <summary>True when the record is settled: the original is back (read back from the display), or there is nothing of the launcher's to undo (a damaged record, a display that holds its own or another program's ramp).
    /// A display that cannot be read (also one that is not there), is an HDR output (or not known to be none), refused or ignored the restore keeps the record, tried again every <see cref="RetryEvery"/> and at the next start and close;
    /// it is never dropped for being unreadable. <paramref name="force"/> ignores the wait.</summary>
    bool TryRestore(GammaSaved rec, bool force)
    {
        var key = rec.Display ?? "";
        if (!force && retryAt.TryGetValue(key, out var next) && Now < next) return false;
        var original = key.Length > 0 ? Decode(rec.Ramp) : null;
        var applied = Decode(rec.Applied);
        var pending = Decode(rec.Pending);
        if (original is null || applied is null || rec.Pending is not null && pending is null)
        {
            log?.LogWarning("The saved gamma ramp record is damaged and dropped");
            Drop(key);
            return true;
        }
        if (ramps.Get(key) is not { } now) return Failed(key, "it cannot be read");
        if (Classify(now, original, applied, pending) != Owner.Ours)
        {
            Drop(key);
            return true;
        }
        if (!Safe(key)) return Failed(key, "it is an HDR output, or Windows does not say");
        ramps.Set(key, original);
        if (ramps.Get(key) is { } after && Classify(after, original, applied, pending) != Owner.Ours)
        {
            log?.LogInformation("Gamma ramp of {Display} put back", key);
            Drop(key);
            return true;
        }
        return Failed(key, "Windows did not take the ramp");
    }

    bool Failed(string display, string why)
    {
        retryAt[display] = Now + RetryEvery;
        if (logged.Add(display)) log?.LogWarning("The gamma ramp of {Display} could not be put back ({Why}); it is tried again", display, why);
        return false;
    }

    /// <summary>Puts the display's own ramp back wherever one was applied (the game ended) or a launcher left one (its start). A record stays, for the next try, until its display is read back as it was.</summary>
    public void Restore()
    {
        lock (gate)
        {
            held = null;
            foreach (var r in Records()) TryRestore(r, true);
        }
    }

    /// <summary>A game's run starts and owns the display from now on: the end-of-run restore and the retries of an older run (<see cref="Restore(int)"/>, <see cref="Retry"/>) do nothing any more, the new run's ticks look after any record still outstanding.</summary>
    public int Begin()
    {
        lock (gate) return ++run;
    }

    /// <summary>The end of run <paramref name="mine"/> (<see cref="Begin"/>): <see cref="Restore()"/>, unless a newer run has begun.</summary>
    public void Restore(int mine)
    {
        lock (gate)
            if (run == mine) Restore();
    }

    /// <summary>The records that are still outstanding are tried again (at the pace of <see cref="RetryEvery"/>); false when none is left, the launcher has closed, or a newer run than <paramref name="mine"/> has begun.</summary>
    public bool Retry(int mine)
    {
        lock (gate)
        {
            if (stopped || run != mine) return false;
            foreach (var r in Records()) TryRestore(r, false);
            return Records().Count > 0;
        }
    }

    /// <summary>The launcher closes: the ramps are put back and nothing is written again, whatever a worker still looks at.</summary>
    public void Stop()
    {
        lock (gate)
        {
            stopped = true;
            foreach (var r in Records()) TryRestore(r, true);
        }
    }

    /// <summary>
    /// While <paramref name="running"/>: asks every <see cref="LookEvery"/> (every <paramref name="step"/> when that is shorter) which window is in front, and looks after the game's ramp (<see cref="Tick"/>) when that changed and once per <paramref name="step"/> (the game's window moved, another program set a ramp),
    /// re-reading <paramref name="value"/> then, so that a slider moved in game shows; a step is counted in pauses, so a PC clock that is set back stops nothing; a value that cannot be read now is the last one read.
    /// Not <paramref name="windowed"/> (the game runs in its exclusive mode): nothing is looked at while it runs, but the end is handled the same way. The display's own ramp is back when the game has ended (the process is gone, a crash too); a restore that did not take is tried again every step
    /// (at <see cref="RetryEvery"/>) for <paramref name="after"/> (<see cref="AfterExit"/>) once the game has ended, and later at the next game's ticks, the next start and close.
    /// <paramref name="wait"/> is the pause between two looks (<see cref="Task.Delay(TimeSpan)"/>; a test's moves its clock).
    /// </summary>
    public static async Task KeepAsync(IGameWindow windows, Gamma gamma, Func<int?> value, int pid, Func<bool> running, TimeSpan step, TimeSpan? after = null, int? run = null, bool windowed = true, Func<TimeSpan, Task>? wait = null)
    {
        int? v = null;
        var mine = run ?? gamma.Begin();
        var look = windowed && LookEvery < step ? LookEvery : step;
        try
        {
            nint window = 0, front = 0;
            for (var since = step; running(); await (wait?.Invoke(look) ?? Task.Delay(look)))
            {
                if (!windowed) continue;
                var due = since >= step;
                since = due ? look : since + look;
                windows.Foreground(window, out var now); // next to nothing to ask: the window list and the ramp are only looked at again when the answer changed, or the step is over
                if (!due && now == front) continue;
                if (due) v = value() ?? v;
                window = windows.Find(pid);
                // the window in front that is remembered is the one of the answer acted on: it can change while the window list is read
                var foreground = windows.Foreground(window, out front);
                gamma.Tick(window, window != 0 && foreground == true, v);
            }
        }
        finally { gamma.Restore(mine); }
        await gamma.RetryAsync(mine, step, after);
    }

    /// <summary>At the launcher's start: puts back what a launcher that was killed left on a display. The first try is made before this returns; one that does not take is tried again as after a game's exit, until a game starts.</summary>
    public Task RecoverAsync(TimeSpan step, TimeSpan? after = null)
    {
        var mine = Begin();
        Restore(mine);
        return RetryAsync(mine, step, after);
    }

    async Task RetryAsync(int mine, TimeSpan step, TimeSpan? after)
    {
        // no caller needs its own thread back: the launcher's start calls this on the window's thread
        for (var until = DateTime.UtcNow + (after ?? AfterExit); Retry(mine) && DateTime.UtcNow < until;) await Task.Delay(step).ConfigureAwait(false);
    }

    public static readonly IDisplayRamp Win32 = new Win32Ramp();

    sealed class Win32Ramp : IDisplayRamp
    {
        const uint Nearest = 2; // MONITOR_DEFAULTTONEAREST
        static readonly nint PerMonitorV2 = -4; // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2: the window's place in physical pixels, whatever the launcher's own awareness

        public string? Display(nint window)
        {
            var before = SetThreadDpiAwarenessContext(PerMonitorV2);
            try
            {
                var info = new MonitorInfoEx { Size = (uint)Marshal.SizeOf<MonitorInfoEx>() };
                return GetMonitorInfo(MonitorFromWindow(window, Nearest), ref info) ? info.Device : null;
            }
            finally { if (before != 0) SetThreadDpiAwarenessContext(before); }
        }

        public ushort[]? Get(string display) => OnDisplay(display, dc => { var ramp = new ushort[3 * 256]; return GetDeviceGammaRamp(dc, ramp) ? ramp : null; });

        public bool Set(string display, ushort[] ramp) => OnDisplay(display, dc => SetDeviceGammaRamp(dc, ramp));

        // QueryDisplayConfig's active paths: a path is 72 bytes (source: adapter at 0, id at 8; target: adapter at 20, id at 28), a mode 64 bytes; both are only passed through.
        // True when any target of the display's source (a mirrored display has several) has advanced colour on, false when every one answered and none has, null when Windows did not answer
        public bool? AdvancedColor(string display)
        {
            const uint ActivePaths = 2; // QDC_ONLY_ACTIVE_PATHS
            const int PathBytes = 72, ModeBytes = 64, SourceName = 1, AdvancedColorInfo = 9, EnabledBit = 2; // DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME, ..._GET_ADVANCED_COLOR_INFO, advancedColorEnabled
            if (GetDisplayConfigBufferSizes(ActivePaths, out var paths, out var modes) != 0) return null;
            var pathBytes = new byte[paths * PathBytes];
            var modeBytes = new byte[modes * ModeBytes];
            if (QueryDisplayConfig(ActivePaths, ref paths, pathBytes, ref modes, modeBytes, 0) != 0) return null;
            var found = false;
            for (var i = 0; i < paths; i++)
            {
                var p = pathBytes.AsSpan(i * PathBytes);
                var source = new SourceNameInfo { Header = new(SourceName, (uint)Marshal.SizeOf<SourceNameInfo>(), BitConverter.ToUInt32(p), BitConverter.ToInt32(p[4..]), BitConverter.ToUInt32(p[8..])) };
                if (DisplayConfigGetDeviceInfo(ref source) != 0 || source.Name != display) continue;
                var color = new ColorInfo { Header = new(AdvancedColorInfo, (uint)Marshal.SizeOf<ColorInfo>(), BitConverter.ToUInt32(p[20..]), BitConverter.ToInt32(p[24..]), BitConverter.ToUInt32(p[28..])) };
                if (DisplayConfigGetDeviceInfo(ref color) != 0) return null;
                if ((color.Value & EnabledBit) != 0) return true;
                found = true;
            }
            return found ? false : null;
        }

        [StructLayout(LayoutKind.Sequential)] record struct InfoHeader(int Type, uint Size, uint AdapterLow, int AdapterHigh, uint Id);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct SourceNameInfo { public InfoHeader Header; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name; }
        [StructLayout(LayoutKind.Sequential)] struct ColorInfo { public InfoHeader Header; public uint Value, Encoding, BitsPerChannel; }

        [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
        [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint paths, byte[] pathInfo, ref uint modes, byte[] modeInfo, nint topology);
        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] static extern int DisplayConfigGetDeviceInfo(ref SourceNameInfo info);
        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] static extern int DisplayConfigGetDeviceInfo(ref ColorInfo info);

        static T? OnDisplay<T>(string display, Func<nint, T> f)
        {
            var dc = CreateDC("DISPLAY", display, null, 0);
            if (dc == 0) return default;
            try { return f(dc); }
            finally { DeleteDC(dc); }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct MonitorInfoEx
        {
            public uint Size;
            public int Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        }

        [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint window, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")] static extern bool GetMonitorInfo(nint monitor, ref MonitorInfoEx info);
        [DllImport("user32.dll")] static extern nint SetThreadDpiAwarenessContext(nint context);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateDCW")] static extern nint CreateDC(string driver, string device, string? output, nint init);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
        [DllImport("gdi32.dll")] static extern bool GetDeviceGammaRamp(nint dc, [Out] ushort[] ramp);
        [DllImport("gdi32.dll")] static extern bool SetDeviceGammaRamp(nint dc, [In] ushort[] ramp);
    }
}
