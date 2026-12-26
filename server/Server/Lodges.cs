// Lodge edits and trophy visibility (community server): the lodge rows a restore wrote or a store purchase made, edited in place, and the
// lodge reads of any account. A lodge exists when its rows do; a restore brings its own and the store item of a lodge type adds one (<see cref="GrantLodge"/>).
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Resurgence.Restore;

namespace Resurgence.Server;

public sealed partial class State
{
    internal const string LodgeList = "/game/user/lodges", LodgeOne = "/game/user/lodge";
    const int MaxText = 100, MaxSlots = 200;  // generous (the largest lodge has 163 animal slots): other players download the whole lodge

    /// <summary>Deliver the items (<see cref="Deliver"/>), with <see cref="UnlimitedAmmo"/> a full box of every ammunition their weapons need and the account has no row of (<see cref="MissingAmmo"/>; in the same
    /// update 10, its slot-0 row is the lodge's stack), and a lodge for each unit of a lodge item of the facts file (inside the caller's transaction); the guids of the rows of <paramref name="itemIds"/>.</summary>
    long[] Give(Db con, IEnumerable<long> itemIds)
    {
        long[] ids = [.. itemIds];
        List<long> ammo = [];
        if (UnlimitedAmmo && ids.Any(IsWeapon))  // a weapon bought mid-hunt is usable at once, not only after the next launch
            ammo = MissingAmmo(ids, [.. ids, .. con.Rows("SELECT DISTINCT item_id FROM items WHERE account_id = $a").Select(r => Convert.ToInt64(r[0]))]);
        var guids = Deliver(con, [.. ids, .. ammo], ItemInfo)[..ids.Length];
        foreach (var id in ids)
            if (facts.LodgeOfItem(id) is { } type)
                GrantLodge(con, id, type);
        return guids;
    }

    /// <summary>The first lodge id the server makes (#1337). The original lodges' ids stay below 50,000, and the game reads an id as a signed 32-bit number: this is far from both.</summary>
    internal const long ServerLodgeBase = 10_000_000;

    /// <summary>The next lodge id the server makes: one counter for all accounts (the game compares lodge ids between players), at least <see cref="ServerLodgeBase"/>, above `restore_keep.lodge_last` too (the highest id ever granted or retired: an id whose lodge is gone is never given again, #1473). Inside a write transaction, so two grants cannot take one id. Only grants hold ids
    /// from <see cref="ServerLodgeBase"/> up (a restore refuses them: <see cref="InServerLodgeRange"/>). It throws, so the grant's transaction is dropped, rather than give an id the game cannot read (it reads a lodge id as a signed 32-bit number).</summary>
    static long NextLodgeId(Db con) =>
        (long)con.Scalar("SELECT MAX(?, COALESCE(MAX(CAST(id AS INTEGER)), 0) + 1, (SELECT lodge_last + 1 FROM restore_keep)) FROM lodges WHERE $a IS NOT NULL", ServerLodgeBase)! is var id && id < int.MaxValue  // every account's lodges on purpose: `$a` only satisfies the per-player table check
            ? id : throw new InvalidOperationException($"the next lodge id {id} is past what the game reads");

    /// <summary>Whether a stored lodge id reads, as <see cref="NextLodgeId"/> reads it (SQLite's CAST: its leading whole number), as an id of the server's range. No original lodge has one.</summary>
    internal static bool InServerLodgeRange(string id) =>
        System.Text.RegularExpressions.Regex.Match(id, @"^\s*\+?([0-9]+)") is { Success: true } m && !(long.TryParse(m.Groups[1].Value, out var n) && n < ServerLodgeBase);

    /// <summary>One new lodge of the layout, named for it, unlocked, empty, style 0: the two rows of a lodge (the list's and the single's) under the next lodge id (<see cref="NextLodgeId"/>).</summary>
    static void GrantLodge(Db con, long item, (long Engine, string Name, string Define) type)
    {
        var id = NextLodgeId(con);
        con.Exec("UPDATE restore_keep SET lodge_last = ?", id);
        var row = new JsonObject
        {
            ["id"] = id, ["locked"] = false, ["lodge_engine_id"] = type.Engine, ["lodge_type_define"] = type.Define, ["lodge_type_id"] = item, ["name"] = type.Name, ["style_id"] = 0,
        };
        PlayerRows.AddLodge(con, LodgeList, id.ToString(), row);
        row["animal_slots"] = new JsonArray();
        row["weapon_slots"] = new JsonArray();
        PlayerRows.AddLodge(con, LodgeOne, id.ToString(), row);
    }

    /// <summary>How the game reads a lodge value (jsoncpp, no error handling: a value of another type closes the game while the lodge loads, for every visitor of the lodge too).</summary>
    enum Read { Unsigned, Signed, Number, Text, Object }

    static readonly Dictionary<string, Read> LodgeReads = new() { ["lodge_type_id"] = Read.Signed, ["lodge_engine_id"] = Read.Signed, ["style_id"] = Read.Signed, ["name"] = Read.Text };
    static readonly Dictionary<string, Read> AnimalReads = new() { ["slot_id"] = Read.Unsigned, ["trophy_id"] = Read.Unsigned, ["pose_id"] = Read.Signed, ["rotation"] = Read.Number, ["base_texture"] = Read.Text };
    static readonly Dictionary<string, Read> WeaponReads = new() { ["weapon_id"] = Read.Unsigned, ["slot_id"] = Read.Unsigned, ["rotation"] = Read.Number };
    static readonly Dictionary<string, Read> DetailReads = new()
    {
        ["species"] = Read.Unsigned, ["gender"] = Read.Unsigned, ["texture_id"] = Read.Unsigned, ["holed"] = Read.Unsigned, ["antlers_seed"] = Read.Signed, ["reserve_id"] = Read.Signed,
        ["antlers_score_percentage"] = Read.Number, ["scale"] = Read.Number, ["score"] = Read.Number, ["weight"] = Read.Number,
        ["base_texture"] = Read.Text, ["fur_texture"] = Read.Text, ["timestamp"] = Read.Text, ["additional_data"] = Read.Object,
    };
    static readonly Dictionary<string, Read> ExtraReads = new() { ["tail_feather_scale"] = Read.Number };

    /// <summary>A value as the game reads it, else null (a missing key or null reads safely, so a value that cannot be read is left out, not guessed). An integer kind takes an integer in range, text holding one
    /// (the original API sent numbers as text too: sent as the integer), or a real in range (the game cuts it: sent as the integer, so a stored `2.0` is 2); a number kind a finite number, or text holding a number (sent as the number);
    /// a text kind text, and for `timestamp` a number (Unix seconds) written as the server writes one; an object kind an object. A value that is returned unchanged is the same node.</summary>
    static JsonNode? Readable(JsonNode v, Read kind, string key)
    {
        if (kind == Read.Object) return v is JsonObject ? v : null;
        if (v is not JsonValue j || Py.IsBool(j)) return null;
        var (isText, isInt) = (Py.IsStr(j), Py.IsInt(j));
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (kind == Read.Text)
            return isText ? v : key == "timestamp" && Py.D(j) is > -62135596800 and < 253402300800 and var secs ? JsonValue.Create(RewardEvents.Iso((long)Math.Floor(secs))) : null;
        double d;
        if (!isText) d = Py.D(j);
        else if (!double.TryParse((string)j!, System.Globalization.NumberStyles.Float, inv, out d)) return null;
        if (!double.IsFinite(d)) return null;
        if (key == "trophy_id" && d % 1 != 0) return null;  // a fraction is no trophy id: it is not cut to another trophy's
        if (kind == Read.Number) return isText ? JsonValue.Create(d) : v;
        var (low, high) = kind == Read.Unsigned ? (0d, (double)uint.MaxValue) : (int.MinValue, int.MaxValue - 1d);
        if (d < low || d > high || isText && !long.TryParse((string)j!, System.Globalization.NumberStyles.AllowLeadingSign, inv, out _)) return null;  // text must hold an integer
        return isInt ? v : JsonValue.Create((long)d);
    }

    /// <summary>The antler seed sent or stored instead of a suspect one (#1946).</summary>
    const long FallbackAntlerSeed = 31375;

    /// <summary>Whether to send the seed as it is. From the client's code a multiple of 2147483647 is suspected to stop its antler generator; not confirmed in the game (#1946).
    /// A missing or unreadable seed counts as 0.</summary>
    static bool UsableAntlerSeed(JsonNode? seed) => seed is not null && Readable(seed, Read.Signed, "antlers_seed") is { } v && Py.L(v) is not (0 or -2147483647);  // 2147483647 itself is out of Read.Signed's range

    /// <summary>A trophy or harvest page on its way to the game: a suspect seed becomes <see cref="FallbackAntlerSeed"/>, any other is left as it is. The same for every species.</summary>
    static void FixAntlerSeed(JsonObject trophy)
    {
        if (!UsableAntlerSeed(trophy["antlers_seed"])) trophy["antlers_seed"] = FallbackAntlerSeed;
    }

