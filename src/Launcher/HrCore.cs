using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text;
using Microsoft.Extensions.Logging;
using Resurgence.Services;

namespace Resurgence.Launcher;

/// <summary>
/// The game's fixes run in the game's own process (docs/hr-core.md): <c>hr_core.dll</c>, next to the launcher's exe, applies them while the game starts. The launcher starts the game suspended and writes, in a read-write page of the game's
/// memory, the launch block (<see cref="Block"/>: what this start asks for, and where hr_core answers), the DLL's path and a report buffer, and in an execute-read page a small routine (<see cref="Stub"/>) with its texts, and points the exe's entry at the routine.
/// When the game runs, the routine loads the DLL through the game's own imports of <c>GetModuleHandle</c> and <c>GetProcAddress</c> and calls its <c>init</c> with the block. <c>init</c> applies the fixes, reports each outcome,
/// runs the payload when the start has one, and waits until the launcher has read the report (<c>go</c>); it then puts the entry's bytes back and the game starts as it would have.
/// Nothing is written unless the DLL, its <c>init</c> and both imports are found; a game the launcher does not let run is ended, never left suspended. Nothing on disk changes.
/// </summary>
public static class HrCore
{
    /// <summary>The DLL the game loads: next to the launcher's exe.</summary>
    public static string DllPath => Path.Combine(AppContext.BaseDirectory, "hr_core.dll");

    /// <summary>The DLLs of the game's folder the crash reporter is made of: both must be the clean files (<see cref="CleanDlls.Clean"/>).</summary>
    public static readonly string[] ReporterDlls = ["sentry.dll", "SentryProxy.dll"];

    /// <summary>The block's <c>flags</c>: the start's choices.</summary>
    public static class Flag
    {
        /// <summary>A direct start: the host patch, the key binding patch, the decompression patch (with <see cref="Compression"/>) and the crash reporter's redirect (with <see cref="ReporterOff"/>).</summary>
        public const uint Direct = 1;
        /// <summary>A Borderless start: the frameless start patch.</summary>
        public const uint Frameless = 2;
        /// <summary>The server's switch of the decompression patch.</summary>
        public const uint Compression = 4;
        /// <summary>The start's arguments turn the crash reporter off.</summary>
        public const uint ReporterOff = 8;
        /// <summary>The crash reporter's two DLLs are the clean files.</summary>
        public const uint DllsClean = 16;
        /// <summary>The staging profile: hr_core reads its content folder (<c>hunter-resurgence-staging\content</c>, <see cref="LauncherProfile.Folder"/>).</summary>
        public const uint Staging = 32;
        /// <summary>No content folder is looked at (<see cref="LauncherProfile.Root"/> is set: the tests' sandbox, which never reads the Windows user's folders): the content folder patch reports off.</summary>
        public const uint NoContent = 64;
        /// <summary>The hunt starts in a seasonal event's evening hours (the server's <c>day_end: false</c>, <see cref="GameLaunch.NoDayEnd"/>): the end of day fix moves the game's end of day past midnight.</summary>
        public const uint NoDayEnd = 256;
        /// <summary>hr_core loads the closed part beside it: the launcher has checked the file (<see cref="ClosedPart"/>).</summary>
        public const uint Closed = 512;
    }

    /// <summary>What hr_core finds in the profile's content folder (<c>hunter-resurgence[-staging]\content</c> below the Windows user's local application data folder): <see cref="Found"/> an archive it will mount, <see cref="Nothing"/>, <see cref="Refused"/> (a link anywhere, a name or path the game's calls cannot take) or <see cref="PathUnreadable"/>: refused because the folder's own path cannot be spelled to the game.</summary>
    internal enum Content { Nothing, Found, Refused, PathUnreadable }

    /// <summary>Whether this PC has content the game will mount: hr_core's rules (<c>content_folder::resolve</c>), which this mirrors and the cases in <c>native/hr_core/tests_data/vectors/content_walk.json</c> pin on both sides (hr_core is 32-bit and runs inside the game, so the launcher cannot call it). The launcher knows only this before the game starts, not whether the fixes will apply on this exe.</summary>
    // any package counts, and the server then takes the game to have the event's animals and coats: a content list names `texts` only beside `community`
    internal static bool HasContent(string? localAppData, LauncherProfile profile) => ContentIn(localAppData, profile) == Content.Found;

