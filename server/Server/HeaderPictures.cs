// The profile header picture (#938): the player chooses it among the ones the account has unlocked (docs/server.md#header-pictures).
using System.Globalization;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The restored reply of the original's `/game/user/backgrounds`: the pictures the account had been granted there (`url` is the file name).</summary>
    const string RestoredHeaders = "game_user_backgrounds.json";

    /// <summary>The header picture the account chose, read on the connection of the account's read (<see cref="Store.HeaderPictureOf"/> opens its own); empty for none.</summary>
    static string ChosenHeader(Db con) => con.Scalar("SELECT header_picture FROM accounts WHERE id = $a") as string ?? "";

    /// <summary>The header pictures of the catalogue (`achievement_categories` of the application: per category its `title` and `backgrounds`, trigger number to file name; the trigger is the position,
    /// from 1, in the thresholds of the category's achievements) as (category, title, trigger, file), by category then trigger; empty without them.</summary>
    List<(long Category, string Title, long Trigger, string File)> HeaderCatalogue()
    {
        var all = new List<(long, string, long, string)>();
        if (G(application, "achievement_categories", null) is not JsonObject categories) return all;
        foreach (var (key, node) in categories)
            if (long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var category) && node is JsonObject c && c["backgrounds"] is JsonObject backgrounds)
                foreach (var (trigger, file) in backgrounds)
                    if (long.TryParse(trigger, NumberStyles.None, CultureInfo.InvariantCulture, out var level) && Py.IsStr(file))
                        all.Add((category, Py.IsStr(c["title"]) ? (string)c["title"]! : "", level, (string)file!));
        return [.. all.OrderBy(p => p.Item1).ThenBy(p => p.Item3)];
    }

    /// <summary>The header pictures the account has unlocked, each file once, by category then trigger: a picture of the catalogue whose trigger every achievement of its category has reached (the thresholds,
    /// in order, of each achievement: its trigger-th one has an earn time; a category with no achievement unlocks nothing this way), and those the account was granted on the original, which a restore brought: its `/game/user/backgrounds` list and the header its restored profile shows (some show a picture whose thresholds the account no longer reaches). A picture stays unlocked
    /// once earned, as the earn times are kept.</summary>
    // The events header picture is such a case (no achievement of its category can be earned here): a player who has it from a restore keeps it, and nobody else can get it.
    List<(string File, string Title)> UnlockedHeaders(long account)
    {
        using var con = Con(account);
        var times = con.Rows("SELECT id, triggers FROM achievements WHERE account_id = $a").ToDictionary(r => Convert.ToInt64(r[0]), r => Parse(r[1]));
        var granted = con.Scalar("SELECT body FROM extras WHERE account_id = $a AND path = ?", RestoredHeaders) is string s
            ? Arr(JsonNode.Parse(s)).OfType<JsonObject>().Select(g => g["url"]).Where(Py.IsStr).Select(u => (string)u!).ToHashSet() : [];
        var achievements = Arr(G(connect, "achievements", null)).OfType<JsonObject>().Where(d => TryKey(d["id"], out _)).ToLookup(d => TryKey(d["category"], out var c) ? c : 0);
        bool Reached(JsonObject def, long trigger)
        {
            var thresholds = Arr(def["triggers"]).Where(Py.IsNum).ToList();
            return trigger >= 1 && trigger <= thresholds.Count && times.GetValueOrDefault(Py.L(def["id"]))?[Py.Str(thresholds[(int)trigger - 1])] is { } time && Py.IsNum(time) && Py.D(time) > 0;
        }
        if (RestoredProfile(con)?["background"] is { } shown && Py.IsStr(shown)) granted.Add((string)shown!);  // the header the restored profile shows is unlocked too, whatever its thresholds say now
        var seen = new HashSet<string>();
        return [.. HeaderCatalogue().Where(p => (granted.Contains(p.File) || achievements[p.Category].ToList() is { Count: > 0 } defs && defs.All(d => Reached(d, p.Trigger))) && seen.Add(p.File))
            .Select(p => (p.File, p.Title))];
    }

    /// <summary>`GET /account/headers`: `{current, pictures: [{file, title}]}`: the header picture the player chose (null: the default one, <see cref="ProfileBackground"/>) and the ones the account has unlocked, each with the title
    /// of its category.</summary>
    public JsonObject HeaderChoices(long account) => new()
    {
        ["current"] = Store.HeaderPictureOf(account) is { Length: > 0 } chosen ? chosen : null,
        ["pictures"] = new JsonArray([.. UnlockedHeaders(account).Select(p => (JsonNode)new JsonObject { ["file"] = p.File, ["title"] = p.Title })]),
    };

    /// <summary>`POST /account/header`: the account's profile header becomes the unlocked picture <paramref name="file"/>, or the default one for an empty name. False, and nothing changed, for a file that is not one of the unlocked pictures.</summary>
    public bool SetHeaderPicture(long account, string file)
    {
        if (file.Length > 0 && !UnlockedHeaders(account).Any(p => p.File == file)) return false;
        Store.SetHeaderPicture(account, file);
        return true;
    }
}