    /// <summary>The whole id the reply sends for the field <paramref name="key"/> read as <see cref="Read.Unsigned"/> (an integer, or text holding one, 0..4294967295), else null: the one conversion the lookups of a coat's rules and the wire share.</summary>
    internal static long? WireId(JsonNode? n, string key) => n is null || Readable(n, Read.Unsigned, key) is not { } r ? null : Py.L(r);

    /// <summary>A lodge slot's `trophy_id` as the game can read it, else null (an empty slot): an integer 0..4294967295 stays, text holding one or a whole real (`7.0`) becomes that integer. A fraction is no id: it is not cut to another trophy's.</summary>
    internal static JsonNode? TrophyId(JsonNode? n) => n is null ? null : Readable(n, Read.Unsigned, "trophy_id")?.DeepClone();

    /// <summary>The keys of the object the game reads, each as <see cref="Readable"/>; one left out is logged (account, lodge, place, key; never the value).</summary>
    static void Sendable(JsonObject o, Dictionary<string, Read> reads, long account, string lodge, string place)
    {
        foreach (var (key, kind) in reads)
            if (o[key] is { } v && Readable(v, kind, key) is var sent)
            {
                if (sent is null)
                {
                    o.Remove(key);
                    Console.WriteLine($"lodges: account {account} lodge {lodge} {place}{key} left out of the reply (not a value the game reads)");
                }
                else if (!ReferenceEquals(sent, v)) o[key] = sent;
            }
    }

    /// <summary>One lodge row about to be sent: every value the game reads has the type it reads (<see cref="Readable"/>; the stored rows stay as they are), and `id` is the requested lodge's (else the row's own, read the same way).</summary>
    static void Sendable(long account, JsonObject lodge, int position, long? requested)
    {
        if (requested is { } asked) lodge["id"] = asked;
        else Sendable(lodge, new() { ["id"] = Read.Signed }, account, $"at position {position}", "");
        var label = lodge["id"]?.ToJsonString() ?? $"at position {position}";
        Sendable(lodge, LodgeReads, account, label, "");
        foreach (var (list, reads) in new[] { ("animal_slots", AnimalReads), ("weapon_slots", WeaponReads) })
            if (lodge[list] is JsonArray slots)
                for (var i = 0; i < slots.Count; i++)
                    if (slots[i] is JsonObject slot)
                    {
                        Sendable(slot, reads, account, label, $"{list}[{i}].");
                        if (slot["trophy_details"] is JsonObject details)
                        {
                            Sendable(details, DetailReads, account, label, $"{list}[{i}].trophy_details.");
                            if (list == "animal_slots") FixAntlerSeed(details);
                            if (details["additional_data"] is JsonObject extra) Sendable(extra, ExtraReads, account, label, $"{list}[{i}].trophy_details.additional_data.");
                        }
                    }
    }

    /// <summary>Every animal slot of a lodge row keeps only what <see cref="TrophyId"/> reads from its `trophy_id` (an unreadable id becomes null: an empty slot): what a restore stores.</summary>
    internal static void ReadableTrophyIds(JsonNode? lodge)
    {
        foreach (var slot in (lodge?["animal_slots"] as JsonArray ?? []).OfType<JsonObject>())
            if (slot["trophy_id"] is { } sent) slot["trophy_id"] = TrophyId(sent);
    }

    /// <summary>At start (community servers): <see cref="BackfillLodges(long)"/> for every account, beside players' requests (<see cref="StartPasses.AfterListening"/>). Each account is looked at
    /// without the write lock first, as nearly none has anything to write; what one has is worked out again inside its transaction, as the player may buy or restore in between.</summary>
    public void BackfillLodges() => BackfillLodges(looked: null);

    /// <summary><see cref="BackfillLodges()"/>; `looked` runs between the look at an account that has something to write and its transaction (a test's).</summary>
    internal void BackfillLodges(Action<long>? looked)
    {
        foreach (var account in Store.AccountIds())
        {
            if (!LodgesDue(account)) continue;
            looked?.Invoke(account);
            try { StartPasses.Retry(() => WriteLodges(account)); }
            catch (Exception e) { LodgesLeft(account, e); }
        }
    }

    /// <summary>The account's lodges by `lodge_type_id` (a lodge item's id): a lodge counts once by id, with the first usable type of its rows (the list's first; `780`, `780.0` or `"780"`); one with none counts under 0.</summary>
    static Dictionary<long, int> LodgeTypeCounts(Db con)
    {
        var types = new Dictionary<long, long>();  // lodge id -> type (0: none usable yet)
        foreach (var r in con.Rows("SELECT CAST(id AS INTEGER), node FROM lodges WHERE account_id = $a AND source IN (?, ?) ORDER BY source = ? DESC", LodgeList, LodgeOne, LodgeList))
        {
            var id = (long)r[0];  // the allocator's reading of an id: "03" and "3.0" are one lodge
            if (types.GetValueOrDefault(id) == 0)
                types[id] = JsonNode.Parse((string)r[1]) is JsonObject node && (TryKey(node["lodge_type_id"], out var type) || Py.IsStr(node["lodge_type_id"]) && long.TryParse((string)node["lodge_type_id"]!, out type)) ? type : 0;
        }
        return types.Values.GroupBy(t => t).ToDictionary(g => g.Key, g => g.Count());
    }

    /// <summary>An account that owns more units of a lodge item than it has lodges of that type (a purchase made before the store added lodges, or a restore's inventory)
    /// gets the missing lodges (<see cref="GrantLodge"/>). A lodge counts once by id, with the first usable `lodge_type_id` of its rows (the list's first; `780`, `780.0` or `"780"`).
    /// Run at start and after each restore. Idempotent: a second run finds none. An account whose data fails is left as it was (its transaction is dropped).</summary>
    public void BackfillLodges(long account)
    {
        try { WriteLodges(account); }
        catch (Exception e) { LodgesLeft(account, e); }
    }

    // restored rows are player uploads: whatever shape throws, only that account is skipped
    static void LodgesLeft(long account, Exception e) => Console.WriteLine($"lodges: account {account} left as it was ({e.Message})");

    bool LodgesDue(long account)
    {
        try
        {
            using var con = Con(account);
            con.BeginRead();
            var due = UpkeepLodges(con, write: false);
            con.Commit();
            return due;
        }
        catch (Exception e)
        {
            LodgesLeft(account, e);
            return false;
        }
    }

    void WriteLodges(long account)
    {
        using var con = Con(account);
        con.Begin();
        UpkeepLodges(con, write: true);
        con.Commit();
    }

    /// <summary>The account's missing lodges, stored slots to fit and big lodge notice. `write` false writes nothing and returns whether there is anything to write.</summary>
    bool UpkeepLodges(Db con, bool write)
    {
        var have = LodgeTypeCounts(con);
        foreach (var r in con.Rows("SELECT item_id, COUNT(*) FROM items WHERE account_id = $a GROUP BY item_id"))
            if (facts.LodgeOfItem((long)r[0]) is { } type)
                for (var missing = (long)r[1] - have.GetValueOrDefault((long)r[0]); missing > 0; missing--)
                {
                    if (!write) return true;
                    GrantLodge(con, (long)r[0], type);
                }
        if (!write) return FitStored(con, write: false) || NoticeBigLodge(con, write: false);
        FitStored(con, write: true);
        NoticeBigLodge(con);
        return true;
    }

    /// <summary>The stored lodges of the account given the slot fields of <see cref="Fit"/> (rows saved before the server set them). A row that already has them is not written.</summary>
    bool FitStored(Db con, bool write)
    {
        var changed = false;
        var rows = con.Rows("SELECT n, CAST(id AS INTEGER), node FROM lodges WHERE account_id = $a AND source IN (?, ?)", LodgeList, LodgeOne)
            .Select(r => (N: r[0], Id: (long)r[1], Node: JsonNode.Parse((string)r[2]) as JsonObject)).Where(r => r.Node is not null).ToList();
        var engines = new Dictionary<long, JsonNode?>();  // the list's row and the single's name the layout alike; either may lack it
        foreach (var r in rows)
            if (Py.IsNum(r.Node!["lodge_engine_id"])) engines.TryAdd(r.Id, r.Node["lodge_engine_id"]);
        foreach (var r in rows)
            if (Fit(r.Node!, engines.GetValueOrDefault(r.Id)))
            {
                if (!write) return true;
                con.Exec("UPDATE lodges SET node = ? WHERE account_id = $a AND n = ?", Py.Dumps(r.Node!), r.N);
                changed = true;
            }
        return changed;
    }

    /// <summary>A lodge with this many mounted trophies or more gets its owner the inbox message of <see cref="NoticeBigLodge"/> (#974): about 100 trophies add roughly 180 MB of textures to a 32-bit process that a hunt
    /// already fills to 2.5-2.9 GB of its 4 GB.</summary>
    internal const int BigLodge = 75;
    /// <summary>The notice in every language as a LIKE pattern, the once-only marker (<see cref="NoticeBigLodge"/> looks for one in the notice sender's messages): an account that has it, in whatever language it was
    /// sent, gets no second. Rewording a text of `big_lodge` in `inbox-texts.json` sends every qualifying owner of that language the message again.</summary>
    static readonly string[] BigLodgePatterns = [.. InboxTexts.Table.Values.Select(t => t["big_lodge"].Replace("{0}", "%").Replace("{1}", "%"))];
    const int NoticeNameChars = 60;

