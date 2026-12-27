// The mission reward bonus (#830, docs/server.md#mission-reward-bonus): settings.json `mission_reward_bonus` multiplies the gm$ and em$ a completed mission pays, the gm$ of a daily mission and, with `community`, the rewards of the
// event's community missions, and the pages show the multiplied amount. A payment passes its base and the bonus event to AddCurrency, as a harvest does (docs/server.md#reward-bases-and-events).
using System.Globalization;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    volatile ScheduledBonus[] missionScheduled = [];
    bool missionLoaded;  // the settings' mission bonuses have been put in force once: the next time is a reload

    /// <summary>What a mission bonus period multiplies: a catalogue mission (not under `dailies_only`), a daily mission (always), a community mission (only under `community`, because one target pays many players at once).
    /// Referral and daily-link rewards are never multiplied. A server before 1.95.0 ignores `dailies_only` and pays every mission: no rollback past it while such a period runs.</summary>
    internal enum Pays { Mission, Daily, Community }

    /// <summary>The mission reward periods in force, swapped whole; each one is written to the events log (a bonus that is over too: the confirmation of a mission at a start pays by the time of its harvest).</summary>
    public List<string> SetMissionBonuses(IEnumerable<GmBonus> bonuses) =>
        Schedule(bonuses, "Mission rewards", RewardEvents.MissionBonus, RewardEvents.MissionReward, endedToo: true, missionLoaded ? missionScheduled : null, items => (missionScheduled, missionLoaded) = (items, true));

    /// <summary>Sets the periods from the settings' `mission_reward_bonus` (Settings.cs); a period with no `from` starts now.
    /// So write `from` for every period (of `harvest_gm_bonus` too): else a restart after it began moves its start, and for missions, paid by the time they were completed, probably also what a late confirmation pays.</summary>
    public List<string> LoadMissionBonuses(JsonNode? cfg) => SetMissionBonuses(Periods(cfg));

    /// <summary>The multiplier a mission reward has at `now` (1 outside every period; by `kind`: a community mission only when its period has `community`, a catalogue mission not when it has `dailies_only`, a daily always) and the period's events_log id, from one lookup.</summary>
    internal (double Multiplier, long? Event) MissionAt(double now, Pays kind = Pays.Mission)
    {
        var running = Array.Find(missionScheduled, s => s.Bonus.From <= now && now < s.Bonus.Until);
        var applies = running is not null && kind switch { Pays.Community => running.Bonus.Community, Pays.Mission => !running.Bonus.DailiesOnly, _ => true };
        return applies ? (running!.Bonus.Multiplier, running.Event) : (1, null);
    }

    /// <summary>Pays a mission, daily or community reward: `amount` times the bonus running at `at` (Unix seconds), rounded to a whole number, with the base `amount` and the bonus event on its wallet row. Null as <see cref="AddCurrency"/> does,
    /// and when the bonus makes it nothing.</summary>
    JsonNode? PayMission(Db con, string currency, long amount, string summary, double at, Pays kind = Pays.Mission)
    {
        var (times, bonus) = MissionAt(at, kind);
        if (times == 1)
            return AddCurrency(con, currency, amount, summary);
        var paid = Py.RoundInt(amount * times);
        return paid > 0 ? AddCurrency(con, currency, paid, summary, null, amount, bonus) : null;
    }

    /// <summary>What <see cref="Complete"/> pays for `m` when the event `at` finished it: its gm$ and em$ under the bonus of that event's time (the dry run of the start reports it).</summary>
    (long Gm, long Em) MissionPay(Db con, MissionDef m, long at)
    {
        var times = MissionAt(EventTime(con, at)).Multiplier;
        return (Py.RoundInt(m.Gm * times), Py.RoundInt(m.Em * times));
    }

    /// <summary>The time a mission is paid by when the server completes it by itself after the fact (<see cref="ConfirmMissions"/>): when the server received the event that finished it; 0, which no bonus covers, for an event from before it kept the time.</summary>
    static double EventTime(Db con, long eventId) => con.Scalar("SELECT ts FROM events WHERE account_id = $a AND id = ?", eventId) is double ts ? ts : 0;

    /// <summary>A reward amount as the pages show it at `now`: multiplied by the bonus running, whole, and the mark that says so (` (×2)`; empty outside a period), from one lookup.
    /// On the website and in the launcher a completed mission, a past day and a day already done show the catalogue's amount, not what was paid then; the wallet history has that.</summary>
    (long Amount, string Mark) Boosted(long amount, double now, Pays kind = Pays.Mission)
    {
        var times = MissionAt(now, kind).Multiplier;
        return times == 1 ? (amount, "") : (Py.RoundInt(amount * times), $" (×{times.ToString(CultureInfo.InvariantCulture)})");
    }

    /// <summary>The gm$ and em$ lines of a catalogue mission's `rewards` ({text} entries) as the pages show them now, in place: each `N gm$` or `N em$` as the multiplied amount and the mark (`1500 gm$ (×2)`). The in-game pages read these.
    /// Known limits in the game: the missions page probably reads the texts when it loads (not checked in the game), so an open one keeps its old amounts; `Application/application` (catalogue.json) does not carry the bonus;
    /// and the catalogue is the same for every account, so a completed mission shows the multiplied amount there too.</summary>
    void ShowMissionBonus(JsonNode? missionList)
    {
        var now = Clock();
        foreach (var line in (missionList as JsonArray ?? []).OfType<JsonObject>().SelectMany(m => Arr(m["rewards"]).OfType<JsonObject>()))
            if (line["text"] is JsonValue text && text.TryGetValue<string>(out var s) && Reward.Match(s) is { Success: true } paid
                && Boosted(long.Parse(paid.Groups[1].Value), now) is var (amount, mark) && mark.Length > 0)
                line["text"] = $"{amount} {paid.Groups[2].Value.ToLowerInvariant()}${mark}";
    }
}
