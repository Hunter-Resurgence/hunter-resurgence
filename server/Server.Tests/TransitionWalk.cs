using Resurgence.Server;

namespace Resurgence.Server.Tests;

/// <summary>The starts a database goes through while decisions are stored, and what others see of a precomputed table after each (its owner always sees everything).</summary>
internal static class TransitionWalk
{
    public static readonly string[] Names = ["off to observe", "observe to enforce", "enforce to off", "stored while off", "lifted while off", "previous release"];

    /// <param name="start">A start of this build in that mode.</param>
    /// <param name="decide">Stores a decision on the hunt: 1 shadowed, 0 shown.</param>
    /// <param name="previous">A start of the release before, on this database.</param>
    /// <param name="others">Whether others see the hunt left out (true) or counted (false), and that its owner sees it counted.</param>
    public static void Run(string name, Action<string> start, Action<int> decide, Action previous, Action<bool> others)
    {
        switch (name)
        {
            case "off to observe":
                start("off");
                decide(1);
                others(false);
                start("observe");
                others(false);
                break;
            case "observe to enforce":
                start("observe");
                decide(1);
                others(false);
                start("enforce");
                others(true);
                break;
            case "enforce to off":
                start("enforce");
                decide(1);
                others(true);
                start("off");
                others(false);
                break;
            case "stored while off":
                start("enforce");
                start("off");
                decide(1);
                others(false);
                start("enforce");
                others(true);
                break;
            case "lifted while off":
                start("enforce");
                decide(1);
                others(true);
                start("off");
                decide(0);
                start("enforce");
                others(false);
                break;
            case "previous release":
                start("enforce");
                decide(1);
                others(true);
                previous();
                start("enforce");
                others(true);
                break;
            default:
                throw new ArgumentException(name);
        }
    }

    /// <summary>What the release before does to the aggregates at its start: it knows no decisions, fills a table again only where its own fingerprint differs from the stored one, and leaves the owner-view tables alone.</summary>
    public static void PreviousRelease(State state)
    {
        using var con = state.Store.Open();
        con.Begin();
        con.Script("CREATE TEMP TABLE kept_bests AS SELECT * FROM bests_own; CREATE TEMP TABLE kept_entries AS SELECT * FROM competition_entries_own");
        con.Filtering = false;
        Aggregates.Migrate(con);
        con.Script("INSERT OR IGNORE INTO bests_own SELECT * FROM kept_bests; INSERT OR IGNORE INTO competition_entries_own SELECT * FROM kept_entries; DROP TABLE kept_bests; DROP TABLE kept_entries");
        con.Commit();
    }
}
