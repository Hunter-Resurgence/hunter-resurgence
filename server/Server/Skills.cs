// Hunter skills: the XP curve behind `Skill/list` numbers and the XP heartbeat events earn
// (XP curve and heartbeat XP rules). XP here includes the 0.1 every skill starts with (a fresh skill reads 1.007).
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public static class Skills
{
    public const double FRESH_XP = 0.1;
    public const int MAX_LEVEL = 20;
    public const double SPOT_XP = 2.0;  // event 11: spotting of the animal's species
    public const double HIT_XP = 2.0;  // event 1 with permitted ammo: the weapon's family; kills and misses earn nothing
    public const double GROUND_BIRD = 0.5;  // weapon XP of a ground bird is 0.5, of a flying one 1
    public static readonly double[] TRACK_XP = [0.8, 1.2, 1.6, 0.4];  // event 12: the n-th clue on one animal in a hunt; 0.2 from the 5th on

    /// <summary>XP at which `level` starts: level L spans 15 * L XP.</summary>
    public static double Threshold(long level) => 7.5 * level * (level - 1);

    /// <summary>Skill/list number: level plus the fraction of its span, 3 decimals; int 20 from Threshold(20) on.</summary>
    public static JsonNode Value(double xp)
    {
        long level = 1;
        while (level < MAX_LEVEL && xp >= Threshold(level + 1)) level++;
        return level == MAX_LEVEL ? JsonValue.Create((long)MAX_LEVEL) : JsonValue.Create(Py.Round(level + (xp - Threshold(level)) / (15 * level), 3));
    }

    /// <summary>Inverse of Value() (to 0.1 XP; above level ~10 the 3 decimals blur it by up to 0.15).</summary>
    public static double Xp(double number)
    {
        var level = Math.Min((long)number, MAX_LEVEL);
        return Py.Round(Threshold(level) + (number - level) * 15 * level, 1);
    }

    /// <summary>Real tracking XP over its floor (`TRACK_XP[0]` per counted track), the median of 3,000 archived players that have both a Skill/list and statistics: the statistics' `tracks` counts animals tracked per hunt, not clues.
    /// The quartiles are 1.63 and 3.3, so a level is right on average and off either way for one player; the floor itself is at or under the real value on 97% of the rows. Spotting of older accounts sometimes reads lower than its count suggests.</summary>
    public const double TRACK_REAL_OVER_FLOOR = 2.31;

    /// <summary>Tracking and spotting XP estimated from one species' statistics (`data.animal.<species>`): spotting `FRESH_XP + SPOT_XP * spots` (exact on 66% of the archived rows), tracking `FRESH_XP + TRACK_XP[0] * 2.31 * tracks`
    /// (the median of the real values), each at most the XP of the top level; a kind with no count (0, missing, no JSON number: a count in text is none) is null: no estimate. Weapon skills are not estimated: the statistics' hits cannot be told apart by species.</summary>
    public static (double? Tracking, double? Spotting) Estimate(JsonNode? animal)
    {
        var counts = animal as JsonObject;
        double? Of(double count, double perCount) => count > 0 ? Math.Min(Xp(MAX_LEVEL), Py.Round(FRESH_XP + perCount * count, 1)) : null;
        return (Of(Resurgence.Restore.StatsBlock.SkillCount(counts?["tracks"]), TRACK_XP[0] * TRACK_REAL_OVER_FLOOR), Of(Resurgence.Restore.StatsBlock.SkillCount(counts?["spots"]), SPOT_XP));
    }

    /// <summary>Weapon XP of one permitted hit.</summary>
    public static double HitXp(long species, JsonNode? animalState)
    {
        var groundBird = (int)species == species && Scoring.BIRDS_AG.Contains((int)species) && !Scoring.InFlying(animalState);
        return HIT_XP * (groundBird ? GROUND_BIRD : 1);
    }

    /// <summary>Tracking XP of the n-th clue (event 12) on one animal in one hunt.</summary>
    public static double TrackXp(long n)
    {
        if (n > TRACK_XP.Length) return 0.2;
        return TRACK_XP[n - 1 < 0 ? n - 1 + TRACK_XP.Length : n - 1];  // negative index counts from the end, like the list
    }

    /// <summary>Level-up toast text in the language (English without one), e.g. "Mule Deer Tracking: level 2 reached"; `name` is the caller's, in the same language.</summary>
    public static string LevelUpText(string kind, string? name, long level, string? lang = null)
    {
        var texts = MissionTexts.Notice(lang);
        var skill = name ?? "None";
        if (kind != "weapon") skill = string.Format(System.Globalization.CultureInfo.InvariantCulture, kind == "spotting" ? texts.Spotting : texts.Tracking, skill);
        return string.Format(System.Globalization.CultureInfo.InvariantCulture, texts.LevelUp, skill, level);
    }
}
