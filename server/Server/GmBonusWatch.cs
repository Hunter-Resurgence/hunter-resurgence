// Applies `harvest_gm_bonus`, `mission_reward_bonus`, `store_sales`, `referral`, `bug_bounty`, `daily_links`, `competitions`, `game_direct`, `game_direct_min_launcher`, `min_launcher`, `game_compression`, `rename_cooldown_days` and the `donate_` settings (as one set) of settings.json again when the file changes, so the operator schedules a bonus or a sale, sets a referral reward, turns direct mode on or off,
// turns the launcher's decompression patch off, or changes a donation address or the Donate page's threshold, without a restart
// (docs/server.md#harvest-gm-bonus, docs/server.md#store-sales, docs/server.md#referrals, docs/server.md#the-game-without-the-player-kit, docs/server.md#donate).
// It polls the file's time and size instead of a FileSystemWatcher: the server's container has the folder bind-mounted, and an editor that replaces the file (a new inode)
// or a mount that does not carry change notifications would leave a watcher blind, where a stat every few seconds cannot miss it.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed class GmBonusWatch(State state, string file, JsonNode? loaded, JsonNode? loadedSales = null, JsonNode? loadedReferral = null, string? directHost = null, JsonNode? loadedMissions = null, JsonNode? loadedBounty = null)
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

    public Action<string> Log { get; set; } = Console.WriteLine;

    (DateTime Time, long Length)? seen;  // none yet: the first look reads the file, so an edit made during the start is not missed
    string? applied = loaded?.ToJsonString(), appliedMissions = loadedMissions?.ToJsonString(), appliedSales = loadedSales?.ToJsonString(), appliedReferral = loadedReferral?.ToJsonString(), appliedBounty = loadedBounty?.ToJsonString(), appliedDirect = state.GameDirect ? "true" : "false",
        appliedMinLauncher = state.GameDirectMinLauncher is { } min ? JsonValue.Create(min.ToString(3)).ToJsonString() : null,
        appliedMinHunt = state.MinLauncher is { } minHunt ? JsonValue.Create(minHunt.ToString(3)).ToJsonString() : null, appliedCompression = state.GameCompression ? "true" : "false", appliedDonation = state.Donation.ToJsonString(),
        appliedRename = state.RenameCooldownDays.ToString(System.Globalization.CultureInfo.InvariantCulture), appliedGuard = GuardJson(state.Guard.Config).ToJsonString(), appliedReadRefuse = state.ReadRefusePerDay.ToString(System.Globalization.CultureInfo.InvariantCulture);
    string? appliedLinks = state.DailyLinksJson, appliedCompetitions = state.CompetitionsJson, appliedChecks = (ReferenceEquals(state.HarvestRules, HarvestRules.Off) ? HarvestRules.Normalize(null, null) : state.HarvestRules.Json).ToJsonString()  /* a State not given the settings: a file without them changes nothing */, appliedWriteLimits = state.WriteLimits.ToJsonString();
    string? lastError;

    /// <summary>The session guard's settings as one value: the rules and the website's addresses are read, compared and published together (a request never sees the new peers with the old rules).</summary>
    static JsonObject GuardJson(GuardConfig c) => new() { ["rules"] = c.Modes.ToJson(), ["peers"] = new JsonArray([.. c.Peers.Select(n => (JsonNode?)JsonValue.Create(n.ToString()))]) };

    static (DateTime, long)? Stamp(string file) => new FileInfo(file) is { Exists: true } f ? (f.LastWriteTimeUtc, f.Length) : null;

    /// <summary>One look at the file: when it changed, its `harvest_gm_bonus` and its `store_sales` are each checked and, if it is another value than the one in force, applied. A wrong file or a wrong setting is logged
    /// and what is in force stays (it is not read again until the file changes; a good setting beside a wrong one is still applied); any other failure is logged too and the file is read again at the next look.</summary>
    public void Check()
    {
        try
        {
            if (Stamp(file) is not { } stamp || stamp == seen) return;  // gone for a moment (an editor replacing it), or unchanged
            seen = stamp;
            var root = Settings.Read(file);
            Apply("harvest_gm_bonus", "bonuses", () => Settings.ParseHarvestGmBonus(root["harvest_gm_bonus"], (long)state.Clock()), state.LoadHarvestGmBonuses, ref applied);
            Apply("mission_reward_bonus", "mission bonuses", () => Settings.ParseMissionRewardBonus(root["mission_reward_bonus"], (long)state.Clock()), state.LoadMissionBonuses, ref appliedMissions);
            Apply("store_sales", "sales", () => Settings.ParseStoreSales(root["store_sales"]), n => { foreach (var line in state.LoadStoreSales(n)) Log(line); }, ref appliedSales);
            Apply("referral", "referral settings", () => Settings.ParseReferral(root["referral"]), state.LoadReferral, ref appliedReferral);
            Apply("bug_bounty", "bug bounty settings", () => Settings.ParseBugBounty(root["bug_bounty"]), state.LoadBugBounty, ref appliedBounty, n => $"bug_bounty: {(n is null ? "off" : "on")}, read from {file}");  // never the block: it holds the secret
            Apply("daily_links", "daily links", () => Settings.ParseDailyLinks(root["daily_links"]), state.LoadDailyLinks, ref appliedLinks);
            Apply("competitions", "competitions", () => Settings.ParseCompetitions(root["competitions"]), n => state.LoadCompetitions(n), ref appliedCompetitions);  // a changed definition refills competition_entries
            // the minimum first, so a switch turned on in the same edit never runs without it; and while the file's minimum is refused, direct mode is off (fail closed), `false` always applies
            Apply("game_direct_min_launcher", "direct mode settings", () => Settings.ParseLauncherVersion(root, "game_direct_min_launcher")?.ToString(3) is { } min ? JsonValue.Create(min) : null,
                n => state.GameDirectMinLauncher = n is null ? null : Version.Parse((string)n!), ref appliedMinLauncher,
                n => $"game_direct_min_launcher: {(string?)n ?? "none"}, read from {file}");
            Apply("min_launcher", "minimum launcher", () => Settings.ParseLauncherVersion(root, "min_launcher")?.ToString(3) is { } min ? JsonValue.Create(min) : null,
                n => state.MinLauncher = n is null ? null : Version.Parse((string)n!), ref appliedMinHunt,
                n => $"min_launcher: {(string?)n ?? "none"}, read from {file}");
            string? minRefused = null;
            try { Settings.ParseLauncherVersion(root, "game_direct_min_launcher"); }
            catch (InvalidDataException e) { minRefused = e.Message; }
            var wasOn = state.GameDirect;
            Apply("game_direct", "direct mode settings", () => JsonValue.Create(minRefused is null && Settings.ParseGameDirect(root)), n => state.GameDirect = (bool)n!, ref appliedDirect,
                n => minRefused is not null ? $"game_direct: direct mode off while game_direct_min_launcher is refused, read from {file}"
                    : (bool)n! && directHost is null ? $"game_direct: on in {file}, but game_direct_host is not in force: direct mode stays off until a restart"
                    : $"game_direct: direct mode {((bool)n! ? "on" : "off")}, read from {file}");
            if (minRefused is not null && !wasOn && WantsDirect(root))  // already off: said all the same, the file asks for it on
                Log($"game_direct: direct mode stays off while game_direct_min_launcher is refused, read from {file}");
            Apply("game_compression", "direct mode settings", () => JsonValue.Create(Settings.ParseGameCompression(root)), n => state.GameCompression = (bool)n!, ref appliedCompression,
                n => $"game_compression: the launcher's decompression patch {((bool)n! ? "on" : "off")}, read from {file}");
            Apply("rename_cooldown_days", "rename setting", () => JsonValue.Create(Settings.ParseRenameCooldown(root)), n => state.RenameCooldownDays = (int)n!, ref appliedRename,
                n => $"rename_cooldown_days: {(int)n!} days between a player's own renames, read from {file}");
            // the rules and the website's addresses together: one wrong one keeps both of what is in force
            Apply("session_rules", "session guard settings", () => new JsonObject { ["rules"] = Settings.ParseSessionRules(root), ["peers"] = Settings.ParseWebsitePeers(root) },
                n => state.Guard.Config = new(SessionRules.Of((JsonObject)n!["rules"]!), [.. ((JsonArray)n["peers"]!).Select(p => Settings.TryNetwork((string)p!, out var net) ? net : throw new InvalidDataException("website_peers: not a network"))]), ref appliedGuard,
                n => $"session_rules: {string.Join(", ", ((JsonObject)n!["rules"]!).Select(kv => $"{kv.Key} {kv.Value}"))}; website_peers: {(((JsonArray)n["peers"]!).Count == 0 ? "none (the website-session rule is off)" : string.Join(", ", (JsonArray)n["peers"]!))}, read from {file}");
            Apply("read_refuse_per_day", "read limit", () => JsonValue.Create(Settings.ParseReadRefusePerDay(root)), n => state.ReadRefusePerDay = (int)n!, ref appliedReadRefuse,
                n => $"read_refuse_per_day: {((int)n! == 0 ? "off" : $"{(int)n!} reads a day")}, read from {file}");
            Apply("harvest_checks", "harvest checks", () => HarvestRules.Normalize(root["harvest_checks"], root["harvest_bounds"]), n => state.HarvestRules = new((JsonObject)n!), ref appliedChecks,
                n => $"harvest_checks: {string.Join(", ", ((JsonObject)n!["checks"]!).Select(kv => $"{kv.Key} {kv.Value}"))}, read from {file}");
            Apply("write_limits", "write limits", () => State.WriteLimitsOf(root["write_limits"]), n => state.WriteLimits = (JsonObject)n!, ref appliedWriteLimits,
                n => $"write_limits: {string.Join(", ", ((JsonObject)n!).Select(kv => $"{kv.Key} {kv.Value!["minute"]}/min {kv.Value["day"]}/day"))}, read from {file}");
            var wasDonation = state.Donation;
            Apply("donate_*", "donate settings", () => Donate.Parse(root, new JsonObject()), n => state.Donation = (JsonObject)n!, ref appliedDonation,
                n => $"donate: {Donate.Changes(wasDonation, (JsonObject)n!)}, read from {file}");
            lastError = null;
        }
        catch (InvalidDataException e) when (e.InnerException is null or JsonException)
        {
            Log($"settings: not applied, the bonuses and sales in force stay: {e.Message}");
        }
        catch (Exception e)
        {
            seen = null;  // not the file's fault (a read that failed, the database): the next look tries again
            var line = $"settings: not applied, the bonuses and sales in force stay, tried again at the next look: {e.GetType().Name}: {e.Message}";
            if (line != lastError) Log(line);  // a failure that persists is said once, not at every look
            lastError = line;
        }
    }

    /// <summary>Whether the file asks for direct mode (a wrong `game_direct` asks for nothing).</summary>
    static bool WantsDirect(JsonObject root)
    {
        try { return Settings.ParseGameDirect(root); }
        catch (InvalidDataException) { return false; }
    }

    /// <summary>said: the line logged when the setting is applied; default: how many entries were read.</summary>
    void Apply(string key, string what, Func<JsonNode?> read, Action<JsonNode?> load, ref string? inForce, Func<JsonNode?, string>? said = null)
    {
        try
        {
            var node = read();
            if (node?.ToJsonString() == inForce) return;  // else another setting changed
            load(node);
            inForce = node?.ToJsonString();
            Log(said?.Invoke(node) ?? $"{key}: {(node as JsonArray)?.Count ?? (node is null ? 0 : 1)} read from {file}");
        }
        catch (InvalidDataException e) when (e.InnerException is null or JsonException)
        {
            Log($"{key}: not applied, the {what} in force stay: {e.Message}");
        }
    }

    public async Task Run(CancellationToken stop, TimeSpan? every = null)
    {
        using var timer = new PeriodicTimer(every ?? Every);
        string? pickError = null;
        try
        {
            while (await timer.WaitForNextTickAsync(stop))
            {
                Check();
                try { state.RecordSalePicks(); pickError = null; }  // a period of a random sale that starts is written down at the next look
                catch (Exception e)
                {
                    var line = $"store_sales: the picks were not recorded: {e.GetType().Name}: {e.Message}";
                    if (line != pickError)
                    {
                        Log(line);
                        ErrorReports.Capture(e, "store sales");
                    }
                    pickError = line;
                }
            }
        }
        catch (OperationCanceledException) { }
    }
}
