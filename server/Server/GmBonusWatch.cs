// Reads settings.json again when it changes and puts every setting in force without a restart (docs/server.md#settings-reload): the file is checked whole by the start's own check (Settings.Load), and a wrong file keeps every
// setting as it is. A key only a restart can apply (RestartKeys) keeps its value and is logged. What a hunt in progress decided (its event) stays its own; tables built from a setting are filled again when it changes.
// It polls the file's time and size instead of a FileSystemWatcher: the server's container has the folder bind-mounted, and an editor that replaces the file (a new inode)
// or a mount that does not carry change notifications would leave a watcher blind, where a stat every few seconds cannot miss it.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary><paramref name="loaded"/>: the settings the server started with (null: the first look reads the file as the start). <paramref name="game"/>: the game hosts, whose <see cref="Replay.Game.Cfg"/> is swapped for the new settings.</summary>
public sealed class GmBonusWatch(State state, string file, Settings? loaded = null, Replay.Game? game = null)
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

    /// <summary>The keys a running server cannot take (docs/server.md#settings-reload): a change is logged and the value of the start stays until a restart. Why:</summary>
    // Host names (`*_host`, `nat_host`, `game_direct_host`): the routing, the rewritten pages and the sign-in addresses are built from them at the start.
    // `listeners`, `max_body_bytes`: sockets, certificates and request limits are opened at the start.
    // `trusted_proxies`, `host_header`: whose forwarded headers are believed is set together with the listeners (and the IP bans spare those proxies).
    // `data_dir`, `archive_db`: the open databases. `install_dir`, `mirror_dir`: the game's files are read into memory at the start.
    // `offline_mode`: makes the server a local or a community one, which decides which services and start passes run.
    // `spawn_named_animals`: the missions are loaded under it and the stamp of the start passes holds it.
    // `photo_store`: moving the pictures has its own order, the switch first and the copy after, else pictures stored in between are lost.
    // `sentry_*`: the error reports start once per process.
    // Discord keys (client, role bot, guild, both roles, `discord_veteran_at`): the Linked Roles routes, the role bot and the bug bounty's Discord hook are set up at the start.
    // `steam_web_api_key`, `steam_app_id`: the licence service and its memory are built at the start. `cloudflare_*`: so is the Cloudflare mirror of the IP bans.
    // `attestation*`: the service's client, queue and routes are built at the start.
    public static readonly string[] RestartKeys = [.. Replay.HostKeys, "nat_host", "game_direct_host", "listeners", "trusted_proxies", "host_header", "max_body_bytes", "data_dir", "archive_db", "install_dir", "mirror_dir",
        "offline_mode", "spawn_named_animals", "photo_store", "photo_reads", "sentry_dsn", "sentry_environment", "discord_client_id", "discord_client_secret", "discord_role_bot_token", "discord_guild_id", "discord_role_verified", "discord_role_veteran",
        "discord_veteran_at", "steam_web_api_key", "steam_app_id", "cloudflare_api_token", "cloudflare_zone_id", "attestation", "attestation_service", "attestation_service_secret_file"];

    /// <summary>The keys read at each use from the settings in force (the state's, <see cref="Replay.Configure"/>, or <see cref="Replay.Game.Cfg"/>) that log no line of their own: a change is logged by name only (some hold a secret).</summary>
    static readonly string[] Reread = ["addons", "content_sign_in", "event", "event_community_divisor", "all_licenses", "unlimited_ammo", "unlimited_fuel", "range_session", "start_part_message", "default_inventory_capacity", "playtime_since", "avatar_uploads", "avatar_uploads_dir", "images_dir",
        "game_build", "link_discord", "review_webhook", "signup_webhook", "trophy_feed", "news_webhook", "upload_account_files", "upload_account_bytes", "upload_total_bytes", "upload_min_free_bytes", "picture_link_hosts",
        "geoip_file", "natpt_clients_file", "closed_value_file", "mission_texts_dir", "item_texts_dir", "page_texts_dir", "backup_store"];

    public Action<string> Log { get; set; } = Console.WriteLine;

    /// <summary>Told the alert of a refused file (<see cref="Alerts.Text"/>; Program.cs: the review webhook): the file stays on disk and stops the next start, so also the next deploy and
    /// the rollback of a deploy, which read the same file; the operator must fix it at once.</summary>
    public Action<string>? Alert { get; set; }

    (DateTime Time, long Length)? seen;  // none yet: the first look reads the file, so an edit made during the start is not missed
    Settings? start = loaded, inForce = loaded;  // the start's values of RestartKeys; the settings in force
    string? applied = loaded?.Cfg["harvest_gm_bonus"]?.ToJsonString(), appliedMissions = loaded?.Cfg["mission_reward_bonus"]?.ToJsonString(), appliedSales = loaded?.Cfg["store_sales"]?.ToJsonString(),
        appliedStoreItems = loaded?.Cfg["store_items"]?.ToJsonString(),
        appliedMarkers = loaded?.Cfg["stats_markers"]?.ToJsonString(),
        appliedReferral = loaded?.Cfg["referral"]?.ToJsonString(), appliedBounty = loaded?.Cfg["bug_bounty"]?.ToJsonString(), appliedDirect = state.GameDirect ? "true" : "false",
        appliedMinLauncher = state.GameDirectMinLauncher is { } min ? JsonValue.Create(min.ToString(3)).ToJsonString() : null,
        appliedMinHunt = state.MinLauncher is { } minHunt ? JsonValue.Create(minHunt.ToString(3)).ToJsonString() : null, appliedCompression = state.GameCompression ? "true" : "false", appliedDonation = state.Donation.ToJsonString(),
        appliedRename = state.RenameCooldownDays.ToString(System.Globalization.CultureInfo.InvariantCulture), appliedGuard = GuardJson(state.Guard.Config).ToJsonString(), appliedReadRefuse = state.ReadRefusePerDay.ToString(System.Globalization.CultureInfo.InvariantCulture);
    string? appliedEvent = loaded?.Raw?["event"]?.ToJsonString();
    string? appliedLinks = state.DailyLinksJson, appliedCompetitions = state.CompetitionsJson, appliedChecks = (ReferenceEquals(state.HarvestRules, HarvestRules.Off) ? HarvestRules.Normalize(null, null) : state.HarvestRules.Json).ToJsonString()  /* a State not given the settings: a file without them changes nothing */, appliedWriteLimits = state.WriteLimits.ToJsonString();
    (string Line, (DateTime, long)? File)? lastError;

    /// <summary>The session guard's settings as one value: the rules and the website's addresses are read, compared and published together (a request never sees the new peers with the old rules).</summary>
    static JsonObject GuardJson(GuardConfig c) => new() { ["rules"] = c.Modes.ToJson(), ["peers"] = new JsonArray([.. c.Peers.Select(n => (JsonNode?)JsonValue.Create(n.ToString()))]) };

    static (DateTime, long)? Stamp(string file) => new FileInfo(file) is { Exists: true } f ? (f.LastWriteTimeUtc, f.Length) : null;

    static bool Same(JsonNode? a, JsonNode? b) => a?.ToJsonString() == b?.ToJsonString();

    /// <summary>One look at the file: when it changed, it is checked whole as the start checks it, and each setting that differs from the one in force is applied. A wrong file is logged with its key and reason and every setting
    /// in force stays (it is not read again until the file changes); a setting the catalogue refuses (an item, a species it lacks) is refused alone, as at the start; any other failure is logged and the file is read again at the next look.</summary>
    public void Check()
    {
        (DateTime, long)? stamp = null;
        try
        {
            if ((stamp = Stamp(file)) is null || stamp == seen) return;  // gone for a moment (an editor replacing it), or unchanged
            seen = stamp;
            var next = Settings.Load(file, (long)state.Clock());  // the file as written passes the start's check, restart keys too, or nothing changes
            var (root, cfg) = (next.Raw!, next.Cfg);
            start ??= next;
            if (RestartKeys.Where(k => !Same(start.Raw![k], root[k])).ToList() is { Count: > 0 } restart)
            {
                // the start's values made again from its file (a node has one parent, and a copy of a secret's node is its redacted text)
                var kept = Settings.Of(new JsonObject(RestartKeys.Where(start.Raw!.ContainsKey).Select(k => KeyValuePair.Create(k, start.Raw[k]?.DeepClone()))), file).Cfg;
                foreach (var key in restart)
                {
                    Log($"{key}: changed, needs a restart");
                    if (kept.TryGetPropertyValue(key, out var value) && kept.Remove(key)) cfg[key] = value;
                    else cfg.Remove(key);
                    if (start.Raw![key] is { } was) root[key] = was.DeepClone();  // the text the settings version is made from holds the values in force
                    else root.Remove(key);
                }
            }
            var directHost = (string?)start.Cfg["game_direct_host"];
            if (root["event"]?.ToJsonString() is var eventText && eventText != appliedEvent)
            {
                appliedEvent = "failed";  // stays when the refill throws: the next look sets the file's event again, also when the edit is taken back
                state.SetSeasonal(SeasonalEvent.Parse(cfg["event"]));  // before the sales, which name it; new hunts only; refills event_counts when the campaign's rule changed
                appliedEvent = eventText;
                foreach (var line in state.EventMissionLines()) Log(line);
            }
            Apply("harvest_gm_bonus", "bonuses", cfg, n => { foreach (var line in state.LoadHarvestGmBonuses(n)) Log(line); }, ref applied);
            Apply("mission_reward_bonus", "mission bonuses", cfg, n => { foreach (var line in state.LoadMissionBonuses(n)) Log(line); }, ref appliedMissions);
            // before the sales and the rewards, which price what is in force
            Apply("store_items", "store items", cfg, n => { foreach (var line in state.LoadStoreItems(n)) Log(line); (pricesToLook, pricesRetryAt) = (true, 0); }, ref appliedStoreItems,
                n => $"store_items: {(n?["items"] as JsonObject)?.Count ?? 0} items and {(n?["bundles"] as JsonObject)?.Count ?? 0} bundles set, read from {file}");
            Apply("store_sales", "sales", cfg, n => { foreach (var line in state.LoadStoreSales(n)) Log(line); }, ref appliedSales);
            Apply("stats_markers", "markers", cfg, state.LoadStatsMarkers, ref appliedMarkers);
            Apply("referral", "referral settings", cfg, state.LoadReferral, ref appliedReferral);
            Apply("bug_bounty", "bug bounty settings", cfg, state.LoadBugBounty, ref appliedBounty, n => $"bug_bounty: {(n is null ? "off" : "on")}, read from {file}");  // never the block: it holds the secret
            Apply("daily_links", "daily links", cfg, state.LoadDailyLinks, ref appliedLinks);
            Apply("competitions", "competitions", cfg, n => state.LoadCompetitions(n), ref appliedCompetitions);  // a changed definition refills competition_entries
            // the minimum first, so a switch turned on in the same edit never runs without it
            Apply("game_direct_min_launcher", "direct mode settings", cfg, n => state.GameDirectMinLauncher = n is null ? null : Version.Parse((string)n!), ref appliedMinLauncher,
                n => $"game_direct_min_launcher: {(string?)n ?? "none"}, read from {file}");
            Apply("min_launcher", "minimum launcher", cfg, n => state.MinLauncher = n is null ? null : Version.Parse((string)n!), ref appliedMinHunt,
                n => $"min_launcher: {(string?)n ?? "none"}, read from {file}");
            Apply("game_direct", "direct mode settings", cfg, n => state.GameDirect = (bool)n!, ref appliedDirect,
                n => (bool)n! && directHost is null ? $"game_direct: on in {file}, but game_direct_host is not in force: direct mode stays off until a restart"
                    : $"game_direct: direct mode {((bool)n! ? "on" : "off")}, read from {file}");
            Apply("game_compression", "direct mode settings", cfg, n => state.GameCompression = (bool)n!, ref appliedCompression,
                n => $"game_compression: the launcher's decompression patch {((bool)n! ? "on" : "off")}, read from {file}");
            Apply("rename_cooldown_days", "rename setting", cfg, n => state.RenameCooldownDays = (int)n!, ref appliedRename,
                n => $"rename_cooldown_days: {(int)n!} days between a player's own renames, read from {file}");
            // the rules and the website's addresses together
            Apply("session_rules", "session guard settings", new JsonObject { ["session_rules"] = new JsonObject { ["rules"] = cfg["session_rules"]!.DeepClone(), ["peers"] = Settings.ParseWebsitePeers(root) } },
                n => state.Guard.Config = new(SessionRules.Of((JsonObject)n!["rules"]!), [.. ((JsonArray)n["peers"]!).Select(p => Settings.TryNetwork((string)p!, out var net) ? net : throw new InvalidDataException("website_peers: not a network"))]), ref appliedGuard,
                n => $"session_rules: {string.Join(", ", ((JsonObject)n!["rules"]!).Select(kv => $"{kv.Key} {kv.Value}"))}; website_peers: {(((JsonArray)n["peers"]!).Count == 0 ? "none (the website-session rule is off)" : string.Join(", ", (JsonArray)n["peers"]!))}, read from {file}");
            Apply("read_refuse_per_day", "read limit", cfg, n => state.ReadRefusePerDay = (int)n!, ref appliedReadRefuse,
                n => $"read_refuse_per_day: {((int)n! == 0 ? "off" : $"{(int)n!} reads a day")}, read from {file}");
            Apply("harvest_checks", "harvest checks", cfg, n => state.HarvestRules = new((JsonObject)n!), ref appliedChecks,
                n => $"harvest_checks: {string.Join(", ", ((JsonObject)n!["checks"]!).Select(kv => $"{kv.Key} {kv.Value}"))}, read from {file}");
            Apply("write_limits", "write limits", cfg, n => state.WriteLimits = (JsonObject)n!, ref appliedWriteLimits,
                n => $"write_limits: {string.Join(", ", ((JsonObject)n!).Select(kv => $"{kv.Key} {kv.Value!["minute"]}/min {kv.Value["day"]}/day"))}, read from {file}");
            var wasDonation = state.Donation;
            Apply("donate_*", "donate settings", new JsonObject { ["donate_*"] = Donate.Parse(root, new JsonObject()) }, n => state.Donation = (JsonObject)n!, ref appliedDonation,
                n => $"donate: {Donate.Changes(wasDonation, (JsonObject)n!)}, read from {file}");
            Reapply(inForce?.Cfg ?? new JsonObject(), inForce?.Raw ?? new JsonObject(), next);
            inForce = next;
            lastError = null;
        }
        catch (InvalidDataException e) when (e.InnerException is null or JsonException)
        {
            var line = $"settings: not applied, every setting in force stays: {e.Message}";
            Log(line);
            Alert?.Invoke(Alerts.Text("\U0001F4DD", "Settings file refused", null, ("why", e.Message), ("file", file)));
        }
        catch (Exception e)
        {
            seen = null;  // not the file's fault (a read that failed, the database): the next look tries again
            var line = $"settings: not applied, every setting in force stays, tried again at the next look: {e.GetType().Name}: {e.Message}";
            if ((line, stamp) != lastError) Log(line);  // a failure that persists is said once for each edit of the file, not at every look
            lastError = (line, stamp);
        }
    }

    /// <summary>The <see cref="Reread"/> keys of <paramref name="next"/> that differ from the ones in force: each logged, and what was built from them at the start built again; then <paramref name="next"/> is the settings in force.</summary>
    void Reapply(JsonObject was, JsonObject wasRaw, Settings next)
    {
        var cfg = next.Cfg;
        var changed = Reread.Where(k => !Same(wasRaw[k], next.Raw![k])).ToHashSet();
        foreach (var key in changed) Log($"{key}: changed, read from {file}");
        var texts = new StringWriter();
        if (changed.Count > 0) Replay.Configure(state, cfg);  // the same values again when only other keys changed
        if (changed.Contains("mission_texts_dir")) state.Texts = MissionTexts.Load((string)cfg["mission_texts_dir"]!, texts);
        if (changed.Contains("item_texts_dir")) state.ItemTexts = ItemTexts.Load((string)cfg["item_texts_dir"]!, texts);
        if (changed.Contains("page_texts_dir") && game is not null) game.PageTexts = PageTexts.Load((string)cfg["page_texts_dir"]!, texts);
        if (state.Online && changed.Contains("geoip_file"))
        {
            (state.Places, var message) = Places.Open((string?)cfg["geoip_file"], clock: () => state.Clock());  // ponytail: the old file stays open until the collector closes it
            texts.WriteLine(message);
        }
        if (state.Online && changed.Contains("natpt_clients_file"))
        {
            var (nat, message) = NatClients.Open((string?)cfg["natpt_clients_file"]);
            state.Nat = nat;
            texts.WriteLine(message);
        }
        foreach (var line in texts.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) Log(line);
        if (next.Raw!.ToJsonString() is var text && text != state.SettingsStart) state.SettingsStart = text;  // the settings version a kill records
        if (game is not null && !Same(was, cfg)) game.Cfg = cfg;
    }

    /// <summary>Applies `cfg[key]` when it differs from the value in force. said: the line logged when it is applied; default: how many entries were read. A value the state refuses (the catalogue lacks an item) is logged and the one in force stays.</summary>
    void Apply(string key, string what, JsonObject cfg, Action<JsonNode?> load, ref string? inForce, Func<JsonNode?, string>? said = null)
    {
        try
        {
            var node = cfg[key];
            if (node?.ToJsonString() == inForce) return;  // else another setting changed
            try { load(node); }
            catch (Exception e) when (e is not InvalidDataException)
            {
                inForce = "failed";  // the load stopped part way (a refill): the next look loads the file's value again, also when the edit is taken back
                throw;
            }
            inForce = node?.ToJsonString();
            Log(said?.Invoke(node) ?? $"{key}: {(node as JsonArray)?.Count ?? (node is null ? 0 : 1)} read from {file}");
        }
        catch (InvalidDataException e) when (e.InnerException is null or JsonException)
        {
            Log($"{key}: not applied, the {what} in force stay: {e.Message}");
        }
    }

    bool pricesToLook = true;  // at the start, and after each change of `store_items`
    string? priceError;
    long pricesRetryAt;  // after a failure: not at every look (Environment.TickCount64)
    const long PriceRetryMs = 600_000;

    /// <summary>After a look at the file: records each price that went down and pays what the recorded cuts owe (PriceRefunds.cs, docs/server.md#price-refunds). A failure is logged once and tried again after 10 minutes, or after the next change of `store_items`.</summary>
    public void RefundPriceCuts()
    {
        if (!pricesToLook || Environment.TickCount64 < pricesRetryAt) return;
        try
        {
            foreach (var line in state.RecordPriceCuts())
            {
                Log($"price refunds: {line}");
                Alert?.Invoke(Alerts.Text("\U0001F4B0", "Price refunds wait for you", null, ("what", line)));
            }
            var failed = new List<long>();
            foreach (var line in state.PayPriceCuts(failed)) Log(line.StartsWith("price refunds", StringComparison.Ordinal) ? line : $"price refunds: {line}");
            (pricesToLook, priceError) = (failed.Count > 0, null);
            if (failed.Count > 0) pricesRetryAt = Environment.TickCount64 + PriceRetryMs;
        }
        catch (Exception e)
        {
            var line = $"price refunds: not done, tried again in 10 minutes: {e.GetType().Name}: {e.Message}";
            if (line != priceError)
            {
                Log(line);
                ErrorReports.Capture(e, "price refunds");
            }
            priceError = line;
            pricesRetryAt = Environment.TickCount64 + PriceRetryMs;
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
                state.ClosedValue.Look(Log, Alert);  // its file changes on its own
                RefundPriceCuts();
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
