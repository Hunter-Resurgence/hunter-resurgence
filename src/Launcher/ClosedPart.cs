using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Resurgence.Services;
using Velopack.Locators;
using ClosedOutcome = Resurgence.Launcher.HrCore.ClosedOutcome;
using ClosedState = Resurgence.Launcher.HrCore.ClosedState;

namespace Resurgence.Launcher;

/// <summary>
/// The closed part as the launcher sees it (docs/hr-core.md#the-closed-part): <c>hr_closed.dll</c> beside <c>hr_core.dll</c>. Before a start it decides whether hr_core loads the file (<see cref="Open"/>); after it, it keeps what
/// happened for the problem report and the server's numbers, and remembers a file that failed (<see cref="Prefs.ClosedFailed"/>). A file that is missing or is not the release's is never loaded, and is taken again from the installed version's package.
/// Nothing about the game depends on it.
/// </summary>
/// <param name="version">The launcher's version: a remembered failure holds for this one.</param>
/// <param name="core">hr_core.dll: the file lies beside it, and only a build of it that expects one loads it (<see cref="HrCore.ExpectsClosed"/>).</param>
/// <param name="own">The launcher's exe: the file's signer must be its signer.</param>
public sealed class ClosedPart(Prefs prefs, Func<bool> save, string version, ILogger? log, string? core = null, string? own = null)
{
    public const string Dll = "hr_closed.dll";

    readonly string core = core ?? HrCore.DllPath;
    readonly string? own = own ?? Environment.ProcessPath;
    readonly object gate = new();  // the game check and a start may look at the file at once
    string? sending;  // the version and day of the newest report on its way to the server
    string? said;  // the reason of the last fetch that failed: a reason that stays is logged once

