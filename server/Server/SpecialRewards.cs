// The one-time special rewards of the Hard daily missions done in one streak (#1518, docs/server.md, "Daily missions"): the facts file's `daily_missions.special_rewards`.
// The row of `daily_missions` holds the streak's count (`hard`) and the highest step ever rewarded (`hard_paid`), written by the transaction that completes the day.
// The items 1100 to 1104 exist only as special rewards: the catalogue (operator's data) has them with price 0 and `notbuyable`, so no store call or sale sells them. Keep it so, or a reward goes up for sale.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The wallet rows of the special rewards: the em$, and 0 gm$ listing a given item, which is the record a restore keeps the copy by (<see cref="GiftSummaries"/>).</summary>
    public const string SpecialRewardSummary = "Daily mission special reward";

    /// <summary>Once per database (`schema_marks` 1518, the issue number; the server's start, before it answers): the Hard days completed before the special rewards are paid by the operator, so every account that has some and no
    /// `hard_paid` gets their number as `hard_paid`, and the server pays only the steps above it. Written now, not at the row's first read: a restore before that read drops what the count starts from, and `days` grows with
    /// every later Hard day.</summary>
    void MarkHardDaysPaidByHand()
    {
        if (facts.Special is not { } special)
            return;
        using var con = Store.Open();
        con.Begin();
        if (con.Scalar("SELECT 1 FROM schema_marks WHERE version = 1518") is null)
        {
            var days = $"""json_extract(body, '$.days."{special.Difficulty.ToString(CultureInfo.InvariantCulture)}"')""";
            var marked = con.Unchecked($"UPDATE daily_missions SET body = json_set(body, '$.hard_paid', {days}) WHERE {days} > 0 AND json_extract(body, '$.hard_paid') IS NULL");
            con.Exec("INSERT INTO schema_marks VALUES (1518, ?, 0)", (long)Clock());
            if (marked > 0)
                Console.WriteLine($"special rewards: the Hard days of {marked} accounts from before are marked as paid by hand");
        }
        con.Commit();
    }

    /// <summary>The days of a streak before its day `day` (0 first) that have the special rewards' difficulty.</summary>
    long HardBefore(long day, long difficulty) =>
        day / facts.DailyCycle.Length * facts.DailyCycle.Count(d => d == difficulty) + facts.DailyCycle.Take((int)(day % facts.DailyCycle.Length)).Count(d => d == difficulty);

    /// <summary>The row's `hard`, never more than the streak has had Hard days before its day `day`: an older server that ran the row in between starts a new streak without dropping the key.</summary>
    long HardDone(JsonObject s, long day, long difficulty) => Py.IsNum(s["hard"]) ? Math.Min(Py.L(s["hard"]), HardBefore(day, difficulty)) : 0;

    /// <summary>The count a row from before the special rewards starts from: the Hard days completed here (`days`), at most the Hard days the streak can hold. Days of an earlier streak are taken off where the wallet shows
    /// them: a Hard day's reward row dated before the running streak's first date, on an account that never got a Resume Streak card here (with one, the streak may be older than its day says).</summary>
    long HardAtStart(Db con, JsonObject s)
    {
        if (facts.Special is not { } special)
            return 0;
        var frozen = Py.Truthy(s["frozen"]);
        var day = Py.L(s[frozen ? "larger" : "day"]);  // a broken streak keeps its length for Resume Streak
        var days = s["days"]?[special.Difficulty.ToString(CultureInfo.InvariantCulture)] is { } done && Py.IsNum(done) ? Py.L(done) : 0;
        if (days > 0 && !frozen && con.Scalar("SELECT 1 FROM wallet_log w, json_each(w.item_ids) j WHERE w.account_id = $a AND j.value = ? LIMIT 1", ResumeItem) is null)
            days -= (long)con.Scalar("SELECT COUNT(*) FROM wallet_log WHERE account_id = $a AND summary = ? AND COALESCE(base, amount) >= ? AND ts < ?",
                DailyRewardSummary, facts.DailyDifficulties.Single(d => d.Id == special.Difficulty).Reward, BeginOf(s) - day * 86400.0)!;
        return Math.Clamp(days, 0, HardBefore(day + (!frozen && Py.Truthy(s["done"]) ? 1 : 0), special.Difficulty));
    }

    /// <summary>The day `day` of the streak was just completed: when it is a Hard one it counts, and a step above every one rewarded before (in any streak) gives its reward: em$ (not multiplied by the mission reward bonus), an item the account owns no copy of, or a
    /// trophy it does not hold; a toast names the step also when nothing is left to give. An item the catalogue lacks is logged and left out. Call inside the transaction that saves the row.</summary>
    void GiveSpecialReward(Db con, JsonObject s, long day, Action<JsonObject> now)
    {
        if (facts.Special is not { } special || DifficultyAt(day).Id != special.Difficulty)
            return;
        var step = HardDone(s, day, special.Difficulty) + 1;
        s["hard"] = step;
        PayStep(con, s, step, now);
    }

    /// <summary>A resumed streak's count of Hard missions: the broken one's `before` and the ones the running streak did in its `ran` days. A step the two reach together and no streak was rewarded for is paid now.
    /// (With the shipped cycle a streak has no Hard day within the days a broken one stays resumable.) Call inside the transaction that saves the row.</summary>
    void ResumeHardCount(Db con, JsonObject s, long before, long ran, Action<JsonObject> now)
    {
        if (facts.Special is not { } special)
            return;
        var added = HardDone(s, ran, special.Difficulty);
        s["hard"] = before + added;
        for (var step = before + 1; step <= before + added; step++)
            PayStep(con, s, step, now);
    }

    /// <summary>The reward of the streak's `step`-th Hard mission, unless a step as high was rewarded before.</summary>
    void PayStep(Db con, JsonObject s, long step, Action<JsonObject> now)
    {
        if (facts.Special is not { } special || step <= HardPaid(s))
            return;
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
            con.Exec("INSERT OR IGNORE INTO wallet (account_id, currency, amount) VALUES ($a, 'em', 0)");  // an account without the wallet row would be marked paid and get nothing
            if (AddCurrency(con, "em", special.Em, SpecialRewardSummary) is { } balance)
                now(new JsonObject { ["amount"] = balance, ["type"] = "em", ["update"] = 15 });
            name = _ => $"{special.Em} em$";
        }
        else
            return;
        s["hard_paid"] = step;
        Toast(con, lang => MissionTexts.SpecialReward(lang, name(lang)));
    }

    /// <summary>The item into the lodge (update 10) and its wallet row of 0 gm$ (<see cref="SpecialRewardSummary"/>), the record a restore keeps it by: no `purchases` row, so it is not sold back.</summary>
    internal void GiveSpecialItem(Db con, long itemId)
    {
        Give(con, [itemId]);
        con.Exec("INSERT OR IGNORE INTO wallet (account_id, currency, amount) VALUES ($a, 'gm', 0)");  // without it there is no row to keep the copy by
        AddCurrency(con, "gm", 0, SpecialRewardSummary, [itemId]);
    }

    string SpecialItemName(string? lang, JsonObject item) => ItemName(lang, item, Py.Str(item["name"]).Split(" (")[0]);

    static long HardPaid(JsonObject s) => Py.IsNum(s["hard_paid"]) ? Py.L(s["hard_paid"]) : 0;

    /// <summary>The website's line for the next step that pays (above the streak's count and every step rewarded before) and the Hard missions left to it; null when none is left.</summary>
    string? NextSpecialReward(JsonObject s, string? lang)
    {
        if (facts.Special is not { } special)
            return null;
        var done = HardDone(s, Py.L(s["day"]) + (Py.Truthy(s["done"]) ? 1 : 0), special.Difficulty);
        for (var step = Math.Max(done, HardPaid(s)) + 1; step <= special.Steps.Keys.Max(); step++)
        {
            var reward = special.Steps.GetValueOrDefault(step);
            var name = reward is null ? $"{special.Em} em$" : reward.Trophy is { } trophy ? trophy.Name
                : reward.Item is { } id && items.GetValueOrDefault(id) is { } item ? SpecialItemName(lang, item) : null;
            if (name is not null)
                return MissionTexts.NextSpecialReward(lang, name, step - done);
        }
        return null;
    }
}
