// The presents of a seasonal event (facts `events.<name>.presents`, #1977; docs/server.md, "Presents"): the connect places them on the presents' reserves (`presents.reserves`, default the event's) for a hunt that plays the event, a pickup (heartbeat event 24) of one pays by colour,
// the missions read pickups, and the community's paid pickups open the event's gift tiers for every account with enough of its own.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>What every `event` column of the present tables holds: the event's name and the year of its start (`christmas@2026`), so an event that comes back under the same name next year counts from zero, and an operator's edit of `start` within the year changes nothing.</summary>
    static string PresentKey(SeasonalEvent e) => $"{e.Name}@{e.Start.UtcDateTime.Year}";

    static string PresentName(string key) => key[..key.IndexOf('@')];

    /// <summary>What identifies a pickup: the game's id of the object, its type and its place. The same pickup resent after a reconnect (another hunt) is the same key; a new present that takes an id used before at another place is another.</summary>
    static string PickupKey(JsonObject e, long type) =>
        Py.Dumps(new JsonArray(e["collectable_id"]?.DeepClone(), JsonValue.Create(type), e["x"]?.DeepClone(), e["y"]?.DeepClone(), e["z"]?.DeepClone()));

    /// <summary>The connect of a hunt that plays <paramref name="e"/> on a reserve the presents cover: every present row of the reply (`collectables`, `extra.count_per_area`: the install's sample has 0) gets the event's count, and the hunt is recorded
    /// (`present_hunts`) as one whose connect placed them: only a pickup in such a hunt pays. The row of a type the event does not list stays as it came.</summary>
    void PlacePresents(Db con, JsonObject reply, SeasonalEvent e, long hunt)
    {
        if (facts.PresentsOf(e.Name) is not { } p)
            return;
        var placed = 0;
        foreach (var c in Arr(reply["collectables"]).OfType<JsonObject>())
            if (Py.IsNum(c["id"]) && p.Types.TryGetValue(Py.L(c["id"]), out var type) && c["extra"] is JsonObject extra)
            {
                extra["count_per_area"] = type.Count;
                placed++;
            }
        if (placed > 0)
            con.Exec("INSERT OR IGNORE INTO present_hunts (account_id, hunt, event) VALUES ($a, ?, ?)", hunt, PresentKey(e));
    }

    /// <summary>The hunt the event row <paramref name="eventId"/> belongs to: the latest one that started before it.</summary>
    static long? PresentHuntOf(Db con, long eventId) =>
        con.Scalar("SELECT MAX(id) FROM expeditions WHERE account_id = $a AND COALESCE(first_event, 0) < ?", eventId) as long?;

    /// <summary>A pickup (event 24, just stored as the event row `LastEvent`) of a present of the running event: judged once, in the heartbeat's transaction. It counts only in a hunt whose connect placed that type and that the event decided
    /// for (`present_hunts`, the hunt's recorded decision, a tutorial's rows excluded; the connect places presents only while the event runs, and a hunt placed then pays until it ends, by the event it was placed with, whatever the setting says now);
    /// the game repeats the event until update 7 answers it, so a pickup (<see cref="PickupKey"/>) of the event counts once, in whichever hunt it is resent. Paid by colour (the wallet row
    /// `<label> (<colour>)`, update 15, a toast), with no limit per day.</summary>
    void PresentEvent(Db con, JsonObject e, JsonArray updates)
    {
        if (!Is(e["event"], 24) || e["collectable_id"] is null || PickupType(e, false) is not { } type)
            return;
        var eventId = LastEvent(con);
        if (PresentHuntOf(con, eventId) is not { } hunt || con.Scalar("SELECT event FROM present_hunts WHERE account_id = $a AND hunt = ?", hunt) is not string key
            || HuntEventSent(con, eventId) != PresentName(key) || facts.PresentsOf(PresentName(key)) is not { } p
            || !p.Types.TryGetValue(type, out var present) || present.Count == 0)
        {  // this hunt cannot pay it, but a resend of an already paid pickup (a reconnect into a hunt without presents) gets the reward text too
            if (HuntEventSent(con, eventId) is { Length: > 0 } sent && facts.PresentsOf(sent) is { } q && q.Types.GetValueOrDefault(type) is { } paid
                && con.Scalar("SELECT 1 FROM present_pickups WHERE account_id = $a AND collectable = ? AND event LIKE ?", PickupKey(e, type), sent + "@%") is not null)
                SayReward(con, e, updates, paid);
            return;
        }
        if (con.Exec("INSERT OR IGNORE INTO present_pickups (account_id, hunt, collectable, event, type, event_id) VALUES ($a, ?, ?, ?, ?, ?)",
                     hunt, PickupKey(e, type), key, type, eventId) == 0)
        {  // a resend of a paid pickup (this hunt or another): pays nothing, but its update 7 says the reward too
            SayReward(con, e, updates, present);
            return;
        }
        var lines = new List<string>();
        foreach (var (currency, amount) in new[] { ("gm", present.Gm), ("em", present.Em) })
            if (amount > 0 && AddCurrency(con, currency, amount, $"{p.Label} ({present.Colour})") is { } balance)
            {
                Into(updates)(new JsonObject { ["amount"] = balance, ["type"] = currency, ["update"] = 15 });
                lines.Add($"{amount} {currency}$");
            }
        if (lines.Count == 0)
            return;
        SayReward(con, e, updates, present);
        var (own, qualify) = (PresentOwn(con, key), p.Qualify);  // where the player stands, so the game says it too
        string Standing(string? lang) => own < qualify ? Texts.Say(lang, "toast.stand.below", " Your presents: {0} of {1}.", $"{own}", $"{qualify}")
            : own == qualify ? Texts.Say(lang, "toast.stand.equal", " Your presents: {0} - you share in the community gifts now!", $"{own}") : Texts.Say(lang, "toast.stand.above", " Your presents: {0}.", $"{own}");
        Toast(con, lang => Texts.Say(lang, "toast.present", "{0} present: {1}.{2}", Texts.Text(lang, $"colour.{present.Colour}", present.Colour),
            string.Join(Texts.Text(lang, "toast.and", " and "), lines), Standing(lang)));
    }

    /// <summary>The pickup message shows update 7's text as is: the reward of the colour, as the toast says it, not the drawn score as points.</summary>
    void SayReward(Db con, JsonObject e, JsonArray updates, Facts.PresentType present)
    {
        var lines = new[] { ("gm", present.Gm), ("em", present.Em) }.Where(c => c.Item2 > 0).Select(c => $"{c.Item2} {c.Item1}$").ToList();
        if (updates.LastOrDefault(u => u is JsonObject o && Is(o["update"], 7) && Is(o["collectable_id"], Py.D(e["collectable_id"]))) is JsonObject pickup && lines.Count > 0)
            pickup["score"] = MissionTexts.ForToast(lang => string.Join(Texts.Text(lang, "toast.and", " and "), lines), LanguageOf(con));
    }

    /// <summary>The type of the present pickup the event row <paramref name="eventId"/> carries, when <see cref="PresentEvent"/> judged it (one row per pickup of its hunt, the row that first carried it: a resend is another
    /// event row and counts nowhere); null for any other pickup.</summary>
    static long? JudgedPickup(Db con, JsonObject e, long eventId) =>
        e["collectable_id"] is not null && PickupType(e, false) is { } type
            ? con.Scalar("SELECT type FROM present_pickups WHERE account_id = $a AND collectable = ? AND event_id = ?", PickupKey(e, type), eventId) as long? : null;

    /// <summary>Does the pickup of a present of type <paramref name="type"/> (event row <paramref name="eventId"/>) meet a pickup objective: its type is one the rule lists and, for `Min` presents, that many judged pickups of those types
    /// were made since the mission's `after` (every hunt, a repeat of a pickup counted once).</summary>
    static bool PickupMeets(Db con, Rule rule, long type, long eventId, long after) =>
        !rule.Unknown && rule.Tests?.FirstOrDefault(t => t.Check == Check.Pickup) is { } t && t.Ids!.Contains(type)
        && (t.Min <= 1 || (long)con.Scalar($"SELECT COUNT(*) FROM present_pickups WHERE account_id = $a AND event_id > ? AND event_id <= ? AND type IN ({string.Join(',', t.Ids)})", after, eventId)! >= t.Min);

    // the words of the colours the facts give the presents (`Green`, `Golden` and its alias `gold`), to the collectable type they name; the same words in every event that lists one
    Dictionary<string, long> PresentWords() => PresentTypes().SelectMany(t => new[] { (t.Colour, t.Type), (t.Alias ?? "", t.Type) }).Where(w => w.Item1.Length > 0)
        .GroupBy(w => w.Item1.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First().Item2);

    IEnumerable<Facts.PresentType> PresentTypes() => facts.EventNames.Select(facts.PresentsOf).OfType<Facts.PresentsDef>().SelectMany(p => p.Types.Values);

    static readonly Regex PresentWord = new(@"\bpresents?\b", RegexOptions.CultureInvariant);
    static readonly string[] CountWords = "zero one two three four five six seven eight nine ten".Split(' ');

    /// <summary>The pickup objective a title makes (its words <see cref="Normalise"/>d): `Find 3 presents`, `Find a Golden Present`, `Collect two red presents`. The colours it names are the types it accepts (none: every present) and its number
    /// is the pickups it needs (default 1); a word the reader does not know is `left` over and the objective is never met.</summary>
    (Test[] Tests, string Left) ReadPickup(string text)
    {
        var words = PresentWords();
        HashSet<long> types = [];
        long count = 1;
        var left = new List<string>();
        foreach (var w in text.Split(' ')[1..])
            if (words.TryGetValue(w, out var type)) types.Add(type);
            else if (long.TryParse(w, out var n) && n >= 1) count = n;
            else if (Array.IndexOf(CountWords, w) is var i and >= 1) count = i;
            else if (w is not ("a" or "an" or "the" or "and" or "up" or "present" or "presents" or "christmas"))
                left.Add(w);
        return ([new(Check.Pickup, count, Ids: types.Count > 0 ? types : PresentTypes().Select(t => t.Type).ToHashSet())], string.Join(' ', left));
    }

    /// <summary>The colour words of a `presents` condition in the operator's file (`presents: Golden, Red x3`, `presents: any`): the types, and how many pickups it needs.</summary>
    Test PresentsIn(string value)
    {
        var m = Regex.Match(value, @"\A(?<c>.+?)(?: x(?<n>\d+))?\z", RegexOptions.CultureInvariant);
        var words = PresentWords();
        var ids = m.Groups["c"].Value == "any" ? PresentTypes().Select(t => t.Type).ToHashSet()
            : m.Groups["c"].Value.Split(", ").Select(c => words.TryGetValue(c.ToLowerInvariant(), out var type) ? type : throw new InvalidDataException($"\"{c}\" is no colour of a present")).ToHashSet();
        return new(Check.Pickup, m.Groups["n"].Success ? Whole(m.Groups["n"].Value, 1, 1000, "a number of presents") : 1, Ids: ids);
    }

    /// <summary>A `presents` condition in words: the colours (`any` for every one) and `x<n>` for n pickups.</summary>
    string DescribePresents(Test t)
    {
        var colours = t.Ids!.Select(id => PresentTypes().FirstOrDefault(p => p.Type == id)?.Colour ?? "type " + id).ToList();
        return "presents: " + (t.Ids!.SetEquals(PresentTypes().Select(p => p.Type)) ? "any" : Names(colours)) + " x" + Num(Math.Max(t.Min, 1));
    }

    long PresentMin(Facts.PresentTier t) => (t.Min + CommunityDivisor - 1) / CommunityDivisor;

    /// <summary>The community total: every pickup but a banned account's and, while decisions are applied, those made in a shadowed hunt.</summary>
    static long PresentTotal(Db con, string key)
    {
        // a hunt id is unique over all accounts; ids are numbers, so they go into the text
        var left = con.Filtering ? string.Join(',', con.UncheckedRows("SELECT id FROM expeditions WHERE shadowed = 1").Select(r => (long)r[0])) : "";
        return (long)con.Scalar("SELECT COUNT(*) FROM present_pickups p JOIN accounts a ON a.id = p.account_id WHERE p.event = ? AND a.banned = 0"
                                + (left.Length > 0 ? $" AND p.hunt NOT IN ({left})" : ""), key)!;
    }

    static long PresentOwn(Db con, string key) =>
        (long)con.Scalar("SELECT COUNT(*) FROM present_pickups WHERE event = ? AND account_id = $a", key)!;

    /// <summary>The gifts of the tiers the community has reached (each tier's `min` over `event_community_divisor`, rounded up, of pickups), of every event the account has had a hunt with presents in, not only the running one (a contributor who plays after the event
    /// was switched is given what it earned), given at the heartbeat of every account with at least `qualify` pickups of its own in that event that has not had them (`present_prizes`: one row per account, tier and item, so a second pass gives nothing):
    /// each item lands in the lodge inventory like a mission's item (<see cref="Give"/>); one the account owns up to its limit pays <see cref="SellBackPercent"/> % of its gm$ list price instead, at most what a copy costs in the store (<see cref="AtMostStorePrice"/>; the item's row keeps that gm$). A tier with an item
    /// the catalogue lacks is given to nobody and recorded for nobody until it is there (one line in the log). A toast says what came. Live, as the tier is passed: every contributor is given theirs at their own next heartbeat, like a
    /// community mission's reward (<see cref="CommunityPay"/>).
    /// ponytail: per event with presents, one COUNT of the event's rows per heartbeat of a qualified account that still has a tier to wait for or to take.</summary>
    void PresentPrizes(Db con, JsonArray updates)
    {
        foreach (var r in con.Rows("SELECT DISTINCT event FROM present_hunts WHERE account_id = $a"))
            if ((string)r[0]! is var key && facts.PresentsOf(PresentName(key)) is { } p)
                PresentPrizes(con, updates, key, p);
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<(string, long), byte> giftsMissing = new();

    void PresentPrizes(Db con, JsonArray updates, string eventName, Facts.PresentsDef p)
    {
        if (p.Tiers.Length == 0
            || (long)con.Scalar("SELECT COUNT(*) FROM present_prizes WHERE event = ? AND account_id = $a", eventName)! >= p.Tiers.Sum(t => t.Items.Length)
            || PresentOwn(con, eventName) < Math.Max(p.Qualify, 1))
            return;
        var total = PresentTotal(con, eventName);
        var due = p.Tiers.Where(t => total >= PresentMin(t)).ToList();
        if (due.Count == 0)
            return;
        con.Begin();
        foreach (var tier in due)
        {
            if (tier.Items.Where(id => !items.ContainsKey(id)).ToList() is { Count: > 0 } missing)
            {
                if (giftsMissing.TryAdd((eventName, tier.Level), 0))
                    Console.WriteLine($"present gift: {eventName} level {tier.Level}: item {string.Join(", ", missing)} is not in the catalogue, the tier is given to nobody until it is");
                continue;
            }
            var got = new List<Func<string?, string>>();
            foreach (var id in tier.Items)
            {
                if (con.Exec("INSERT OR IGNORE INTO present_prizes (event, account_id, level, item, gm, ts) VALUES (?, $a, ?, ?, 0, ?)", eventName, tier.Level, id, (long)Clock()) == 0)
                    continue;  // this item was given: a plain archive claim keeps every row, another restore that kept the wallet those of the items it paid back
                var item = items[id];
                var name = Py.Str(G(item, "name", "")).Split(" (")[0];
                if (Room(con, id) > 0)
                {
                    Give(con, [id]);
                    got.Add(lang => ItemName(lang, item, name));
                }
                else if (AtMostStorePrice(id, Listed(item, "silver_price") * SellBackPercent / 100) is > 0 and var refund && AddCurrency(con, "gm", refund, $"{p.Label} gift ({name})") is { } balance)
                {
                    Into(updates)(new JsonObject { ["amount"] = balance, ["type"] = "gm", ["update"] = 15 });
                    got.Add(lang => Texts.Say(lang, "toast.refund", "{0} gm$ for {1}, which you own already", $"{refund}", ItemName(lang, item, name)));
                    con.Exec("UPDATE present_prizes SET gm = ? WHERE event = ? AND account_id = $a AND level = ? AND item = ?", refund, eventName, tier.Level, id);
                }
            }
            if (got.Count > 0)
                Toast(con, lang => Texts.Say(lang, "toast.gift", "{0} gift {1}: {2}.", MissionTexts.ToastName(Texts.Text(lang, $"label.{p.Label}", p.Label), p.Label), $"{tier.Level}", string.Join(", ", got.Select(g => g(lang)))));
        }
        con.Commit();
    }

    /// <summary>The item's name in the language for a toast (<see cref="MissionTexts.ToastName"/>), without its parenthesis as the toast always had it.</summary>
    string ItemName(string? lang, JsonObject item, string english) => ItemTexts.Name(lang, item) is { } n ? MissionTexts.ToastName(Py.Str(n).Split(" (")[0], english) : english;

    /// <summary>The panel's `presents` (null for an event without): `label`, `reserves` (where they are placed: the facts' list, else the event's reserves; empty for every reserve), `qualify`, `own` and `qualified` (the player's pickups), `community` (all accounts'), the `types` the connect places (`colour`, the `gm` and `em` a pickup
    /// pays, cheapest first) and the gift `tiers` (level, the divided `min`, the `items` with their names, `reached`, `given`: the player has had it).</summary>
    JsonObject? PresentsPanel(Db con, SeasonalEvent e)
    {
        if (facts.PresentsOf(e.Name) is not { } p)
            return null;
        var key = PresentKey(e);
        var (own, community) = (PresentOwn(con, key), PresentTotal(con, key));
        var given = con.Rows("SELECT level, COUNT(*) FROM present_prizes WHERE event = ? AND account_id = $a GROUP BY level", key)
            .ToDictionary(r => Convert.ToInt64(r[0], System.Globalization.CultureInfo.InvariantCulture), r => Convert.ToInt64(r[1], System.Globalization.CultureInfo.InvariantCulture));
        return new JsonObject
        {
            ["label"] = p.Label, ["reserves"] = new JsonArray([.. (p.Reserves ?? e.Reserves).Select(r => (JsonNode?)JsonValue.Create(r))]), ["qualify"] = p.Qualify, ["own"] = own, ["qualified"] = own >= p.Qualify, ["community"] = community,
            ["types"] = new JsonArray([.. p.Types.Values.Where(t => t.Count > 0).OrderBy(t => t.Gm).ThenBy(t => t.Type)
                .Select(t => (JsonNode?)new JsonObject { ["colour"] = t.Colour, ["gm"] = t.Gm, ["em"] = t.Em })]),
            ["tiers"] = new JsonArray([.. p.Tiers.Select(t => (JsonNode?)new JsonObject
            {
                ["level"] = t.Level, ["min"] = PresentMin(t), ["reached"] = community >= PresentMin(t), ["given"] = given.GetValueOrDefault(t.Level) >= t.Items.Length,
                ["items"] = new JsonArray([.. t.Items.Where(items.ContainsKey).Select(i => (JsonNode?)new JsonObject { ["id"] = i, ["name"] = Py.Str(G(items[i], "name", "")).Split(" (")[0] })]),
            })]),
        };
    }
}