    /// <summary>
    /// The account owns a lodge with <see cref="BigLodge"/> mounted trophies or more: one inbox message from the notice sender, naming its largest such lodge (the lowest id on a tie). The game keeps a lodge's trophies in memory after the player
    /// leaves it, until another lodge is chosen, and with about 100 or more a hunt can run out of the 32-bit game's memory (<see cref="BigLodge"/>). Once per account, ever: the message is its own marker (a restore keeps messages), so a later start, restore or save finds it and sends none.
    /// A mounted trophy is an animal slot with a `trophy_id`, counted once per id over the lodge's two rows. Nothing is limited or hidden, and a lodge is never shortened for its size: the editor's `PUT` replaces the slot list, so a trophy left out of the reply would be taken down by its next save (only a mount the game cannot build is left out, and <see cref="KeepUnbuilt"/> keeps that one). Inside the caller's transaction (start, restore, a lodge save).
    /// </summary>
    static bool NoticeBigLodge(Db con, bool write = true)
    {
        // a notice is a courtesy: whatever its reading of restored rows throws, it is logged and the caller's work (a lodge save, the start's lodge pass) goes on
        try
        {
            if (con.Scalar($"SELECT 1 FROM messages WHERE account_id = $a AND sender = ? AND ({string.Join(" OR ", BigLodgePatterns.Select(_ => "content LIKE ?"))})", [SYSTEM_SENDER, .. BigLodgePatterns]) is not null) return false;
            var mounted = new Dictionary<long, HashSet<string>>();  // lodge id (as the allocator reads it) -> the trophy ids its slots hold
            var names = new Dictionary<long, string>();
            foreach (var r in con.Rows("SELECT CAST(id AS INTEGER), node FROM lodges WHERE account_id = $a AND source IN (?, ?) ORDER BY source = ? DESC, n", LodgeOne, LodgeList, LodgeOne))
            {
                if (JsonNode.Parse((string)r[1]) is not JsonObject node) continue;
                var id = (long)r[0];
                if (Py.IsStr(node["name"])) names.TryAdd(id, ((string)node["name"]!).Trim());
                if (!mounted.TryGetValue(id, out var held)) mounted[id] = held = [];
                foreach (var slot in (node["animal_slots"] as JsonArray ?? []).OfType<JsonObject>())
                    if (TrophyId(slot["trophy_id"]) is { } trophy) held.Add(Py.Str(trophy));  // only an id the game can read: another value in a stored slot is no trophy
            }
            var (largest, count) = mounted.OrderByDescending(m => m.Value.Count).ThenBy(m => m.Key).Select(m => (m.Key, m.Value.Count)).FirstOrDefault();
            if (count < BigLodge) return false;
            if (!write) return true;
            var name = names.GetValueOrDefault(largest) is { Length: > 0 } n ? n : $"#{largest}";
            if (name.Length > NoticeNameChars) name = name[..(char.IsHighSurrogate(name[NoticeNameChars - 1]) ? NoticeNameChars - 1 : NoticeNameChars)] + "…";
            Uploads.Notify(con, lang => InboxTexts.Say(lang, "big_lodge", name, count));
            return true;
        }
        catch (Exception e)
        {
            Console.WriteLine($"lodges: no big lodge notice ({e.Message})");
            return false;
        }
    }

    /// <summary>The saved `lodge_contents` of a section save that was restored before it was read as lodges: kept whole in `extras` under this name.</summary>
    const string LodgeContentsExtra = "json_lodge_contents.json";

    /// <summary>`admin backfill-lodges`: for every account (or `only`) with <see cref="LodgeContentsExtra"/> in its extras, each listed lodge (a `/game/user/lodges` row) that has no `/game/user/lodge` row gets the
    /// saved contents as that row (the animals it mounts are shown as trophies at read time, <see cref="MountedRows"/>). A lodge that has contents is never touched, so a second run adds nothing. One line per
    /// account and lodge. Without `apply` the same rows are made and dropped: nothing is written.</summary>
    public List<string> BackfillLodgeContents(bool apply, long? only = null)
    {
        var lines = new List<string>();
        foreach (var account in only is { } one ? [one] : Store.AccountIds())
        {
            try
            {
                using var con = Con(account);
                con.Begin(apply);  // a dry run only reads: it never holds the write lock (#1199)
                var added = false;
                if (con.Scalar("SELECT body FROM extras WHERE account_id = $a AND path = ?", LodgeContentsExtra) is not string body || JsonNode.Parse(body) is not JsonObject saved) continue;
                var contents = saved.Where(kv => long.TryParse(kv.Key, out _) && kv.Value is JsonObject).ToLookup(kv => long.Parse(kv.Key), kv => (JsonObject)kv.Value!);
                var held = con.Rows("SELECT CAST(id AS INTEGER) FROM lodges WHERE account_id = $a AND source = ?", LodgeOne).Select(r => (long)r[0]).ToHashSet();
                foreach (var r in con.Rows("SELECT id, CAST(id AS INTEGER) FROM lodges WHERE account_id = $a AND source = ? ORDER BY 2, n", LodgeList))
                {
                    var (id, number) = ((string)r[0], (long)r[1]);
                    if (!held.Add(number) || contents[number].FirstOrDefault() is not { } lodge) continue;
                    if (apply)
                        PlayerRows.AddLodge(con, LodgeOne, id, lodge.DeepClone());
                    added = true;
                    var slots = ((lodge["animal_slots"] as JsonArray)?.Count ?? 0) + ((lodge["weapon_slots"] as JsonArray)?.Count ?? 0);
                    lines.Add($"account {account} lodge {number}: {(apply ? "added" : "would add")}, {slots} slots");
                }
                if (apply)
                {
                    if (added) Aggregates.Rebuild(con, account);  // the mounted animals are candidates of an account without saved bests: its Season 1 rows may change
                    con.Commit();
                }
            }
            catch (Exception e)  // restored rows are player uploads: whatever shape throws, only that account is skipped
            {
                lines.Add($"account {account}: left as it was ({e.Message})");
            }
        }
        return lines;
    }

    /// <summary>A lodge id written as a plain whole number (`41`), else null (`41.0`, `03`, ` 4`, `-1`): the one rule by which the originals' ids and the stored ids are compared (#1337).</summary>
    static long? ExactId(string? text) =>
        long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n.ToString(System.Globalization.CultureInfo.InvariantCulture) == text ? n : null;

    /// <summary>The lodge count a restore recorded in its audit report: `lodges N, extras` of a full or fill restore, `lodge rows X of N` of a merge; null when the report has neither. N is the importer's lodge rows of the source (each list row and each
    /// single-lodge reply: a lodge with both is two), the count every version of the restore wrote.</summary>
    static int? OfferedLodges(string report) =>
        System.Text.RegularExpressions.Regex.Match(report, @"\blodges (\d+), extras|lodge rows \d+ of (\d+)") is { Success: true } m ? int.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : null;

