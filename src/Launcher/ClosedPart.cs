using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Resurgence.Services;
using ClosedOutcome = Resurgence.Launcher.HrCore.ClosedOutcome;
using ClosedState = Resurgence.Launcher.HrCore.ClosedState;

namespace Resurgence.Launcher;

/// <summary>
/// The closed part as the launcher sees it (docs/hr-core.md#the-closed-part): <c>hr_closed.dll</c> beside <c>hr_core.dll</c>. Before a start it decides whether hr_core loads the file (<see cref="Open"/>); after it, it keeps what
/// happened for the problem report and the server's numbers, and remembers a file that failed (<see cref="Prefs.ClosedFailed"/>), so that this launcher version does not load it again. Nothing about the game depends on it.
/// </summary>
/// <param name="version">The launcher's version: a remembered failure holds for this one.</param>
/// <param name="core">hr_core.dll: the file lies beside it, and only a build of it that expects one loads it (<see cref="HrCore.ExpectsClosed"/>).</param>
/// <param name="own">The launcher's exe: the file's signer must be its signer.</param>
public sealed class ClosedPart(Prefs prefs, Action save, string version, ILogger? log, string? core = null, string? own = null)
{
    public const string Dll = "hr_closed.dll";

    readonly string core = core ?? HrCore.DllPath;
    readonly string? own = own ?? Environment.ProcessPath;
    string? sending;  // the version and day of the newest report on its way to the server

    /// <summary>Windows' signature check of the file (<see cref="Authenticode.Verify"/>); a test stands in for an answer of this PC it cannot bring about.</summary>
    internal Func<string, int>? Verify { get; init; }

    /// <summary>How the closed part did in the last start that looked for it; null before one.</summary>
    public ClosedOutcome? Last { get; private set; }

    /// <summary>The closed part's line of the problem report; null when there is nothing to say (this launcher expects none and none lies there, or no start has run and none failed).</summary>
    public string? Summary => Last is { } last ? HrCore.Describe(last) : prefs.ClosedFailed is { } f && f.Version == version ? "failed in an earlier run: " + f.Why : null;

    /// <summary>
    /// The file the start about to run has hr_core load, held open so that what was checked is what the game loads; null when it is not to be loaded: this launcher expects none, it is not there, it failed for this launcher version before
    /// or its signature is not the launcher's or could not be checked. Every such answer is logged and kept; only one that is about the file itself is remembered for later starts.
    /// </summary>
    public Held? Open()
    {
        var file = Path.Combine(Path.GetDirectoryName(core)!, Dll);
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
            stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            var sha = Convert.ToHexStringLower(SHA256.HashData(stream));
            if (prefs.ClosedFailed is { } f && f.Version == version && f.Sha256 == sha) Tell(new(ClosedState.LeftOut, f.Why));
            else if (Authenticode.Refusal(file, own, log, Verify) is { } refusal)
            {
                var refused = new ClosedOutcome(ClosedState.BadSignature, refusal.Why);
                Tell(refused);
                if (refusal.Final) Keep(refused, sha);
            }
            else held = new(this, stream, sha);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { Tell(new(ClosedState.Missing)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Tell(new(ClosedState.LoadFailed, e.Message)); }
        finally { if (held is null) stream?.Dispose(); }
        return held;
    }

    void Tell(ClosedOutcome outcome)
    {
        Last = outcome;
        HrCore.TellClosed(log, outcome);
    }

    /// <summary>Keeps how the start went (hr_core's lines are logged already) and, when the file itself failed, remembers it: this launcher version tries it no more, another version or another file does.</summary>
    void Keep(ClosedOutcome outcome, string sha)
    {
        Last = outcome;
        if (outcome.State is not (ClosedState.BadSignature or ClosedState.LoadFailed or ClosedState.Crashed or ClosedState.Hung)) return;
        prefs.ClosedFailed = new(version, sha, HrCore.Describe(outcome));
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

    /// <summary>The checked file of one start, open for reading only until the start is over.</summary>
    public sealed class Held(ClosedPart part, FileStream file, string sha256) : IDisposable
    {
        /// <summary>How hr_core's load went; null: the start says nothing about it.</summary>
        public void Ended(ClosedOutcome? outcome)
        {
            if (outcome is not null) part.Keep(outcome, sha256);
        }

        public void Dispose() => file.Dispose();
    }
}