    /// <summary>The SHA-256 of the file this launcher was built with (the project file takes it from <c>HR_CLOSED_DLL</c>, signed by then); null for a build without one.</summary>
    static readonly string? Packed = typeof(ClosedPart).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "HrClosedSha256")?.Value;

    /// <summary>Windows' signature check of the file (<see cref="Authenticode.Verify"/>); a test stands in for an answer of this PC it cannot bring about.</summary>
    internal Func<string, int>? Verify { get; init; }

    /// <summary>The SHA-256 the file must have (<see cref="Packed"/>); null: nothing is fetched and the player is told nothing.</summary>
    internal string? Expected { get; init; } = Packed;

    /// <summary>The installed version's full package; null when the launcher was not installed. After a setup or an update it lies in Velopack's packages folder, until a newer version's download removes it.</summary>
    internal Func<string?> Package { get; init; } = () => PackageOf(VelopackLocator.IsCurrentSet ? VelopackLocator.Current : null);

    internal static string? PackageOf(IVelopackLocator? installed) =>
        installed is { AppId: { } id, PackagesDir: { } folder, CurrentlyInstalledVersion: { } current } ? Path.Combine(folder, $"{id}-{current.ToNormalizedString()}-full.nupkg") : null;

    internal Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>How the closed part did in the last start that looked for it; null before one.</summary>
    public ClosedOutcome? Last { get; private set; }

    /// <summary>The closed part's line of the problem report; null when there is nothing to say (this launcher expects none and none lies there, or no start has run and none failed).</summary>
    public string? Summary => Last is { } last ? HrCore.Describe(last) : Failure is { } f && f.Version == version ? "failed in an earlier run: " + f.Why : null;

    string Today => Now().UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    string Beside => Path.Combine(Path.GetDirectoryName(core)!, Dll);

    static readonly TimeSpan AfterACrash = TimeSpan.FromHours(24);

    /// <summary>A crash or a hang: the file gets one more try, <see cref="AfterACrash"/> later; any other failure is tried again every day.</summary>
    static bool Fatal(ClosedFailure f) =>
        f.Why.StartsWith(HrCore.Describe(new(ClosedState.Crashed)), StringComparison.Ordinal) || f.Why.StartsWith(HrCore.Describe(new(ClosedState.Hung)), StringComparison.Ordinal);

    /// <summary>What the settings remember; null also for a damaged entry.</summary>
    ClosedFailure? Failure => prefs.ClosedFailed is { Version: not null, Sha256: not null, Why: not null } f ? f : null;

    ClosedFailure? Remembered(string sha) => Failure is { } f && f.Version == version && f.Sha256 == sha ? f : null;

    /// <summary>The file crashed or hung the game before and has not run since; it may by now be remembered for another failure.</summary>
    static bool AfterCrash(ClosedFailure f) => Fatal(f) || f.Crashed is not null;

    /// <summary>Until when a start leaves the remembered file out, in words; null: this start tries it. A clock set back brings no try.</summary>
    string? OffUntil(ClosedFailure f)
    {
        if (f.Again) return "the next launcher version";
        DateTimeOffset until;
        if (!Fatal(f))
        {
            if (f.Day != Today) return null;
            until = new(Now().UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        }
        else if (f.Crashed is { } at && Now() - at < AfterACrash) until = at <= DateTimeOffset.MaxValue - AfterACrash ? at + AfterACrash : at;
        else return null;
        return until.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The file the start about to run has hr_core load, held open so that what was checked is what the game loads; null when it is not to be loaded: this launcher expects none, it is not there, it is not the file the launcher was built
    /// with, it crashed or hung a game of this launcher version less than a day ago or for a second time, it failed earlier today, or its signature is not the launcher's or could not be checked. Every such answer is logged and kept; only one that is about the file itself
    /// and that the next start cannot see again for itself is remembered for later starts.
    /// </summary>
    public Held? Open()
    {
        lock (gate)
        {
            var file = Beside;
            if (!HrCore.ExpectsClosed(core))
            {
                // a launcher that expects none loads none, whatever lies there
                if (File.Exists(file)) Tell(new(ClosedState.NotExpected));
                return null;
            }
            FileStream? stream = null;
            Held? held = null;
            try
            {
                (stream, var sha) = Find(file);
                if (stream is null) Tell(new(ClosedState.Missing));
                // the build says which file is its own: no other one is loaded, whoever signed it
                else if (Expected is not null && !IsExpected(sha)) Tell(new(ClosedState.LoadFailed, "it is not this launcher's file"));
                else if (Remembered(sha) is { } f && OffUntil(f) is { } until) Tell(new(ClosedState.LeftOut, $"{f.Why}; off until {until}"));
                else if (Authenticode.Refusal(file, own, log, Verify) is { } refusal)
                {
                    var refused = new ClosedOutcome(ClosedState.BadSignature, refusal.Why);
                    Tell(refused);
                    if (refusal.Final) Keep(refused, sha);
                }
                else
                {
                    ClosedFailure? before = null;  // what was remembered when this start is the one more try
                    // the one more try after a crash or a hang is noted before the game runs, so that a start that never says how it went is not followed by another one; not noted, it is not made
                    if (Remembered(sha) is { } tried && AfterCrash(tried))
                    {
                        prefs.ClosedFailed = tried with { Day = Today, Crashed = Now() };
                        if (save())
                        {
                            before = tried;
                            log?.LogInformation("The game's closed fixes part is tried again after a crash or hang");
                        }
                        else
                        {
                            prefs.ClosedFailed = tried;
                            Tell(new(ClosedState.LeftOut, $"{tried.Why}; off while the settings cannot be saved"));
                            return null;
                        }
                    }
                    held = new(this, stream, sha, before);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Tell(new(ClosedState.LoadFailed, e.Message)); }
            finally { if (held is null) stream?.Dispose(); }
            return held;
        }
    }

    /// <summary>For the game check: whether the player should hear that a part of the launcher is missing or blocked. A missing or changed file is fetched first; nothing is loaded. A crash or a hang is not said: there is nothing the player
    /// could do about it. A build without the file's SHA-256 says nothing.</summary>
    public bool Broken()
    {
        lock (gate)
        {
            if (Expected is null || !HrCore.ExpectsClosed(core)) return false;
            try
            {
                var (stream, sha) = Find(Beside);
                using (stream)
                    // the signature is asked anew, not remembered: what a start would refuse shows after a reopening too, and no longer once the file or Windows' answer is good
                    return stream is null || !IsExpected(sha) || Remembered(sha) is { } f && !Fatal(f) || Authenticode.Refusal(Beside, own, null, Verify) is not null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
        }
    }

    bool IsExpected(string sha) => sha.Equals(Expected, StringComparison.OrdinalIgnoreCase);

    /// <summary>The file, fetched again first when it is not the release's: open for reading with its SHA-256, or a null stream when it is not there.</summary>
    (FileStream? Stream, string Sha) Find(string file)
    {
        var found = Read(file);
        var fetched = false;
        if (Expected is not null && (found.Stream is null || !IsExpected(found.Sha)))
        {
            found.Stream?.Dispose();
            fetched = Fetch(file);
            found = Read(file);
        }
        // a file that is gone, or has just been put back, is a change: what failed before for another reason than a crash is tried at once
        if ((fetched || found.Stream is null) && Failure is { } f && !Fatal(f) && (f.Crashed is null || f.Day is not null))
        {
            prefs.ClosedFailed = f.Crashed is null ? null : f with { Day = null };  // a crash before it is not forgotten
            save();
        }
        return found;

        static (FileStream? Stream, string Sha) Read(string file)
        {
            FileStream stream;
            for (var again = 3; ; again--)
            {
                try
                {
                    stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                    break;
                }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (null, ""); }
                // another launcher that is putting the file in place holds it for that instant
                catch (Exception e) when (again > 0 && e is IOException or UnauthorizedAccessException) { Thread.Sleep(20); }
            }
            try { return (stream, Convert.ToHexStringLower(SHA256.HashData(stream))); }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
    }

    /// <summary>Puts the release's file from the installed version's package in <paramref name="file"/>'s place; false, with a log line, when that could not be done and nothing changed. Once the writing began, this day is used up: an antivirus
    /// that removes or refuses the file would otherwise tell the player at every start. A package that is not there or cannot be read, and a file a start holds, cost nothing: the next start tries again.</summary>
    bool Fetch(string file)
    {
        var day = $"{version} {Today}";
        if (prefs.ClosedFetched == day) return false;
        var part = $"{file}.{Guid.NewGuid():N}.part";  // another launcher may be fetching too
        var writing = false;
        try
        {
            if (Package() is not { } package || !File.Exists(package)) throw new FileNotFoundException("this version's package is not on this PC");
            byte[] bytes;
            using (var zip = ZipFile.OpenRead(package))
            {
                var entry = zip.GetEntry("lib/app/" + Dll) ?? throw new InvalidDataException("the package holds none");
                bytes = new byte[entry.Length];
                using var content = entry.Open();
                content.ReadExactly(bytes);
            }
            if (!IsExpected(Convert.ToHexStringLower(SHA256.HashData(bytes)))) throw new InvalidDataException("the package's file is not this launcher's");
            if (InUse(file)) throw new IOException("a game start holds the file");
            writing = true;
            File.WriteAllBytes(part, bytes);
            if (Authenticode.Refusal(part, own, log, Verify) is { } refusal) throw new InvalidDataException(refusal.Why);
            File.Move(part, file, overwrite: true);  // in one step
            log?.LogInformation("The game's closed fixes part was fetched again from this version's package");
            said = null;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            writing &= !InUse(file);  // a start that took the file meanwhile is no antivirus
            if (said != e.Message) log?.LogWarning("The game's closed fixes part was not fetched again: {Why}", said = e.Message);
            return false;
        }
        finally
        {
            if (writing)
            {
                prefs.ClosedFetched = day;
                save();
            }
            try { File.Delete(part); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }  // left behind: the next update replaces the folder
        }
    }

    /// <summary>Whether someone holds the file so that nothing can be put in its place: a start of this or another launcher, or the game that loaded it.</summary>
    static bool InUse(string file)
    {
        try
        {
            new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete).Dispose();
            return false;
        }
        catch (IOException e) { return e.HResult == unchecked((int)0x80070020); }  // a sharing violation; not there is none
        catch (UnauthorizedAccessException) { return false; }  // the writing is refused: the attempt finds that out itself
    }

    void Tell(ClosedOutcome outcome)
    {
        Last = outcome;
        HrCore.TellClosed(log, outcome);
    }

    /// <summary>Keeps how the start went (hr_core's lines are logged already) and, when the file itself failed, remembers it. A file that crashed or hung and does so again in its one more try is left out for as long as this launcher version and that file last; one that is only blocked then is tried again like any blocked file. A file that ran is no longer remembered.</summary>
    void Keep(ClosedOutcome outcome, string sha, bool retry = false)
    {
        Last = outcome;
        var before = Failure is { } f && f.Version == version && AfterCrash(f) ? f : null;
        if (outcome.State is ClosedState.Ran && (before is null || before.Sha256 == sha) && prefs.ClosedFailed is not null) prefs.ClosedFailed = null;
        else if (outcome.State is ClosedState.BadSignature or ClosedState.LoadFailed or ClosedState.Crashed or ClosedState.Hung)
        {
            var failed = new ClosedFailure(version, sha, HrCore.Describe(outcome), Today);
            if (Fatal(failed)) failed = failed with { Crashed = Now(), Again = retry || before is { Again: true } && before.Sha256 == sha };
            else if (before is not null)
            {
                if (before.Sha256 != sha || before.Again) return;  // the crash stays remembered
                failed = failed with { Crashed = before.Crashed ?? Now() };
            }
            prefs.ClosedFailed = failed;
        }
        else return;
        save();
    }

    /// <summary>The report for the server: once per launcher version and UTC day; null when there is nothing to report, the server has counted this day, or the day's report is on its way (<see cref="ReportAnswered"/> ends that).</summary>
    public ClosedDayReport? TakeReport(DateTimeOffset now)
    {
        var value = Last?.State switch
        {
            null or ClosedState.NotExpected => null,
            ClosedState.Ran => "ran",
            ClosedState.Missing => "missing",
            _ => "failed",
        };
        var day = $"{version} {now.UtcDateTime:yyyy-MM-dd}";
        if (value is null || prefs.ClosedReported == day || sending == day) return null;
        sending = day;
        return new(value, day);
    }

    /// <summary>The server counted <paramref name="report"/> (<paramref name="counted"/>): its day is done. Otherwise the next start of that day takes it again. The answer for a day before the one now on its way says nothing: that day is over.</summary>
    public void ReportAnswered(ClosedDayReport report, bool counted)
    {
        if (report.Day != sending) return;
        sending = null;
        if (!counted) return;
        prefs.ClosedReported = report.Day;
        save();
    }

    void Restore(ClosedFailure failure)
    {
        prefs.ClosedFailed = failure;
        save();
    }

    /// <summary>The checked file of one start, open for reading only until the start is over.</summary>
    public sealed class Held(ClosedPart part, FileStream file, string sha256, ClosedFailure? before) : IDisposable
    {
        /// <summary>How hr_core's load went; null: the start says nothing about it.</summary>
        public void Ended(ClosedOutcome? outcome)
        {
            if (outcome is null) return;
            lock (part.gate) part.Keep(outcome, sha256, before is not null);
        }

        /// <summary>Windows blocked the game: the start says nothing of the file, and the one more try this start was is still to come.</summary>
        public void Blocked()
        {
            if (before is null) return;
            lock (part.gate) part.Restore(before);
        }

        public void Dispose() => file.Dispose();
    }
}
