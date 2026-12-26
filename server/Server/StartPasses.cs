// The passes of the server's start that read every account (the hunterscore recount and the missions check) run only when something they read changed, and after the server listens (#1308).
// A server update that changed none of it left the server without an answer for the 100 seconds or more they take, long enough for the game to give up the hunts.
// On live data loading took 12 s and the passes 118 s, and the game gives up a hunt's connection after about 90 s: hence they run after the listen.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The catalogue and the achievement definitions of the connect reply as text (<see cref="StartPasses.Stamp"/>).</summary>
    internal string CatalogueText() => application.ToJsonString() + (connect["achievements"]?.ToJsonString() ?? "");
}

public static class StartPasses
{
    /// <summary>The file in the data folder that holds the stamp of the last start whose passes ran to the end. A database copy put back by hand (docs/deploy.md, "Backups") or a server image from before #1308 run on the data (docs/deploy.md, "Rollback") needs it deleted.</summary>
    // Why delete it then: such an image runs its own passes at every start and never writes this file, so the stamp still names the build before it and the next deploy would skip the passes.
    public const string StampFile = "passes.stamp";

    static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    static string HashFile(string? file) => file is not null && File.Exists(file) ? Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)))[..16] : "none";

    /// <summary>The settings that change what the passes judge: named animals placed (a harvest meets a named animal's objective by its place), and whether the server is a community one.</summary>
    public static string Settings(JsonObject cfg) => $"{(bool?)cfg["spawn_named_animals"] ?? false}|{(bool?)cfg["offline_mode"] ?? true}";

    /// <summary>The build id of the server's assembly: any change of the server's code changes it (a deterministic build keeps it for the same source), so a release that touches the code that judges runs the passes again and nobody has to remember to say so.</summary>
    public static string Build => typeof(StartPasses).Assembly.ManifestModule.ModuleVersionId.ToString("N");

    /// <summary>Everything the passes read: the build of the server, the schema, the operator's rules file and shapes file, the facts file, the catalogue and the achievement definitions, the settings, and how
    /// every objective of the catalogue is read in words (the `coverage --rules` report: the reader, the weapons an objective accepts, the overrides). `build`: another build id (a test's). It takes a second or two: call it after the server listens.</summary>
    public static string Stamp(State state, string? rulesFile, string settings, string? build = null, string? areasFile = null) =>
        $"{Store.Version}|{HashFile(rulesFile)}|{HashFile(areasFile)}|{HashFile(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json"))}|{Hash(state.CatalogueText())}|{Hash(string.Join('\n', state.MissionCoverage(rules: true)))}|{Hash(settings)}|{build ?? Build}";

    /// <summary>Did the last start's passes run to the end with this stamp?</summary>
    public static bool Done(string dataDir, string stamp) =>
        Path.Combine(dataDir, StampFile) is var file && File.Exists(file) && File.ReadAllText(file) == stamp;

    /// <summary>The start's decision and the passes (`cfg`: the settings): skipped when the stamp is the one the last complete run left, else <see cref="Run"/>. Returns whether they ran.</summary>
    public static bool RunIfChanged(State state, string dataDir, JsonObject cfg)
    {
        var stamp = Stamp(state, Replay.DataPath(cfg, State.MissionRulesFile), Settings(cfg), areasFile: Replay.DataPath(cfg, State.MissionAreasFile));
        if (Done(dataDir, stamp))
        {
            Console.WriteLine("start passes: nothing they read changed since the last start, skipped");
            return false;
        }
        Console.WriteLine("start passes: something they read changed: the hunterscore recount and the missions check run now, the server answers meanwhile");
        Run(state, dataDir, stamp);
        return true;
    }

    /// <summary>The work of a start that runs after the server listens: the lodge backfill (`lodges`: a community server whose one-time ownership limits pass has run; before it, the start backfills before the
    /// ports open, in the old order) and then the passes. Each is reported on its own and never stops the server; what one did not finish the next start does.</summary>
    public static void AfterListening(State state, string dataDir, JsonObject cfg, bool lodges, StartLog? log = null)
    {
        try
        {
            if (lodges)
                try
                {
                    var since = System.Diagnostics.Stopwatch.GetTimestamp();
                    state.BackfillLodges();
                    log?.After("lodge backfill", since);
                }
                catch (Exception e)
                {
                    Console.WriteLine($"start passes: stopped, the lodge backfill runs again at the next start: {e}");  // the log review looks for this line
                    Resurgence.ErrorReports.Capture(e, "lodge backfill");
                }
            RunIfChanged(state, dataDir, cfg);
        }
        catch (Exception e)
        {
            // the deploy's health check only sees the port open: a pass that fails at every start stays green, and this log line is the only sign
            Console.WriteLine($"start passes: stopped, they run again at the next start: {e}");  // the log review looks for this line
            Resurgence.ErrorReports.Capture(e, "start passes");
        }
        finally { state.LiveReferrals = true; }  // the passes never pay a referral reward themselves (Referrals.cs); a recruit's change meanwhile settles at his next one
    }

    /// <summary>Runs one account's step again when another writer held the lock past the busy timeout (`database is locked`, #2055), so a pass does not stop for good on it; what the step committed before stays.</summary>
    public static void Retry(Action step)
    {
        for (var attempt = 1; ; attempt++)
            try { step(); return; }
            catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteErrorCode == 5 && attempt < 20)
            {
                Console.Error.WriteLine($"database is locked, the account is done again ({attempt})");  // stderr: `admin carcasses` prints JSON lines on stdout
                Thread.Sleep(1000);
            }
    }

    /// <summary>The recount and the missions check, then the stamp: a start that stopped before the end leaves the old stamp, so the next one runs them again. Returns how many objectives the check finished.</summary>
    public static int Run(State state, string dataDir, string stamp)
    {
        var recount = System.Diagnostics.Stopwatch.StartNew();
        state.RecountHunterscores();
        Console.WriteLine($"start passes: hunterscores counted again ({recount.Elapsed.TotalSeconds:0.0} s)");
        var check = System.Diagnostics.Stopwatch.StartNew();
        var confirmed = state.ConfirmMissions();
        if (confirmed > 0)
            Console.WriteLine($"missions: {confirmed} objectives confirmed against the harvests and clues made before this start");
        Console.WriteLine($"start passes: missions checked ({check.Elapsed.TotalSeconds:0.0} s)");
        var file = Path.Combine(dataDir, StampFile);
        File.WriteAllText(file + ".new", stamp);
        File.Move(file + ".new", file, overwrite: true);
        return confirmed;
    }
}