    /// <summary>The walk of <c>content_folder::resolve</c>. Nothing without a base or a folder, and when the walk finds no archive with its table (whatever the folder's spelling). Refused when the base is not absolute, the profile's folder or <c>content</c> is a link (any reparse point), and in the walk (names that start with a dot are checked as entries but not entered) a link, an <c>.arc</c>'s <c>.tab</c> that is a link or cannot be opened for reading (access denied, held without sharing; the next start tries again), a folder whose <c>\*.*</c> pattern is over 259 bytes even below no path (it is not read), a read error; and, only when an archive is found, a folder or archive the walk reaches with a name that is not ASCII, or a folder path over 259 bytes (<c>&lt;folder&gt;\*.*</c>) or an archive's, or a folder path the game cannot be given in under 200 bytes (<see cref="Spell"/>; no spelling at all is <see cref="Content.PathUnreadable"/>). Found: an <c>.arc</c> (lower case) with its <c>.tab</c> beside it, at any depth.</summary>
    internal static Content ContentIn(string? localAppData, LauncherProfile profile, Func<string, byte[]?>? spell = null)
    {
        const int MaxPathBytes = 200, Longest = 259;
        // a profile with a root is the tests' sandbox: hr_core is told not to look (Flag.NoContent), so there is no content
        if (string.IsNullOrEmpty(localAppData) || profile.Root is not null) return Content.Nothing;
        if (!Path.IsPathFullyQualified(localAppData)) return Content.Refused;
        var profileDir = Path.Combine(localAppData, profile.Folder);
        var dir = Path.Combine(profileDir, "content");
        foreach (var place in new[] { profileDir, dir })
        {
            var info = new DirectoryInfo(place);
            if (!info.Exists) return Content.Nothing;
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return Content.Refused;
        }
        var walk = new Walk();
        if (!Scan(dir, walk)) return Content.Refused;
        if (!walk.Pair) return Content.Nothing;
        if (walk.Unspellable) return Content.Refused;
        var text = spell is null ? Spell(dir, 0, ShortName) : spell(dir);
        if (text is null) return Content.PathUnreadable;
        return text.Length >= MaxPathBytes || text.Length + walk.Longest > Longest ? Content.Refused : Content.Found;

        // false: refused
        static bool Scan(string root, Walk walk)
        {
            // the folders still to read, each with the length of its path below the content folder; one of them is open at a time
            var folders = new Stack<(string Path, int Below)>([(root, 0)]);
            try
            {
                while (folders.TryPop(out var folder))
                    foreach (var e in new DirectoryInfo(folder.Path).EnumerateFileSystemInfos())
                    {
                        if (e.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
                        if (e.Name.StartsWith('.')) continue;
                        var at = folder.Below + 1 + e.Name.Length;
                        if (e is DirectoryInfo d)
                        {
                            // a search pattern over the limit even below no path at all: it is not read
                            if (at + 4 > Longest) return false;
                            walk.Longest = Math.Max(walk.Longest, at + 4);
                            walk.Unspellable |= !IsAscii(e.Name);
                            folders.Push((d.FullName, at));
                        }
                        else if (e.Extension == ".arc")
                        {
                            // the table is looked at without following a link; only "not found" means none, any other error refuses
                            FileAttributes table;
                            try { table = File.GetAttributes(Path.ChangeExtension(e.FullName, ".tab")); }
                            catch (Exception x) when (x is FileNotFoundException or DirectoryNotFoundException) { continue; }
                            if (table.HasFlag(FileAttributes.ReparsePoint)) return false;
                            if (table.HasFlag(FileAttributes.Directory)) continue;
                            // as the game reads it: access denied or held without sharing refuses (the catch below)
                            try { File.Open(Path.ChangeExtension(e.FullName, ".tab"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete).Dispose(); }
                            catch (Exception x) when (x is FileNotFoundException or DirectoryNotFoundException) { continue; }
                            walk.Pair = true;
                            walk.Longest = Math.Max(walk.Longest, at);
                            walk.Unspellable |= !IsAscii(e.Name);
                        }
                    }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
            return true;
        }
    }

    /// <summary>What a walk of the content found: an archive with its table, the longest path below the folder's own the game's calls are given (the <c>\*.*</c> pattern of each folder, each archive's name) and a folder or archive the walk reaches whose name is not ASCII.</summary>
    sealed class Walk { public bool Pair, Unspellable; public int Longest = 4; }

    /// <summary>The folder's path as the game's calls get it (<c>content_folder::spell</c>): as it is when plain ASCII, else its 8.3 name, else in the code page <paramref name="codePage"/> (0: the system's ANSI one, which the game reads it with) when that is exact; null when none of these can.</summary>
    internal static byte[]? Spell(string dir, uint codePage, Func<string, string?> shortName) =>
        IsAscii(dir) ? System.Text.Encoding.ASCII.GetBytes(dir)
        : shortName(dir) is { } s ? System.Text.Encoding.ASCII.GetBytes(s)
        : InCodePage(dir, codePage);

    static bool IsAscii(string t) => t.All(c => c < 128);

    /// <summary>The bytes only when they read back as exactly the same text (so never a best fit or a <c>?</c> for a letter the code page lacks).</summary>
    static byte[]? InCodePage(string text, uint codePage)
    {
        var bytes = new byte[text.Length * 4]; // no code page takes more than 4 bytes for a UTF-16 unit
        var n = WideCharToMultiByte(codePage, 0, text, text.Length, bytes, bytes.Length, 0, 0);
        var back = new char[bytes.Length];
        var m = MultiByteToWideChar(codePage, 0, bytes, n, back, back.Length);
        return m > 0 && text.AsSpan().SequenceEqual(back.AsSpan(0, m)) ? bytes[..n] : null;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int WideCharToMultiByte(uint codePage, uint flags, string wide, int wideLength, [System.Runtime.InteropServices.Out] byte[] bytes, int size, nint defaultChar, nint usedDefault);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int MultiByteToWideChar(uint codePage, uint flags, byte[] bytes, int length, [System.Runtime.InteropServices.Out] char[] wide, int size);

    /// <summary>The 8.3 name of a folder whose path has other than ASCII characters, null when it has none or it is not ASCII.</summary>
    static string? ShortName(string path)
    {
        var buffer = new char[260];
        var n = GetShortPathName(path, buffer, (uint)buffer.Length);
        return n == 0 || n >= buffer.Length || new string(buffer, 0, (int)n) is not { } text || !IsAscii(text) ? null : text;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern uint GetShortPathName(string path, [System.Runtime.InteropServices.Out] char[] buffer, uint size);

    /// <summary>The block's <c>status</c>: the launcher waits for anything but <see cref="Pending"/> and <see cref="Running"/>.</summary>
    public static class Status
    {
        public const uint Pending = 0, Running = 1;
        /// <summary>The report is complete and hr_core waits for <c>go</c>.</summary>
        public const uint Done = 2;
        /// <summary>The host patch refused: nothing after it was applied.</summary>
        public const uint Refused = 3;
        /// <summary>Written by the routine: the DLL or its <c>init</c> could not be loaded.</summary>
        public const uint LoadFailed = 4;
        /// <summary>The payload found the game's memory changed under it.</summary>
        public const uint Tampered = 5;
        /// <summary>The closed part is running: set before its file is loaded; hr_core waits for <see cref="Go.ClosedSeen"/>.</summary>
        public const uint Closed = 6;
        /// <summary>The closed part has returned, or could not be loaded; hr_core waits for <see cref="Go.ClosedEndedSeen"/>.</summary>
        public const uint ClosedEnded = 7;
    }

    /// <summary>What the launcher writes into the block's <c>go</c>: hr_core waits for each before it goes on, so that a game which ends or hangs between the two marks of the closed part is known to have done so inside it.</summary>
    public static class Go
    {
        public const uint Run = 1, ClosedSeen = 2, ClosedEndedSeen = 3;
    }

    /// <summary>How the closed part (<c>hr_closed.dll</c>, docs/hr-core.md#the-closed-part) did in a start. <see cref="Ran"/>, <see cref="Missing"/> and <see cref="LoadFailed"/> are hr_core's report, <see cref="Crashed"/> and <see cref="Hung"/> what the launcher saw of the
    /// game; the rest is the launcher's own decision not to load the file (<see cref="ClosedPart"/>).</summary>
    public enum ClosedState { NotExpected, Missing, BadSignature, LeftOut, Ran, LoadFailed, Crashed, Hung }

    public sealed record ClosedOutcome(ClosedState State, string? Why = null);

    /// <summary>The state in words, for the problem report and the remembered failure.</summary>
    public static string Describe(ClosedOutcome closed) => closed.State switch
    {
        ClosedState.Ran => "ran",
        ClosedState.NotExpected => "not expected",
        ClosedState.Missing => "not there",
        ClosedState.BadSignature => $"not accepted (signature: {closed.Why})",
        ClosedState.LoadFailed => $"could not be loaded ({closed.Why})",
        ClosedState.Crashed => "crashed" + Where(closed),
        ClosedState.Hung => "hung" + Where(closed),
        _ => $"left out for this file, it failed before: {closed.Why}",
    };

    static string Where(ClosedOutcome closed) => closed.Why is null ? "" : $" ({closed.Why})";

    /// <summary>The closed part's line in <c>launcher.log</c>.</summary>
    public static void TellClosed(ILogger? log, ClosedOutcome closed)
    {
        switch (closed.State)
        {
            case ClosedState.Ran: log?.LogInformation("The game's closed fixes part has run"); break;
            case ClosedState.NotExpected: log?.LogInformation("The game's closed fixes part is not loaded: this launcher expects none"); break;
            case ClosedState.Missing: log?.LogWarning("The game's closed fixes part is not there, the game starts without it"); break;
            case ClosedState.BadSignature: log?.LogWarning("The game's closed fixes part is not accepted (signature: {Why}), the game starts without it", closed.Why); break;
            case ClosedState.LoadFailed: log?.LogWarning("The game's closed fixes part could not be loaded ({Why}), the game starts without it", closed.Why); break;
            case ClosedState.Crashed: log?.LogWarning("The game's closed fixes part crashed the game, which was ended{Where}", Where(closed)); break;
            case ClosedState.Hung: log?.LogWarning("The game's closed fixes part did not return, the game was ended{Where}", Where(closed)); break;
            default: log?.LogWarning("The game's closed fixes part is left out for this file, it failed before: {Why}", closed.Why); break;
        }
    }

    /// <summary>The block's size and the offsets the launcher reads and writes (the same as <c>native/hr_core/src/block.rs</c>).</summary>
    public const int BlockSize = 400, StatusAt = 8, GoAt = 12, ReportLenAt = 392;

    /// <summary>Where the parts of the execute-read page start (its <see cref="CodeSize"/> bytes): the routine, then its four texts (<c>LoadLibraryW</c>, <c>ExitProcess</c>, <c>Sleep</c>, then <c>kernel32.dll</c> in the width of the import used).</summary>
    public const int StubAt = 0, LoadLibraryAt = 144, ExitProcessAt = 160, SleepAt = 176, KernelAt = 192, CodeSize = 224;

    /// <summary>Where the read-write page's parts start: the block (<see cref="BlockSize"/> bytes), the DLL's path (UTF-16), the list of the fixes to leave out (<see cref="Request.Skip"/>) and, at the next multiple of 16, the report.</summary>
    public const int PathAt = 400;

    /// <summary>The report's room; hr_core drops a line that does not fit whole.</summary>
    public const int ReportCap = 8192;

    /// <summary>How long the launcher waits for hr_core's answer, and how often it looks. The closed part has its own limit, <see cref="ClosedWithin"/>, which does not count against that answer.</summary>
    public static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(30), ClosedWithin = TimeSpan.FromSeconds(10), Every = TimeSpan.FromMilliseconds(5);

    /// <summary>What one start hands hr_core: the <see cref="Flag"/>s, the names of a direct start (the one the game has built in and the one to use), the server's launch (seed, launch id, payload), the server's time in seconds since 1970 (0: not known) and the ids of the fixes to leave out (<see cref="PatchSkips"/>).</summary>
    public sealed record Request(uint Flags, string? Canonical = null, string? Host = null, GameLaunch? Launch = null, long Now = 0, IReadOnlyList<string>? Skip = null);

    /// <summary>
    /// How a start went. <paramref name="Resumed"/>: the game runs (every other game was ended). <paramref name="Refused"/>: why the game was ended on purpose (the host patch's reason, or why hr_core could not run).
    /// <paramref name="CrashRedirected"/>: whether the crash reporter's call was retargeted, null when not tried. <paramref name="LodgePatches"/>: the three lodge patches all applied. <paramref name="Tampered"/>: the payload ended the start.
    /// <paramref name="ExitCode"/>: only when the game ended by itself while hr_core ran (#1930), with <paramref name="Ran"/> the time from its resume.
    /// <paramref name="Closed"/>: how the closed part did; null when hr_core was not asked to load it, or the start failed before or after it in a way that says nothing about it.
    /// <paramref name="Part"/>: whether the server's optional part of this start ran, as the report of it names it (<see cref="PartOf"/>); null when none was handed over or hr_core's report was not read.
    /// </summary>
    public sealed record Outcome(bool Resumed, string? Refused = null, bool? CrashRedirected = null, bool LodgePatches = false, bool Tampered = false, int? ExitCode = null, TimeSpan Ran = default, ClosedOutcome? Closed = null, string? Part = null);

    /// <summary>
    /// Starts <paramref name="game"/> (created suspended) through hr_core (<paramref name="dll"/>, default <see cref="DllPath"/>), logs the report as each fix logged it before, and lets the game run. Every game that does not run
    /// (a refusal, a load failure, a tampered start, no answer within <paramref name="within"/>, a closed part that did not return within <paramref name="closedWithin"/>, a failed write or resume, an exception) is ended.
    /// </summary>
    public static Outcome Start(ISuspendedGame game, Request request, ILogger? log, string? dll = null, TimeSpan? within = null, TimeSpan? closedWithin = null)
    {
        var resumed = false;
        try
        {
            var outcome = Run(game, request, log, dll ?? DllPath, within ?? AnswerWithin, closedWithin ?? ClosedWithin);
            resumed = outcome.Resumed;
            return outcome;
        }
        finally { if (!resumed) game.Kill(); }
    }

    static Outcome Run(ISuspendedGame game, Request request, ILogger? log, string dll, TimeSpan within, TimeSpan closedWithin)
    {
        if (ExportRva(dll, "init") is not { } init) return Refuse($"{Path.GetFileName(dll)} is missing or has no init");
        var image = game.Image;
        if (image == 0 || Headers(game, image) is not { } pe) return Refuse("the game's headers could not be read");
        if (Slots(game, image, pe.Imports) is not { } slots) return Refuse("the game's imports of GetProcAddress and GetModuleHandle could not be found");
        var entry = image + pe.Entry;
        if (game.Read(entry, 8) is not { } entryBytes) return Refuse("the game's entry could not be read");

        uint payload = 0;
        var blob = request.Launch?.Payload ?? [];
        if (blob.Length > 0)
        {
            // data until hr_core has checked it and mapped its code into a page of its own
            payload = game.Allocate(blob.Length, executable: false);
            if (payload == 0) return Refuse("no memory could be allocated in the game");
            if (!WriteBack(game, payload, blob)) return Refuse("the payload could not be written");
        }
        var path = Encoding.Unicode.GetBytes(dll + "\0");
        var skipAt = PathAt + path.Length;
        var skip = request.Skip is { Count: > 0 } ids ? Encoding.ASCII.GetBytes(string.Join(',', ids) + "\0") : [];
        var reportAt = (skipAt + skip.Length + 15) & ~15;
        // the routine and its texts in a page that cannot be written once they are in; the block, the path and the report in one that cannot run
        var code = game.Allocate(CodeSize);
        var data = game.Allocate(reportAt + ReportCap, executable: false);
        if (code == 0 || data == 0) return Refuse("no memory could be allocated in the game");
        byte[] kernel = slots.Wide ? Encoding.Unicode.GetBytes("kernel32.dll\0") : [.. "kernel32.dll\0"u8];
        var page = new byte[reportAt + ReportCap];
        Block(request, entry, entryBytes, payload, (uint)blob.Length, data + (uint)reportAt, skip.Length == 0 ? 0 : data + (uint)skipAt).CopyTo(page, 0);
        path.CopyTo(page, PathAt);
        skip.CopyTo(page, skipAt);
        var text = new byte[CodeSize];
        Stub(code, data, image, slots.GetModule, slots.GetProc, init, entry).CopyTo(text, StubAt);
        "LoadLibraryW\0"u8.CopyTo(text.AsSpan(LoadLibraryAt));
        "ExitProcess\0"u8.CopyTo(text.AsSpan(ExitProcessAt));
        "Sleep\0"u8.CopyTo(text.AsSpan(SleepAt));
        kernel.CopyTo(text, KernelAt);
        if (!WriteBack(game, data, page)) return Refuse("the launch block could not be written");
        if (!WriteBack(game, code, text)) return Refuse("the routine could not be written");
        if (!WriteBack(game, entry, [.. H("E9"), .. D(unchecked(code + StubAt - (entry + 5)))])) return Refuse("the jump to hr_core could not be written");
        var waited = Stopwatch.StartNew();
        if (!game.Resume()) return new(false);
        return Answer(game, data, request, log, within, closedWithin, waited);
    }

    /// <summary>Waits for hr_core's status (<paramref name="waited"/> since the resume), answering its two marks around the closed part; on <see cref="Status.Done"/> logs the report and writes <c>go</c>.</summary>
    static Outcome Answer(ISuspendedGame game, uint block, Request request, ILogger? log, TimeSpan within, TimeSpan closedWithin, Stopwatch waited)
    {
        uint status;
        var inClosed = TimeSpan.Zero; // what the closed part took, which does not count against within
        TimeSpan? entered = null; // when the closed part started, while it runs
        List<(string Id, char Kind, string Why)>? reported = null; // the report as last read while it ran
        uint length = 0; // its length then
        for (; ; Thread.Sleep(Every))
        {
            // a game that ended meanwhile has no memory left to read
            if (game.Read(block + StatusAt, 4) is not { } s)
            {
                var ended = Ended(game, log, waited);
                return entered is null ? ended : ClosedEndedTheGame(log, ended, ClosedState.Crashed, ClosedCrashed, Reached(reported, request.Flags, ClosedState.Crashed));
            }
            status = U32(s);
            if (status == Status.Closed)
            {
                // read while the game lives: after a crash there is nothing left to read
                if (game.Read(block + ReportLenAt, 4) is { } n && U32(n) != length && Report(game, block) is { } now) (length, reported) = (U32(n), now);
                // a write that fails is a game that ended: the next read sees it
                if (entered is null) (entered, _) = (waited.Elapsed, game.Write(block + GoAt, D(Go.ClosedSeen)));
                else if (waited.Elapsed - entered >= closedWithin) return ClosedEndedTheGame(log, Refuse(ClosedHung), ClosedState.Hung, ClosedHung, Reached(reported, request.Flags, ClosedState.Hung));
                continue;
            }
            if (status == Status.ClosedEnded && entered is { } at)
            {
                (inClosed, entered) = (inClosed + (waited.Elapsed - at), null);
                game.Write(block + GoAt, D(Go.ClosedEndedSeen));
            }
            if (status is not (Status.Pending or Status.Running or Status.ClosedEnded)) break;
            if (waited.Elapsed - inClosed >= within) return Refuse("hr_core did not answer");
        }
        return status switch
        {
            Status.Done => Done(game, block, request, log, waited),
            Status.Refused => Refuse(Report(game, block)?.FirstOrDefault(l => l is { Id: "host_patch", Kind: 'n' }).Why ?? "hr_core refused the start"),
            Status.LoadFailed => Refuse("hr_core.dll could not be loaded"),
            Status.Tampered => new Outcome(false, Tampered: true),
            _ => Refuse($"hr_core answered with status {status}"),
        };
    }

    /// <summary>
    /// The refusal when hr_core's status cannot be read: a fixed text, so that refusals group by it. How and when the game ended (its exit code, the time since the resume) goes to its own log line, to the run's record and to the
    /// dialog's cause (#1930): it tells a crash from a kill by another program (#2078). A process that is still going away gets <see cref="ExitWithin"/> to end.
    /// </summary>
    static Outcome Ended(ISuspendedGame game, ILogger? log, Stopwatch waited)
    {
        var ran = waited.Elapsed;
        var ms = (long)ran.TotalMilliseconds;
        var code = game.ExitCode;
        for (var w = Stopwatch.StartNew(); code is null && w.Elapsed < ExitWithin; code = game.ExitCode) Thread.Sleep(Every);
        if (code is not { } c) return Refuse("hr_core's status could not be read, the game still runs");
        log?.LogWarning("The game ended while hr_core ran: exit code {Code} (0x{Hex:X8}), {Ms} ms after the resume", c, c, ms);
        return Refuse("the game ended while hr_core ran") with { ExitCode = c, Ran = ran };
    }

    static readonly TimeSpan ExitWithin = TimeSpan.FromMilliseconds(200);

    /// <summary>The <see cref="Outcome.Refused"/> of a game the closed part crashed or did not return in; <see cref="Outcome.Closed"/> says which.</summary>
    public const string ClosedCrashed = "the game ended while the closed fixes part ran", ClosedHung = "the closed fixes part did not return";

    /// <summary>
    /// How far the closed part came, from the lines it had reported: one as each fix ends, in <see cref="ClosedFixes"/>' order, so the one after the last was running or about to. After a crash only what was read before it
    /// is known, and the run may have gone on: no next one is named then.
    /// </summary>
    static string? Reached(List<(string Id, char Kind, string Why)>? lines, uint flags, ClosedState state)
    {
        if (lines is null) return null;
        var last = lines.LastOrDefault(l => ClosedFixes.Contains(l.Id)).Id;
        if (state == ClosedState.Crashed) return last is null ? null : $"last fix seen reported: {last}";
        var next = ClosedFixes.Skip(Array.IndexOf(ClosedFixes, last) + 1).FirstOrDefault(id => Asked(id, flags));
        var said = last is null ? "no fix had reported" : $"last fix reported: {last}";
        return next is null ? said : $"{said}, running or next: {next}";
    }

    /// <summary>Whether a start with these <see cref="Flag"/>s asks for the closed part's fix <paramref name="id"/>.</summary>
    static bool Asked(string id, uint flags) => id != "frameless_start" || (flags & Flag.Frameless) != 0;

    static Outcome ClosedEndedTheGame(ILogger? log, Outcome ended, ClosedState state, string why, string? reached)
    {
        var closed = new ClosedOutcome(state, reached);
        TellClosed(log, closed);
        return ended with { Refused = why, Closed = closed };
    }

    static ClosedOutcome ClosedFrom(char kind, string why) =>
        new(kind switch { 'a' => ClosedState.Ran, 'o' => ClosedState.Missing, _ => ClosedState.LoadFailed }, why.Length == 0 ? null : why);

    /// <summary>Logs the report, then lets hr_core return into the game (<c>go</c>).</summary>
    static Outcome Done(ISuspendedGame game, uint block, Request request, ILogger? log, Stopwatch waited)
    {
        if (Report(game, block) is not { } lines) return Refuse("hr_core's report could not be read");
        foreach (var (id, kind, why) in lines) Tell(log, id, kind, why, request.Host);
        // the closed part reports each of its fixes it was asked for: one without a line did not run (no part, or one that does not hold it)
        var lacking = ClosedFixes.Where(id => Asked(id, request.Flags) && !lines.Any(l => l.Id == id)).ToList();
        if (lacking.Count > 0)
            log?.LogWarning("These fixes of the game's closed part did not run, so they are not applied: {Patches}", string.Join(", ", lacking.Select(id => PatchNames[id])));
        log?.LogInformation("hr_core answered after {Ms} ms", waited.ElapsedMilliseconds);
        var closed = lines.Where(l => l.Id == "closed").Select(l => ClosedFrom(l.Kind, l.Why)).FirstOrDefault();
        var part = lines.Where(l => l.Id == "payload").Select(l => PartOf(l.Kind, l.Why)).FirstOrDefault();
        bool Applied(string id) => lines.Any(l => l.Id == id && l.Kind == 'a');
        bool? redirected = lines.Any(l => l.Id == "crash_redirect") ? Applied("crash_redirect") : null;
        // a game whose report does not say the content folder patch is off for want of a folder (applied; refused or skipped count as not applied, and so does no line at all: the closed part, whose fix it is, did not run it) tells the server whether the content is mounted with the species fixes now: the game does not run its own code before `go`
        if (request.Launch?.SpeciesReport is { } report && !lines.Any(l => l.Id == "content_folder" && l.Kind == 'o'))
        {
            switch (report(Applied("species_slots") && Applied("species_kin") && Applied("antler_location") && Applied("content_folder")))
            {
                case SpeciesVerdict.FixesFailed: return Refuse(SpeciesRefused) with { Closed = closed, Part = part };
                case SpeciesVerdict.NotConfirmed: return Refuse(SpeciesUnconfirmed) with { Closed = closed, Part = part };
            }
        }
        // the optional part did not run: the player may rather start again, asked while the game still waits for go (docs/launcher.md#start-again)
        if (part is not (null or "started") && request.Launch?.PartMissing is { } goesOn && !goesOn()) return Refuse(Declined) with { Closed = closed, Part = part };
        return game.Write(block + GoAt, D(Go.Run)) ? new(true, null, redirected, Applied("lodge_join") && Applied("lodge_flag") && Applied("lodge_far"), Closed: closed, Part: part) : new(false, Closed: closed, Part: part);
    }

    /// <summary>hr_core's <c>payload</c> line as the <c>part</c> field of the report of a start (docs/hr-core.md#the-payload): <c>started</c>, the return code as digits, or the word for one of the failures without a number; empty for a failure the report has no word for, null for a line that says neither.</summary>
    internal static string? PartOf(char kind, string why)
    {
        const string code = "the payload did not start (code ";
        return (kind, why) switch
        {
            ('a', _) => "started",
            ('n', "bad signature") => "signature",
            ('n', "expired") => "expired",
            ('n', "for another exe") => "other_exe",
            ('n', "the payload could not be mapped") => "no_memory",
            ('n', _) when why.StartsWith(code, StringComparison.Ordinal) && why.EndsWith(')') => why[code.Length..^1],
            ('n', _) => "",
            _ => null,
        };
    }

    /// <summary>The <see cref="Outcome.Refused"/> of a game ended because <see cref="GameLaunch.PartMissing"/> said it must not go on: the player's own choice, nothing is recorded or reported against the start.</summary>
    public const string Declined = "the start was given up before the game went on";

    /// <summary>The <see cref="Outcome.Refused"/> of a game ended because the species report said it must not run (<see cref="GameLaunch.SpeciesReport"/>): the launcher fails that start with its own text, not as an unsupported copy.</summary>
    public const string SpeciesRefused = "the species fixes for the content are not applied";

    /// <summary>The <see cref="Outcome.Refused"/> of a game ended because the server did not take the species report (<see cref="SpeciesVerdict.NotConfirmed"/>): the fixes may be fine, the start fails with a text that says to try again.</summary>
    public const string SpeciesUnconfirmed = "the server did not take the species report";

    static Outcome Refuse(string why) => new(false, why);

    /// <summary>The report's lines, each the id of a fix (or <c>payload</c>), <c>a</c> (applied), <c>n</c> (not applied, with the reason) or <c>o</c> (off); null when it cannot be read.</summary>
    static List<(string Id, char Kind, string Why)>? Report(ISuspendedGame game, uint block)
    {
        if (game.Read(block + 384, 12) is not { } r) return null;
        var (at, length) = (U32(r), Math.Min(U32(r, 8), (uint)ReportCap));
        if (game.Read(at, (int)length) is not { } text) return null;
        return [.. Lines(Encoding.UTF8.GetString(text))];
    }

    internal static IEnumerable<(string Id, char Kind, string Why)> Lines(string report) =>
        report.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t', 3)).Where(p => p is [_, { Length: 1 }, _]).Select(p => (p[0], p[1][0], p[2]));

    /// <summary>One line of the report as launcher.log had it when the launcher applied the fix itself. The host patch is not logged here (its refusal is the start's), nor is a start without a payload.</summary>
    static void Tell(ILogger? log, string id, char kind, string why, string? host)
    {
        if (kind == 's')
        {
            log?.LogInformation("The game's {Patch} is not applied (skipped by the player's setting)", PatchNames.GetValueOrDefault(id, id));
            return;
        }
        switch (id, kind)
        {
            case ("host_patch", _): return;
            case ("closed", _): TellClosed(log, ClosedFrom(kind, why)); return;
            case ("crash_redirect", 'a'): log?.LogInformation("The game's crash reporter is redirected to {Host}", host); return;
            case ("crash_redirect", 'n'): log?.LogWarning("The game's crash reporter stays off, the game starts as it is: {Why}", why); return;
            case ("decompression", 'o'): log?.LogInformation("The game's decompression patch is off (server)"); return;
            case ("file_buffering", 'o'): log?.LogInformation("The game's file buffering patch is off (the drives do not need it)"); return;
            case ("content_folder", 'o'): log?.LogInformation("The game's content folder patch is off (no content folder)"); return;
            // off with the content folder: said by its own line
            case ("species_slots" or "species_kin" or "antler_location" or "own_texts", 'o'): return;
        }
        if (Templates.TryGetValue(id, out var t) && kind is 'a' or 'n')
        {
            if (kind == 'a') log?.LogInformation(t.Applied);
            else log?.LogWarning(t.NotApplied, why);
        }
        else log?.LogWarning("hr_core reported an outcome the launcher does not know: {Id} {Kind} {Why}", id, kind, why);
    }

    static readonly Dictionary<string, (string Applied, string NotApplied)> Templates = new()
    {
        ["goose_call"] = ("The game's goose call patch is applied", "The game's goose call patch is not applied, the game starts without it: {Why}"),
        ["rabbit_sound"] = ("The game's rabbit sound patch is applied", "The game's rabbit sound patch is not applied, the game starts without it: {Why}"),
        ["coat_table"] = ("The game's coat table patch is applied", "The game's coat table patch is not applied, the game starts without it: {Why}"),
        ["dog_answer"] = ("The game's dog answer patch is applied", "The game's dog answer patch is not applied, the game starts without it: {Why}"),
        ["cupid_arrow"] = ("The game's Cupid arrow patch is applied", "The game's Cupid arrow patch is not applied, the game starts without it: {Why}"),
        ["built_in_sight"] = ("The game's built-in sight patch is applied", "The game's built-in sight patch is not applied, the game starts without it: {Why}"),
        ["joint_guard"] = ("The game's joint guard is applied", "The game's joint guard is not applied, the game starts without it: {Why}"),
        ["empty_fetch"] = ("The game's empty fetch patch is applied", "The game's empty fetch patch is not applied, the game starts without it: {Why}"),
        ["body_remove"] = ("The game's body remove guard is applied", "The game's body remove guard is not applied, the game starts without it: {Why}"),
        ["dog_bird"] = ("The game's dog bird patch is applied", "The game's dog bird patch is not applied, the game starts without it: {Why}"),
        ["dog_in_blind"] = ("The game's dog in blind patch is applied", "The game's dog in blind patch is not applied, the game starts without it: {Why}"),
        ["dog_refusal"] = ("The game's dog refusal patch is applied", "The game's dog refusal patch is not applied, the game starts without it: {Why}"),
        ["shot_weapon_name"] = ("The game's shot weapon name patch is applied", "The game's shot weapon name patch is not applied, the game starts without it: {Why}"),
        ["box_announce"] = ("The game's added items patch is applied", "The game's added items patch is not applied, the game starts without it: {Why}"),
        ["item_position"] = ("The game's item position guard is applied", "The game's item position guard is not applied, the game starts without it: {Why}"),
        ["help_hint"] = ("The game's help hint patch is applied", "The game's help hint patch is not applied, the game starts without it: {Why}"),
        ["confirm_score"] = ("The game's confirm kill score patch is applied", "The game's confirm kill score patch is not applied, the game starts without it: {Why}"),
        ["predator_self"] = ("The game's own-predator patch is applied", "The game's own-predator patch is not applied, the game starts without it: {Why}"),
        ["carcass_feeding"] = ("The game's carcass feeding patch is applied", "The game's carcass feeding patch is not applied, the game starts without it: {Why}"),
        ["rack_draw"] = ("The game's antler build patch is applied", "The game's antler build patch is not applied, the game starts without it: {Why}"),
        ["pellet_organs"] = ("The game's pellet organ patch is applied", "The game's pellet organ patch is not applied, the game starts without it: {Why}"),
        ["hit_part"] = ("The game's hit body part patch is applied", "The game's hit body part patch is not applied: {Why}"),
        ["lodge_join"] = ("The game's lodge join patch is applied", "The game's lodge join patch is not applied, the game starts without it: {Why}"),
        ["lodge_flag"] = ("The game's lodge mark patch is applied", "The game's lodge mark patch is not applied, the game starts without it: {Why}"),
        ["lodge_far"] = ("The game's far lodge patch is applied", "The game's far lodge patch is not applied: {Why}"),
        ["lodge_floor"] = ("The game's lodge floor patch is applied", "The game's lodge floor patch is not applied: {Why}"),
        ["lodge_visibility"] = ("The game's lodge visibility patch is applied", "The game's lodge visibility patch is not applied: {Why}"),
        ["lodge_recount"] = ("The game's lodge recount patch is applied", "The game's lodge recount patch is not applied, the game starts without it: {Why}"),
        ["remote_kill"] = ("The game's remote kill patch is applied", "The game's remote kill patch is not applied, the game starts without it: {Why}"),
        ["stuck_death"] = ("The game's stuck death patch is applied", "The game's stuck death patch is not applied, the game starts without it: {Why}"),
        ["spawn_fuel"] = ("The game's spawn fuel patch is applied", "The game's spawn fuel patch is not applied, the game starts without it: {Why}"),
        ["tent_lodge_access"] = ("The game's tent lodge access patch is applied", "The game's tent lodge access patch is not applied, the game starts without it: {Why}"),
        ["lost_track"] = ("The game's lost track patch is applied", "The game's lost track patch is not applied, the game starts without it: {Why}"),
        ["track_jam"] = ("The game's track jam patch is applied", "The game's track jam patch is not applied, the game starts without it: {Why}"),
        ["track_pictures"] = ("The game's track pictures patch is applied", "The game's track pictures patch is not applied, the game starts without it: {Why}"),
        ["track_pick"] = ("The game's track pick patch is applied", "The game's track pick patch is not fully applied: {Why}"),
        ["collectable_pick"] = ("The game's collectable pick patch is applied", "The game's collectable pick patch is not fully applied: {Why}"),
        ["hint_places"] = ("The game's hint places patch is applied", "The game's hint places patch is not fully applied: {Why}"),
        ["migration_spot"] = ("The game's migration spot patch is applied", "The game's migration spot patch is not applied, the game starts without it: {Why}"),
        ["shot_scale"] = ("The game's screenshot size patch is applied", "The game's screenshot size patch is not applied, the game starts without it: {Why}"),
        ["small_turns"] = ("The game's small turns patch is applied", "The game's small turns patch is not applied, the game starts without it: {Why}"),
        ["file_buffering"] = ("The game's file buffering patch is applied", "The game's file buffering patch is not applied, the game starts without it: {Why}"),
        ["animation_list"] = ("The game's animation list patch is applied", "The game's animation list patch is not fully applied: {Why}"),
        ["track_fade"] = ("The game's track fade patch is applied", "The game's track fade patch is not applied, the game starts without it: {Why}"),
        ["keep_tracks"] = ("The game's kept tracks patch is applied", "The game's kept tracks patch is not applied, the game starts without it: {Why}"),
        ["trophy_drag"] = ("The game's trophy drag guard is applied", "The game's trophy drag guard is not applied, the game starts without it: {Why}"),
        ["arrow_bone"] = ("The game's arrow bone guard is applied", "The game's arrow bone guard is not applied, the game starts without it: {Why}"),
        ["mission_call"] = ("The game's mission call guard is applied", "The game's mission call guard is not fully applied: {Why}"),
        ["decoy_message"] = ("The game's decoy message patch is applied", "The game's decoy message patch is not fully applied: {Why}"),
        ["stand_pickup"] = ("The game's stand pick-up patch is applied", "The game's stand pick-up patch is not applied, the game starts without it: {Why}"),
        ["stand_outline"] = ("The game's stand outline patch is applied", "The game's stand outline patch is not applied, the game starts without it: {Why}"),
        ["left_player"] = ("The game's left player patch is applied", "The game's left player patch is not applied, the game starts without it: {Why}"),
        ["dead_bodies"] = ("The game's dead animal patch is applied", "The game's dead animal patch is not applied, the game starts without it: {Why}"),
        ["sunken_animals"] = ("The game's sunken animal patch is applied", "The game's sunken animal patch is not applied, the game starts without it: {Why}"),
        ["overheating"] = ("The game's overheating patch is applied", "The game's overheating patch is not applied, the game starts without it: {Why}"),
        ["dog_stay"] = ("The game's dog stay patch is applied", "The game's dog stay patch is not applied, the game starts without it: {Why}"),
        ["frameless_start"] = ("The game's frameless start patch is applied", "The game's frameless start patch is not applied, the window is made borderless after it opens: {Why}"),
        ["day_end"] = ("The game's end of day patch is applied", "The game's end of day patch is not applied: {Why}"),
        ["key_bindings"] = ("The game's key binding patch is applied", "The game's key binding patch is not applied, the game starts anyway (each template keeps its length, a template written calls the pages' callback object, one not written does nothing as before): {Why}"),
        ["decompression"] = ("The game's decompression patch is applied", "The game's decompression patch is not applied, the game starts without it: {Why}"),
        ["species_slots"] = ("The game's species slots patch is applied", "The game's species slots patch is not applied, the game starts without the content folder: {Why}"),
        ["species_kin"] = ("The game's species kin patch is applied", "The game's species kin patch is not applied, the game starts without the content folder: {Why}"),
        ["antler_location"] = ("The game's antler location patch is applied", "The game's antler location patch is not applied, the game starts without the content folder: {Why}"),
        ["content_folder"] = ("The game's content folder patch is applied", "The game's content folder patch is not applied, the game starts without it: {Why}"),
        ["own_texts"] = ("The game's own texts patch is applied", "The game's own texts patch is not applied, the game starts without it: {Why}"),
        ["guest_clock"] = ("The game's guest clock patch is applied", "The game's guest clock patch is not applied, the game starts without it: {Why}"),
        ["guest_calls"] = ("The game's guest calls patch is applied", "The game's guest calls patch is not applied, the game starts without it: {Why}"),
        ["caller_sender"] = ("The game's unknown caller patch is applied", "The game's unknown caller patch is not applied, the game starts without it: {Why}"),
        ["late_pong"] = ("The game's late answer patch is applied", "The game's late answer patch is not applied, the game starts without it: {Why}"),
        ["lost_page"] = ("The game's missed reconnect patch is applied", "The game's missed reconnect patch is not applied, the game starts without it: {Why}"),
        ["device_lost"] = ("The game's lost device patch is applied", "The game's lost device patch is not applied, the game starts without it: {Why}"),
        ["sound_device"] = ("The game's sound device patch is applied", "The game's sound device patch is not applied, the game starts without it: {Why}"),
        ["wide_view"] = ("The game's wide view patch is applied", "The game's wide view patch is not applied, the game starts without it: {Why}"),
        ["host_answer"] = ("The game's host answer patch is applied", "The game's host answer patch is not applied, the game starts without it: {Why}"),
        ["flock_landing"] = ("The game's flock landing patch is applied", "The game's flock landing patch is not applied, the game starts without it: {Why}"),
        ["flock_air"] = ("The game's flock air patch is applied", "The game's flock air patch is not applied, the game starts without it: {Why}"),
        ["goose_flocks"] = ("The game's goose flocks patch is applied", "The game's goose flocks patch is not applied, the game starts without it: {Why}"),
        ["flock_two"] = ("The game's second flock patch is applied", "The game's second flock patch is not applied, the game starts without it: {Why}"),
        ["reindeer_herds"] = ("The game's reindeer herds patch is applied", "The game's reindeer herds patch is not applied, the game starts without it: {Why}"),
        ["empty_ammo"] = ("The game's empty ammo patch is applied", "The game's empty ammo patch is not applied, the game starts without it: {Why}"),
        ["screen_ratio"] = ("The game's screen ratio patch is applied", "The game's screen ratio patch is not applied, the game starts without it: {Why}"),
        ["scope_shape"] = ("The game's scope shape patch is applied", "The game's scope shape patch is not applied, the game starts without it: {Why}"),
        ["scope_frame"] = ("The game's scope frame patch is applied", "The game's scope frame patch is not applied, the game starts without it: {Why}"),
        ["photo_click"] = ("The game's photo click patch is applied", "The game's photo click patch is not applied, the game starts without it: {Why}"),
        ["item_sound"] = ("The game's item sound patch is applied", "The game's item sound patch is not applied, the game starts without it: {Why}"),
        ["blind_seat"] = ("The game's blind seat patch is applied", "The game's blind seat patch is not applied, the game starts without it: {Why}"),
        ["log_lock"] = ("The game's log lock is applied", "The game's log lock is not applied, the game starts without it: {Why}"),
        ["payload"] = ("The game's payload is started", "The game's payload is not started, the game starts without it: {Why}"),
    };

    /// <summary>The fixes that are the closed part's (hr_core's <c>AWAKE</c>, docs/hr-core.md#the-closed-part).</summary>
    static readonly string[] ClosedFixes = [
        "rabbit_sound", "coat_table", "dog_answer", "cupid_arrow", "built_in_sight", "dog_in_blind", "dog_refusal", "help_hint", "confirm_score", "rack_draw", "pellet_organs", "hit_part",
        "lodge_join", "lodge_flag", "lodge_visibility", "spawn_fuel", "tent_lodge_access", "lost_track", "track_jam", "track_pictures", "hint_places", "shot_scale", "small_turns", "decoy_message",
        "stand_outline", "left_player", "overheating", "dog_stay", "frameless_start", "guest_clock", "sound_device", "screen_ratio", "track_pick", "collectable_pick",
        "predator_self", "lodge_recount", "keep_tracks", "dead_bodies", "guest_calls", "flock_air", "goose_flocks", "flock_two", "reindeer_herds",
        "species_slots", "species_kin", "antler_location", "content_folder", "own_texts", "carcass_feeding", "scope_shape", "scope_frame", "photo_click", "item_sound",
    ];

    /// <summary>The fixes a player may leave out (<c>skip_patches</c>), each by hr_core's id with what <c>launcher.log</c> calls it: every one of <see cref="Templates"/> but the payload, and the crash reporter's redirect. Never the host patch.</summary>
    internal static readonly Dictionary<string, string> PatchNames = Templates.Where(t => t.Key != "payload")
        .ToDictionary(t => t.Key, t => t.Value.Applied["The game's ".Length..t.Value.Applied.IndexOf(" is ", StringComparison.Ordinal)])
        .Append(new("crash_redirect", "crash reporter")).ToDictionary();

    /// <summary>
    /// The launch block (<see cref="BlockSize"/> bytes) of a page whose report starts at <paramref name="report"/> and, when the start leaves fixes out, whose list of them is at <paramref name="skip"/>. A seed that is not 16 bytes is left zero; a launch id, a built-in name or a name to use that is not ASCII or longer than its field
    /// (63, 127, 127) is left empty: hr_core then refuses a name with the reason of a wrong one.
    /// </summary>
    public static byte[] Block(Request request, uint entry, byte[] entryBytes, uint payload, uint payloadLength, uint report, uint skip = 0)
    {
        var b = new byte[BlockSize];
        "HRLB"u8.CopyTo(b);
        Put(b, 4, 1);
        Put(b, 16, request.Flags);
        Put(b, 20, entry);
        entryBytes.AsSpan(0, 8).CopyTo(b.AsSpan(24));
        if (request.Launch?.Seed is { Length: 16 } seed) seed.CopyTo(b, 32);
        Put(b, 48, payload);
        Put(b, 52, payloadLength);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(56), (ulong)request.Now);
        Text(b, 64, 63, request.Launch?.LaunchId);
        Text(b, 128, 127, request.Canonical);
        Text(b, 256, 127, request.Host);
        Put(b, 384, report);
        Put(b, 388, ReportCap);
        Put(b, 396, skip);
        return b;
    }

    static void Text(byte[] block, int at, int max, string? text)
    {
        if (text is null || text.Length > max || !Ascii.IsValid(text)) return;
        block[at] = (byte)text.Length;
        Encoding.ASCII.GetBytes(text, block.AsSpan(at + 1));
    }

    /// <summary>
    /// The routine of the execute-read page at <paramref name="code"/>, written at <see cref="StubAt"/> in it (its texts at <see cref="LoadLibraryAt"/>, <see cref="ExitProcessAt"/>, <see cref="SleepAt"/> and <see cref="KernelAt"/>): loads the DLL through the game's import slots
    /// <paramref name="getModule"/> (<c>GetModuleHandleW</c> or <c>GetModuleHandleA</c>, the text at <see cref="KernelAt"/> in its width) and <paramref name="getProc"/> (<c>GetProcAddress</c>), calls its <c>init</c> (<paramref name="init"/> from the DLL's
    /// base) with the block at the start of the read-write page <paramref name="data"/> and jumps to the game's entry with every register as the game had it. When a step returns 0 it sets the status to <see cref="Status.LoadFailed"/>, sleeps
    /// <see cref="EndAfterMs"/> ms (<c>Sleep</c>, not a loop: no CPU while the launcher ends the game) and ends the game itself with <c>ExitProcess(1)</c>; when <c>kernel32.dll</c>, <c>ExitProcess</c> or <c>Sleep</c> cannot be found it spins. It uses absolute addresses only.
    /// </summary>
    public static byte[] Stub(uint code, uint data, uint image, uint getModule, uint getProc, uint init, uint entry) => [
        // pushad; pushfd; GetModuleHandle("kernel32.dll"); 0: jz to the failure
        .. H("60 9C 68"), .. D(code + KernelAt), .. H("FF15"), .. D(image + getModule), .. H("85C0 7432"),
        // GetProcAddress(it, "LoadLibraryW"); 0: jz to the failure
        .. H("68"), .. D(code + LoadLibraryAt), .. H("50 FF15"), .. D(image + getProc), .. H("85C0 7422"),
        // LoadLibraryW(the DLL's path); 0: jz to the failure
        .. H("68"), .. D(data + PathAt), .. H("FFD0 85C0 7417"),
        // init(block), cdecl; the registers and flags back; push the entry; ret
        .. H("05"), .. D(init), .. H("68"), .. D(data), .. H("FFD0 83C404 9D 61 68"), .. D(entry), .. H("C3"),
        // the failure: mov dword [status], LoadFailed; GetModuleHandle("kernel32.dll") into esi; 0: jz to the spin
        .. H("C705"), .. D(data + StatusAt), .. D(Status.LoadFailed),
        .. H("68"), .. D(code + KernelAt), .. H("FF15"), .. D(image + getModule), .. H("85C0 742F 89C6"),
        // GetProcAddress(esi, "ExitProcess") into edi; GetProcAddress(esi, "Sleep"); 0: jz to the spin
        .. H("68"), .. D(code + ExitProcessAt), .. H("56 FF15"), .. D(image + getProc), .. H("85C0 741D 89C7"),
        .. H("68"), .. D(code + SleepAt), .. H("56 FF15"), .. D(image + getProc), .. H("85C0 740B"),
        // Sleep(EndAfterMs); ExitProcess(1); the spin: pause; jmp to the pause
        .. H("68"), .. D(EndAfterMs), .. H("FFD0 6A01 FFD7 F390 EBFC"),
    ];

    /// <summary>How long the stub sleeps for the launcher to end the game after a failure: 120 s.</summary>
    const uint EndAfterMs = 120000;

    /// <summary>Whether <paramref name="dll"/> (default <see cref="DllPath"/>) accepts a payload: it was built with a payload key and so exports <c>payload_keyed</c>. Without it the launcher never fetches a payload.</summary>
    public static bool AcceptsPayload(string? dll = null) => ExportRva(dll ?? DllPath, "payload_keyed") is not null;

    /// <summary>Whether <paramref name="dll"/> loads a closed part: it was built with the release's lock naming one and so exports <c>closed_expected</c>.</summary>
    public static bool ExpectsClosed(string dll) => ExportRva(dll, "closed_expected") is not null;

    /// <summary>The offset from the DLL's base of its export <paramref name="name"/>; null when the file is missing, unreadable, no 32-bit DLL or has no such export.</summary>
    public static uint? ExportRva(string path, string name)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(path));
            if (pe.PEHeaders.PEHeader is not { Magic: PEMagic.PE32, ExportTableDirectory: { Size: > 0 } exports }) return null;
            var dir = Bytes(pe, exports.RelativeVirtualAddress, 40);
            var (count, functions, names, ordinals) = (U32(dir, 24), (int)U32(dir, 28), (int)U32(dir, 32), (int)U32(dir, 36));
            for (var i = 0; i < count; i++)
            {
                if (!ExportNamed(pe, (int)U32(Bytes(pe, names + 4 * i, 4)), name)) continue;
                var ordinal = BinaryPrimitives.ReadUInt16LittleEndian(Bytes(pe, ordinals + 2 * i, 2));
                var rva = U32(Bytes(pe, functions + 4 * ordinal, 4));
                // an address inside the export directory is a forward to another DLL, not code
                return rva == 0 || rva >= exports.RelativeVirtualAddress && rva < exports.RelativeVirtualAddress + exports.Size ? null : rva;
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException or ArgumentException) { return null; }
    }

    static bool ExportNamed(PEReader pe, int rva, string name)
    {
        var block = pe.GetSectionData(rva);
        return block.Length > name.Length && block.GetReader(0, name.Length + 1).ReadBytes(name.Length + 1).AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(name + "\0"));
    }

    static byte[] Bytes(PEReader pe, int rva, int count)
    {
        var block = pe.GetSectionData(rva);
        if (block.Length < count) throw new BadImageFormatException();
        return block.GetReader(0, count).ReadBytes(count);
    }

    /// <summary>The entry's and the import directory's offsets from the in-memory headers of a 32-bit exe (mapped while it is suspended); null when they cannot be read.</summary>
    internal static (uint Entry, uint Imports)? Headers(ISuspendedGame game, uint image)
    {
        if (game.Read(image, 64) is not { } dos || dos[0] != 'M' || dos[1] != 'Z') return null;
        // the signature, the file header (20 bytes), then the optional header: AddressOfEntryPoint at 16, NumberOfRvaAndSizes at 92, the import directory at 104
        if (game.Read(image + U32(dos, 60), 136) is not { } nt || U32(nt) != 17744 || BinaryPrimitives.ReadUInt16LittleEndian(nt.AsSpan(24)) != 267 || U32(nt, 116) < 2) return null;
        var (entry, imports) = (U32(nt, 40), U32(nt, 128));
        return entry == 0 || imports == 0 ? null : (entry, imports);
    }

    /// <summary>
    /// The offsets of the exe's import slots of <c>GetProcAddress</c> and of <c>GetModuleHandleW</c> (<paramref name="Wide"/>), else <c>GetModuleHandleA</c>, matched by name in any DLL's imports (the DLL may be named by an API set).
    /// The names are read from the lookup table, or from the slots themselves when there is none (the loader has not filled them yet). Null when one is missing or the directory cannot be read.
    /// </summary>
    internal static (uint GetProc, uint GetModule, bool Wide)? Slots(ISuspendedGame game, uint image, uint directory)
    {
        uint? proc = null, wide = null, narrow = null;
        for (var d = image + directory; ; d += 20)
        {
            if (game.Read(d, 20) is not { } desc) return null;
            if (U32(desc, 12) == 0) break;
            var (lookup, slots) = (U32(desc), U32(desc, 16));
            var names = lookup != 0 ? lookup : slots;
            for (var i = 0u; ; i++)
            {
                if (game.Read(image + names + 4 * i, 4) is not { } t) return null;
                var thunk = U32(t);
                if (thunk == 0) break;
                if ((thunk & 2147483648) != 0) continue; // by ordinal
                var slot = slots + 4 * i;
                // the hint (2 bytes), then the name
                if (proc is null && Named(game, image + thunk + 2, "GetProcAddress\0"u8)) proc = slot;
                else if (wide is null && Named(game, image + thunk + 2, "GetModuleHandleW\0"u8)) wide = slot;
                else if (narrow is null && Named(game, image + thunk + 2, "GetModuleHandleA\0"u8)) narrow = slot;
            }
        }
        return proc is { } p && (wide ?? narrow) is { } m ? (p, m, wide is not null) : null;
    }

    static bool Named(ISuspendedGame game, uint at, ReadOnlySpan<byte> name) => game.Read(at, name.Length) is { } found && found.AsSpan().SequenceEqual(name);

    /// <summary>Writes and reads back.</summary>
    static bool WriteBack(ISuspendedGame game, uint at, byte[] bytes) => game.Write(at, bytes) && game.Read(at, bytes.Length) is { } back && back.AsSpan().SequenceEqual(bytes);

    static byte[] D(uint value) => BitConverter.GetBytes(value);
    static byte[] H(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    static uint U32(byte[] b, int at = 0) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
    static void Put(byte[] b, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), value);
}
