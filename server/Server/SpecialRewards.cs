// The one-time special rewards of the Hard daily missions done in one streak (#1518, docs/server.md, "Daily missions"): the facts file's `daily_missions.special_rewards`.
// The count is `hard` in the account's `daily_missions` row, so the step and what it gave are written by the transaction that completes the day.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The wallet rows of the special rewards: the em$, and 0 gm$ listing a given item, which is the record a restore keeps the copy by (<see cref="RewardCopies"/>).</summary>
    public const string SpecialRewardSummary = "Daily mission special reward";

    /// <summary>The days of a streak before its day `day` (0 first) that have the special rewards' difficulty.</summary>
    long HardBefore(long day, long difficulty) =>
        day / facts.DailyCycle.Length * facts.DailyCycle.Count(d => d == difficulty) + facts.DailyCycle.Take((int)(day % facts.DailyCycle.Length)).Count(d => d == difficulty);

    /// <summary>The row's `hard`, never more than the streak has had Hard days before its day `day`: an older server that ran the row in between starts a new streak without dropping the key.</summary>
    long HardDone(JsonObject s, long day, long difficulty) => Py.IsNum(s["hard"]) ? Math.Min(Py.L(s["hard"]), HardBefore(day, difficulty)) : 0;

    /// <summary>The day `day` of the streak was just completed: when it is a Hard one it counts, and the step's reward is given: em$ (not multiplied by the mission reward bonus), an item the account owns no copy of, or a
    /// trophy it does not hold; a toast names the step also when nothing is left to give. An item the catalogue lacks is logged and left out. Call inside the transaction that saves the row.</summary>
    void GiveSpecialReward(Db con, JsonObject s, long day, Action<JsonObject> now)
    {
        if (facts.Special is not { } special || DifficultyAt(day).Id != special.Difficulty)
            return;
        var step = HardDone(s, day, special.Difficulty) + 1;
        s["hard"] = step;
        Func<string?, string> name;
        if (special.Steps.GetValueOrDefault(step) is { Trophy: { } trophy })
        {
            if (con.Scalar("SELECT 1 FROM trophies WHERE account_id = $a AND source = '/v1/Trophy/list' AND (json_extract(node, '$.name') = ?1 OR json_extract(node, '$.trophy_id') = ?2)", trophy.Name, trophy.Id) is null)
                AddEventTrophy(con, trophy.Name, trophy.Image, trophy.Id);
            name = _ => trophy.Name;
        }
        else if (special.Steps.GetValueOrDefault(step) is { Item: { } id })
        {
            if (items.GetValueOrDefault(id) is not { } item)
            {
                Console.WriteLine($"daily missions: account {con.Account}, Hard mission {step} of the streak: item {id} is not in the catalogue, the special reward is not given");
                return;
            }
            if (con.Scalar("SELECT 1 FROM items WHERE account_id = $a AND item_id = ? LIMIT 1", id) is null)
                GiveSpecialItem(con, id);
            name = lang => SpecialItemName(lang, item);
        }
        else if (step <= special.Steps.Keys.Max())
        {
            if (AddCurrency(con, "em", special.Em, SpecialRewardSummary) is { } balance)
                now(new JsonObject { ["amount"] = balance, ["type"] = "em", ["update"] = 15 });
            name = _ => $"{special.Em} em$";
        }
        else
            return;
        Toast(con, lang => MissionTexts.SpecialReward(lang, name(lang)));
    }

    /// <summary>The item into the lodge (update 10) and its wallet row of 0 gm$ (<see cref="SpecialRewardSummary"/>), the record a restore keeps it by: no `purchases` row, so it is not sold back.</summary>
    internal void GiveSpecialItem(Db con, long itemId)
    {
        Give(con, [itemId]);
        AddCurrency(con, "gm", 0, SpecialRewardSummary, [itemId]);
    }

    string SpecialItemName(string? lang, JsonObject item) => ItemName(lang, item, Py.Str(item["name"]).Split(" (")[0]);

    /// <summary>The website's line for the next item or trophy of the streak and the Hard missions left to it; null when the streak is frozen (ACTIVATE starts the count again) or none is left.</summary>
    string? NextSpecialReward(JsonObject s, string? lang)
    {
        if (facts.Special is not { } special || Py.Truthy(s["frozen"]))
            return null;
        var done = HardDone(s, Py.L(s["day"]) + (Py.Truthy(s["done"]) ? 1 : 0), special.Difficulty);
        foreach (var (step, reward) in special.Steps.OrderBy(r => r.Key).Where(r => r.Key > done))
            if (reward.Trophy is { } trophy)
                return MissionTexts.NextSpecialReward(lang, trophy.Name, step - done);
            else if (reward.Item is { } id && items.GetValueOrDefault(id) is { } item)
                return MissionTexts.NextSpecialReward(lang, SpecialItemName(lang, item), step - done);
        return null;
    }
}
