using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO.Compression;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Resurgence.Services;

namespace Resurgence.Launcher;

/// <summary>Builds the problem report zip (docs/launcher.md, "Report a problem"): what the game wrote, its settings, the Windows crash events, what runs beside it and the launcher's last starts.
/// Nothing that carries a sign-in goes in, except the crash dump: <c>jwt.json</c> is never read and every line of every text that looks like a credential is replaced (<see cref="Scrub"/>); the crash dump is the one file that is not cleaned (it is memory of the game; the hang record's dump, <see cref="HangWatch"/>, was cleaned by its writer). A file that is missing or locked is
/// listed in <see cref="ProblemReport.Missing"/>, never an error. The probes are delegates (the default is this PC) so that a test needs no Windows. Never read: the Steam sign-in, the hosts file, the launcher's session (session.dat), jwt.json.</summary>
/// <param name="install">The game's install; null: no game folder to read.</param>
/// <param name="settingsFiles">The game's settings files (the graphics and options files in %APPDATA%).</param>
/// <param name="outFolder">Where the zip is written; default a folder in the temp folder.</param>
/// <param name="processes">Names of the running processes (without .exe).</param>
/// <param name="antivirus">Antivirus products as Windows reports them.</param>
/// <param name="gpu">Graphics card, driver and screen lines.</param>
/// <param name="events">Application events of the last 7 days (errors, Windows Error Reporting, hangs) naming one of the exes (the game's, the launcher's, WebView2's: the names passed), each one formatted.</param>
/// <param name="installChecks">The install check's results (docs/launcher.md#the-install-check): they go into system.txt and report.json.</param>
/// <param name="popups">The newest Application Popup events (System log, id 26) naming the exe, each one formatted; default this PC's. Read only after a run that ended with STATUS_ENTRYPOINT_NOT_FOUND or STATUS_DLL_NOT_FOUND.</param>
/// <param name="cleanDlls">The DLLs of a clean install by name (docs/launcher.md#the-install-check); default <see cref="CleanDlls.Files"/>.</param>
/// <param name="dumps">Crash dump files that may be the game exe's, by its file name (the default looks where Windows writes them); the newest one written after the start of the last run and of the process that run started (#1812: <see cref="GameRun.Pid"/>; not the browser helper's, see <paramref name="faults"/>; a full-memory .hdmp gives way to a .dmp or .mdmp of the same crash) that opens and, compressed, fits the report limit goes into the zip.</param>
/// <param name="launcherLog">The launcher's own log (<see cref="LauncherLog"/>); it and its older copy <c>launcher.1.log</c> go into the zip, and the dump of a hung game next to it when it is of the latest game (<see cref="HangDump"/>). Null: none.</param>
/// <param name="connection">The connection of the next start (<see cref="DirectMode.Describe"/>): its mode, why, the name the server announced and the exe's SHA-256 go into system.txt and report.json (the SHA-256 into report.json only: the line scrub would remove it). Null: none.</param>
/// <param name="clockOffset">This PC's clock minus the server's (<see cref="ServerClock.Offset"/>), a line in system.txt (null from it: not measured). Null: no line.</param>
/// <param name="movedFiles">The newest backup of files the launcher moved out of the game folder and did not put back (<see cref="GameFolderMods.Newest"/>): when and their names, one line in system.txt. Null, or none: no line.</param>
/// <param name="faults">The Application Error and Windows Error Reporting events naming one of the exes, as read (<see cref="WinEvent"/>), whose process id and fault offset name a dump; default this PC's. Without them every dump counts as the game's.</param>
/// <param name="webView2">The installed WebView2 Runtime's version (<c>CoreWebView2Environment.GetAvailableBrowserVersionString</c>, which throws when none is installed), one line in system.txt (<c>unknown</c> when it throws, then listed as missing). Null: no line.</param>
/// <param name="clientCopies">The running copies of the game exe (<see cref="ClientCopies.Read"/> for the exe, with the overlay modules each holds), listed in system.txt: kind (<c>--type=</c> of a browser helper), parent, start, session, window, whether it is already exiting, command line (#1552). Null: no section.</param>
/// <param name="renderer">The Vulkan renderer (DXVK, #1637) as the launcher decided it for the last start, or what the setting says before one (<see cref="Dxvk.Describe"/>): on, off or native or the fallback with its reason, and the Vulkan device and API version; a line in system.txt and <c>renderer</c> in report.json. Null: no line.</param>
/// <param name="dxvkLogs">DXVK's log folder (<see cref="Dxvk.Logs"/>): its <c>*.log</c> files go into the zip as <c>dxvk/</c> (a game that dies in DXVK leaves its reason there, #1663); the shader cache next to them never does. Null: none.</param>
/// <param name="launcherSettings">The launcher's own settings (<see cref="Prefs"/>, #1683): an allowlist of fields goes into system.txt as the "Launcher settings:" block. Null from it: no launcher.json, one line `none saved`; it throws: one line `unknown`, listed as missing. Null function: no block.</param>
/// <param name="contentFolder">The content folder, whose archives the game opens like its own: the sector size of its drive is one line in system.txt, after the one of the game's drive (#2616). Null: no line.</param>
/// <param name="sectorSize">The sector size of the drive a path lies on (<see cref="DriveSectors.Size"/>, the default); null from it: unknown.</param>
public sealed class Diagnostics(Func<GameInstall?> install, IReadOnlyList<string> settingsFiles, string version, Func<IReadOnlyList<GameRun>> runs, string? outFolder = null,
    Func<IEnumerable<string>>? processes = null, Func<IEnumerable<string>>? antivirus = null, Func<IEnumerable<string>>? gpu = null, Func<IReadOnlyList<string>, IEnumerable<string>>? events = null, Func<IReadOnlyList<InstallCheck>>? installChecks = null,
    Func<string, IEnumerable<string>>? dumps = null, Func<string, IEnumerable<string>>? popups = null, IReadOnlyDictionary<string, (long Size, string Sha256)>? cleanDlls = null, string? launcherLog = null, Func<Connection?>? connection = null,
    Func<TimeSpan?>? clockOffset = null, Func<MovedFiles?>? movedFiles = null, Func<IReadOnlyList<string>, IEnumerable<Diagnostics.WinEvent>>? faults = null, Func<string?>? webView2 = null, Func<string, IReadOnlyList<ClientCopy>>? clientCopies = null,
    Func<string?>? renderer = null, string? dxvkLogs = null, Func<Prefs?>? launcherSettings = null, string? contentFolder = null, Func<string, int?>? sectorSize = null, Func<string?>? closedPart = null)
{
    public const long Limit = 5 * 1024 * 1024;
    const int LogBytes = 2 * 1024 * 1024, NetLogs = 5, EventDays = 7, EventsMax = 20, EventChars = 2000;
    const int DumpTries = 3;
    static readonly TimeSpan WmiTimeout = TimeSpan.FromSeconds(10);
    const string Removed = "[line removed: it may hold a credential]";

    /// <summary>Game launchers, boosters and overlays that hook into or squeeze games; running ones are named in system.txt. Data: a new one is a new line.</summary>
    static readonly (string Process, string Name)[] Troublemakers =
    [
        ("RazerCortex", "Razer Cortex"), ("Razer Cortex", "Razer Cortex"), ("WiseGameBooster", "Wise Game Booster"), ("GameFire", "Game Fire"), ("ProcessLasso", "Process Lasso"),
        ("MSIAfterburner", "MSI Afterburner"), ("RTSS", "RivaTuner Statistics Server"), ("RTSSHooksLoader64", "RivaTuner Statistics Server"),
        ("GameBar", "Xbox Game Bar"), ("GameBarFTServer", "Xbox Game Bar"), ("NVIDIA Overlay", "NVIDIA overlay"), ("NVIDIA Share", "NVIDIA overlay"),
        ("RadeonSoftware", "AMD Radeon software"), ("Overwolf", "Overwolf"), ("OverwolfBrowser", "Overwolf"), ("Discord", "Discord (overlay)"),
        ("obs64", "OBS Studio"), ("bdcam", "Bandicam"), ("Fraps", "Fraps"), ("Medal", "Medal"), ("wallpaper64", "Wallpaper Engine"), ("wallpaper32", "Wallpaper Engine"),
        ("GameOverlayUI", "Steam overlay"), ("ReShade", "ReShade"), ("AutoHotkey", "AutoHotkey"), ("MsiDragonCenter", "MSI Center"), ("ArmouryCrate.Service", "ASUS Armoury Crate"),
    ];

    /// <summary>A line that looks like it carries a credential (a JWT, a token, cookie, bearer or authorization header, or a run of 32 or more hex digits such as the game's session id and refresh token) is replaced as a whole.</summary>
    static readonly Regex Secret = new(@"eyJ[\w-]{8,}\.[\w-]{8,}|token|cookie|bearer|authorization|\bjwt\b|secret|password|[0-9a-f]{32,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The profile folder name in <c>C:\Users\name</c> or <c>\\share\Users\name</c> (either slash): up to the next slash, or, at the end of the path, up to a space or punctuation.</summary>
    static readonly Regex ProfileName = new(@"(?<=[\\/]Users[\\/])(?:[^\\/:*?""<>|\r\n]+(?=[\\/])|[^\s\\/:*?""<>|,;()'\[\]]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex? Own = OwnNames(Environment.UserName, Environment.GetEnvironmentVariable("USERPROFILE") ?? "");

    /// <summary>The account name and the profile path, each also as the Latin-1 reading of its UTF-8 bytes (one-byte logs are read as Latin-1, so a non-ASCII name shows up that way).</summary>
    internal static Regex? OwnNames(string userName, string profile)
    {
        static IEnumerable<string> Forms(string v) => v.Length == 0 ? [] : [v, Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(v))];
        profile = profile.TrimEnd('\\', '/');
        var parts = Forms(userName).Select(n => $@"(?<!\w){Regex.Escape(n)}(?!\w)")
            .Concat(profile.Length > 3 ? Forms(profile).Select(p => Regex.Escape(p) + @"(?![\w])") : []).Distinct().ToList();
        return parts.Count == 0 ? null : new(string.Join('|', parts), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>Replaces credential lines as a whole, then the Windows user name (profile folder in a path, the profile path, the account name) by <c>&lt;user&gt;</c>, keeping the rest of the line.</summary>
    public static string Scrub(string text) => Scrub(text, Own);

    /// <summary>A name becomes <c>&lt;user&gt;</c>, a profile path keeps all but its last folder.</summary>
    static string OwnReplacement(Match m) => m.Value.LastIndexOfAny(['\\', '/']) is >= 0 and var i ? m.Value[..(i + 1)] + "<user>" : "<user>";

    /// <summary>The player's own name and profile path first (they may hold spaces), then any other profile folder.</summary>
    internal static string Scrub(string text, Regex? own) => string.Join('\n', text.Split('\n').Select(l => Secret.IsMatch(l) ? Removed : Names(l, own)));

    static string Names(string line, Regex? own) => ProfileName.Replace(own?.Replace(line, OwnReplacement) ?? line, "<user>");

    /// <summary>Only the user-name half of <see cref="Scrub(string)"/>, for a text that is no free text: a stack trace the runtime wrote (<see cref="LauncherLog"/>), whose frames name code (a method with a Token parameter must stay) and paths.</summary>
    internal static string ScrubNames(string text) => string.Join('\n', text.Split('\n').Select(l => Names(l, Own)));

    /// <summary>Builds the zip; never throws for what it reads. ponytail: a zip over <see cref="Limit"/> is rebuilt with each file cut to a quarter (the dump cannot be cut, only compressed), until it fits; when even the shortest logs do not fit with the newest crash dump, with the next one, then without one.</summary>
    public ProblemReport Build(string trigger)
    {
        var missing = new List<string>();
        var exe = install() is { } g ? Path.GetFileName(g.ClientExe) : null;
        var checks = installChecks is null ? null : Try(() => installChecks(), missing, "install checks");
        var history = Try(() => runs(), missing, "runs.json") ?? [];
        var link = connection is null ? null : Try(() => connection()!, missing, "connection");
        var system = SystemText(missing, exe, checks, link);
        var events = EventsText(missing, exe, history.Count > 0 ? history[^1].ExitCode : null);
        var run = JsonSerializer.Serialize(history, RunHistory.Json);
        Func<string, string, string> left = (dump, _) => dump; // no game exe, no dumps
        var candidates = exe is null ? [] : Dumps(missing, exe, history.Count > 0 ? history[^1] : null, out left);
        var hang = HangDump(missing, trigger, history.Count > 0 ? history[^1] : null);
        // a dump is worth more than long log tails: the logs shrink first, and a dump gives way only when it does not fit with the shortest
        ProblemReport Fit(string? dump)
        {
            for (var cap = LogBytes; ; cap /= 4)
            {
                var r = Zip(trigger, cap, new(missing), system, events, run, checks, link, dump, hang);
                if (r.Bytes <= Limit || cap < 4096 || dump is not null && !r.Files.Contains($"game/{Path.GetFileName(dump)}")) return r;
            }
        }
        // the hang's dump first: it is what a hung run is reported for, a crash dump takes the room it leaves
        if (hang is not null)
        {
            var r = Fit(null);
            var fits = r.Bytes <= Limit;
            if (!r.Files.Contains(HangEntry) || !fits)
            {
                missing.Add($"{HangEntry} ({(fits ? "it could not be read" : "the report would be over the size limit")})");
                hang = null;
            }
        }
        // the newest dump first; one that would push the zip over the limit gives way to the next, then to none
        foreach (var dump in candidates)
        {
            var r = Fit(dump);
            if (!r.Files.Contains($"game/{Path.GetFileName(dump)}")) missing.Add(left(dump, "it could not be read")); // the next one
            else if (r.Bytes <= Limit) return r;
            else missing.Add(left(dump, "the report would be over the size limit"));
        }
        return Fit(null);
    }

    const string HangEntry = "game/hang.dmp";

    /// <summary>Whether the report's zip holds the hang dump.</summary>
    internal static bool HoldsHangDump(ProblemReport report) => report.Files.Contains(HangEntry);

    /// <summary>The same report with the hang dump taken out of its zip.</summary>
    internal static ProblemReport LeaveOutHangDump(ProblemReport report)
    {
        using (var zip = ZipFile.Open(report.Path, ZipArchiveMode.Update))
        {
            zip.GetEntry(HangEntry)?.Delete();
            // report.json lists the zip's files
            if (zip.GetEntry("report.json") is { } about)
            {
                JsonNode json;
                using (var read = about.Open()) json = JsonNode.Parse(read)!;
                if (json["files"] is JsonArray files && files.FirstOrDefault(f => (string?)f == HangEntry) is { } listed) files.Remove(listed);
                about.Delete();
                using var write = zip.CreateEntry("report.json", CompressionLevel.Optimal).Open();
                JsonSerializer.Serialize(write, json, RunHistory.Json);
            }
        }
        return report with { Files = [.. report.Files.Where(f => f != HangEntry)], Bytes = new FileInfo(report.Path).Length };
    }

    /// <summary>The one place that decides which reports the hang dump leaves the PC with. Those the player sends or saves himself (the page's dialog says so before it sends, <c>Report.Info</c>; the window menu asks first, <c>Report.HangAsk</c>). Automatic ones when he allowed them knowing that (<see cref="Prefs.ReportTextVersion"/>) and did not leave the dump out; none about a start that never ran (<c>patch</c>).</summary>
    bool SendsHangDump(string trigger)
    {
        if (trigger == "manual") return true;
        if (trigger == "patch") return false;
        try { return launcherSettings?.Invoke() is { ReportConsent: "auto", ReportWithoutDump: false, ReportText: >= Prefs.ReportTextVersion }; }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }

    /// <summary>The dump the hang record left next to the launcher's log, when it is of the latest game: of <paramref name="last"/>'s own process, or written after that run ended (a game that still hangs, or one whose end nobody watched).
    /// Which reports take it: <see cref="SendsHangDump"/>.</summary>
    string? HangDump(List<string> missing, string trigger, GameRun? last)
    {
        if (launcherLog is null || !SendsHangDump(trigger)) return null;
        return Try(() => HangWatch.Dumps(Path.GetDirectoryName(launcherLog)!).Where(d =>
        {
            var written = File.GetLastWriteTimeUtc(d.Path);
            return last is null || written >= (last.Start + last.Ran).UtcDateTime || written >= last.Start.UtcDateTime && (last.Pid is null || last.Pid == d.Pid);
        }).Select(d => d.Path).Take(1).ToList(), missing, HangEntry)?.FirstOrDefault();
    }

    /// <summary>The game exe's crash dumps of the last run's own process (<see cref="Mine"/>: an older one belongs to another crash, one of another launcher's game or of a game nobody here started to another process; no run, no dump), newest first, at most <see cref="DumpTries"/>; one that is gone is listed in <c>missing</c> and skipped, and so is the dump of a
    /// browser helper's quit cleanup (<see cref="HelperExit"/>), found by the process id in the dump's name and the game's Application Error event of this run with that id; never throws. The Windows log is read only when there is a dump to judge.
    /// <paramref name="left"/> words a dump that is left out, with the fault offset and process id when known. A full-memory <c>.hdmp</c> gives way to a <c>.dmp</c> or <c>.mdmp</c> of the same crash (the same folder).</summary>
    List<string> Dumps(List<string> missing, string exe, GameRun? last, out Func<string, string, string> left)
    {
        var fault = new Dictionary<int, (string Offset, bool Helper)>(); // process id -> the fault of this run's process
        left = (dump, reason) =>
        {
            var pid = DumpPid(dump);
            var offset = pid is { } p && fault.TryGetValue(p, out var f) ? f.Offset : null;
            return $"game/{Path.GetFileName(dump)} ({reason}{(offset is null ? "" : $", fault offset {offset}")}{(pid is null ? "" : $", process id {pid}")})";
        };
        if (last is null) return [];
        var since = last.Start;
        var self = left;
        return Try(() =>
        {
            var listed = (dumps ?? FindDumps)(exe).Where(File.Exists).Where(f => Mine(f, last)).OrderByDescending(File.GetLastWriteTimeUtc).ToList();
            if (listed.Count == 0) return new List<string>();
            // Application Error (1000): the exe at 0, the fault offset at 7 and the process id at 8, which the reader gives as a number; newest first, so the first one of an id is the newest. Windows reuses ids: only this exe, since this run
            string[] names = [exe, .. OwnExes];
            foreach (var e in Try(() => (faults ?? ReadFaults)(names).Where(e => e.Id == 1000 && e.Values.Count > 8 && string.Equals(e.Values[0], exe, StringComparison.OrdinalIgnoreCase) && e.Time is { } t && t >= since).ToList(), missing, "crash events") ?? [])
                if (int.TryParse(e.Values[8], NumberStyles.None, CultureInfo.InvariantCulture, out var id)) fault.TryAdd(id, (e.Values[7] ?? "", HelperExit(e, names)));
            var found = new List<string>();
            foreach (var f in listed)
            {
                try { _ = new FileInfo(f).Length; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { missing.Add(self(f, "it is gone")); continue; } // gone since it was listed
                // ponytail: for a run with a pid only the main process's dump gets here, so this filter serves the older records without one; drop it once they are gone
                if (DumpPid(f) is { } p && fault.TryGetValue(p, out var x) && x.Helper) missing.Add(self(f, "the browser helper's quit, not the crash"));
                else found.Add(f);
            }
            static bool Heap(string f) => Path.GetExtension(f).Equals(".hdmp", StringComparison.OrdinalIgnoreCase);
            return found.Where(f => !Heap(f) || !found.Any(o => !Heap(o) && Path.GetDirectoryName(o) == Path.GetDirectoryName(f))).Take(DumpTries).ToList();
        }, missing, "crash dump") ?? [];
    }

    /// <summary>
    /// Whether the dump can be of the game that <paramref name="run"/> started (#1812): written after its start and, when the run kept its process id (<see cref="GameRun.Pid"/>), of that process: a dump of another id, which another launcher's or a hand-started game left, is not.
    /// A dump that names no process (WER's report folders) counts only when it was written within <see cref="DumpAfterEnd"/> of the run's end: one game runs at a time (<see cref="GameStartLock"/>), so a crash in that time is this run's.
    /// </summary>
    static bool Mine(string dump, GameRun run)
    {
        var written = File.GetLastWriteTimeUtc(dump);
        if (written < run.Start.UtcDateTime) return false;
        if (run.Pid is not { } pid) return true;
        return DumpPid(dump) is { } named ? named == pid : written <= run.Start.UtcDateTime + run.Ran + DumpAfterEnd;
    }

    /// <summary>How long after a run's end a crash dump that names no process still counts as the run's: Windows writes it in the seconds after the crash.</summary>
    static readonly TimeSpan DumpAfterEnd = TimeSpan.FromMinutes(2);

    /// <summary>The process id in a dump's name, <c>&lt;exe&gt;.&lt;id&gt;.dmp</c> (WER's report folders name none).</summary>
    static int? DumpPid(string dump) => Regex.Match(Path.GetFileName(dump), @"\.(\d{1,9})\.dmp$", RegexOptions.IgnoreCase) is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;

    /// <summary>Where Windows keeps the dumps of a crashed program: the LocalDumps folder (the default <c>%LOCALAPPDATA%\CrashDumps</c> or the one the registry names, for all programs or for the exe) as <c>&lt;exe&gt;.&lt;id&gt;.dmp</c>, and the
    /// report folders of Windows Error Reporting (<c>ReportArchive</c> and <c>ReportQueue</c>, in <c>ProgramData</c> and the user's profile) named after the exe. A folder that cannot be read is skipped, the others are still read.</summary>
    internal static IEnumerable<string> FindDumps(string exe)
    {
        var found = new List<string>();
        static void Each(Action read) { try { read(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException) { } }
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var folders = new List<string> { Path.Combine(local, "CrashDumps") };
        const string Key = @"SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps";
        foreach (var path in new[] { Key, Key + "\\" + exe })
            Each(() =>
            {
                using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path);
                if (k?.GetValue("DumpFolder") is string d) folders.Add(Environment.ExpandEnvironmentVariables(d));
            });
        foreach (var folder in folders) Each(() => found.AddRange(Directory.EnumerateFiles(folder, exe + ".*.dmp")));
        var wer = new[] { Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.LocalApplicationData }.Select(s => Path.Combine(Environment.GetFolderPath(s), "Microsoft", "Windows", "WER"));
        foreach (var root in wer)
            foreach (var kind in new[] { "ReportArchive", "ReportQueue" })
                Each(() =>
                {
                    foreach (var report in Directory.EnumerateDirectories(Path.Combine(root, kind), $"*_{exe}_*"))
                        Each(() => found.AddRange(Directory.EnumerateFiles(report).Where(p => Path.GetExtension(p) is ".dmp" or ".mdmp" or ".hdmp")));
                });
        return found;
    }

    ProblemReport Zip(string trigger, int cap, List<string> missing, string system, string events, string runsJson, IReadOnlyList<InstallCheck>? checks, Connection? link, string? dump, string? hang)
    {
        var files = new List<string>();
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            void Add(string name, string text, Encoding enc, bool scrub = true)
            {
                using var s = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                s.Write(enc.GetBytes(scrub ? Scrub(text) : text));
                if (!files.Contains(name)) files.Add(name);
            }
            void AddFile(string name, string path, Func<string?>? alternate = null)
            {
                // a file the tidy holds for a moment is tried again; the other place only when the file is gone (never an older file of the same name), and tried again the same way
                (string Text, Encoding Encoding)? Held(string p)
                {
                    var r = Tail(p, cap);
                    for (var tries = 0; r is null && tries < 5 && File.Exists(p); tries++) { Thread.Sleep(100); r = Tail(p, cap); }
                    return r;
                }
                var read = alternate is null ? Tail(path, cap) : Held(path);
                if (read is null && alternate is not null && !File.Exists(path) && alternate() is { } other) read = Held(other);
                if (read is not null) Add(name, read.Value.Text, read.Value.Encoding);
                else missing.Add(name);
            }

            Add("system.txt", system, Encoding.UTF8);
            Add("events.txt", events, Encoding.UTF8);
            Add("runs.json", runsJson, Encoding.UTF8);
            if (launcherLog is not null)
            {
                AddFile("launcher.log", launcherLog);
                if (File.Exists(LauncherLog.OlderOf(launcherLog))) AddFile("launcher.1.log", LauncherLog.OlderOf(launcherLog));
            }
            if (install() is { } g && Path.GetDirectoryName(g.ClientExe) is { } folder && Directory.Exists(folder))
            {
                AddFile("game/debug.log", Path.Combine(folder, "debug.log"));
                AddFile("game/console.log", Path.Combine(folder, "console.log"));
                AddFile("game/cef.log", Path.Combine(folder, "cef.log"));
                AddFile("game/.sentry-native/last_crash", Path.Combine(folder, ".sentry-native", "last_crash"));
                // netlogs carry tokens: only through the line scrub, and only the newest (the current run's is in the root, the others in logs\)
                // one name once; a file the tidy moves while the report is built is read at its other place
                var logs = Try(() => GameLog.NetLogs(folder).Take(NetLogs).ToList(), missing, "game/*.netlog") ?? [];
                if (logs.Count == 0 && !missing.Contains("game/*.netlog")) missing.Add("game/*.netlog");
                foreach (var f in logs) AddFile("game/" + f.Name, f.FullName, () => GameLog.Alternate(folder, f));
            }
            else missing.Add("game folder");
            // the player's own text, through the line scrub (a path holds the Windows user name); the shader cache in the same folder is binary and large: only *.log
            if (dxvkLogs is not null && Directory.Exists(dxvkLogs))
                foreach (var f in Try(() => Directory.EnumerateFiles(dxvkLogs, "*.log").OrderByDescending(File.GetLastWriteTimeUtc).Take(NetLogs).ToList(), missing, "dxvk/*.log") ?? [])
                    AddFile("dxvk/" + Path.GetFileName(f), f);
            foreach (var f in settingsFiles) AddFile("settings/" + Path.GetFileName(f), f);
            void AddDump(string name, string path)
            {
                try
                {
                    using var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var s = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                    // a dump of dozens of MiB is compressed only as far as the limit: past it the zip is over anyway (Build drops it), so the rest is never read
                    var buf = new byte[81920];
                    for (int n; ms.Length <= Limit && (n = src.Read(buf)) > 0;) s.Write(buf, 0, n);
                    files.Add(name);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { missing.Add(name); }
            }
            if (hang is not null) AddDump(HangEntry, hang);
            if (dump is not null) AddDump("game/" + Path.GetFileName(dump), dump);
            files.Add("report.json");
            // JSON is scrubbed by value, not by line (a replaced line is no longer JSON; a name with a non-ASCII letter next to a word such as jwt is escaped into a boundary by the serializer)
            Add("report.json", JsonSerializer.Serialize(new { trigger, created = DateTimeOffset.UtcNow, launcher = version, connection = link?.Mode, connection_why = link?.Why, direct_host = link?.Host, exe_sha256 = link?.ExeSha256, renderer = RendererText(missing) is { } render ? Scrub(render) : null, files = files.Select(Scrub), missing = missing.Select(Scrub), checks = checks?.Select(c => c with { Args = c.Args?.ToDictionary(a => a.Key, a => Scrub(a.Value)) }) }, RunHistory.Json), Encoding.UTF8, scrub: false);
        }
        var folderOut = outFolder ?? LauncherProfile.Current.ReportFolder;
        try
        {
            Directory.CreateDirectory(folderOut);
            // the older ones are the player's already saved or sent; one a dialog may still hold (written in the last 10 minutes) stays, and every build has its own name
            // and at most the newest 3 are kept
            var cutoff = DateTime.UtcNow.AddMinutes(-10);
            foreach (var old in (Try(() => Directory.GetFiles(folderOut, "hunter-resurgence-report-*.zip"), [], "") ?? []).OrderByDescending(f => File.GetLastWriteTimeUtc(f)).Select((f, n) => (f, n)).Where(x => x.n >= 3 || File.GetLastWriteTimeUtc(x.f) < cutoff))
                Try(() => { File.Delete(old.f); return old.f; }, [], "");
            var path = Path.Combine(folderOut, $"hunter-resurgence-report-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.zip");
            File.WriteAllBytes(path, ms.ToArray());
            return new(path, files, missing, ms.Length, trigger);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // no place for the zip (the temp folder is full, locked or not allowed): a report without a file, which Send and Save refuse (ProblemReporter)
            return new("", files, [.. missing, "report zip"], 0, trigger);
        }
    }

    /// <summary>The last <paramref name="cap"/> bytes of a file (from the start of a line), read although the game still writes it, and the encoding to write it back with: Latin-1 keeps every byte of a one-byte
    /// text, a UTF-16 text (a byte order mark, or the zero bytes of mostly ASCII text) is decoded so that the scrub sees its lines, and goes into the zip as UTF-8. Null when it is missing or locked.</summary>
    static (string Text, Encoding Encoding)? Tail(string path, int cap)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = f.Length; // the game may still write: one size for the whole read
            var head = new byte[(int)Math.Min(length, 4096)];
            f.ReadExactly(head);
            var utf16 = Utf16Of(head);
            var n = Math.Min(length, cap);
            var start = length - n;
            if (utf16 is not null) // whole characters, counted from the start of the file
            {
                start += start % 2;
                n = (length - start) & ~1L;
            }
            var buf = new byte[n];
            f.Seek(start, SeekOrigin.Begin);
            f.ReadExactly(buf);
            var text = (utf16 ?? Encoding.Latin1).GetString(buf);
            if (start == 0 && text.StartsWith('\uFEFF')) text = text[1..];
            if (start > 0 && text.IndexOf('\n') is >= 0 and var i) text = text[(i + 1)..];
            return (text, utf16 is null ? Encoding.Latin1 : Encoding.UTF8);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>UTF-16 by its byte order mark, or by a quarter or more of the first bytes being zero, nearly all of them at even or all at odd places (ASCII text in UTF-16 is half zeros on one side); null for a one-byte text, also one that starts with zeros.</summary>
    static Encoding? Utf16Of(byte[] head)
    {
        if (head is [255, 254, ..]) return Encoding.Unicode;
        if (head is [254, 255, ..]) return Encoding.BigEndianUnicode;
        int even = 0, odd = 0;
        for (var i = 0; i < head.Length; i++)
            if (head[i] == 0) { if (i % 2 == 0) even++; else odd++; }
        return head.Length >= 4 && even + odd >= head.Length / 4 && Math.Min(even, odd) * 8 < Math.Max(even, odd) ? odd >= even ? Encoding.Unicode : Encoding.BigEndianUnicode : null;
    }

    string? RendererText(List<string> missing) => renderer is null ? null : Try(() => renderer()!, missing, "renderer");
    static string[] Archives(string exe) => Path.Combine(Path.GetDirectoryName(exe)!, "archives") is var folder && Directory.Exists(folder) ? Directory.GetFiles(folder) : [];

    string SystemText(List<string> missing, string? exe, IReadOnlyList<InstallCheck>? checks, Connection? link)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Launcher: {version}");
        sb.AppendLine($"Windows: {RuntimeInformation.OSDescription} ({Environment.OSVersion.Version})");
        sb.AppendLine($"Windows language: {CultureInfo.InstalledUICulture.Name}");
        if (webView2 is not null) sb.AppendLine("WebView2: " + (Try(webView2, missing, "WebView2 version") ?? "unknown"));
        foreach (var line in Try(() => (gpu ?? Gpu)().ToList(), missing, "graphics card") ?? []) sb.AppendLine(line);
        var av = Try(() => (antivirus ?? Antivirus)().Distinct().ToList(), missing, "antivirus");
        sb.AppendLine(av is null ? "Antivirus: unknown" : av.Count == 0 ? "Antivirus: none reported" : "Antivirus: " + string.Join(", ", av));
        var running = Try(() => (processes ?? Processes)().ToHashSet(StringComparer.OrdinalIgnoreCase), missing, "running programs");
        var names = running is null ? [] : Troublemakers.Where(t => running.Contains(t.Process)).Select(t => $"{t.Name} ({t.Process})").Distinct().ToList();
        sb.AppendLine(running is null ? "Boosters and overlays: unknown" : names.Count == 0 ? "Boosters and overlays: none running" : "Boosters and overlays running: " + string.Join(", ", names));
        // a player may have linked the archives to another drive than the exe's: then both are named
        if (install()?.ClientExe is { } client)
            sb.AppendLine("Sector size of the game's drive: " + (Try(() => DriveSectors.Text([client, .. Archives(client)], sectorSize), missing, "sector size") ?? "unknown"));
        if (contentFolder is not null)
            sb.AppendLine("Sector size of the content folder's drive: " + (Try(() => DriveSectors.Text([contentFolder], sectorSize), missing, "sector size") ?? "unknown"));
        if (exe is not null && clientCopies is not null && Try(() => clientCopies(exe), missing, "game copies") is { } copies)
        {
            sb.AppendLine(copies.Count == 0 ? "Copies of the game running: none" : $"Copies of the game running: {copies.Count}");
            foreach (var line in copies.SelectMany(ClientCopies.Lines)) sb.AppendLine(line);
        }
        if (checks is not null)
        {
            sb.AppendLine("Install checks:");
            foreach (var c in checks) sb.AppendLine($"  {c.Id}: {c.Level} {c.Text}" + (c.Args is { Count: > 0 } a ? " (" + string.Join(", ", a.Select(kv => $"{kv.Key}={kv.Value}")) + ")" : ""));
        }
        if (link is not null) sb.AppendLine($"Connection of the next start: {link.Mode} ({link.Why}), announced host: {link.Host ?? "none"}");
        if (RendererText(missing) is { } render) sb.AppendLine("Vulkan renderer (DXVK): " + render);
        if (closedPart?.Invoke() is { } closed) sb.AppendLine("Closed fixes part: " + closed);
        if (clockOffset is not null)
            sb.AppendLine("PC clock minus the server's: " + (Try(() => clockOffset() is { } o ? $"{Math.Round(o.TotalSeconds):+0;-0;0} s" : "not measured", missing, "clock offset") ?? "unknown"));
        foreach (var line in DllLines(missing, checks)) sb.AppendLine(line);
        if (movedFiles is not null && Try(() => movedFiles() is { } m ? $"Files moved out of the game folder by the launcher on {m.At.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture)}, not put back: {string.Join(", ", m.Names)}" : "", missing, "moved files") is { Length: > 0 } moved)
            sb.AppendLine(moved);
        foreach (var line in SettingsLines(missing)) sb.AppendLine(line);
        return sb.ToString();
    }

    /// <summary>The launcher settings block of system.txt: an allowlist of <see cref="Prefs"/> fields in a fixed order, by their <c>launcher.json</c> names (a field added to <see cref="Prefs"/> is not sent until it is added here on purpose; the screen position and the announced name, which report.json has, are left out). Null from the call: no launcher.json.</summary>
    IEnumerable<string> SettingsLines(List<string> missing)
    {
        if (launcherSettings is null) return [];
        Prefs? p;
        try { p = launcherSettings(); }
        catch (Exception) { missing.Add("launcher settings"); return ["Launcher settings: unknown"]; }
        if (p is null) return ["Launcher settings: none saved"];
        static string Text(string? v) => string.IsNullOrEmpty(v) ? "none" : v.ReplaceLineEndings(" "); // one line per field: a value cannot add fields
        static string Flag(bool v) => v ? "true" : "false";
        return ["Launcher settings:",
            $"  language: {Text(p.Language)}", $"  game_language: {Text(p.GameLanguage)}", $"  host_language: {Text(p.HostLanguage)}",
            $"  start_with_steam: {Flag(p.StartWithSteam)}", $"  minimize_while_running: {Flag(p.MinimizeWhileRunning)}",
            $"  dxvk_opt_in: {Flag(p.Dxvk)}", $"  dxvk_fallback: {Text(p.DxvkFallback)}", $"  dxvk_written: {(p.DxvkWritten is null ? "not set" : "set")}", $"  card_lost: {Text(p.CardLost)}",
            $"  display_mode: {Text(p.DisplayModeText)}", $"  disable_gpu: {Flag(p.DisableGpu)}", $"  compression: {Flag(p.Compression)}", $"  skip_patches: {Text(string.Join(", ", p.SkipPatches))}",
            $"  game_settings_saved: {Flag(p.GameSettingsSaved)}", $"  report_consent: {Text(p.ReportConsent)}", $"  report_text: {p.ReportText}", $"  report_without_dump: {Flag(p.ReportWithoutDump)}",
            $"  mods_answer: {Text(p.ModsAnswer)}", $"  mods_ignored: {Text(p.ModsIgnored)}",
            $"  steam_option_set: {Text(p.SteamOptionSet)}", $"  steam_option_never: {Flag(p.SteamOptionNever)}",
            $"  steam_option_asked: {(p.SteamOptionAsked is { } a ? a.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "never")}",
            $"  game_folder: {Text(p.GameFolder)}",
            $"  last_start: {(p.LastStart is { } s ? $"reserve {s.Reserve}, start {s.Start}, hour {s.Hour}" : "none")}"];
    }

    /// <summary>The executables whose crashes go into events.txt besides the game's: the launcher and WebView2, its browser. msedgewebview2.exe events can be another program's: the report cannot tell and lists them all.</summary>
    internal static readonly string[] OwnExes = ["resurgence-launcher.exe", "msedgewebview2.exe"];

    /// <summary>One line for each <c>.dll</c> or <c>.asi</c> file next to the exe that a clean install does not have (extra) or has otherwise (changed), with its size and file version, or <c>Game folder DLLs: as installed</c> (every file was compared); none without a game folder or when it cannot be read (then listed as missing).</summary>
    List<string> DllLines(List<string> missing, IReadOnlyList<InstallCheck>? checks)
    {
        if (install() is not { } g) return [];
        var build = checks?.FirstOrDefault(c => c.Id == "version")?.Args?.GetValueOrDefault("build");
        if (!CleanDlls.Judges(build)) return [$"Game folder DLLs: not compared (the game is build {build}, the clean list is of build {CleanDlls.Build})"];
        var found = Try(() => CleanDlls.Foreign(Path.GetDirectoryName(g.ClientExe)!, cleanDlls ?? CleanDlls.Files), missing, "game folder DLLs");
        string Line((FileInfo File, CleanDlls.State State) f)
        {
            var kind = f.State switch { CleanDlls.State.Changed => "changed", CleanDlls.State.Extra or CleanDlls.State.Original => "extra", _ => "not readable, not compared" };
            if (f.State == CleanDlls.State.Missing) return $"Game folder DLL: {f.File.Name}, missing";
            try { return $"Game folder DLL: {f.File.Name}, {kind}, {f.File.Length} bytes, version {FileVersionInfo.GetVersionInfo(f.File.FullName).FileVersion ?? "none"}"; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"Game folder DLL: {f.File.Name}, {kind}, size and version not readable"; } // gone since it was listed
        }
        return found is null ? [] : found.Count == 0 ? ["Game folder DLLs: as installed"] : [.. found.Select(Line)];
    }

    string EventsText(List<string> missing, string? exe, int? lastExit)
    {
        Func<IReadOnlyList<string>, IEnumerable<string>> read = events ?? ReadEvents;
        string[] names = exe is null ? OwnExes : [exe, .. OwnExes];
        var list = Try(() => read(names).ToList(), missing, "events.txt");
        // after a DLL or an entry point is missing Windows writes no Application Error, only this popup; its own probe: another log that cannot be read does not hide it
        if (exe is not null && lastExit is LauncherBridge.EntryPointNotFound or LauncherBridge.DllNotFound && Try(() => (popups ?? ReadPopups)(exe).Take(1).ToList(), missing, "application popup") is { Count: > 0 } popup) list = [.. popup, .. list ?? []];
        return list is null ? "The Windows event log could not be read." : list.Count == 0 ? $"No Application Error, Windows Error Reporting or Application Hang event of the last {EventDays} days names {string.Join(", ", names)}." : string.Join("\n\n", list);
    }

    /// <summary>Runs a probe; a probe that fails (Windows services off, no rights, a vanished file) is listed as missing instead of failing the report.</summary>
    static T? Try<T>(Func<T> probe, List<string> missing, string name) where T : class
    {
        try { return probe(); }
        catch (Exception) { if (name.Length > 0) missing.Add(name); return null; } // a report builds whatever a probe does
    }

    static IEnumerable<string> Processes()
    {
        var all = Process.GetProcesses();
        try { return all.Where(p => !GameProcess.Ended(p.Id)).Select(p => p.ProcessName).ToList(); }
        finally { foreach (var p in all) p.Dispose(); }
    }

    internal static IEnumerable<string> Antivirus()
    {
        using var s = new ManagementObjectSearcher(@"root\SecurityCenter2", "SELECT displayName FROM AntiVirusProduct") { Options = { Timeout = WmiTimeout } };
        foreach (var o in s.Get()) using (o) if (o["displayName"] is string n) yield return n;
    }

    static IEnumerable<string> Gpu()
    {
        using var s = new ManagementObjectSearcher("SELECT Name, DriverVersion, CurrentHorizontalResolution, CurrentVerticalResolution, CurrentRefreshRate FROM Win32_VideoController") { Options = { Timeout = WmiTimeout } };
        foreach (var o in s.Get())
            using (o) yield return $"Graphics: {o["Name"]}, driver {o["DriverVersion"]}, screen {o["CurrentHorizontalResolution"]}x{o["CurrentVerticalResolution"]} at {o["CurrentRefreshRate"]} Hz";
    }

    /// <summary>The last <see cref="EventDays"/> days of Application Error (1000), Windows Error Reporting (1001) and Application Hang (1002) events whose text names one of the exes, newest first, at most <see cref="EventsMax"/>, without the game's known helper exits (<see cref="HelperExit"/>).</summary>
    internal static IEnumerable<string> ReadEvents(IReadOnlyList<string> names) => PickEvents(LogEvents(), names);

    /// <summary>One Windows event as read: its text and the values of its properties (the same in every Windows language).</summary>
    public sealed record WinEvent(DateTimeOffset? Time, int Id, string Provider, string Text, IReadOnlyList<string?> Values);

    static IEnumerable<WinEvent> LogEvents()
    {
        var age = (long)TimeSpan.FromDays(EventDays).TotalMilliseconds;
        // an event id means something per provider: Application Error is 1000, Windows Error Reporting 1001, Application Hang 1002
        using var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName, $"*[System[((Provider[@Name='Application Error'] and EventID=1000) or (Provider[@Name='Windows Error Reporting'] and EventID=1001) or (Provider[@Name='Application Hang'] and EventID=1002)) and TimeCreated[timediff(@SystemTime) <= {age}]]]") { ReverseDirection = true });
        while (reader.ReadEvent() is { } e)
            using (e)
                if (e.FormatDescription() is { } text)
                    yield return new(e.TimeCreated, e.Id, e.ProviderName, text, [.. e.Properties.Select(p => p.Value?.ToString())]);
    }

    /// <summary>The events for events.txt: those whose text names one of the exes, newest first, at most <see cref="EventsMax"/>; a known helper exit is left out, so it never pushes a real crash out of the list.</summary>
    internal static List<string> PickEvents(IEnumerable<WinEvent> events, IReadOnlyList<string> names) =>
        [.. NamedBy(events, names).Where(e => !HelperExit(e, names)).Take(EventsMax).Select(e => FormatEvent(e.Time, e.Id, e.Provider, e.Text))];

    static IEnumerable<WinEvent> NamedBy(IEnumerable<WinEvent> events, IReadOnlyList<string> names) => events.Where(e => names.Any(n => e.Text.Contains(n, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Every event whose text names one of the exes, the helper exits too.</summary>
    static IEnumerable<WinEvent> ReadFaults(IReadOnlyList<string> names) => NamedBy(LogEvents(), names);

    /// <summary>The game's built-in browser runs its helper processes from the game's exe, and each one (one a few seconds after the start, one as the game closes), as it ends normally, faults in its last step: an access violation (c0000005) at offset 5c5a of the supported build's exe (<see cref="CleanDlls.ExeStamp"/>; docs/launcher.md, "Report a problem"). The game itself is not affected. A new supported build updates the offset with the stamp.</summary>
    internal static bool HelperExit(WinEvent e, IReadOnlyList<string> names)
    {
        // the faulting module, its PE time stamp, exception code and offset: Application Error 1000 has them at 3, 5, 6 and 7, Windows Error Reporting's APPCRASH (1001) at 8, 10, 11 and 12
        if (e.Id is not (1000 or 1001)) return false; // a hang (1002) names no faulting module
        var (module, code, offset) = e.Id == 1000 ? (3, 6, 7) : (8, 11, 12);
        string? At(int i) => i < e.Values.Count ? e.Values[i] : null;
        if (e.Id == 1001 && At(2) != "APPCRASH") return false;
        return At(module) is { } m && !OwnExes.Contains(m, StringComparer.OrdinalIgnoreCase) && names.Contains(m, StringComparer.OrdinalIgnoreCase)
            && uint.TryParse(At(module + 2), NumberStyles.HexNumber, null, out var stamp) && stamp == CleanDlls.ExeStamp
            && string.Equals(At(code), "c0000005", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(At(offset), NumberStyles.HexNumber, null, out var o) && o == 0x5c5a;
    }

    /// <summary>One event for events.txt: its time in UTC (the <c>Z</c> of <c>u</c> is true; the event log gives local times), scrubbed first, then cut at <see cref="EventChars"/>, so that a credential on the cut is not left half (a prefix too short for the line scrub).</summary>
    internal static string FormatEvent(DateTimeOffset? time, int id, string provider, string text)
    {
        text = Scrub(text);
        return $"{time?.UtcDateTime:u}  event {id}  {provider}\n{(text.Length > EventChars ? text[..EventChars] + " [cut]" : text)}";
    }

    /// <summary>The Application Popup events (System log, id 26) of the last <see cref="EventDays"/> days whose text names the exe, newest first: the "entry point … could not be located in … .dll" text of a game that stopped at its start.</summary>
    internal static IEnumerable<string> ReadPopups(string exe)
    {
        var age = (long)TimeSpan.FromDays(EventDays).TotalMilliseconds;
        using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, $"*[System[Provider[@Name='Application Popup'] and (EventID=26) and TimeCreated[timediff(@SystemTime) <= {age}]]]") { ReverseDirection = true });
        while (reader.ReadEvent() is { } e)
            using (e)
                if (e.FormatDescription() is { } text && text.Contains(exe, StringComparison.OrdinalIgnoreCase))
                    yield return FormatEvent(e.TimeCreated, e.Id, e.ProviderName, text);
    }
}
