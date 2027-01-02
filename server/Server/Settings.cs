// The operator's settings.json: the host names the server answers for, where its files are, how it listens and which
// proxies it trusts. Relative paths are relative to the settings file.
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>One address and port to listen on. Cert and Key (PEM files) make it HTTPS; without them it is plain HTTP.
/// Admin: the admin API, Swagger UI and the OpenAPI documents are served on this listener (loopback addresses only).
/// Keep the listener a proxy connects to unmarked and give the admin API one of its own (such as 127.0.0.1:8081, reached through an SSH tunnel): a proxy on the same machine is a loopback peer too.</summary>
public sealed record Listener(IPAddress Address, int Port, string? Cert, string? Key, bool Admin = false);

public sealed class Settings
{
    // Keep this way in (and the forwarder's routes) although the current launcher starts the game only through the direct host: launchers older than the player kit's removal (#654) still use the kit.
    public const string DefaultHostHeader = "X-Game-Host";
    public const long DefaultMaxBodyBytes = 16L << 20;

    /// <summary>The host keys of Replay.HostKeys and install_dir, as Replay.Game, ArchiveFile and Scoring read them.</summary>
    public required JsonObject Cfg { get; init; }
    /// <summary>The settings file as it was read, before anything was worked out of it: what <see cref="State.SettingsStart"/> is made from.</summary>
    public JsonObject? Raw { get; init; }
    public required string DataDir { get; init; }
    public required string MirrorDir { get; init; }
    public required IReadOnlyList<Listener> Listeners { get; init; }
    /// <summary>The address and port of every listener that serves the admin API.</summary>
    public IReadOnlyList<(IPAddress Address, int Port)> AdminListeners => [.. Listeners.Where(l => l.Admin).Select(l => (l.Address, l.Port))];
    /// <summary>Peers whose HostHeader is believed: the proxies of this server. Never the proxy network's gateway or subnet: anyone reaching the host directly could then name his own address.
    /// After adding one, run `admin ban-ip --list`: an address ban whose range holds it is no longer enforced at all. Ban the rest of the range apart and lift the old row.</summary>
    public IReadOnlyList<IPNetwork> TrustedProxies { get; init; } = [];
    /// <summary>The website's own addresses (`website_peers`): the peers a website session may be shown from on the data routes (<see cref="SessionGuard"/>); none: that rule is off.</summary>
    public IReadOnlyList<IPNetwork> WebsitePeers { get; init; } = [];
    /// <summary>`host_header`: the game routes by host name, which a proxy hides, so a local forwarder in front of the proxy puts the name the client asked for in this header.</summary>
    public string HostHeader { get; init; } = DefaultHostHeader;
    public long MaxBodyBytes { get; init; } = DefaultMaxBodyBytes;

    /// <summary>Reads and checks the file; InvalidDataException says what is wrong. <paramref name="now"/> (Unix seconds, default the wall clock): when the bonus periods are checked from (<see cref="GmBonusWatch"/> passes the state's clock).</summary>
    public static Settings Load(string path, long? now = null) => Of(Read(path), path, now);

