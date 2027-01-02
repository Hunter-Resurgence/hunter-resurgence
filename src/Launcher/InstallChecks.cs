using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using Resurgence.Services;

namespace Resurgence.Launcher;

/// <summary>
/// The install check (#631, docs/launcher.md#the-install-check): fifteen checks of the game's install and of the launcher's own files, one <see cref="InstallCheck"/> each, in the order game, version, files, exe, compat, path, steam,
/// windows, disk, display, running, dlls, runtime, content, launcher. Nothing is ever written into the game folder (the one fix, <see cref="FixDisplay"/>, writes the graphics file in %APPDATA%). A check whose probe fails (no rights, a vanished file, no network) reports ok: a probe never blocks a start.
/// The probes after <paramref name="isRunning"/> are what this PC says; a test passes fakes.
/// </summary>
/// <param name="install">The game in use (the game check); null or without its exe: none.</param>
/// <param name="appId">The Steam app id of the manifest (<c>appmanifest_&lt;id&gt;.acf</c>); null: no version check.</param>
/// <param name="serverBuild">The build the community server supports (<c>GET /stats/game</c>, also where the server announces the direct connection: <see cref="FetchBuild"/>); null when unset or unreachable: the build is not compared.</param>
/// <param name="steamSignedIn">Whether somebody is signed in to Steam (does not start Steam).</param>
/// <param name="isRunning">Whether the game's exe runs and refuses this (<see cref="GameFiles.ClientBlocks"/>: a client Windows' error-reporting window holds is a crashed game, ended first, #1551).</param>
/// <param name="manifest">The text of the game's app manifest; null when it has none (not a Steam install).</param>
/// <param name="isNetwork">Whether a path is on a network drive.</param>
/// <param name="oneDrive">The OneDrive folders of this user.</param>
/// <param name="freeBytes">Free bytes on the drive of a path; null when unknown.</param>
/// <param name="temp">The temp folder.</param>
/// <param name="blocks">The Windows events of the last 7 days that tell of a blocked file, each formatted.</param>
/// <param name="goodRunEnd">When the newest recorded run that showed the game's window ended; null when none is known.</param>
/// <param name="steamInstalled">Whether Steam is installed for this user; null: not asked (a Steam that is not signed in is then the only reading).</param>
/// <param name="cleanDlls">The DLLs of a clean install by name, with size and SHA-256 (the dlls check); default <see cref="CleanDlls.Files"/>.</param>
/// <param name="screen">What this PC says of the screen (the display check); null: the check reports ok.</param>
/// <param name="systemDrive">The system drive's root (Windows' temp folder and the game's caches live there; the disk check); null: the drive Windows runs from.</param>
/// <param name="startWithSteam">The Game settings' box "Start the game using Steam"; false: the start never uses Steam, so the steam check reports ok. Null: checked.</param>
/// <param name="searched">Where Windows looks for a DLL of the game after the exe's folder, the 32-bit system folder first (the runtime check); null: <see cref="StartFiles.Searched"/>.</param>
/// <param name="compat">The compatibility settings of an exe as the registry holds them (<see cref="CompatFlags.Read(string)"/>); null: not asked.</param>
/// <param name="partBroken">Whether a part of the launcher is missing or blocked, after the launcher has tried to put it back (<see cref="ClosedPart.Broken"/>; the launcher check); null: not asked.</param>
public sealed class InstallChecks(Func<GameInstall?> install, string? appId, Func<Task<long?>> serverBuild, Func<bool> steamSignedIn, Func<string, bool> isRunning,
    Func<GameInstall, string?>? manifest = null, Func<string, bool>? isNetwork = null, Func<IEnumerable<string>>? oneDrive = null, Func<string, long?>? freeBytes = null, string? temp = null,
    Func<IEnumerable<string>>? blocks = null, Func<bool>? steamInstalled = null, IReadOnlyDictionary<string, (long Size, string Sha256)>? cleanDlls = null, ScreenProbes? screen = null, Func<bool>? startWithSteam = null, string? systemDrive = null, IReadOnlyList<string>? searched = null, Func<bool>? contentUnreadable = null, Func<DateTimeOffset?>? goodRunEnd = null, Func<bool>? partBroken = null, Func<string, IEnumerable<string>>? compat = null)
{
    // two players' games crashed at their start with under 250 MB free on the system drive
    const long LowBytes = 1L << 30;
    const int LongPath = 200, Archives = 12, NamesShown = 5;
    static readonly TimeSpan BuildKept = TimeSpan.FromMinutes(5), BuildMissedKept = TimeSpan.FromMinutes(1);

    sealed record Fetched(long? Build, DateTime At);
    Fetched? fetched;

    /// <summary>The checks for this PC. The server is asked at <c>server_url</c> only; without it, or when it answers nothing, the build is not compared.</summary>
    public static InstallChecks For(LauncherEnv env)
    {
        var s = env.Settings;
        var http = s.ServerUrl is { } server ? LauncherServices.ServerClient(server, TimeSpan.FromSeconds(5)) : null;
        return new(() => env.Install, s.SteamAppId, () => http is null ? Task.FromResult<long?>(null) : FetchBuild(http, env.Clock, env.Direct), () => Steam.ActiveAccount() != 0, exe => GameFiles.ClientBlocks(exe, env.Log, own: GameOwner.Launcher.Ids),
            steamInstalled: Steam.Installed, startWithSteam: () => env.Prefs.StartWithSteam,
            goodRunEnd: () => new RunHistory(RunHistory.PathNextTo(env.PrefsPath), env.Log).Load().LastOrDefault(r => r.WindowSeen && r.ExitCode != LauncherBridge.Blocked) is { } run ? run.Start + run.Ran : null,
            contentUnreadable: () => HrCore.ContentIn(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LauncherProfile.Current) == HrCore.Content.PathUnreadable,
            screen: ScreenProbes.Real(s, () => env.Prefs.StartWithSteam ? SteamProbes.Real.PlannedMode() : "nosteam", () => env.Prefs.DisplayMode == DisplayMode.Fullscreen),
            // also a file that crashed or hung a game and is left out for it: <see cref="ClosedPart.Broken"/> does not count that, and the player would hear of it nowhere
            partBroken: () => env.Closed.Broken() || env.Prefs.ClosedFailed?.Version == env.Version,
            compat: CompatFlags.Read);
    }

    /// <summary>Runs the checks off the calling thread.</summary>
    /// <param name="opening">The launcher has just opened: the game must not run yet (the running check); later it is the launcher's own start that runs it.</param>
    /// <param name="blocksOnly">Only what can block a start is probed: path, Windows and disk report ok.</param>
    public Task<IReadOnlyList<InstallCheck>> RunAsync(bool opening, bool blocksOnly = false) => Task.Run(async () =>
    {
        var g = install() is { } i && File.Exists(i.ClientExe) ? i : null;
        InstallCheck Run(string id, Func<GameInstall, InstallCheck> check) => Safe(id, () => g is null ? Ok(id) : check(g));
        InstallCheck Info(string id, Func<GameInstall, InstallCheck> check) => blocksOnly ? Ok(id) : Run(id, check);
        var version = Ok("version");
        try
        {
            // the server's answer also carries the name direct starts use (DirectMode.Announce): asked for every game, with or without a manifest
            if (g is not null)
            {
                await ServerBuild();
                version = await Version(g);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { } // a probe never blocks a start
        return (IReadOnlyList<InstallCheck>)
        [
            g is null ? new("game", "block", "Check.Game.NotFound", null, "choose-folder") : Ok("game"),
            version,
            Run("files", Files),
            Run("exe", x => Exe(x, version.Args?.GetValueOrDefault("build"))),
            Info("compat", Compat),
            Info("path", PathCheck),
            // the game starts without Steam when it is not installed or not signed in: a warning, a block only when there is no game to start
            Safe("steam", () => startWithSteam?.Invoke() == false || steamSignedIn() ? Ok("steam")
                : g is null ? new("steam", "block", "Check.Steam.SignedOut", null, "open-steam")
                : steamInstalled?.Invoke() == false ? new("steam", "warn", "Check.Steam.NotInstalled")
                : new("steam", "warn", "Check.Steam.Fallback", null, "open-steam")),
            Info("windows", Windows),
            Info("disk", Disk),
            Run("display", Display),
            // a launcher that has just opened has started no game: the one that runs is not its own, so there is nothing for it to close (#1812)
            Run("running", x => opening && isRunning(x.ClientExe) ? new("running", "block", "Check.Running") : Ok("running")),
            Info("dlls", x => Dlls(x, version.Args?.GetValueOrDefault("build"))),
            Info("runtime", Runtime),
            // content: downloaded content the game cannot be told the folder of (hr_core's content folder patch stays off)
            Info("content", _ => contentUnreadable?.Invoke() == true ? new("content", "warn", "Check.Content.UserName") : Ok("content")),
            // the launcher's own file, not the game's: asked without a game too
            blocksOnly ? Ok("launcher") : Safe("launcher", () => partBroken?.Invoke() == true ? new("launcher", "warn", "Check.Launcher.Part") : Ok("launcher")),
        ];
    });

    static InstallCheck Ok(string id, Dictionary<string, string>? facts = null) => new(id, "ok", "Check.Ok", facts);
    static InstallCheck Safe(string id, Func<InstallCheck> check)
    {
        try { return check(); }
        catch (Exception e) when (e is not OutOfMemoryException) { return Ok(id); }
    }

    // version: Steam's manifest says which build is installed and whether Steam is still working on it (StateFlags 4: fully installed)
    async Task<InstallCheck> Version(GameInstall g)
    {
        var text = manifest is null ? ReadManifest(g.Folder, appId) : manifest(g);
        if (text is null) return Ok("version");
        var (flags, local) = (Number(text, "StateFlags"), Number(text, "buildid"));
        var facts = new Dictionary<string, string>();
        if (local is { } l) facts["build"] = l.ToString(CultureInfo.InvariantCulture);
        if (flags is not null and not 4) return new("version", "block", "Check.Version.Updating", facts, "open-steam");
        if (local is not { } b || await ServerBuild() is not { } s) return Ok("version", facts);
        facts["server"] = s.ToString(CultureInfo.InvariantCulture);
        return b == s ? Ok("version", facts) : b < s ? new("version", "block", "Check.Version.Old", facts, "open-steam") : new("version", "warn", "Check.Version.Newer", facts);
    }

    static long? Number(string text, string key) => GameFinder.VdfValue(text, key) is { } v && long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>The manifest sits in the steamapps folder above <c>common\&lt;install&gt;</c>; a folder elsewhere (chosen by hand) has none.</summary>
    static string? ReadManifest(string folder, string? id)
    {
        var common = Directory.GetParent(folder.TrimEnd('\\', '/'));
        if (id is null || common is not { Name: "common", Parent: { Name: "steamapps" } steamapps }) return null;
        var file = Path.Combine(steamapps.FullName, $"appmanifest_{id}.acf");
        return File.Exists(file) ? File.ReadAllText(file) : null;
    }

    /// <summary>Asks the server now for its switch of direct starts (<see cref="Fetch"/>), with no cache; true when it answered.</summary>
    internal static async Task<bool> ReadSwitchAsync(HttpClient http, ServerClock? clock, DirectMode direct) => (await Fetch(http, clock, direct)).Answered;

    // ponytail: remembered for 5 minutes (the server's own cache time), a miss for 1: a start on a server that does not answer waits for the client's timeout once, not every time
    async Task<long?> ServerBuild()
    {
        if (fetched is { } f && DateTime.UtcNow - f.At < (f.Build is null ? BuildMissedKept : BuildKept)) return f.Build;
        var build = await serverBuild();
        fetched = new(build, DateTime.UtcNow);
        return build;
    }

    /// <summary>The build the server supports: a positive whole number, else null (<see cref="Fetch"/>).</summary>
    internal static async Task<long?> FetchBuild(HttpClient http, ServerClock? clock = null, DirectMode? direct = null) => (await Fetch(http, clock, direct)).Build;

    /// <summary>The answer of <c>GET /stats/game</c>: whether it came and could be read, and the build. The answer's <c>Date</c> header is what <paramref name="clock"/> measures the PC's clock by, and its <c>direct_host</c> is the name
    /// <paramref name="direct"/> is told (none: the direct connection is off), with <c>compression</c> (only <c>false</c> turns the decompression patch off); an answer that does not come or cannot be read tells <paramref name="direct"/> nothing, so it keeps what it has.</summary>
    static async Task<(bool Answered, long? Build)> Fetch(HttpClient http, ServerClock? clock, DirectMode? direct)
    {
        try
        {
            using var answer = await http.GetAsync("/stats/game");
            clock?.Observe(answer);
            using var doc = JsonDocument.Parse(await answer.EnsureSuccessStatusCode().Content.ReadAsStringAsync());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (false, null);
            long? build = root.TryGetProperty("build", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetInt64(out var v) && v > 0 ? v : null;
            direct?.Announce(root.TryGetProperty("direct_host", out var h) && h.ValueKind == JsonValueKind.String && h.GetString() is { Length: > 0 } host ? host : null,
                !(root.TryGetProperty("compression", out var c) && c.ValueKind == JsonValueKind.False));
            return (true, build);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException) { return (false, null); }
    }

    // compat: "Run this program as an administrator" or a compatibility mode on the game's exe; a warning only, the player turns it off himself
    InstallCheck Compat(GameInstall g)
    {
        var flags = compat is null ? [] : CompatFlags.Harm(compat(g.ClientExe));
        return flags.Count == 0 ? Ok("compat")
            : new("compat", "warn", "Check.Compat.On", new Dictionary<string, string> { ["file"] = Path.GetFileName(g.ClientExe), ["settings"] = string.Join(", ", flags) }, "open-folder");
    }

    // files: the archive set; a file Steam did not finish or lost is missing or empty
    static InstallCheck Files(GameInstall g)
    {
        var dir = Path.Combine(g.Folder, "game", "archives");
        for (var i = 0; i < Archives; i++)
            foreach (var ext in new[] { ".arc", ".tab" })
            {
                var file = $"pc{i}{ext}";
                if (new FileInfo(Path.Combine(dir, file)) is not { Exists: true, Length: > 0 })
                    return new("files", "block", "Check.Files.Missing", new Dictionary<string, string> { ["file"] = file }, "verify-files");
            }
        return Ok("files", new() { ["archives"] = $"pc0..pc{Archives - 1} present" });
    }

    // exe, listed after files: it is the game's own program of the supported build. A program of another make put in its place (the one a launcher fix or a mod leaves) has another PE time stamp; the file version is a resource anybody can set (the .NET program that
    // replaced the exe in #1051 was 1.0.0.0, the game's own is 1.0.0.1), so the stamp is what is judged; the version and size go to the report. A file that is not a PE file tells nothing (a probe never blocks a start);
    // a game of another build, or of an unknown one (no Steam manifest: a folder chosen by hand), is not judged (the version check tells of another build; an unknown one has nothing to compare).
    InstallCheck Exe(GameInstall g, string? build)
    {
        if (build is null || !CleanDlls.Judges(build) || ExeStamp(g.ClientExe) is not { } stamp) return Ok("exe");
        var info = FileVersionInfo.GetVersionInfo(g.ClientExe);
        var facts = new Dictionary<string, string>
        {
            ["version"] = info.FileVersion is null ? "none" : $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}",
            ["size"] = new FileInfo(g.ClientExe).Length.ToString(CultureInfo.InvariantCulture),
            ["stamp"] = stamp.ToString(CultureInfo.InvariantCulture),
        };
        return stamp == CleanDlls.ExeStamp ? Ok("exe", facts) : new("exe", "block", "Check.Exe.Other", facts, "open-steam");
    }

    /// <summary>The TimeDateStamp of the PE header of <paramref name="path"/>; null when it is not a PE file.</summary>
    internal static uint? ExeStamp(string path)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> dos = stackalloc byte[0x40], pe = stackalloc byte[12];
        if (s.ReadAtLeast(dos, dos.Length, false) < dos.Length || dos[0] != 'M' || dos[1] != 'Z') return null;
        s.Position = BitConverter.ToUInt32(dos[0x3c..]);
        return s.ReadAtLeast(pe, pe.Length, false) == pe.Length && pe[0] == 'P' && pe[1] == 'E' && pe[2] == 0 && pe[3] == 0 ? BitConverter.ToUInt32(pe[8..]) : null;
    }

    // path: a path the game or Steam handles badly; a warning only
    InstallCheck PathCheck(GameInstall g)
    {
        var p = g.Folder;
        var named = new Dictionary<string, string> { ["path"] = p };
        if ((isNetwork ?? IsNetwork)(p)) return new("path", "warn", "Check.Path.Network", named, "choose-folder");
        if ((oneDrive ?? OneDriveRoots)().Any(r => Under(p, r))) return new("path", "warn", "Check.Path.OneDrive", named, "choose-folder");
        if (p.Any(c => c > 127)) return new("path", "warn", "Check.Path.NonAscii", named, "choose-folder");
        if (p.Length > LongPath) return new("path", "warn", "Check.Path.Long", new Dictionary<string, string> { ["length"] = p.Length.ToString(CultureInfo.InvariantCulture) }, "choose-folder");
        return Ok("path", new() { ["length"] = p.Length.ToString(CultureInfo.InvariantCulture) });
    }

    static bool Under(string path, string root) =>
        Path.GetFullPath(path).TrimEnd('\\') is var p && Path.GetFullPath(root).TrimEnd('\\') is var r && r.Length > 0 && (p.Equals(r, StringComparison.OrdinalIgnoreCase) || p.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase));

    static IEnumerable<string> OneDriveRoots() => new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }.Select(Environment.GetEnvironmentVariable).OfType<string>().Where(v => v.Length > 0);

    static bool IsNetwork(string path)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        if (root is null) return false;
        if (root.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        try { return new DriveInfo(root).DriveType == DriveType.Network; }
        catch (ArgumentException) { return false; }
    }

    // windows: Code Integrity (Smart App Control) and Defender events that name a file under the game's folder; the file is shown relative to the folder
    InstallCheck Windows(GameInstall g)
    {
        // event texts name a file as \Device\HarddiskVolume3\dir\file or file:_C:\dir\file: the folder is looked for without its drive
        if (Path.GetPathRoot(g.Folder) is not { Length: 3 } root || root[1] != ':' || g.Folder[2..].TrimEnd('\\') is not { Length: > 1 } inside) return Ok("windows");
        var named = new Regex(Regex.Escape(inside) + @"\\([^\r\n]*?\.(?:dll|exe|sys))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var hits = (blocks ?? ReadBlocks)().Select(row => (Event: row.StartsWith("event ", StringComparison.Ordinal) ? row.Split('\n', 2)[0][6..] : null, File: named.Match(row))).Where(h => h.File.Success)
            .OrderByDescending(h => EventTime(h.Event) ?? DateTimeOffset.MinValue).ToList(); // each log comes newest first, the two together do not
        if (hits.Count == 0) return Ok("windows");
        var (first, file) = (hits[0].Event, hits[0].File.Groups[1].Value);
        var args = new Dictionary<string, string> { ["file"] = file };
        // which event, when, and what it says: Defender's detection or Smart App Control's block (#1930)
        if (first is not null) args["event"] = first;
        // a run that showed the game's window ended after the newest block (one logged while it ran did no harm): nothing is left to advise
        if (EventTime(first) is { } blocked && goodRunEnd?.Invoke() > blocked) return Ok("windows", args);
        // Smart App Control has no list of exceptions, so it gets its own advice. Only a 3077 names the policy: for a 3033, the newest 3077 of the same file tells it
        var decider = IsEvent(first, 3033) ? hits.FirstOrDefault(h => IsEvent(h.Event, 3077) && h.File.Groups[1].Value.Equals(file, StringComparison.OrdinalIgnoreCase)).Event : first;
        var smart = IsEvent(decider, 3077) && decider!.EndsWith(" VerifiedAndReputableDesktop", StringComparison.Ordinal);
        return new("windows", "warn", smart ? "Check.Windows.SmartApp" : "Check.Windows.Blocked", args);
    }

    /// <summary>The time in the first line of an event's <see cref="Summary"/>, in UTC; null when it has none.</summary>
    static DateTimeOffset? EventTime(string? head) =>
        head?.Split(' ', 4) is [_, var day, var time, ..] && DateTimeOffset.TryParse($"{day} {time}", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    static bool IsEvent(string? head, int id) => head is not null && head.StartsWith(string.Create(CultureInfo.InvariantCulture, $"{id} "), StringComparison.Ordinal);

    /// <summary>
    /// The first line of a row of <see cref="ReadBlocks"/> after <c>event </c>: the event's id, its time in UTC and what it names, from the event's own fields (their names do not depend on Windows' language), without a folder:
    /// Defender's <c>Threat Name</c> (1116), else the <c>File Name</c> (3077) or <c>FileNameBuffer</c> (3033) Code Integrity did not load and its <c>PolicyName</c> where there is one (3077), else the rule's <c>ID</c> (1121, an attack surface reduction rule).
    /// </summary>
    internal static string Summary(int id, DateTime? utc, IReadOnlyDictionary<string, string> data)
    {
        string? Field(string name) => data.GetValueOrDefault(name) is { Length: > 0 } v ? v.Trim() : null;
        var what = Field("Threat Name")
            ?? ((Field("File Name") ?? Field("FileNameBuffer")) is { } file ? $"{Path.GetFileName(file)} {Field("PolicyName")}".TrimEnd() : null)
            ?? Field("ID") ?? "";
        return $"{id} {utc:u} {what}".TrimEnd();
    }

    /// <summary>The last 7 days of Code Integrity blocks (3033, 3077) and Defender detections and blocks (1116, 1121), at most 200 of each log, newest first, each <c>event </c> and its <see cref="Summary"/>, then the event's field values, one per line; an event whose XML cannot be read is skipped. A log that is missing or not readable for this user adds nothing.</summary>
    internal static IEnumerable<string> ReadBlocks()
    {
        var age = (long)TimeSpan.FromDays(7).TotalMilliseconds;
        var found = new List<string>();
        foreach (var (log, ids) in new[] { ("Microsoft-Windows-CodeIntegrity/Operational", "EventID=3033 or EventID=3077"), ("Microsoft-Windows-Windows Defender/Operational", "EventID=1116 or EventID=1121") })
            try
            {
                using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, $"*[System[({ids}) and TimeCreated[timediff(@SystemTime) <= {age}]]]") { ReverseDirection = true });
                for (var n = 0; n < 200 && reader.ReadEvent() is { } e; n++)
                    using (e)
                        AddEvent(found, e.Id, e.TimeCreated?.ToUniversalTime(), e.ToXml());
            }
            catch (Exception e) when (e is EventLogException or UnauthorizedAccessException) { }
        return found;
    }

    /// <summary>Adds the row of one event to <paramref name="found"/>; an event whose XML is not valid is skipped.</summary>
    internal static void AddEvent(List<string> found, int id, DateTime? utc, string? xml)
    {
        if (xml is null) return;
        try
        {
            var data = new Dictionary<string, string>();
            foreach (var d in System.Xml.Linq.XDocument.Parse(xml).Descendants().Where(x => x.Name.LocalName == "Data"))
                data[(string?)d.Attribute("Name") ?? data.Count.ToString(CultureInfo.InvariantCulture)] = d.Value;
            found.Add($"event {Summary(id, utc, data)}\n{string.Join('\n', data.Values)}");
        }
        catch (System.Xml.XmlException) { }
    }

    // disk: the system drive (Windows' temp folder and the game's caches live there: under 1 GB the game is likely to crash at start, #1707), the game's drive, the temp folder (the launcher's downloads and the report go there)
    InstallCheck Disk(GameInstall g)
    {
        var facts = new Dictionary<string, string>();
        foreach (var (name, place, text) in new[] { ("system", SystemRoot, "Check.Disk.System"), ("game", g.Folder, "Check.Disk.Low"), ("temp", temp ?? Path.GetTempPath(), "Check.Disk.Low") })
        {
            if ((freeBytes ?? Free)(place) is not { } free) continue;
            facts[name] = Size(free);
            if (free < LowBytes) return LowDisk(text, place, free);
        }
        return Ok("disk", facts);
    }

    string SystemRoot => systemDrive ?? Path.GetPathRoot(Environment.SystemDirectory)!;

    static InstallCheck LowDisk(string text, string place, long free) =>
        new("disk", "warn", text, new Dictionary<string, string> { ["drive"] = Path.GetPathRoot(Path.GetFullPath(place)) ?? place, ["free"] = Size(free) });

    /// <summary>The warning the Play dialog shows (#1707): the system drive is under 1 GB free; null when it is not or the free space is unknown.</summary>
    public InstallCheck? LowSystemDisk() => (freeBytes ?? Free)(SystemRoot) is { } free && free < LowBytes ? LowDisk("Check.Disk.System", SystemRoot, free) : null;

    // display, listed after disk: exclusive full screen at a mode the primary display does not offer (the game closes at start), and a primary display device that is no working screen. Probed on a start as well: it can end the start at once.
    // The mode is judged only when the saved display mode is Fullscreen (exclusive): Borderless (also no saved mode) and Windowed starts never use the exclusive full screen, whatever the file says now.
    // An adapter's name never triggers the second warning: a working screen on an adapter named like a virtual one is fine.
    // The game always draws on the primary adapter: without a working screen there it ends with 16011 even when another adapter has one (system.txt shows no screen size for it).
    InstallCheck Display(GameInstall g)
    {
        if (screen is null) return Ok("display");
        var modes = screen.Exclusive?.Invoke() == true ? screen.Modes() : [];
        if (modes.Count > 0 && NotOffered(modes).FirstOrDefault().Settings is { } bad)
            return new("display", "warn", "Check.Display.Mode", new Dictionary<string, string> { ["mode"] = $"{bad.Width}x{bad.Height} {bad.Hz} Hz" }, "fix-display");
        var primary = screen.Adapters().FirstOrDefault(a => a.Primary);
        if (primary is not null && (!primary.Attached || !primary.Monitor))
            return new("display", "warn", "Check.Display.Virtual", new Dictionary<string, string> { ["adapter"] = primary.Name });
        return Ok("display", primary is null ? null : new() { ["adapter"] = primary.Name });
    }

    /// <summary>The graphics files the game may start with that say exclusive full screen at a mode that is not in <paramref name="modes"/>, each with its settings.</summary>
    IEnumerable<(string File, GraphicsSettings? Settings)> NotOffered(IReadOnlyList<(int W, int H, int Hz)> modes) =>
        screen!.GraphicsFiles().Select(f => (f, GameFiles.ReadGraphics(f).Value)).Where(r => r.Value is { Fullscreen: true } s && !modes.Contains((s.Width, s.Height, s.Hz)));

    /// <summary>The fix of <c>Check.Display.Mode</c>: the display's current mode goes into each graphics file that is full screen at a mode the display does not offer; every other value stays. A graphics file in a format the launcher does not
    /// know (the game's exit 16008, cause <c>settings</c>) is kept beside as <c>.old</c> and written anew in the game's format, windowed at the display's mode. Nothing while the game runs.
    /// A failure is a Strings key (<c>GameSettings.*</c>).</summary>
    public Result FixDisplay()
    {
        if (screen is null || install() is not { } g) return Result.Fail("GameSettings.NotConfigured");
        if (isRunning(g.ClientExe)) return Result.Fail("GameSettings.ClientRunning");
        if (screen.Current() is not { } now) return Result.Fail("GameSettings.SaveFailed");
        try
        {
            foreach (var (file, s) in NotOffered(screen.Modes()).ToList()) GameFiles.WriteGraphics(file, s! with { Width = now.W, Height = now.H, Hz = now.Hz });
            foreach (var file in screen.GraphicsFiles().Where(f => GameFiles.ReadGraphics(f).Problem == FileProblem.BadFormat).ToList())
            {
                File.Move(file, file + ".old", true);
                GameFiles.CreateGraphics(file, GameFiles.DefaultGraphics() with { Width = now.W, Height = now.H, Hz = now.Hz });
            }
            return Result.Success;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { return Result.Fail("GameSettings.SaveFailed"); }
    }

    static string Size(long bytes) => bytes >= LowBytes ? $"{(bytes / (double)LowBytes).ToString("0.#", CultureInfo.InvariantCulture)} GB" : $"{bytes >> 20} MB";

    static long? Free(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace; }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }

    // the DLLs the 32-bit game imports that a clean Windows does not have, and what brings each (#2092)
    static readonly (string Dll, string Component)[] Needed =
    [
        ("msvcr100.dll", "Microsoft Visual C++ 2010 Redistributable (x86)"), ("msvcp100.dll", "Microsoft Visual C++ 2010 Redistributable (x86)"), ("d3dx9_43.dll", "DirectX End-User Runtime (June 2010)"),
    ];

    // runtime: looked for where the loader of the 32-bit game looks (the exe's folder, the system folders, PATH), never loaded, so a DLL of the wrong bitness is left to the game's exit code. No system folder to look into: ok
    InstallCheck Runtime(GameInstall g)
    {
        var after = searched ?? [.. StartFiles.Searched(Environment.GetEnvironmentVariable("PATH"))];
        if (!Directory.Exists(after[0])) return Ok("runtime");
        var folders = after.Prepend(Path.GetDirectoryName(g.ClientExe)!).Select(f => f.Trim('"')).ToList();
        var missing = Needed.Where(n => !folders.Any(f => File.Exists(Path.Combine(f, n.Dll)))).ToList();
        return missing.Count == 0 ? Ok("runtime") : new("runtime", "warn", "Check.Runtime.Missing", new Dictionary<string, string>
        {
            ["components"] = string.Join(", ", missing.Select(n => n.Component).Distinct()),
            ["files"] = string.Join(", ", missing.Select(n => n.Dll)),
        }, "install-runtimes");
    }

    // dlls: .dll files next to the exe that a clean install of the supported build does not have, or has in another size or content; a warning only, some players use wrappers on purpose.
    // A game of another build is not judged (the version check tells of an old or a new one): the table is of one build.
    InstallCheck Dlls(GameInstall g, string? build)
    {
        if (!CleanDlls.Judges(build)) return Ok("dlls");
        var foreign = CleanDlls.Foreign(Path.GetDirectoryName(g.ClientExe)!, cleanDlls ?? CleanDlls.Files).Where(f => f.State != CleanDlls.State.Unreadable && !CleanDlls.Harmless(f) && f.File.Extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)).ToList(); // a file that cannot be read tells nothing: the report names it
        InstallCheck Warn(string text, CleanDlls.State state, string fix)
        {
            var names = foreign.Where(f => f.State == state).Select(f => f.File.Name).ToList();
            return new("dlls", "warn", text, new Dictionary<string, string> { ["files"] = string.Join(", ", names.Take(NamesShown)) + (names.Count > NamesShown ? ", …" : "") }, fix);
        }
        return foreign.Any(f => f.State == CleanDlls.State.Missing) ? Warn("Check.Dlls.Missing", CleanDlls.State.Missing, "verify-files") : foreign.Any(f => f.State == CleanDlls.State.Extra) ? Warn("Check.Dlls.Extra", CleanDlls.State.Extra, "open-folder") : foreign.Any(f => f.State == CleanDlls.State.Changed) ? Warn("Check.Dlls.Changed", CleanDlls.State.Changed, "verify-files") : Ok("dlls");
    }
}
