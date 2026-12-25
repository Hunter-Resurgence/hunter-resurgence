// `admin restore-skills` (#1512): the tracking and spotting of an archive claim made without a Skill/list, estimated from its statistics (docs/restore.md#storing-the-model).
using System.Globalization;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The line `admin restore-skills` appends to the restore's report (`restore_audit`) once it estimated the account's skills: the restore is marked, so a second run adds nothing, and a later restore (its own report) starts over.
    /// It is also the line a restore's report holds when it estimated them itself.</summary>
    const string SkillsEstimatedMark = "skills: tracking and spotting estimated from statistics";

    /// <summary>`admin restore-skills` (#1512): for each account whose latest restore that is not a merge was an archive claim that stored a new player's skills (its report holds <see cref="Restorer.SkillsNotInTheZip"/>) and that has a statistics row, every
    /// species' tracking and spotting XP becomes the estimate of its counts (<see cref="Skills.Estimate"/>) plus what the account earned here since the restore (its row minus the XP the restore stored, level 1) at most the top level; a row the result does not raise is not written
    /// (never lowered), and a species with no count is left. One JSON line per account and species that changes {account, species, name, trackingBefore, trackingAfter, spottingBefore, spottingAfter} (the numbers of Skill/list), then {accounts, rows, skipped, applied}: `skipped`
    /// are the accounts that qualify but have no statistics row (run `admin restore-stats` first). With `apply` each account is one transaction that also marks its restore (<see cref="SkillsEstimatedMark"/>, appended to its report), so a second run lists nothing;
    /// without `apply` nothing is written and no write lock is taken (#1199).</summary>
    public IEnumerable<string> RestoreSkills(bool apply, long? only = null)
    {
        var (accounts, rows, skipped) = (0L, 0L, 0L);
        var start = Skills.Xp(1);  // what a restore without skills stores for every species slot
        foreach (var account in (only is { } one ? [one] : Store.AccountIds()).Order())
        {
            using var con = Con(account);
            con.Begin(apply);
            if (LatestArchiveRestore(con) is not { } last || !last.Report.Contains(Restorer.SkillsNotInTheZip, StringComparison.Ordinal) || last.Report.Contains(SkillsEstimatedMark, StringComparison.Ordinal))
                continue;
            if (con.Scalar("SELECT user_stats FROM statistics WHERE account_id = $a") is not string stats)
            {
                skipped++;
                continue;
            }
            var animal = JsonNode.Parse(stats)?["animal"] as JsonObject;
            var held = con.Rows("SELECT kind, key, xp FROM skills WHERE account_id = $a AND kind IN ('tracking', 'spotting')").ToDictionary(r => ((string)r[0], (long)r[1]), r => Convert.ToDouble(r[2]));
            var lines = new List<string>();
            for (var species = 0L; species < facts.Animals.Length; species++)
            {
                var estimate = Skills.Estimate(animal?[species.ToString(CultureInfo.InvariantCulture)]);
                var line = new JsonObject { ["account"] = account, ["species"] = species, ["name"] = SpeciesName(species) };
                var changed = false;
                foreach (var (kind, xp) in new[] { ("tracking", estimate.Tracking), ("spotting", estimate.Spotting) })
                {
                    if (!held.TryGetValue((kind, species), out var now)) now = start;
                    var result = xp is { } e ? Math.Min(Skills.Xp(Skills.MAX_LEVEL), Py.Round(e + Math.Max(0, now - start), 1)) : now;  // the estimate and the XP earned here
                    line[kind + "Before"] = Skills.Value(now);
                    line[kind + "After"] = Skills.Value(Math.Max(now, result));
                    if (result <= now) continue;
                    changed = true;
                    rows++;
                    if (apply) PlayerRows.SetSkill(con, kind, species, result);
                }
                if (changed) lines.Add(line.ToJsonString(LineJson));
            }
            if (apply)
            {
                con.Exec("UPDATE restore_audit SET report = report || ? WHERE account_id = $a AND id = ?", $"{SkillsEstimatedMark} (admin restore-skills){Environment.NewLine}", last.Id);
                con.Commit();
            }
            accounts++;
            foreach (var line in lines)
                yield return line;
        }
        yield return new JsonObject { ["accounts"] = accounts, ["rows"] = rows, ["skipped"] = skipped, ["applied"] = apply }.ToJsonString(LineJson);
    }
}