    /// <summary>Checks <paramref name="root"/>, the object of the file <paramref name="path"/> (relative paths are relative to it); InvalidDataException says what is wrong.</summary>
    public static Settings Of(JsonObject root, string path, long? now = null)
    {
        path = Path.GetFullPath(path);
        var at = now ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var baseDir = Path.GetDirectoryName(path)!;
        string Path_(string key, string? fallback = null)
        {
            var v = Text(root, key) ?? fallback ?? throw new InvalidDataException($"{key}: missing");
            return Path.GetFullPath(v, baseDir);
        }

        var cfg = new JsonObject();
        // web_host (our website: sign-in, account) and game_web_host (where the current build sends everything) are required; a name left out is a placeholder that no client can ask for.
        // game_web_host is the game's own host name, not a domain of ours: a player's hosts file points it at his PC, and the request arrives with that name in host_header.
        // map_host and static_host also name folders of the mirror (map tiles; organ, lodge and award pictures): without the name the server has none of those from its mirror.
        // Set crash_host: a placeholder matches no request, so probably no crash report of the game is kept.
        foreach (var key in Replay.HostKeys)
            cfg[key] = Text(root, key) ?? (key is "web_host" or "game_web_host" ? throw new InvalidDataException($"{key}: missing") : key[..^"_host".Length] + ".invalid");
        // optional: the punch-through server's name (Install.PtServer). Where Cloudflare proxies the website's name, this must be a DNS-only name of this machine:
        // punch-through is UDP, which the proxy does not carry, so multiplayer joins would fail with nothing in the server's log
        cfg["nat_host"] = Text(root, "nat_host");
        cfg["game_direct_host"] = GameDirectHost(root, cfg);  // optional: the project's public name the patched game talks to (DirectHost.cs); unset: no such host
        cfg["game_direct"] = ParseGameDirect(root);  // whether GET /stats/game announces it, read again by GmBonusWatch
        cfg["game_direct_min_launcher"] = ParseLauncherVersion(root, "game_direct_min_launcher")?.ToString(3);  // the oldest launcher it is announced to, read again by GmBonusWatch; unset: every requester
        cfg["min_launcher"] = ParseLauncherVersion(root, "min_launcher")?.ToString(3);  // the oldest launcher allowed to start a hunt, read again by GmBonusWatch; unset: every launcher
        cfg["game_compression"] = ParseGameCompression(root);  // false: GET /stats/game turns the launcher's decompression patch off, read again by GmBonusWatch
        cfg["rename_cooldown_days"] = ParseRenameCooldown(root);  // days between a player's own renames and for which the handle he left stays his, read again by GmBonusWatch
        cfg["session_rules"] = ParseSessionRules(root);  // what each rule of the session guard does (SessionGuard.cs), read again by GmBonusWatch
        cfg["read_refuse_per_day"] = ParseReadRefusePerDay(root);  // profile and hunt reads a day past which they are refused; 0 off, read again by GmBonusWatch
        cfg["geoip_file"] = Text(root, "geoip_file") is { } geoip ? Path.GetFullPath(geoip, baseDir) : null;  // optional: the offline city-level IP database (MMDB) behind the multiplayer list's distance dots (HostDistance.cs); unset or missing: no dots
        cfg["natpt_clients_file"] = Text(root, "natpt_clients_file") is { } clients ? Path.GetFullPath(clients, baseDir) : null;  // optional: the punch-through server's list of connected clients (NatClients.cs): an IPv6 host's IPv4 address; unset: an IPv6 host is not joinable
        cfg["install_dir"] = Path_("install_dir");
        // true: a request that no token resolves is the local account's (a player's own PC); false: a community server refuses it
        cfg["offline_mode"] = root["offline_mode"] switch
        {
            null => true,
            JsonValue flag when flag.TryGetValue<bool>(out var offline) => offline,
            _ => throw new InvalidDataException("offline_mode: true or false"),
        };
        // true: every license of the game is unlimited for every player (docs/server.md#licenses)
        cfg["all_licenses"] = root["all_licenses"] switch
        {
            null => true,
            JsonValue flag when flag.TryGetValue<bool>(out var all) => all,
            _ => throw new InvalidDataException("all_licenses: true or false"),
        };
        // true: every player has unlimited ammunition (docs/server.md#unlimited-ammunition)
        cfg["unlimited_ammo"] = root["unlimited_ammo"] switch
        {
            null => true,
            JsonValue flag when flag.TryGetValue<bool>(out var unlimited) => unlimited,
            _ => throw new InvalidDataException("unlimited_ammo: true or false"),
        };
        // true: every player has unlimited vehicle fuel and none is sold (docs/server.md#unlimited-fuel)
        cfg["unlimited_fuel"] = root["unlimited_fuel"] switch
        {
            null => true,
            JsonValue flag when flag.TryGetValue<bool>(out var unlimitedFuel) => unlimitedFuel,
            _ => throw new InvalidDataException("unlimited_fuel: true or false"),
        };
        // true: the launcher may start a range session (docs/server.md#range-session). Off by default until the launcher offers it (#2574)
        cfg["range_session"] = root["range_session"] switch
        {
            null => false,
            JsonValue flag when flag.TryGetValue<bool>(out var range) => range,
            _ => throw new InvalidDataException("range_session: true or false"),
        };
        // false: the launch reply says the launcher shows no message about an optional part of a start (docs/server.md). On when absent
        cfg["start_part_message"] = root["start_part_message"] switch
        {
            null => true,
            JsonValue flag when flag.TryGetValue<bool>(out var message) => message,
            _ => throw new InvalidDataException("start_part_message: true or false"),
        };
        // true: a hunt's reply places the animals the player's missions name (docs/server.md#missions). Off by default (#838): a `spawn` entry the game does not accept could stop a hunt from starting.
        // Before switching it on: a placed animal's objective is then met only by an animal of its population, so the start's re-check finishes nothing from older harvests, and `missions-rollback` reopens what the old guess (any animal of the species within 1000 m) finished.
        cfg["spawn_named_animals"] = root["spawn_named_animals"] switch
        {
            null => false,
            JsonValue flag when flag.TryGetValue<bool>(out var placed) => placed,
            _ => throw new InvalidDataException("spawn_named_animals: true or false"),
        };
        // scheduled gm$ multipliers for harvests (docs/server.md#harvest-gm-bonus): a list of periods, stored as Unix seconds
        cfg["harvest_gm_bonus"] = ParseHarvestGmBonus(root["harvest_gm_bonus"], at);
        cfg["mission_reward_bonus"] = ParseMissionRewardBonus(root["mission_reward_bonus"], at);  // the same for the rewards of missions (docs/server.md#mission-reward-bonus)
        cfg["store_sales"] = ParseStoreSales(root["store_sales"]);  // the store's sales (docs/server.md#store-sales), read again by State.LoadStoreSales and when the file changes
        cfg["store_items"] = ParseStoreItems(root["store_items"]);  // what the store sells and for how much (docs/server.md#store-items), read again by State.LoadStoreItems and when the file changes
        cfg["stats_markers"] = ParseStatsMarkers(root["stats_markers"]);  // the operator's markers of the hunting statistics (docs/server.md#statistics-over-time), read again by State.LoadStatsMarkers and when the file changes
        cfg["referral"] = ParseReferral(root["referral"]);  // the referral codes' rules and rewards (docs/server.md#referrals), read again by State.LoadReferral and when the file changes
        cfg["bug_bounty"] = ParseBugBounty(root["bug_bounty"]);  // the bug bounty's levels, repository, forum, closers and secret (docs/server.md#bug-bounty), read again by State.LoadBugBounty and when the file changes
        cfg["daily_links"] = ParseDailyLinks(root["daily_links"]);  // the operator's links with a daily reward (docs/server.md#daily-links), read again by State.LoadDailyLinks and when the file changes
        cfg["competitions"] = ParseCompetitions(root["competitions"]);  // the operator's competitions (docs/server.md#competitions), read again by State.LoadCompetitions and when the file changes
        cfg["client_pages"] = ClientPages.ParseSetting(root["client_pages"]);  // the in-game pages answered with this server's own version, read at each request
        cfg["harvest_checks"] = HarvestRules.Normalize(root["harvest_checks"], root["harvest_bounds"]);  // the harvest checks and bounds (docs/server.md#harvest-checks), read again by GmBonusWatch
        cfg["write_limits"] = State.WriteLimitsOf(root["write_limits"]);  // the write routes' caps (docs/server.md#harvest-checks), read again by GmBonusWatch
        SeamSettings.Parse(root, cfg, baseDir);  // the anti-cheat service (docs/server.md#anti-cheat-service), read at the start only
        if ((string)cfg[SeamSettings.Mode]! == SeamSettings.Enforce && cfg["write_limits"]!["heartbeat"]!["minute"]!.GetValue<int>() == 0)
            throw new InvalidDataException("attestation: enforce needs write_limits.heartbeat.minute above 0");
        cfg["addons"] = ParseAddons(root["addons"]);  // the add-on animals on offer (docs/server.md#add-on-animals), read at each use
        // true: the content packages are for signed-in players only (docs/server.md#content-packages), read at each request.
        // Switch it on only when nearly all launchers send a session: one that doesn't gets a 401, its player sees nothing, the game starts with the content it has, and a hunt with add-on animals can refuse him later.
        cfg["content_sign_in"] = root["content_sign_in"] switch
        {
            null => false,
            JsonValue flag when flag.TryGetValue<bool>(out var required) => required,
            _ => throw new InvalidDataException("content_sign_in: true or false"),
        };
        // a seasonal event (docs/server.md#seasonal-events): checked here, read again from cfg by Replay.LoadState
        cfg["event"] = SeasonalEvent.Parse(root["event"]) is null ? null : root["event"]!.DeepClone();
        cfg["event_community_divisor"] = root["event_community_divisor"] switch
        {
            null => 20,
            JsonValue n when n.TryGetValue<int>(out var divisor) && divisor >= 1 => divisor,
            _ => throw new InvalidDataException("event_community_divisor: a whole number, at least 1"),
        };
        cfg["default_inventory_capacity"] = Whole(root, "default_inventory_capacity", State.DefaultInventoryCapacity, 1);  // grams every player carries; docs/server.md#backpack-capacity
        cfg["game_build"] = root["game_build"] is null ? null : Whole(root, "game_build", 0, 1);  // the game's Steam build id the server supports, served by GET /stats/game; unset: null
        // the day the server opened (Unix seconds): hunts that started before it are no server playtime (docs/server.md#server-playtime-and-hunting-statistics); an ISO time, no zone means UTC
        cfg["playtime_since"] = root["playtime_since"] switch
        {
            null => State.DefaultPlaytimeSince,
            JsonValue iso when iso.TryGetValue<string>(out var text) && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var since) => since.ToUnixTimeSeconds(),
            _ => throw new InvalidDataException("playtime_since: an ISO time such as \"2026-11-12T00:00:00Z\""),
        };
        cfg["link_discord"] = (Environment.GetEnvironmentVariable("LINK_DISCORD")?.Trim() is { Length: > 0 } env ? env : Text(root, "link_discord")) is { } discord && discord.StartsWith("https://", StringComparison.Ordinal) ? discord : null;  // an https invite shown on the launcher's start page (AuthPages.cs), LINK_DISCORD (set by the deploy) winning over the file; anything else: none
        cfg["review_webhook"] = Text(root, "review_webhook");  // an https URL; unset: no alert (Alerts.cs)
        cfg["signup_webhook"] = Text(root, "signup_webhook");  // an https URL; unset: no alert (Alerts.cs)
        cfg["trophy_feed"] = ParseTrophyFeed(root["trophy_feed"]);  // the trophy shots posted to a Discord channel (TrophyFeed.cs, docs/server.md#trophy-feed); no webhook: off
        cfg["news_webhook"] = Text(root, "news_webhook");  // an https URL of the announcements channel's webhook, for `admin news add --discord` (NewsCommand.cs); unset: --discord is refused
        // Discord Linked Roles (LinkedRoles.cs): the Discord application's id and client secret, both or neither; the secret is the operator's, never committed. Unset: /discord/link and /discord/callback are off
        string? discordId = Text(root, "discord_client_id"), discordSecret = Text(root, "discord_client_secret");
        if ((discordId is null) != (discordSecret is null))
            throw new InvalidDataException("discord_client_id and discord_client_secret go together");
        if (discordId is not null && !LinkedRoles.IsDiscordId(discordId))
            throw new InvalidDataException("discord_client_id: the application id, digits only");
        cfg["discord_client_id"] = discordId;
        cfg["discord_client_secret"] = discordSecret;
        // the role bot (LinkedRoles.RoleBot): a second Discord application's bot that gives the linked players the Verified hunter and Veteran roles and posts and tags the bug bounty threads; the token is the operator's, never committed.
        // Off unless the token, the guild and both roles are set (with Linked Roles on)
        cfg["discord_role_bot_token"] = Text(root, "discord_role_bot_token");
        foreach (var key in new[] { "discord_guild_id", "discord_role_verified", "discord_role_veteran" })
            cfg[key] = Text(root, key) is not { } id ? null : LinkedRoles.IsDiscordId(id) ? id : throw new InvalidDataException($"{key}: a Discord id, digits only");
        // at most 10 million: the website reads it as an int, and its progress bar multiplies a score below it by 100
        cfg["discord_veteran_at"] = Whole(root, "discord_veteran_at", LinkedRoles.RoleBot.DefaultVeteranAt, 0) is var veteranAt && veteranAt <= 10_000_000 ? veteranAt
            : throw new InvalidDataException("discord_veteran_at: a whole number from 0 to 10000000");
        // the Donate page (Donate.cs): the hours played from which a player is offered it (0: off), and the operator's addresses and Ko-fi link; each way unset is not shown
        Donate.Parse(root, cfg);  // read again by GmBonusWatch
        // the Steam licence check (SteamLicence.cs): the operator's Steam Web API key and the game's Steam app id, both or neither; the key is never committed. Unset: /auth/me says unknown and Steam is never called
        string? steamKey = Text(root, "steam_web_api_key"), steamApp = Text(root, "steam_app_id");
        if ((steamKey is null) != (steamApp is null))
            throw new InvalidDataException("steam_web_api_key and steam_app_id go together");
        if (steamApp is not null && !steamApp.All(char.IsAsciiDigit))
            throw new InvalidDataException("steam_app_id: the game's Steam app id, digits only");
        cfg["steam_web_api_key"] = steamKey;
        cfg["steam_app_id"] = steamApp;
        // the Cloudflare mirror of the IP bans (IpBans.cs): the operator's API token (scope Zone: Firewall Services Edit, never committed, never logged) and the zone's id (32 hex digits), both or neither. Unset: a ban holds in the server only and Cloudflare is never called
        string? cloudflareToken = Text(root, "cloudflare_api_token"), cloudflareZone = Text(root, "cloudflare_zone_id");
        if ((cloudflareToken is null) != (cloudflareZone is null))
            throw new InvalidDataException("cloudflare_api_token and cloudflare_zone_id go together");
        if (cloudflareZone is not null && !(cloudflareZone.Length == 32 && cloudflareZone.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("cloudflare_zone_id: the zone's id, 32 hex digits");
        cfg["cloudflare_api_token"] = cloudflareToken;
        cfg["cloudflare_zone_id"] = cloudflareZone;
        // error tracking (ErrorReports.cs, docs/server.md#error-tracking): the operator's DSN (never committed) and the environment its events are filed under. No DSN: the SDK is never started
        cfg["sentry_dsn"] = SentryDsn(root);
        cfg["sentry_environment"] = Text(root, "sentry_environment");  // the environment name on Sentry's events; unset: production
        // what the server stores for the operator (Uploads.cs): zips and bytes an account may have waiting or refused, bytes on the whole server, and the data disk's free bytes below which uploads stop
        cfg["upload_account_files"] = Whole(root, "upload_account_files", Uploads.AccountFilesDefault, 1);
        cfg["upload_account_bytes"] = Whole(root, "upload_account_bytes", Uploads.AccountBytesDefault, 1);
        cfg["upload_total_bytes"] = Whole(root, "upload_total_bytes", Uploads.TotalBytesDefault, 1);
        cfg["upload_min_free_bytes"] = Whole(root, "upload_min_free_bytes", Uploads.MinFreeBytesDefault, 0);
        cfg["picture_link_hosts"] = PictureHosts(root["picture_link_hosts"]);  // the hosts a backup's gallery links are fetched from (PictureLinks.cs); none: nothing is fetched
        cfg["avatar_uploads"] = AvatarUploads(root);  // where a player's uploaded avatar is fetched from by user id (State.AvatarFetchUrl); unset: the avatar list's own base
        // the players' pictures in a private R2 bucket (R2PhotoStore.cs): endpoint, bucket and the bucket's access key; the secret is the operator's, never committed. Read at the start only: a change needs a restart. Unset: the pictures stay on the local disk
        cfg["photo_store"] = R2Config.Parse(root["photo_store"]) is { } photoStore ? JsonValue.Create(photoStore) : null;  // as a value that writes no key: a dump of the cfg never holds the secret
        _ = PhotoReadLimits.Parse(root["photo_reads"]);  // the limits of the bucket reads a player waits for (docs/server.md#picture-read-limits), read at the start only
        cfg["photo_reads"] = root["photo_reads"]?.DeepClone();
        // the database backups in a private R2 bucket of their own (BackupStore.cs): the four keys of photo_store and keep_local; the job is a new process at every run, so it is read when the process starts. Unset: the backups stay on the local disk
        cfg["backup_store"] = BackupStoreConfig.Parse(root["backup_store"]) is { } backupStore ? JsonValue.Create(backupStore) : null;  // redacted as photo_store is

        if (root["listeners"] is not JsonArray { Count: > 0 } rows)
            throw new InvalidDataException("listeners: needs at least one {address, port}");
        var listeners = new List<Listener>();
        foreach (var row in rows)
        {
            var o = row as JsonObject ?? throw new InvalidDataException("listeners: each entry is an object");
            if (!IPAddress.TryParse(Text(o, "address"), out var address))
                throw new InvalidDataException("listeners: address is not an IP address");
            if (o["port"] is not JsonValue p || !p.TryGetValue<int>(out var port) || port is < 1 or > 65535)
                throw new InvalidDataException("listeners: port is not a number from 1 to 65535");
            string? cert = Text(o, "cert"), key = Text(o, "key");
            if ((cert is null) != (key is null))
                throw new InvalidDataException("listeners: cert and key go together");
            var admin = o["admin"] is null ? false
                : o["admin"] is JsonValue a && a.TryGetValue<bool>(out var flag) ? flag : throw new InvalidDataException("listeners: admin is true or false");
            if (admin && !IPAddress.IsLoopback(address))
                throw new InvalidDataException("listeners: admin needs a loopback address");
            listeners.Add(new(address, port, cert is null ? null : Path.GetFullPath(cert, baseDir), key is null ? null : Path.GetFullPath(key, baseDir), admin));
        }

        var proxies = Networks(root, "trusted_proxies");

        var hostHeader = Text(root, "host_header") ?? DefaultHostHeader;
        var maxBody = root["max_body_bytes"] is JsonValue m ? (m.TryGetValue<long>(out var bytes) && bytes > 0 ? bytes : throw new InvalidDataException("max_body_bytes: a positive number")) : DefaultMaxBodyBytes;
        var dataDir = Path_("data_dir", "data");
        cfg["data_dir"] = dataDir;  // the operator's data files: `catalogue.json`, `avatars.json`, `challenges.json`, `mission_rules.json`, `mission_areas.json` (Replay.LoadState)
        cfg["archive_db"] = Path_("archive_db", Path.Combine(dataDir, "archive.db"));  // the operator's archive of public profiles (Archive.cs); a missing file turns claims off
        cfg["avatar_uploads_dir"] = Path_("avatar_uploads_dir", "avatar-uploads");  // the saved copies of the players' uploaded avatars, `242/<uid>.jpg`: a restore reads one before it asks `avatar_uploads` (PictureLinks.LocalAvatar)
        cfg["mission_texts_dir"] = Path_("mission_texts_dir", Path.Combine(dataDir, "mission-texts"));  // the missions' texts per language: game text, so not in the repository (MissionTexts.Load); a missing folder or file means English
        var mirrorDir = Path_("mirror_dir", "mirror");
        cfg["mirror_dir"] = mirrorDir;  // the original's files: State reads the locale scripts' species names from it (SpeciesNames.Load)
        cfg["item_texts_dir"] = Path_("item_texts_dir", Path.Combine(dataDir, "item-texts"));  // the items' names, variants and descriptions per language: game text, so not in the repository (ItemTexts.Load); a missing folder or file means English
        cfg["page_texts_dir"] = Path_("page_texts_dir", Path.Combine(dataDir, "page-texts"));  // the in-game pages' words where the original left English: game text, so not in the repository (PageTexts.Load); a missing folder or file means the original's words
        cfg["images_dir"] = Path_("images_dir", "images");  // the operator's pictures: the game's avatars are `avatar-<id>.png` there (Replay.Game.AvatarPicture), the website's slots too (docs/images.md)

        // optional: the file of the value for the closed part (ClosedValue.cs), read again when it changes
        cfg["closed_value_file"] = root["closed_value_file"] switch
        {
            null => null,
            JsonValue v when v.TryGetValue<string>(out var s) => s.Length == 0 ? null : OutsideServed("closed_value_file", Path.GetFullPath(s, baseDir), cfg),
            _ => throw new InvalidDataException("closed_value_file: a path, or null"),
        };
        return new Settings
        {
            Cfg = cfg,
            Raw = root,
            DataDir = dataDir,
            MirrorDir = mirrorDir,
            Listeners = listeners,
            TrustedProxies = proxies,
            WebsitePeers = Networks(root, "website_peers", strict: true),
            HostHeader = hostHeader,
            MaxBodyBytes = maxBody,
        };
    }

    /// <summary>The file as an object (what <see cref="GmBonusWatch"/> reads when it changes); InvalidDataException says what is wrong.</summary>
    public static JsonObject Read(string path)
    {
        path = Path.GetFullPath(path);
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(File.ReadAllText(path)); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"{path}: {e.Message}", e);  // the cause stays: GmBonusWatch retries a read that failed (an IOException), not a file that is wrong
        }
        var root = parsed as JsonObject ?? throw new InvalidDataException($"{path}: not a JSON object");  // valid JSON that is no object (`[]`, `2`, `null`) is a wrong file too
        Staging.Check(root);  // here, so the start, every command and every look of GmBonusWatch refuse the same file
        return root;
    }

    /// <summary>`game_direct_host`: a lower-case DNS name with a dot, 1 to 127 letters, digits, dots and hyphens, that the game accepts (no `dev` or `beta`, no `map_host` in it) and that is no other host of the settings; absent: null.</summary>
    static string? GameDirectHost(JsonObject root, JsonObject cfg)
    {
        if (Text(root, "game_direct_host") is not { } name) return null;
        if (name.Length > 127 || !name.Contains('.') || name.Split('.').Any(label => label.Length == 0) || !name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-')
            || Uri.CheckHostName(name) != UriHostNameType.Dns)
            throw new InvalidDataException("game_direct_host: a lower-case DNS name with a dot, at most 127 letters, digits, dots and hyphens");
        if (name.Contains("dev", StringComparison.Ordinal) || name.Contains("beta", StringComparison.Ordinal))
            throw new InvalidDataException("game_direct_host: must not contain dev or beta (the game turns to its developer mode on them)");
        if (name.Contains(((string)cfg["map_host"]!).ToLowerInvariant(), StringComparison.Ordinal))
            throw new InvalidDataException("game_direct_host: must not contain map_host (the game's browser answers any address holding it from its own files)");
        foreach (var key in Replay.HostKeys.Append("nat_host"))
            if ((string?)cfg[key] is { } other && other.Equals(name, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"game_direct_host: must differ from {key}");
        return name;
    }

    /// <summary>`game_direct_min_launcher` and `min_launcher`: a launcher version of three numbers (`0.48.1`), the oldest launcher `GET /stats/game` names the direct host to, and the oldest allowed to start a hunt; absent: null, no minimum.
    /// Read at the start and again by <see cref="GmBonusWatch"/>; InvalidDataException says what is wrong. With a direct-host minimum, a build without a version (0.0.0-dev) is told no direct host.
    /// A direct-host minimum above a launcher that has no player kit (#654 and later) locks it out, each start fails with `Launch.NoDirect`; only older ones fall back to the kit.
    /// Keep the pinned Setup (SETUP_RELEASE) at or above both, or a new install cannot hunt: move the pin and deploy first (a minimum works within 5 s, the pin only at a deploy).</summary>
    public static Version? ParseLauncherVersion(JsonObject root, string key) => root[key] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) && StatsApi.LauncherVersion.IsMatch(s) && Version.TryParse(s, out var version) => version,
        _ => throw new InvalidDataException($"{key}: a launcher version of three numbers, such as \"0.48.1\""),
    };

    /// <summary>`game_direct`: true or false (absent: false); true needs `game_direct_host`. Read at the start and again by <see cref="GmBonusWatch"/>; InvalidDataException says what is wrong.
    /// false is an emergency stop: launchers without the player kit (#654 and later) cannot start the game at all (`Launch.NoDirect`); only older ones fall back to the kit.</summary>
    public static bool ParseGameDirect(JsonObject root) => root["game_direct"] switch
    {
        null => false,
        JsonValue v when v.TryGetValue<bool>(out var on) => on && Text(root, "game_direct_host") is null ? throw new InvalidDataException("game_direct: true needs game_direct_host") : on,
        _ => throw new InvalidDataException("game_direct: true or false"),
    };

    /// <summary>`game_compression`: true or false (absent: true); false turns the launcher's decompression patch off (`"compression": false` in GET /stats/game). Read at the start and again by <see cref="GmBonusWatch"/>; InvalidDataException says what is wrong.</summary>
    public static bool ParseGameCompression(JsonObject root) => root["game_compression"] switch
    {
        null => true,
        JsonValue v when v.TryGetValue<bool>(out var on) => on,
        _ => throw new InvalidDataException("game_compression: true or false"),
    };

    /// <summary>The addresses and `address/prefix` entries of the list setting <paramref name="key"/> (`trusted_proxies`, `website_peers`); absent: none. InvalidDataException says what is wrong.</summary>
    public static List<IPNetwork> Networks(JsonObject root, string key, bool strict = false)
    {
        var nets = new List<IPNetwork>();
        if (strict && root[key] is not (null or JsonArray)) throw new InvalidDataException($"{key}: a list of IP addresses or address/prefix entries");
        foreach (var n in root[key] as JsonArray ?? [])
        {
            var text = (n as JsonValue)?.TryGetValue<string>(out var s) == true ? s : null;
            if (text is null || !TryNetwork(text, out var net))
                throw new InvalidDataException($"{key}: each entry is an IP address or an address/prefix");
            nets.Add(net);
        }
        return nets;
    }

    /// <summary>`website_peers` as the array of its entries written out (`172.30.10.3/32`), the form <see cref="GmBonusWatch"/> compares. Read at the start and again by the watch.</summary>
    public static JsonArray ParseWebsitePeers(JsonObject root) => new([.. Networks(root, "website_peers", strict: true).Select(n => (JsonNode?)JsonValue.Create(n.ToString()))]);

    /// <summary>`web_cookie_outside` (`revoke`, `refuse`, `alert` or `off`) and `session_rule_a`, `session_rule_c`, `session_rule_d`, `session_rule_e` (`revoke`, `alert` or `off`): what each rule of the session guard does when it fires; absent: `revoke`.
    /// `session_bind` (`observe` or `off`; absent: `observe`): whether the launcher's sessions are bound to its device key. All as one object (<see cref="SessionRules.Of"/>).
    /// Read at the start and again by <see cref="GmBonusWatch"/>; InvalidDataException says what is wrong.
    /// Every rule is stricter than a plain read: on a new server set them to `alert` by hand (the default is `revoke`) and watch a week of live use first, as a wrong rule signs real players out.</summary>
    public static JsonObject ParseSessionRules(JsonObject root)
    {
        var rules = new JsonObject();
        foreach (var (key, refuse) in new[] { ("web_cookie_outside", true), ("session_rule_a", false), ("session_rule_c", false), ("session_rule_d", false), ("session_rule_e", false) })
            rules[key] = root[key] switch
            {
                null => "revoke",
                JsonValue v when v.TryGetValue<string>(out var mode) && (mode is "revoke" or "alert" or "off" || refuse && mode == "refuse") => mode,
                _ => throw new InvalidDataException($"{key}: " + (refuse ? "revoke, refuse, alert or off" : "revoke, alert or off")),
            };
        rules["session_bind"] = root["session_bind"] switch
        {
            null => "observe",
            JsonValue v when v.TryGetValue<string>(out var mode) && mode is "observe" or "off" => mode,
            _ => throw new InvalidDataException("session_bind: observe or off"),
        };
        return rules;
    }

    /// <summary>`read_refuse_per_day`: the profile and hunt reads of an account in a UTC day past which they are refused until 00:00 UTC (absent or 0: off, the default until weeks of logging confirm the daily maximum). A whole number from 0 to 1000000.
    /// Read at the start and again by <see cref="GmBonusWatch"/>; InvalidDataException says what is wrong.</summary>
    public static int ParseReadRefusePerDay(JsonObject root) => root["read_refuse_per_day"] switch
    {
        null => 0,
        JsonValue v when v.TryGetValue<int>(out var reads) && reads is >= 0 and <= 1_000_000 => reads,
        _ => throw new InvalidDataException("read_refuse_per_day: a whole number of reads from 0 (off) to 1000000"),
    };

    /// <summary>`rename_cooldown_days`: the days between two renames of a player's own, and for which the handle he left stays reserved for him (absent: <see cref="State.DefaultRenameCooldownDays"/>; 0: no cooldown and no reservation). A whole number from 0 to 3650.
    /// Read at the start and again by <see cref="GmBonusWatch"/>; InvalidDataException says what is wrong.</summary>
    public static int ParseRenameCooldown(JsonObject root) => root["rename_cooldown_days"] switch
    {
        null => State.DefaultRenameCooldownDays,
        JsonValue v when v.TryGetValue<int>(out var days) && days is >= 0 and <= 3650 => days,
        _ => throw new InvalidDataException("rename_cooldown_days: a whole number of days from 0 to 3650"),
    };

    /// <summary>`trophy_feed`: `{webhook, delay_minutes, top, rare}`; InvalidDataException says what is wrong. No `webhook` (or no block): null, the feed is off. The webhook is a secret (its URL is never logged); `delay_minutes` defaults to 0 (0 to 1,440), `top` to 25 (0 to 10,000; 0 turns the board rule off), `rare` to true (false turns the rare-coat rule off).</summary>
    public static JsonNode? ParseTrophyFeed(JsonNode? node)
    {
        if (node is null) return null;
        if (node is not JsonObject o || o.Any(kv => kv.Key is not ("webhook" or "delay_minutes" or "top" or "rare")))
            throw new InvalidDataException("trophy_feed: an object of webhook, delay_minutes, top and rare");
        if (o["webhook"] is null) return null;
        if (o["webhook"] is not JsonValue w || !w.TryGetValue<string>(out var url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("trophy_feed.webhook: an https URL");
        int Whole(string key, int fallback, int min, int max) =>
            o[key] is null ? fallback : o[key] is JsonValue v && v.TryGetValue<int>(out var n) && n >= min && n <= max ? n : throw new InvalidDataException($"trophy_feed.{key}: a whole number from {min} to {max}");
        if (o["rare"] is not null && !(o["rare"] is JsonValue r && r.TryGetValue<bool>(out _))) throw new InvalidDataException("trophy_feed.rare: true or false");
        return new JsonObject { ["webhook"] = url, ["delay_minutes"] = Whole("delay_minutes", 0, 0, 1440), ["top"] = Whole("top", 25, 0, 10000), ["rare"] = o["rare"]?.GetValue<bool>() ?? true };
    }

    /// <summary>`referral`: checked as <see cref="ReferralConfig.Parse"/> does (InvalidDataException says what is wrong; the item ids are checked by <see cref="State.LoadReferral"/>); returns the setting as it is, absent: null.</summary>
    public static JsonNode? ParseReferral(JsonNode? node)
    {
        ReferralConfig.Parse(node);
        return node?.DeepClone();
    }

    /// <summary>`daily_links`: checked as <see cref="DailyLinkEntry.Parse"/> does (InvalidDataException says what is wrong; the item ids are checked by <see cref="State.LoadDailyLinks"/>); returns the setting as it is, absent: null.</summary>
    public static JsonNode? ParseDailyLinks(JsonNode? node)
    {
        DailyLinkEntry.Parse(node);
        return node?.DeepClone();
    }

    /// <summary>`competitions`: checked as <see cref="Competition.Parse"/> does (InvalidDataException says what is wrong; the species, coats, reserves and weapons are checked by <see cref="State.LoadCompetitions"/>); returns the setting
    /// as it is, absent: null.</summary>
    public static JsonNode? ParseCompetitions(JsonNode? node)
    {
        Competition.Parse(node);
        return node?.DeepClone();
    }

    /// <summary>`bug_bounty`: checked as <see cref="BugBountyConfig.Parse"/> does (InvalidDataException says what is wrong, never with the secret in it; the item ids are checked by <see cref="State.LoadBugBounty"/>); returns the setting as it is, absent: null.</summary>
    public static JsonNode? ParseBugBounty(JsonNode? node)
    {
        BugBountyConfig.Parse(node);
        return node?.DeepClone();
    }

    /// <summary>`store_items`: checked for its shape as <see cref="StoreEntry.Parse"/> does (InvalidDataException says what is wrong; the ids are checked against the catalogue by <see cref="State.LoadStoreItems"/>); returns the setting as it is, absent: null.</summary>
    public static JsonNode? ParseStoreItems(JsonNode? node)
    {
        StoreEntry.Parse(node);
        return node?.DeepClone();
    }

    /// <summary>`stats_markers`: checked as <see cref="StatsMarkerSetting.Parse"/> does (InvalidDataException says what is wrong); returns the setting as it is, absent: null.</summary>
    public static JsonNode? ParseStatsMarkers(JsonNode? node)
    {
        StatsMarkerSetting.Parse(node);
        return node?.DeepClone();
    }

    /// <summary>`store_sales`: checked as <see cref="StoreSale.Parse"/> does (InvalidDataException says what is wrong); returns the setting as it is, absent: null.</summary>
    public static JsonNode? ParseStoreSales(JsonNode? node)
    {
        StoreSale.Parse(node);
        return node?.DeepClone();
    }

    /// <summary>`harvest_gm_bonus`: a list of `{"multiplier": above 0, "from": an ISO time, "until": an ISO time after it, "name": optional}`, or one such object (today's form). `from` left out:
    /// the period starts when the setting is read, `now` (<see cref="State.LoadHarvestGmBonuses"/>), so `{multiplier, until}` keeps working; one whose `until` is already past is over and is not checked against the others.
    /// A time without a zone is UTC. Periods are half open (from ≤ t &lt; until), so one may start where another ends, but not overlap. Returns them by start, as Unix seconds (`from` null when left out); absent: null.</summary>
    public static JsonArray? ParseHarvestGmBonus(JsonNode? node, long now) => ParsePeriods(node, now, "harvest_gm_bonus", false);

    /// <summary>`addons`: a list of the add-on ids on offer (facts `addons`), returned in the facts' order; absent or empty: none. InvalidDataException for another shape or an id the server does not know.</summary>
    public static JsonArray ParseAddons(JsonNode? node)
    {
        var known = Facts.Default.Addons.Keys;
        var shape = $"addons: a list of add-on ids ({string.Join(", ", known)})";
        string[] named = node switch
        {
            null => [],
            JsonArray list => [.. list.Select(n => n is JsonValue v && v.TryGetValue<string>(out var id) && known.Contains(id) ? id : throw new InvalidDataException(shape))],
            _ => throw new InvalidDataException(shape),
        };
        return new([.. known.Where(named.Contains).Select(id => (JsonNode?)id)]);
    }

    /// <summary>`mission_reward_bonus`: the periods of <see cref="ParseHarvestGmBonus"/> (same fields, same rules) with an optional `"community": true|false` (default false) in each: whether the event's community missions are multiplied too, and an optional `"dailies_only": true|false` (default false; not with `community`, which is refused): only the daily missions are multiplied
    /// (docs/server.md#mission-reward-bonus). Every returned entry has `community` and `dailies_only`.</summary>
    public static JsonArray? ParseMissionRewardBonus(JsonNode? node, long now) => ParsePeriods(node, now, "mission_reward_bonus", true);

    static JsonArray? ParsePeriods(JsonNode? node, long now, string key, bool withCommunity)
    {
        if (node is null) return null;
        var shape = $"{key}: a list of {{\"multiplier\": a number above 0, \"from\": an ISO time, \"until\": an ISO time after it, \"name\": optional{(withCommunity ? ", \"community\": true or false, optional, \"dailies_only\": true or false, optional" : ", \"names\": optional, by language code")}}}; times look like \"2026-11-23T05:00:00Z\"";
        var rows = node as JsonArray ?? (node is JsonObject ? [node.DeepClone()] : throw new InvalidDataException(shape));
        var found = new List<(double Multiplier, long? From, long Until, string? Name, bool Community, bool DailiesOnly, JsonObject? Names)>();
        foreach (var row in rows)
        {
            if (row is not JsonObject b || b["multiplier"] is not JsonValue factor || !factor.TryGetValue<double>(out var times) || !(times > 0) || !double.IsFinite(times)
                || b["until"] is not JsonValue u || !u.TryGetValue<string>(out var untilText) || RewardEvents.ParseTime(untilText) is not { } until)
                throw new InvalidDataException(shape);
            long? from = null;
            if (b["from"] is { } f)
                from = f is JsonValue fv && fv.TryGetValue<string>(out var fromText) && RewardEvents.ParseTime(fromText) is { } start ? start : throw new InvalidDataException(shape);
            string? name = null;
            if (b["name"] is { } n)
                name = n is JsonValue nv && nv.TryGetValue<string>(out var nameText) && nameText.Trim() is { Length: > 0 } trimmed ? trimmed : throw new InvalidDataException(shape);
            var community = false;
            if (withCommunity && b["community"] is { } c)
                community = c is JsonValue cv && cv.TryGetValue<bool>(out var flag) ? flag : throw new InvalidDataException(shape);
            var dailiesOnly = false;
            if (withCommunity && b["dailies_only"] is { } d)
                dailiesOnly = d is JsonValue dv && dv.TryGetValue<bool>(out var only) ? only : throw new InvalidDataException(shape);
            if (community && dailiesOnly) throw new InvalidDataException($"{key}: community and dailies_only cannot both be true (dailies_only multiplies the daily missions alone)");
            JsonObject? names = null;
            if (b["names"] is { } byLanguage)
                names = withCommunity ? throw new InvalidDataException($"{key}: names: only harvest_gm_bonus periods have them")
                    : byLanguage is JsonObject o && o.All(p => MissionTexts.Languages.Contains(p.Key) && p.Value is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length > 0)
                    ? (JsonObject)o.DeepClone() : throw new InvalidDataException($"{key}: names: an object of names by language code ({string.Join(", ", MissionTexts.Languages)})");
            if (from >= until) throw new InvalidDataException($"{key}: until must be after from ({untilText})");
            found.Add((times, from, until, name, community, dailiesOnly, names));
        }
        // an entry without `from` starts when the file is read, so it is checked from `now`, and not at all once it is over
        var running = found.Where(b => (b.From ?? now) < b.Until).OrderBy(b => b.From ?? now).ToList();
        string Span((double Multiplier, long? From, long Until, string? Name, bool Community, bool DailiesOnly, JsonObject? Names) b) =>
            $"x{b.Multiplier.ToString(CultureInfo.InvariantCulture)} from {(b.From is { } s ? RewardEvents.Iso(s) : "the time the file is read (no from)")} until {RewardEvents.Iso(b.Until)}";
        for (var i = 1; i < running.Count; i++)
            if (running[i - 1].Until > (running[i].From ?? now))
                throw new InvalidDataException($"{key}: the periods overlap: {Span(running[i - 1])} and {Span(running[i])}");
        return [.. found.OrderBy(b => b.From ?? Math.Min(now, b.Until)).Select(b =>
        {
            var period = new JsonObject { ["multiplier"] = b.Multiplier, ["from"] = b.From, ["until"] = b.Until, ["name"] = b.Name };
            if (withCommunity) { period["community"] = b.Community; period["dailies_only"] = b.DailiesOnly; }
            if (b.Names is not null) period["names"] = b.Names;
            return period;
        })];
    }

    /// <summary>`sentry_dsn`: a Sentry DSN, `https://&lt;key&gt;@&lt;host&gt;/&lt;project id&gt;` (https only: the reports name accounts); absent or empty: null. The error never quotes it.
    /// The DSN may be of sentry.io or of any service that takes Sentry's events, such as GlitchTip.</summary>
    static string? SentryDsn(JsonObject o) => Text(o, "sentry_dsn") is { } s ? ErrorReports.CheckDsn("sentry_dsn", s) : null;

    /// <summary>`avatar_uploads`: an https base URL (no query or fragment; a trailing `/` is dropped); absent: null.
    /// Set it on a community server: the default, the base of the game's avatar list, is often the dead website host, and restores then silently miss the players' own avatars.
    /// Its host must be in `picture_link_hosts` too, or nothing is fetched.</summary>
    static string? AvatarUploads(JsonObject o) =>
        Text(o, "avatar_uploads") is not { } s ? null
        : Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.UserInfo.Length == 0 && u.Query.Length == 0 && u.Fragment.Length == 0 ? s.TrimEnd('/')
        : throw new InvalidDataException("avatar_uploads: an https URL (no credentials, query or fragment)");

    internal static long Whole(JsonObject o, string key, long fallback, long min) => o[key] switch
    {
        null => fallback,
        JsonValue n when n.TryGetValue<long>(out var v) && v >= min => v,
        _ => throw new InvalidDataException($"{key}: a whole number, at least {min}"),
    };

    /// <summary><paramref name="file"/> when it is neither in `data_dir` nor in a folder whose files the server serves.</summary>
    static string OutsideServed(string key, string file, JsonObject cfg)
    {
        foreach (var folder in (string[])["data_dir", "images_dir", "mirror_dir", "avatar_uploads_dir"])
        {
            var rest = Path.GetRelativePath((string)cfg[folder]!, file);
            if (!Path.IsPathRooted(rest) && rest != ".." && !rest.StartsWith(".." + Path.DirectorySeparatorChar))
                throw new InvalidDataException($"{key}: choose a file outside {folder}");
        }
        return file;
    }

    internal static string? Text(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    /// <summary>`picture_link_hosts`: a list of host names (lower-cased; no scheme, port, path or address); absent: none.</summary>
    static JsonArray PictureHosts(JsonNode? node)
    {
        const string Bad = "picture_link_hosts: a list of host names (no scheme, port, path or IP address)";
        var hosts = new JsonArray();
        foreach (var h in node as JsonArray ?? (node is null ? new JsonArray() : throw new InvalidDataException(Bad)))
            hosts.Add(h is JsonValue v && v.TryGetValue<string>(out var s) && Uri.CheckHostName(s) == UriHostNameType.Dns ? s.ToLowerInvariant() : throw new InvalidDataException(Bad));
        return hosts;
    }

    /// <summary>"10.0.0.0/8", or a single address (a /32 or /128).</summary>
    public static bool TryNetwork(string text, out IPNetwork net)
    {
        if (IPNetwork.TryParse(text, out net)) return true;
        if (!IPAddress.TryParse(text, out var address)) return false;
        net = new IPNetwork(address, address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128);
        return true;
    }
}
