// `admin restore-skills` (#1512): the tracking and spotting of an archive claim made without a Skill/list, estimated from its statistics (docs/restore.md#storing-the-model).
using System.Globalization;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The line `admin restore-skills` appends to the restore's report (`restore_audit`) once it estimated the account's skills: the restore is marked, so a second run adds nothing, and a later restore (its own report) starts over.
    /// It is also the line a restore's report holds when it estimated them itself.</summary>
    const string SkillsEstimatedMark = "skills: tracking and spotting estimated from statistics";

    /// <summary>The start of a restore's report line when the account had skill rows higher than the restored ones.</summary>
    internal const string SkillsKept = "skills: kept ";

    /// <summary>The account's skill rows, read before a restore replaces them.</summary>
    internal static List<(string Kind, long Key, double Xp)> SkillRows(Db con) =>
        [.. con.Rows("SELECT kind, key, xp FROM skills WHERE account_id = $a").Select(r => ((string)r[0], (long)r[1], Convert.ToDouble(r[2])))];

    /// <summary>A restore never lowers a skill (#1924): after the restored rows are written, each row the account had (<paramref name="own"/>, the weapon rows one per weapon type) that is higher than the stored one, and than a fresh skill, is written back.
    /// A value above the top level counts, and is written back, as the top level. Returns how many.</summary>
    internal int KeepSkills(Db con, List<(string Kind, long Key, double Xp)> own)
    {
        var stored = SkillRows(con).ToDictionary(r => (r.Kind, r.Key), r => r.Xp);
        var rows = own.Where(r => r.Kind != "weapon")
            .Concat(OneSkillPerWeaponType(own.Where(r => r.Kind == "weapon").Select(r => (r.Key, r.Xp))).Select(r => (Kind: "weapon", r.Key, r.Xp)));
        var kept = 0;
        var top = Skills.Xp(Skills.MAX_LEVEL);
        foreach (var (kind, key, held) in rows)
        {
            var xp = Math.Min(held, top);
            if (xp <= Math.Max(Skills.FRESH_XP, Math.Min(stored.GetValueOrDefault((kind, key)), top))) continue;
            PlayerRows.SetSkill(con, kind, key, xp);
            kept++;
        }
        return kept;
    }

    /// <summary>`admin restore-skills` (#1512): for each account whose latest restore that is not a merge was an archive claim that stored a new player's skills (its report holds <see cref="Restorer.SkillsNotInTheZip"/>) and that has a statistics row, every
    /// species' tracking and spotting XP becomes the estimate of its counts (<see cref="Skills.Estimate"/>) plus what the account earned here since the restore (its row minus the XP the restore stored, level 1) at most the top level; after a restore that kept higher rows of the account (<see cref="KeepSkills"/>) a row becomes the higher of itself and the estimate, as what it held then cannot be told from what was earned since; a row the result does not raise is not written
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
            var kept = last.Report.Contains(SkillsKept, StringComparison.Ordinal);
            for (var species = 0L; species < facts.Animals.Length; species++)
            {
                var estimate = Skills.Estimate(animal?[species.ToString(CultureInfo.InvariantCulture)]);
                var line = new JsonObject { ["account"] = account, ["species"] = species, ["name"] = SpeciesName(species) };
                var changed = false;
                foreach (var (kind, xp) in new[] { ("tracking", estimate.Tracking), ("spotting", estimate.Spotting) })
                {
                    if (!held.TryGetValue((kind, species), out var now)) now = start;
                    var result = xp is { } e ? Math.Min(Skills.Xp(Skills.MAX_LEVEL), Py.Round(e + (kept ? 0 : Math.Max(0, now - start)), 1)) : now;  // the estimate and the XP earned here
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