    /// <summary>The lodge ids of the account that come from an original player: the lodges of the kept zips and of the archived profiles of its restore history. Fail closed: it throws, so the account is left alone, unless every source
    /// the history names was read and is the one that was restored. Each `restore_audit` entry is a source: a kept zip (`restores/&lt;account&gt;/&lt;sha&gt;.zip`, which must exist and hash to the audited SHA-256: a replacement zip is no proof) or
    /// an `archive:&lt;uid&gt;` profile (also named by a restored claim; the archive must hold its replies, all readable). Each source must read again as the restore saw it: no lodge file read in part (missed, rejected or failed), plain whole-number ids,
    /// and at least as many lodge rows as the audit report says the source offered (counted as the restore counted them), so a lost or reshaped lodge reply cannot pass as "the source had none". A count does not prove which lodges they were: that
    /// is <see cref="WrittenAsGrant"/>'s. The account's own id and the user ids it restored are archive profiles too, used when the archive has them; the other zips in its folder are read as well. A lodge the account holds below
    /// <see cref="ServerLodgeBase"/> that is in none of them, and whose rows a grant wrote, was granted by the server (<see cref="RenumberLodges"/>).</summary>
    internal static HashSet<long> OriginalLodgeIds(Store store, Archive archive, string dataDir, long account)
    {
        var ids = new HashSet<long>();
        var read = new Dictionary<string, int>();  // source (`zip:<sha>`, `archive:<uid>`) -> the lodge rows it gave
        void Add(string key, string source, Report report, IReadOnlyList<RawRow> lodges)
        {
            if (report.Missing.Concat(report.Failed).Concat(report.Rejected).Concat(report.Warnings)
                    .FirstOrDefault(l => l.Contains("lodge", StringComparison.OrdinalIgnoreCase) && l != "lodges (not in the zip)") is { } damaged)  // a source with no lodge list is no damage here: the audit count says whether it had one
                throw new InvalidDataException($"{source} reads lodges only in part ({damaged})");
            foreach (var r in lodges)
                ids.Add(ExactId(r.Id) ?? throw new InvalidDataException($"{source}: lodge id '{r.Id}' is not a whole number"));
            read[key] = lodges.Count;  // rows, as the restore counted them
        }
        using var con = store.Open(account);
        var history = con.Rows("SELECT zip_sha256, report FROM restore_audit WHERE account_id = $a ORDER BY id").Select(r => (Source: (string)r[0], Report: (string)r[1])).ToList();
        var expected = new HashSet<long>(con.Rows("SELECT archived_uid FROM claims WHERE account_id = ? AND state = 'restored'", account).Select(r => (long)r[0]));
        foreach (var entry in history.Where(h => h.Source.StartsWith("archive:", StringComparison.Ordinal)))
            expected.Add(long.TryParse(entry.Source["archive:".Length..], out var uid) ? uid : throw new InvalidDataException($"restore history entry '{entry.Source}' names no user id"));
        foreach (var uid in expected.Where(u => !history.Any(h => h.Source == $"archive:{u}")))
            throw new InvalidDataException($"the restored claim of profile {uid} has no restore history entry");
        var restored = con.Rows("SELECT user_id FROM restored_ids WHERE account_id = ?", account).Select(r => (long)r[0]);
        foreach (var uid in expected.Concat(restored).Append(account).Distinct())
        {
            var must = expected.Contains(uid);
            IReadOnlyList<ArchivedReply> replies = archive.Enabled ? archive.Replies(uid) : [];
            if (replies.Count == 0)
            {
                if (must) throw new InvalidDataException($"the archive has no replies of profile {uid}, which this account's restore history names");
                continue;
            }
            if (archive.ReplyCount(uid) != replies.Count) throw new InvalidDataException($"the archive's replies of profile {uid} were read only in part");
            var profile = Importer.FromReplies(uid.ToString(), "x", replies);
            Add($"archive:{uid}", $"archived profile {uid}", profile.Report, profile.Model.Lodges);
        }
        var folder = Path.Combine(dataDir, "restores", account.ToString());
        var audited = history.Select(h => h.Source).Where(s => !s.StartsWith("archive:", StringComparison.Ordinal)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var sha in audited)
            if (!File.Exists(Path.Combine(folder, sha + ".zip"))) throw new InvalidDataException($"the kept zip {Short(sha)} of this account's restore history is missing");
        if (Directory.Exists(folder))
            foreach (var zip in Directory.EnumerateFiles(folder, "*.zip").Where(z => !z.EndsWith(".pictures.zip", StringComparison.OrdinalIgnoreCase)).Order())
            {
                var name = Path.GetFileNameWithoutExtension(zip);
                var bytes = File.ReadAllBytes(zip);  // read once: the bytes that are hashed are the bytes that are parsed
                if (audited.Contains(name) && !Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)).Equals(name, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"the kept zip {Short(name)} is not the zip of this account's restore history (its SHA-256 differs)");
                var zipRead = Importer.Read(new MemoryStream(bytes));
                Add($"zip:{name}", $"kept zip {Short(name)}", zipRead.Report, zipRead.Model.Lodges);
            }
        foreach (var (source, report) in history)
        {
            var key = source.StartsWith("archive:", StringComparison.Ordinal) ? source : $"zip:{source}";
            if (OfferedLodges(report) is not { } offered) throw new InvalidDataException($"the restore history entry {Short(source)} records no lodge count");
            if (!read.TryGetValue(key, out var got) || offered > got)  // reading more than the restore saw is fine (an importer that did not yet read the lodge files); fewer is doubt
                throw new InvalidDataException($"{Short(source)} offered {offered} lodge row(s) when it was restored and reads {(read.TryGetValue(key, out var n) ? n.ToString() : "no")} now");
        }
        return ids;
    }

    static string Short(string source) => source[..Math.Min(source.StartsWith("archive:", StringComparison.Ordinal) ? source.Length : 8, source.Length)];

    /// <summary>The admin command's JSON lines keep a quote as it is: the reasons read as text.</summary>
    static readonly JsonSerializerOptions LineJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>One stored lodge row as it was judged: the row number, the source, the id column and the node text.</summary>
    readonly record struct LodgeRow(long N, string Source, string Id, string Node);

    static List<LodgeRow> LodgeRows(Db con) =>
        [.. con.Rows("SELECT n, source, id, node FROM lodges WHERE account_id = $a AND source IN (?, ?) ORDER BY n", LodgeList, LodgeOne).Select(r => new LodgeRow((long)r[0], (string)r[1], (string)r[2], (string)r[3]))];

    /// <summary>The rows of one lodge are the two a grant writes: its list row, then its single row right after it (one transaction, so row numbers n and n + 1). A restore writes the single rows of its lodges before their list rows, or a list row
    /// alone, and never moves a row; so an original that a source no longer shows is never taken for a grant, whatever the source's counts say (#1337).</summary>
    static bool WrittenAsGrant(List<LodgeRow> rows) => rows is [{ Source: LodgeList } list, { Source: LodgeOne } one] && one.N == list.N + 1;

    /// <summary>`admin renumber-lodge` (#1337): the lodges the server granted that sit below <see cref="ServerLodgeBase"/> (an id the account holds that <paramref name="originals"/> does not name: before the global counter a grant took the account's highest id + 1,
    /// in the range of the original players' lodges) move to the next ids of the global counter, for every account (or `only`), ascending by account then id. One JSON line per lodge {account, lodge, newId, rows, trophies, contents}, written after the
    /// lodge's transaction committed, then a total line {total, skipped, applied}. Both rows of a lodge, the `lodge_id` of the account's stored trophy rows (as the same whole number, as number or text) and its key, and the `id` inside it, in the saved
    /// <see cref="LodgeContentsExtra"/> change; the lodge's name, slots, lock and style move with the row. Without `apply` the lodges are only listed, with the ids `apply` would give them (the same, while nobody grants a lodge meanwhile), and
    /// no write lock is taken; `apply` changes each lodge in its own short transaction that first checks that its rows, and the account's restore history, are what was judged (a restore or claim in between makes it skip the lodge: nothing is
    /// written). Fail closed: an account whose originals cannot be read completely, or whose lodge ids are not plain whole numbers, gets a {account, skipped} line and no change; a lodge in none of its sources whose rows are not the two a grant
    /// writes (<see cref="WrittenAsGrant"/>: an original a source no longer shows), or that fails its own transaction, a {account, lodge, skipped} line and no change (the lodges moved before it stay moved: they have their lines). `skipped` counts
    /// the lines of both kinds: a run with skips is not complete. A second run lists nothing. Run it with nobody in a lodge and no restore or claim running.</summary>
    public List<string> RenumberLodges(bool apply, Func<long, HashSet<long>> originals, out int skipped, long? only = null)
    {
        var (lines, total, skips, next) = (new List<string>(), 0, 0, 0L);
        string Skip(long account, long? lodge, string why)
        {
            skips++;
            var line = new JsonObject { ["account"] = account };
            if (lodge is { } l) line["lodge"] = l;
            line["skipped"] = why;
            return line.ToJsonString(LineJson);
        }
        (long, long) History(Db con) => (con.Rows("SELECT COUNT(*), COALESCE(MAX(id), 0) FROM restore_audit WHERE account_id = $a") is [var r] ? ((long)r[0], (long)r[1]) : (0, 0));
        foreach (var account in only is { } one ? [one] : Store.AccountIds().Order().ToList())
        {
            List<(long Id, List<LodgeRow> Rows)> granted;
            (long, long) history;
            try
            {
                using var con = Con(account);
                con.BeginRead();
                var rows = LodgeRows(con);
                history = History(con);
                var held = rows.Select(r => (Row: r, Id: ExactId(r.Id) ?? throw new InvalidDataException($"lodge id '{r.Id}' is not a plain whole number"))).ToList();
                var low = held.Select(h => h.Id).Where(id => id is >= 1 and < ServerLodgeBase).Distinct().Order().ToList();
                if (low.Count == 0) continue;
                var original = originals(account);
                var unmatched = low.Where(id => !original.Contains(id)).Select(id => (Id: id, Rows: held.Where(h => h.Id == id).Select(h => h.Row).ToList())).ToList();
                foreach (var (id, _) in unmatched.Where(u => !WrittenAsGrant(u.Rows)))  // in no source, yet not a grant's rows: an original its sources no longer show; kept
                    lines.Add(Skip(account, id, "it is in none of the account's sources, but its rows are not the two a grant writes"));
                granted = [.. unmatched.Where(u => WrittenAsGrant(u.Rows))];
                if (!apply)
                    foreach (var (id, judged) in granted)
                    {
                        var to = next == 0 ? NextLodgeId(con) : next + 1;  // the id apply would take: a lodge that fails (below) uses none, as in apply
                        try
                        {
                            lines.Add(RenumberLine(account, id, to, MoveLodge(con, id, to, write: false, judged)!.Value));
                            (total, next) = (total + 1, to);
                        }
                        catch (Exception e)
                        {
                            lines.Add(Skip(account, id, e.Message));
                        }
                    }
                con.Commit();
            }
            catch (Exception e)  // restored rows and zips are player uploads: whatever shape throws, only that account is skipped
            {
                lines.Add(Skip(account, null, e.Message));
                continue;
            }
            if (!apply) continue;
            foreach (var (id, judged) in granted)
                try
                {
                    using var con = Con(account);
                    con.Begin();
                    if (History(con) != history) { lines.Add(Skip(account, id, "the account was restored or claimed since it was judged")); continue; }
                    var to = NextLodgeId(con);
                    if (MoveLodge(con, id, to, write: true, judged) is not { } moved) { lines.Add(Skip(account, id, "its rows changed since it was judged")); continue; }
                    con.Commit();
                    lines.Add(RenumberLine(account, id, to, moved));
                    total++;
                }
                catch (Exception e)  // the lodge's transaction is dropped: it is as it was
                {
                    lines.Add(Skip(account, id, e.Message));
                }
        }
        lines.Add(new JsonObject { ["total"] = total, ["skipped"] = skips, ["applied"] = apply }.ToJsonString(LineJson));
        skipped = skips;
        return lines;
    }

    static string RenumberLine(long account, long from, long to, (int Rows, int Trophies, bool Contents) moved) =>
        new JsonObject { ["account"] = account, ["lodge"] = from, ["newId"] = to, ["rows"] = moved.Rows, ["trophies"] = moved.Trophies, ["contents"] = moved.Contents }.ToJsonString(LineJson);

    /// <summary>Lodge `from` of the account under the id `to`: the rows judged, the stored trophy rows whose `lodge_id` is that whole number (a number or its text, not `3.0` or another text) and its key (and the `id` inside) in the saved lodge
    /// contents, found the way <see cref="BackfillLodgeContents"/> reads a key (`03` is 3); null, with nothing written, when the account's rows of that id are no longer the ones judged. With `write` false only the counts of what would change,
    /// after the same checks: every row it would rewrite must be a JSON object, the lodge must have at most one saved payload and no saved payload may sit under the new id (it throws, so the lodge is skipped in both modes).</summary>
    static (int Rows, int Trophies, bool Contents)? MoveLodge(Db con, long from, long to, bool write, List<LodgeRow> judged)
    {
        if (!LodgeRows(con).Where(r => ExactId(r.Id) == from).SequenceEqual(judged)) return null;
        var lodgeNodes = judged.Select(r => JsonNode.Parse(r.Node) as JsonObject ?? throw new InvalidDataException("a lodge row is not an object")).ToList();
        var trophies = con.Rows("SELECT n, node FROM trophies WHERE account_id = $a AND ((json_type(node, '$.lodge_id') = 'integer' AND json_extract(node, '$.lodge_id') = ?) OR (json_type(node, '$.lodge_id') = 'text' AND json_extract(node, '$.lodge_id') = ?))",
                                from, from.ToString())
            .Select(r => (N: r[0], Node: JsonNode.Parse((string)r[1]) as JsonObject ?? throw new InvalidDataException("a trophy row is not an object"))).ToList();
        var saved = con.Scalar("SELECT body FROM extras WHERE account_id = $a AND path = ?", LodgeContentsExtra) is string body ? JsonNode.Parse(body) as JsonObject : null;
        static long? KeyId(string key) => long.TryParse(key, out var n) ? n : null;
        var keys = saved?.Where(kv => KeyId(kv.Key) == from).Select(kv => kv.Key).ToList() ?? [];
        if (keys.Count > 1) throw new InvalidOperationException($"the saved lodge contents hold lodge {from} under more than one key ({string.Join(", ", keys)})");
        if (saved?.Any(kv => KeyId(kv.Key) == to) == true) throw new InvalidOperationException($"the saved lodge contents already hold a lodge {to}");
        if (write)
        {
            con.Exec("UPDATE restore_keep SET lodge_last = MAX(lodge_last, ?)", to);  // the counter's own ids are never given again
            for (var i = 0; i < judged.Count; i++)
            {
                lodgeNodes[i]["id"] = to;
                con.Exec("UPDATE lodges SET id = ?, node = ? WHERE account_id = $a AND n = ?", to.ToString(), Py.Dumps(lodgeNodes[i]), judged[i].N);
            }
            foreach (var (n, node) in trophies)
            {
                node["lodge_id"] = to;
                con.Exec("UPDATE trophies SET node = ? WHERE account_id = $a AND n = ?", Py.Dumps(node), n);
            }
            if (keys.Count == 1)
            {
                var payload = saved![keys[0]];
                if (payload is JsonObject o && o.ContainsKey("id")) o["id"] = to;  // BackfillLodgeContents copies the payload whole into a missing lodge row
                saved.Remove(keys[0]);
                saved[to.ToString()] = payload;
                PlayerRows.SetExtra(con, LodgeContentsExtra, saved);
            }
        }
        return (judged.Count, trophies.Count, keys.Count == 1);
    }

    /// <summary>A reply of `/gameengine/trophylodge/<key>`; null for a key the facts file lacks. An add-on that is not on offer is in none: neither its animal or skull entry nor its name among the animals a slot takes.</summary>
    // the lodge selection page asks the layout of every lodge of the player, and one missing layout breaks the whole page: all his lodges vanish, not one
    public byte[]? LodgeCatalogueReply(string key)
    {
        if (facts.LodgeCatalogue(key) is not { } node) return null;
        var hidden = facts.Addons.Values.Where(a => !OfferedAddons.Contains(a.Id)).Select(a => facts.Animals[a.Species].ToUpperInvariant()).ToHashSet();
        if (hidden.Count > 0 && node is JsonArray)  // the lists; a lodge's layout names no animal
        {
            var entries = (JsonArray)(node = node.DeepClone());
            entries.RemoveAll(e => e?["define"] is { } define && hidden.Contains(Py.Str(define)));
            foreach (var list in entries.SelectMany(e => new[] { e?["animals"], e?["skulls"] }).OfType<JsonArray>())
                list.RemoveAll(n => hidden.Contains(Py.Str(n)));
        }
        return Py.DumpBytes(node);
    }

    static readonly string[] AnimalSlotKeys = ["slot_id", "trophy_id", "pose_id", "rotation", "base_texture", "is_skull"];
    static readonly string[] WeaponSlotKeys = ["slot_id", "weapon_id", "rotation"];

    static readonly (string Key, Func<JsonNode?, JsonNode?> Check)[] SlotFields =
        [("name", Text), ("animal_slots", v => Slots(v, AnimalSlotKeys)), ("weapon_slots", v => Slots(v, WeaponSlotKeys))];

    static readonly (string Key, Func<JsonNode?, JsonNode?> Check)[] GameSaveFields = [SlotFields[1], SlotFields[2]];

    static readonly (string Key, Func<JsonNode?, JsonNode?> Check)[] SettingFields =
        [("name", Text), ("locked", v => Is(v, JsonValueKind.True, JsonValueKind.False)), ("style_id", v => v is null ? null : Is(v, JsonValueKind.Number))];  // no style: null

    /// <summary>A copy of a value of one of these kinds; anything else (null too) is a bad request.</summary>
    static JsonNode Is(JsonNode? v, params JsonValueKind[] kinds) =>
        v is JsonValue j && kinds.Contains(j.GetValueKind()) ? v.DeepClone() : throw new FormatException();

    static JsonNode Text(JsonNode? v) => Is(v, JsonValueKind.String) is var text && text.GetValue<string>().Length <= MaxText ? text : throw new FormatException();

    /// <summary>The slots of a lodge: at most MaxSlots objects with a numeric `slot_id`, each reduced to the slot's own keys; a value is a number, true or false
    /// (`base_texture` also a short text, the name of its texture).</summary>
    static JsonNode Slots(JsonNode? v, string[] keys)
    {
        var list = v as JsonArray ?? throw new FormatException();
        if (list.Count > MaxSlots) throw new FormatException();
        var copy = new JsonArray();
        foreach (var item in list)
        {
            if (item is not JsonObject slot || !Py.IsNum(slot["slot_id"])) throw new FormatException();
            var kept = new JsonObject();
            foreach (var key in keys)
                if (slot.TryGetPropertyValue(key, out var value))
                    kept[key] = value is null ? null : key == "base_texture" && value is JsonValue { } t && t.GetValueKind() == JsonValueKind.String ? Text(value)
                        : Is(value, JsonValueKind.Number, JsonValueKind.True, JsonValueKind.False);
            copy.Add(kept);
        }
        return copy;
    }

    /// <summary>Slot types (`type` of a `lodge/<layout>` animal slot) that show a trophy as a full body: round displays (4, 8) and platforms (6, 7, 9). The catalogue
    /// does not carry it; every restored lodge agrees with this table, the other types (wall plaques, bird plaque, skull mounts) hang a head.</summary>
    static readonly long[] FullBodyTypes = [4, 6, 7, 8, 9];

    /// <summary>The lodge's animal slots as the game needs them, from the slot's type (the layout's `lodge/<engine>` slot of the same id): `is_full_body` on every slot,
    /// `rotation: 0` on a mounted slot of a type that can rotate (`slot/animal` `can_rotate`) that has none. True when something changed. A layout or slot the
    /// facts lack is left alone.</summary>
    bool Fit(JsonObject lodge, JsonNode? engine)
    {
        if (!TryKey(engine, out var layoutNumber) || facts.LodgeCatalogue($"lodge/{layoutNumber}")?["animal_slots"] is not JsonArray layout || lodge["animal_slots"] is not JsonArray slots) return false;
        var types = new Dictionary<long, long>();  // slot id -> type
        foreach (var place in layout.OfType<JsonObject>())
            if (TryKey(place["id"], out var id) && TryKey(place["type"], out var type)) types.TryAdd(id, type);
        var rotates = (facts.LodgeCatalogue("slot/animal") as JsonArray ?? []).OfType<JsonObject>().Where(t => t["can_rotate"] is JsonValue v && v.TryGetValue(out bool can) && can)
            .Select(t => Py.L(t["id"])).ToHashSet();
        var changed = false;
        foreach (var slot in slots.OfType<JsonObject>())
            if (TryKey(slot["slot_id"], out var slotId) && types.TryGetValue(slotId, out var type))
            {
                var full = FullBodyTypes.Contains(type);
                if (slot["is_full_body"] is not JsonValue flag || !flag.TryGetValue(out bool stored) || stored != full) (slot["is_full_body"], changed) = (full, true);  // a stored 1 or "true" is no flag: rewritten
                if (slot["trophy_id"] is not null && rotates.Contains(type) && !slot.ContainsKey("rotation")) (slot["rotation"], changed) = (0, true);
            }
        return changed;
    }

    /// <summary>Give each new slot the keys it lacks from the stored slot of the same `slot_id` when it holds the same trophy or weapon (`trophy_details`).
    /// The game saves a lodge without them whenever the player leaves it.</summary>
    static void Carry(JsonArray slots, JsonArray stored)
    {
        foreach (var slot in slots.OfType<JsonObject>())
            if (stored.OfType<JsonObject>().FirstOrDefault(s => SameId(s["slot_id"], slot["slot_id"])) is { } old)
            {
                var same = SameId(old["trophy_id"], slot["trophy_id"]) && SameId(old["weapon_id"], slot["weapon_id"]);
                foreach (var (key, value) in old)
                    if (!slot.ContainsKey(key) && same)
                        slot[key] = value?.DeepClone();
            }
    }

    /// <summary>Two ids that are one number: a lodge restored before #1091 can store `"7"` where the game sends 7.</summary>
    static bool SameId(JsonNode? a, JsonNode? b) => Py.Eq(a, b) || IdOf(a) is { } x && x == IdOf(b);

    static long? IdOf(JsonNode? n) =>
        TryKey(n, out var k) ? k : Py.IsStr(n) && long.TryParse((string)n!, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out k) ? k : null;

    /// <summary>The stored slots with each one the game sent replaced by it (by `slot_id`, <see cref="Carry"/> having filled what it omits), then the sent slots the lodge had none of: a slot the game did not send stays.</summary>
    static JsonArray Merge(JsonArray sent, JsonArray stored)
    {
        var merged = new JsonArray();
        var used = new HashSet<JsonNode>();
        foreach (var old in stored)
            if (old is JsonObject o && sent.OfType<JsonObject>().FirstOrDefault(n => SameId(n["slot_id"], o["slot_id"])) is { } now) { merged.Add(now.DeepClone()); used.Add(now); }
            else merged.Add(old?.DeepClone());
        foreach (var now in sent.OfType<JsonObject>().Where(n => !used.Contains(n)))
            merged.Add(now.DeepClone());
        return merged;
    }

    /// <summary>Set `lodge_id`, `slot_id` and `pose_id` of each trophy row from the account's lodges: the slot that holds the trophy now, else (a row
    /// that named a lodge the account has) none, so a trophy taken down or moved shows where it is. A row of no lodge stays as it is.</summary>
    void Mount(long account, List<JsonNode?> trophies)
    {
        var lodges = Restored(account, "lodges", LodgeOne).Concat(Restored(account, "lodges", LodgeList)).OfType<JsonObject>().ToList();
        var mounts = new Dictionary<string, JsonObject>();
        foreach (var lodge in lodges)
            foreach (var slot in (lodge["animal_slots"] as JsonArray ?? []).OfType<JsonObject>())
                if (TrophyId(slot["trophy_id"]) is { } id)
                    mounts.TryAdd(Py.Str(id), new JsonObject { ["lodge_id"] = C(lodge["id"]), ["slot_id"] = C(slot["slot_id"]), ["pose_id"] = C(slot["pose_id"]) });
        var known = lodges.Select(l => Py.Str(l["id"])).ToHashSet();
        foreach (var row in trophies.OfType<JsonObject>())
            if (mounts.TryGetValue(Py.Str(row["id"]), out var at) || row["lodge_id"] is { } held && known.Contains(Py.Str(held)))
                foreach (var key in new[] { "lodge_id", "slot_id", "pose_id" })
                    row[key] = C(at?[key]);
    }

    /// <summary>`/game/user/<id>/lodges` of an account: its lodges, each animal slot with its `trophy_details`. <paramref name="shared"/>: another player reads them, so a lodge that is locked is left out (the selection page hides it too).
    /// A lodge is locked when either of its two rows (the list's and the contents') says so, since a restore or <see cref="BackfillLodgeContents"/> can leave them apart. Both rows are read by one statement, so the lodges returned and the locks
    /// decided on are one snapshot: a lodge locked while the reply is made is either in it as it was before the lock or not in it.</summary>
    public byte[] LodgesReply(long account, bool shared = false, bool content = false, int contentVersion = 0)
    {
        List<JsonNode?> list;
        HashSet<long> locked;
        using (var con = Con(account))
        {
            var rows = con.Rows("SELECT source, CAST(id AS INTEGER), node FROM lodges WHERE account_id = $a AND source IN (?, ?) ORDER BY n", LodgeList, LodgeOne)
                .Select(r => (Source: (string)r[0], Id: (long)r[1], Node: JsonNode.Parse((string)r[2]))).ToList();
            list = [.. rows.Where(r => r.Source == LodgeList).Select(r => r.Node)];
            locked = shared ? [.. rows.Where(r => Py.Truthy(r.Node?["locked"])).Select(r => r.Id)] : [];
        }
        return Py.DumpBytes(new JsonArray(WithTrophies(account, list, content: content, contentVersion: contentVersion).Where(l => !(shared && (Py.Truthy(l?["locked"]) || TryKey(l?["id"], out var id) && locked.Contains(id)))).ToArray()));
    }

    /// <summary>One lodge as `/game/user/<id>/lodges/<lodge>` sends it; null when the account has none with this id. The game draws the lodge's `weapon_slots` only when `weapon_slots_unlocked` is true. Every recorded original lodge
    /// that holds weapons has it true, and every flagged lodge on this server belongs to an account owning the gun rack item of its layout (the layout's `weapon_slots_item_define`), so the flag is taken to be that ownership (inferred)
    /// and set from the inventory here: a rack bought later, or a restored lodge that lacked the flag, shows its weapons, and a sold rack hides them. A lodge whose layout or rack item is unknown keeps what is stored.
    /// <paramref name="shared"/>: another player reads it; <paramref name="hidden"/> is then true, and the reply null, when either row of the lodge is locked (as <see cref="LodgesReply"/>), whether or not it has contents. A rack slot holding a weapon <paramref name="account"/> (the lodge's owner, also on a visit) does not own is left out (<see cref="HideRackedNotOwned"/>). The lock is read with the contents returned, in one statement, and the rows are matched by the id's number, as the list does (a restored `"03"` and `"3"` are one lodge).</summary>
    public byte[]? LodgeReply(long account, long id, bool shared, out bool hidden, bool content = false, int contentVersion = 0)
    {
        hidden = false;
        List<(string Source, JsonNode? Node)> rows;
        using (var con = Con(account))
            rows = [.. con.Rows("SELECT source, node FROM lodges WHERE account_id = $a AND source IN (?, ?) AND CAST(id AS INTEGER) = ? ORDER BY n", LodgeList, LodgeOne, id).Select(r => ((string)r[0], JsonNode.Parse((string)r[1])))];
        if (shared && rows.Any(r => Py.Truthy(r.Node?["locked"])))
        {
            hidden = true;
            return null;
        }
        if (rows.Find(r => r.Source == LodgeOne).Node is not { } contents) return null;
        if (WithTrophies(account, [contents], id, content, contentVersion).FirstOrDefault() is not { } node) return null;
        if (node is JsonObject lodge)
        {
            using var con = Con(account);
            HideRackedNotOwned(con, lodge);
            if (RackOwned(con, Layout(rows.Select(r => (r.Source, (r.Node as JsonObject)?["lodge_engine_id"])))) is { } unlocked) lodge["weapon_slots_unlocked"] = unlocked;
        }
        return Py.DumpBytes(node);
    }

    public byte[]? LodgeReply(long account, long id) => LodgeReply(account, id, false, out _);

    /// <summary>Leave out of a lodge's reply each rack slot whose weapon (`weapon_id`, an item type id) is not of an item the account's inventory shows: the lodge editor lists its weapons from the game's
    /// own inventory (the connect reply; the rows and the filter of the inventory reply, <see cref="OwnRows"/>), and a racked type the list lacks stops the whole page (#2268). The stored row stays; the editor's next save empties the slot, unless the gun rack is known not to be owned (<see cref="RackOwned"/>).</summary>
    void HideRackedNotOwned(Db con, JsonObject lodge)
    {
        if (lodge["weapon_slots"] is not JsonArray { Count: > 0 } racked) return;
        var shown = con.Rows($"SELECT DISTINCT item_id FROM items WHERE account_id = $a AND {Shown}").Select(r => (long)r[0]).ToHashSet();
        racked.RemoveAll(slot => slot is JsonObject s && WireId(s["weapon_id"], "weapon_id") is > 0 and var type && !shown.Contains(type));
    }

    /// <summary>The layout number of a lodge for its gun rack, from the `lodge_engine_id` of its two stored rows: each read as the reply sends it (<see cref="Readable"/>: text holding a whole number counts),
    /// the single lodge's row first, and a row without a readable value is skipped. Null when neither row has one.</summary>
    static long? Layout(IEnumerable<(string Source, JsonNode? Engine)> rows) => rows.OrderBy(r => r.Source != LodgeOne)
        .Select(r => r.Engine is { } v && Readable(v, Read.Signed, "lodge_engine_id") is { } read ? Py.L(read) : (long?)null)
        .FirstOrDefault(n => n is not null);

    /// <summary>Whether the account owns the gun rack item of the layout (<see cref="Layout"/>); null when the layout or its rack item is not known.</summary>
    bool? RackOwned(Db con, long? layout)
    {
        if (layout is null || facts.LodgeCatalogue($"lodge/{layout}")?["weapon_slots_item_define"] is not JsonValue define || !Py.IsStr(define)) return null;
        if (items.Values.FirstOrDefault(i => Py.IsStr(i["define"]) && (string)i["define"]! == (string)define!) is not { } rack) return null;
        return con.Scalar("SELECT 1 FROM items WHERE account_id = $a AND item_id = ? LIMIT 1", Py.L(rack["id"])) is not null;
    }

    /// <summary>Fill each mounted slot's `trophy_details` from the account's trophy row of that id (a hidden one too: the owner mounted it),
    /// unless the slot came with an object of them; then every lodge goes through <see cref="Sendable(long, JsonObject, int, long?)"/> (`requested`: the id of a single-lodge reply), and an
    /// animal slot without a `trophy_details` object is left out of the reply, as is an `animal_slots` that is not an array (#1946). `content`: the viewer's launcher reported the content of the event (<see cref="Facts.ForViewer"/>).
    /// `contentVersion`: the content version it mounted; the slot of a mount that needs a newer one is left out of the reply, whoever owns the lodge (<see cref="Unshowable"/>; the stored slot and trophy stay).</summary>
    List<JsonNode?> WithTrophies(long account, List<JsonNode?> lodges, long? requested = null, bool content = false, int contentVersion = 0)
    {
        Dictionary<string, JsonNode?>? trophies = null;
        List<JsonObject> unbuilt = [];
        foreach (var slot in lodges.SelectMany(l => l?["animal_slots"] as JsonArray ?? []).OfType<JsonObject>())
        {
            long? kin = null;  // the client-side species a harvest's record names: only for details filled in from the account's own harvest
            if (TrophyId(slot["trophy_id"]) is { } id && slot["trophy_details"] is not JsonObject)
            {
                if (trophies is null)
                {
                    trophies = [];
                    foreach (var row in TrophyRows(account, all: true))
                        trophies.TryAdd(Py.Str(row?["id"]), row);
                }
                slot["trophy_details"] = trophies.GetValueOrDefault(Py.Str(id))?.DeepClone();
                if (slot["trophy_details"] is JsonObject filled)
                {
                    kin = Kin(filled);
                    filled.Remove(Facts.RawSpeciesKey);
                }
            }
            // the reply only (the stored row keeps its species, so scores, pages and boards are unchanged), for details the slot came with as for those filled in: the game builds a mount from this reply alone
            if (slot["trophy_details"] is JsonObject d)
            {
                if (Unshowable(d, kin, contentVersion)) unbuilt.Add(slot);
                else facts.ForViewer(d, content, kin: kin, skull: Py.Truthy(slot["is_skull"]) || Py.Truthy(d["is_skull"]));
            }
        }
        foreach (var slot in unbuilt) ((JsonArray)slot.Parent!).Remove(slot);
        for (var i = 0; i < lodges.Count; i++)
            if (lodges[i] is JsonObject lodge)
            {
                Sendable(account, lodge, i, requested);
                if (lodge["animal_slots"] is JsonArray slots)
                {
                    for (var j = slots.Count - 1; j >= 0; j--)
                        if ((slots[j] as JsonObject)?["trophy_details"] is not JsonObject) slots.RemoveAt(j);
                }
                else lodge.Remove("animal_slots");
            }
        return lodges;
    }

    /// <summary>`GET /account/lodges`: the account's lodges `{lodges: [{id, name, locked, lodge_type}]}`; `lodge_type` the display name of the lodge's type (null when the facts lack it).</summary>
    public JsonObject AccountLodges(long account) => new()
    {
        ["lodges"] = new JsonArray([.. Restored(account, "lodges", LodgeList).OfType<JsonObject>().Where(l => TryKey(l["id"], out _)).Select(l => (JsonNode?)new JsonObject
        {
            ["id"] = Py.L(l["id"]).ToString(), ["name"] = Py.IsStr(l["name"]) ? (string)l["name"]! : "", ["locked"] = l["locked"] is JsonValue v && v.TryGetValue(out bool locked) && locked,
            ["lodge_type"] = TryKey(l["lodge_type_id"], out var type) ? facts.LodgeOfItem(type)?.Name : null,
        })]),
    };

    /// <summary>What a lodge's slots hold: each trophy (by id) or weapon (by item type) with its `slot_id`, both read as the reply sends them (<see cref="WireId"/>); 0 and what is no id are an empty slot.</summary>
    static IEnumerable<(string Key, long? Slot, long Id)> Held(Func<string, JsonNode?> lodge) =>
        from kind in new[] { (Slots: "animal_slots", Item: "trophy_id"), (Slots: "weapon_slots", Item: "weapon_id") }
        from slot in (lodge(kind.Slots) as JsonArray)?.OfType<JsonObject>() ?? []
        let id = WireId(slot[kind.Item], kind.Item)
        where id > 0
        select (kind.Item, WireId(slot["slot_id"], "slot_id"), id.Value);

    /// <summary>The account's other lodges whose contents the sent slots hold, empty when none: a sent slot has a trophy or weapon that such a lodge stores in that slot and lodge <paramref name="id"/> does not.
    /// What lodge <paramref name="id"/> stores in the same slot, or no lodge does, never counts, and nothing else in the save clears it.</summary>
    static long[] OtherLodgesOf(Db con, long id, List<(string Key, JsonNode? Value)> edits)
    {
        var sent = Held(key => edits.Find(e => e.Key == key).Value).ToHashSet();
        if (sent.Count == 0) return [];
        var elsewhere = new List<(long Lodge, (string, long?, long) Held)>();
        foreach (var r in con.Rows("SELECT CAST(id AS INTEGER), node FROM lodges WHERE account_id = $a AND source IN (?, ?)", LodgeList, LodgeOne))
            if (JsonNode.Parse((string)r[1]) is JsonObject node)
            {
                if ((long)r[0] == id) sent.ExceptWith(Held(key => node[key]));
                else elsewhere.AddRange(Held(key => node[key]).Select(held => ((long)r[0], held)));
            }
        return [.. elsewhere.Where(e => sent.Contains(e.Held)).Select(e => e.Lodge).Distinct().Order()];
    }

    /// <summary>`PUT lodges/<id>`: the slots (and name) of the account's lodge; the `weapon_slots` of a lodge whose gun rack is not owned (<see cref="RackOwned"/>) stay as stored. 200; 400 for a body that is not as sent; 404 for a lodge the account has not.</summary>
    public int SaveLodge(long account, long id, byte[] body, int contentVersion = 0) => EditLodge(account, id, body, SlotFields, contentVersion: contentVersion);

    /// <summary>`POST lodges/<id>` of the game, on leaving a lodge or opening the editor. The game sends JSON `{name, style_id, animal_slots?, weapon_slots?}` of the lodge as it has it (an array only when it holds
    /// something), and the game web host's rewrite (<see cref="NewBuild.Rewrite"/>) hands it over as a form: each key a field, an array its JSON text. Only the slots are stored, as <see cref="SaveLodge"/> stores them: they carry
    /// the pose and rotation the player set in the lodge, which only the game knows (the editor sends the pose it loaded, and 0 for a trophy it places). `name` and `style_id` are what the game read when it loaded the lodge,
    /// so taking them would undo a rename or a style saved since (#604). A body with no slots changes nothing. The game sends only the items it managed to build (none for a trophy it has no details or model for),
    /// and inside a lodge it can neither remove nor move one: the slots it sends update the stored slots of the same `slot_id` (<see cref="Merge"/>) and the others stay; removing and moving are the editor's `PUT`.
    /// A save that is another lodge's contents (<see cref="OtherLodgesOf"/>) is answered 200 and stores nothing. A gun rack not owned keeps the stored `weapon_slots`, as in <see cref="SaveLodge"/>. Statuses as <see cref="SaveLodge"/>.</summary>
    public int SaveLodgeOfGame(long account, long id, byte[] body, int contentVersion = 0)
    {
        var text = Encoding.UTF8.GetString(body).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (text.StartsWith('{')) return EditLodge(account, id, Encoding.UTF8.GetBytes(text), GameSaveFields, keep: true, contentVersion);  // the rewrite leaves a body without a length as the game sent it, JSON
        var form = Py.ParseQs(text);
        var sent = new JsonObject();
        try
        {
            foreach (var (key, _) in GameSaveFields)
                if (form.TryGetValue(key, out var field))
                    sent[key] = JsonNode.Parse(field[0]);
        }
        catch (JsonException)
        {
            return 400;
        }
        return EditLodge(account, id, Encoding.UTF8.GetBytes(sent.ToJsonString()), GameSaveFields, keep: true, contentVersion);
    }

    /// <summary>`PUT lodges/<id>/settings`: name, `locked` (hides the lodge from other players, in the game) and `style_id`. Statuses as <see cref="SaveLodge"/>.</summary>
    public int SaveLodgeSettings(long account, long id, byte[] body) => EditLodge(account, id, body, SettingFields);

    /// <summary>The client-side species a harvest's row names (<see cref="TrophyRows"/>); null for any other.</summary>
    static long? Kin(JsonObject row) => Py.IsNum(row[Facts.RawSpeciesKey]) ? Py.L(row[Facts.RawSpeciesKey]) : null;

    /// <summary>Whether a game of content version <paramref name="contentVersion"/> cannot show the mount of these `trophy_details`: an add-on's it cannot build (<see cref="UnbuildableMount"/>), or an event animal or coat of a newer content
    /// (<see cref="Facts.MountVersion"/>; <paramref name="kin"/>: the client-side species of its harvest).</summary>
    bool Unshowable(JsonObject details, long? kin, int contentVersion) => WireId(details["species"], "species") is { } species
        && (species == UnbuildableMount(contentVersion) || contentVersion > 0 && facts.MountVersion(species, WireId(details["texture_id"], "texture_id"), kin) > contentVersion);  // 0: no content, shown plain (Facts.ForViewer)

    /// <summary>Put back into <paramref name="saved"/> the stored mounts the saving game, of content version <paramref name="contentVersion"/>, was not sent (<see cref="Unshowable"/>): each keeps its slot unless the save puts a trophy into that
    /// slot, or that trophy into another. <paramref name="rows"/>: the account's trophies by id, asked only about a slot the save changes.</summary>
    void KeepUnbuilt(JsonArray saved, JsonArray stored, int contentVersion, Func<Dictionary<string, JsonNode?>> rows)
    {
        foreach (var old in stored.OfType<JsonObject>())
        {
            if (TrophyId(old["trophy_id"]) is not { } id
                || saved.OfType<JsonObject>().Any(s => TrophyId(s["trophy_id"]) is { } other && (SameId(other, id) || SameId(s["slot_id"], old["slot_id"]))))
                continue;
            var own = old["trophy_details"] as JsonObject;  // details stored with the slot name no client species, as in the reply
            if ((own ?? rows().GetValueOrDefault(Py.Str(id)) as JsonObject) is not { } details || !Unshowable(details, own is null ? Kin(details) : null, contentVersion))
                continue;
            saved.RemoveAll(s => SameId(s?["slot_id"], old["slot_id"]));
            saved.Add(old.DeepClone());
        }
    }

    /// <summary>Set the keys of the body that are in fields on every stored row of the lodge (the list's and the single's); with <paramref name="keep"/> a slot list updates the stored one (<see cref="Merge"/>) instead of replacing it.
    /// An animal slot the saving game was not sent for its `contentVersion` stays (<see cref="KeepUnbuilt"/>).</summary>
    int EditLodge(long account, long id, byte[] body, (string Key, Func<JsonNode?, JsonNode?> Check)[] fields, bool keep = false, int contentVersion = 0)
    {
        var edits = new List<(string Key, JsonNode? Value)>();
        try
        {
            if (JsonNode.Parse(body) is not JsonObject sent) return 400;
            foreach (var (key, check) in fields)
                if (sent.TryGetPropertyValue(key, out var value))
                    edits.Add((key, check(value)));
        }
        catch (Exception e) when (e is JsonException or FormatException)
        {
            return 400;
        }
        using var con = Con(account);
        con.Begin();
        StoreMounted(con, account);  // before the slots are rewritten
        var rows = con.Rows("SELECT n, source, node FROM lodges WHERE account_id = $a AND source IN (?, ?) AND CAST(id AS INTEGER) = ? ORDER BY source = ? DESC, n", LodgeList, LodgeOne, id, LodgeOne)
            .Select(r => (N: r[0], Source: (string)r[1], Node: JsonNode.Parse((string)r[2]) as JsonObject)).ToList();  // the single's row first, the id matched as a number: as the reply reads them
        if (keep && rows.Count > 0 && OtherLodgesOf(con, id, edits) is { Length: > 0 } others)  // seen: a lodge chosen from inside another, and that one's slots saved under the chosen id (#1913)
        {
            Console.WriteLine($"lodges: account {account} lodge {id} game save ignored ({edits.Sum(e => (e.Value as JsonArray)?.Count ?? 0)} slot(s)): it holds what lodge {string.Join(", ", others)} stores");
            return 200;  // the game does not read the answer; the transaction is dropped, nothing is stored
        }
        var engine = rows.Select(r => r.Node?["lodge_engine_id"]).FirstOrDefault(Py.IsNum);  // either row names the layout for the stored slot fields
        Dictionary<string, JsonNode?>? trophies = null;
        Dictionary<string, JsonNode?> Trophies() => trophies ??= TrophyRows(account, all: true).GroupBy(r => Py.Str(r?["id"])).ToDictionary(g => g.Key, g => g.First());
        if (RackOwned(con, Layout(rows.Select(r => (r.Source, r.Node?["lodge_engine_id"])))) == false) edits.RemoveAll(e => e.Key == "weapon_slots");  // the game was told to hide them, so its list says nothing about them: the stored ones stay (#2189)
        foreach (var (n, _, node) in rows)
            if (node is not null)
            {
                foreach (var (key, value) in edits)
                {
                    var fresh = value?.DeepClone();
                    if (fresh is JsonArray slots && node[key] is JsonArray stored)
                    {
                        Carry(slots, stored);
                        if (keep && (fresh = Merge(slots, stored)) is JsonArray { Count: > MaxSlots }) return 400;  // the merged list is capped like a saved one; the transaction is dropped, nothing is stored
                        if (key == "animal_slots")
                        {
                            KeepUnbuilt((JsonArray)fresh, stored, contentVersion, Trophies);
                            if (fresh is JsonArray { Count: > MaxSlots }) return 400;  // the kept mounts count too, and none is dropped for the cap; nothing is stored
                        }
                    }
                    node[key] = fresh;
                }
                Fit(node, engine);
                con.Exec("UPDATE lodges SET node = ? WHERE account_id = $a AND n = ?", Py.Dumps(node), n);
            }
        NoticeBigLodge(con);
        con.Commit();
        return rows.Count > 0 ? 200 : 404;
    }

    /// <summary>`PUT trophies/<id>` `{hidden}`: show or hide one of the account's trophies (a restored row, an animal of a restored lodge, or a harvest made here) on its
    /// public views. Statuses as <see cref="SaveLodge"/>.</summary>
    public int HideTrophy(long account, long id, byte[] body)
    {
        JsonNode? sent;
        try
        {
            sent = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return 400;
        }
        if (sent is not JsonObject o || o["hidden"] is not JsonValue v || !v.TryGetValue<bool>(out var hidden)) return 400;
        using var con = Con(account);
        con.Begin();
        StoreMounted(con, account);
        var found = con.Exec("UPDATE harvests SET hidden = ? WHERE account_id = $a AND kill_id = ?", hidden ? 1 : 0, id);
        foreach (var r in con.Rows("SELECT n, node FROM trophies WHERE account_id = $a AND source IN ('/game/user/trophies', '/v1/Trophy/list') AND id = ?", id.ToString()))
            if (JsonNode.Parse((string)r[1]) is JsonObject row)
            {
                row["hidden"] = hidden;
                con.Exec("UPDATE trophies SET node = ? WHERE account_id = $a AND n = ?", Py.Dumps(row), r[0]);
                found++;
            }
        if (found > 0) Aggregates.Rebuild(con, account);  // a hidden harvest leaves the boards at once, and the next best takes its place
        con.Commit();
        return found > 0 ? 200 : 404;
    }
}
