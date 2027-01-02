// Replay router: serves the archives and the mirror where the player state does not answer; the player state owns the rest. The
// branch order of Fallback is the routing contract. LoadState reads the operator's data files (catalogue.json, avatars.json, challenges.json, mission_rules.json, mission_areas.json) from data_dir.
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;

namespace Resurgence.Server;

public static class Replay
{
    static readonly HashSet<string> VolatileParams = ["oauth_access_token", "access_token", "callback", "_", "session_ticket"];
    static readonly FileExtensionContentTypeProvider Mime = new();

    public const string HEARTBEAT = ProtocolLiterals.RpcBase + "/heartbeat";
    public const string HEARTBEAT_SCENARIO = ProtocolLiterals.RpcBase + "/heartbeatscenario";  // lower case: NewBuild.Rewrite lower-cases the method
    public const string DISCONNECT = ProtocolLiterals.RpcBase + "/disconnect";
    public const string CONNECT = ProtocolLiterals.RpcBase + "/connect";
    public const string MOVE_MULTIPLE2 = "/v1/Inventory/move_multiple2";
    public const string BUY = "/v1/Inventory/buy";
    public const string ACTIVATE_ITEM = "/v1/Inventory/activate";
    public const string REFILL_BARREL = "/v1/Inventory/refillBarrel";
    public const string DISCOUNTS = "/v1/Application/discounts";
    public const string AVATARS = "/v1/Avatar/getAvatars";
    public const string CHALLENGES = "/v1/Challenge/get_challenges";
    public const string USER_CHALLENGES = "/v1/Challenge/get_user_challenges";
    public const string LAUNCH_START = "/v1/Launch/start";
    public const string LAUNCH_START_MP = "/v1/Launch/start_mp";
    public const string LAUNCH_JOIN = "/v1/Launch/join";
    public const string NETWORK_LIST = "/v1/Network/list";
    public const string MAP_LOCATIONS = "/v1/Map/locations";
    public const string JWT = "/v1/User/jwt";
    public const string OAUTH_TOKEN = "/v1/Oauth/token";
    public const string APPLICATION = "/v1/Application/application";
    public const string PUBLIC_EXPEDITION = "/v1/Public_user/expedition";
    public const string PUBLIC_USER = "/v1/Public_user/getByHostname";
    public const string EXPEDITION_LIST = "/v1/Expedition/list";
    public const string ME = "/v1/Me/me";
    public const string POLL = "/v1/Me/poll";
    public const string ME_FRIENDS = "/v1/Me/friends";
    public const string FRIENDS_LIST = "/v1/User/friendslist";
    public const string BAN_PLAYER = "/v1/User/ban_player";
    public const string FRIEND_ADD = "/v1/Friend/add";
    public const string FRIEND_REMOVE = "/v1/Friend/remove";
    public const string CHAT_CONVERSATIONS = "/v1/Chat/conversations";
    public const string CHAT_CONVERSATION = "/v1/Chat/conversation";
    public const string SKILL_LIST = "/v1/Skill/list";
    public const string STATISTICS_TOTAL = "/v1/Statistics/total";
    public const string ACHIEVEMENT_STATS = "/v1/Achievement/stats";
    public const string INVENTORY_LIST = "/v1/Inventory/list";
    public const string INVENTORY_DICT = "/v1/Inventory/dict";
    public const string TROPHY_LIST = "/v1/Trophy/list";
    public const string LEADERBOARD_PERSONAL = "/v1/Leaderboard/personal";
    public const string CURRENT_PERSONAL = "/v1/Leaderboard/current_personal";
    public const string LEADERBOARDS_ALL = "/v1/Page_content/leaderboards_all";
    public const string LEADERBOARD_DETAILS = "/v1/Page_content/leaderboard_details";
    public const string HALL_OF_FAME = "/v1/Page_content/leaderboards_hall_of_fame";
    public const string GALLERY_LIST = "/v1/Gallery/list";
    public const string GALLERY_DELETE = "/v1/Gallery/delete";
    public const string WALLET_TRANSACTIONS = "/v1/Wallet/transactions";
    public const string WALLET_SILVER_TRANSACTIONS = "/v1/Wallet/silver_transactions";
    public const string WALLET_SPENT = "/v1/Wallet/spent";
    public const string MISSIONS = "/v1/Mission/missions";
    public const string MISSION_ACTIVATE = "/v1/Mission/activate";
    public const string MISSION_ACTIVATE_ALL = "/v1/Mission/activate_all_available";
    public const string MISSION_AUTO = "/v1/Mission/update_automatic_activation";
    public const string MISSION_ONLY_FAVOURITE = "/v1/Mission/update_activate_only_favourite";
    public const string MISSION_HIDE_COMPLETED = "/v1/Mission/update_hide_completed_favourite";
    public const string MISSION_FAVOURITE = "/v1/Mission/update_favourite";
    public const string MISSION_ONLY_RESERVE = "/v1/Mission/" + ReserveBox.Call;
    public const string DAILY_CALENDAR = "/v1/Daily_Mission/get_daily_missions_calendar";
    public const string DAILY_ACTIVATE = "/v1/Daily_Mission/activate_user_progress";
    // the current build's paths, lower case as it sends them (the old ones above are canonical in their own case; NewBuild.Canonical maps any case to them)
    public const string START_SINGLE_PLAYER = "/v1/session/start_single_player";
    public const string START_TUTORIAL = "/v1/session/start_tutorial";
    public const string CLIENT_APPLICATION = "/v1/application/client_application";
    public const string APPLICATION_TOKEN = "/v1/Application/application_token";
    public const string FEED_DATA = "/v1/splash/feed_data";

    // the hosts the server answers for: one settings key each
    public static readonly string[] HostKeys = ["gameserver_host", "api_host", "apiv2_host", "signup_host", "web_host", "game_web_host", "static_host",
        "static_legacy_host", "map_host", "photo_host", "avatar_host", "news_host", "telemetry_host", "crash_host"];

    static string S(JsonObject cfg, string key) => (string)cfg[key]!;

    public static HashSet<string> SinkHosts(JsonObject cfg) => [S(cfg, "telemetry_host").ToLowerInvariant(), S(cfg, "crash_host").ToLowerInvariant()];

    /// <summary>Query plus form-body parameters of a request, tokens and cache busters dropped, sorted by name.</summary>
    public static List<(string Name, List<string> Values)> RequestParams(string query, string body, string? ctype)
    {
        var p = Py.ParseQs(query, keepBlank: true);
        if ((ctype ?? "").Contains("x-www-form-urlencoded"))
            foreach (var (k, v) in Py.ParseQs(body, keepBlank: true))
            {
                if (!p.TryGetValue(k, out var l)) p[k] = l = [];
                l.AddRange(v);
            }
        return p.Where(kv => !VolatileParams.Contains(kv.Key)).Select(kv => (kv.Key, kv.Value))
            .OrderBy(t => t.Key, StringComparer.Ordinal).ToList();
    }

    public static List<(string Name, List<string> Values)> RequestParams(string query, byte[] body, string? ctype) =>
        RequestParams(query, (ctype ?? "").Contains("x-www-form-urlencoded") ? Encoding.UTF8.GetString(body) : "", ctype);

    public static string? MirrorPath(string mirrorDir, string host, string path)
    {
        var p = Uri.UnescapeDataString(path);
        if (p.EndsWith('/') || p.Length == 0) p += "index.html";
        else if (!p[(p.LastIndexOf('/') + 1)..].Contains('.')) p += "/index.html";  // a folder-like path means its index page
        try
        {
            var root = System.IO.Path.GetFullPath(mirrorDir);
            var f = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, host, p.TrimStart('/')));
            return f.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(f) ? f : null;
        }
        catch (ArgumentException) { return null; }
    }

    /// <summary>The bytes of a mirror file that the check reads and a picture is judged by: enough for an SVG's prolog.</summary>
    const int MirrorHead = 4096;

    /// <summary>Whether a file served as `type` starts as one: a JPEG (`.jpg`, `.jpeg`), PNG, GIF or WebP file by its first bytes. A file of any other type is not checked.</summary>
    static bool StartsAs(string type, ReadOnlySpan<byte> start) => type switch
    {
        "image/jpeg" => start is [0xFF, 0xD8, 0xFF, ..],
        "image/png" => start is [0x89, 0x50, 0x4E, 0x47, ..],
        "image/gif" => start is [0x47, 0x49, 0x46, 0x38, ..],
        "image/webp" => start is [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..],
        _ => true,
    };

    /// <summary>Whether a mirror file may go out as `type`: a file with a picture's name must be a picture, of that type or of another (<see cref="IsPicture"/>). The mirror holds what the original site answered, which for a picture it had dropped was an HTML page under the picture's name; the game cannot read that and shows another picture it has (#1498).</summary>
    static bool MayServe(string type, ReadOnlySpan<byte> file) => StartsAs(type, file) || IsPicture(file[..Math.Min(file.Length, MirrorHead)]);

    /// <summary>The start's look at the mirror: one warning line with the picture files that are not served (<see cref="MayServe"/>, or unreadable), those that are a picture of another type than their name's, and the folders it could not read; each with its count and first 10 paths, and no line when there is none. Only the first bytes of each file are read and nothing is written. A request judges the bytes it reads itself, so this is only the operator's notice. It never throws.</summary>
    // To fix a picture of another type than its name's, put a picture of the name's type there; do not rename the file, its name is the address it answers. The files below an unreadable folder are hidden from this check and from the players alike.
    internal static void CheckMirror(string mirrorDir, CancellationToken stop)
    {
        try
        {
            if (!Directory.Exists(mirrorDir)) return;
            List<string> refused = [], misnamed = [], closed = [];
            string Relative(string path) => System.IO.Path.GetRelativePath(mirrorDir, path).Replace('\\', '/');
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };  // hidden files are served too; a closed folder is counted
            var head = new byte[MirrorHead];
            var folders = new Stack<DirectoryInfo>([new(mirrorDir)]);
            while (folders.TryPop(out var folder))
            {
                try
                {
                    foreach (var entry in folder.EnumerateFileSystemInfos("*", options))
                    {
                        if (stop.IsCancellationRequested) return;
                        if (entry is DirectoryInfo sub) { folders.Push(sub); continue; }
                        var type = ContentType(entry.Name);
                        if (!type.StartsWith("image/", StringComparison.Ordinal)) continue;  // not opened
                        int read;
                        try
                        {
                            using var stream = new FileStream(entry.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);  // the operator may replace it meanwhile
                            read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { refused.Add(Relative(entry.FullName)); continue; }
                        var start = head.AsSpan(0, read);
                        if (!StartsAs(type, start)) (IsPicture(start) ? misnamed : refused).Add(Relative(entry.FullName));
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { closed.Add(Relative(folder.FullName)); }
            }
            static string? Part(List<string> paths, string what)
            {
                if (paths.Count == 0) return null;
                paths.Sort(StringComparer.Ordinal);
                return $"{paths.Count} {what}: {string.Join(", ", paths.Take(10))}{(paths.Count > 10 ? ", …" : "")}";
            }
            string?[] parts = [Part(refused, "file(s) with a picture's name that are no picture or unreadable, not served from the mirror (replace each with the real picture, or delete it)"),
                Part(misnamed, "picture(s) of another type than the name says, still served (put a picture of the name's type there)"),
                Part(closed, "folder(s) unreadable, their files not checked (let the server read them)")];
            if (parts.Any(p => p is not null)) Console.WriteLine("mirror: WARNING " + string.Join("; ", parts.Where(p => p is not null)));
        }
        catch (Exception e) { Console.WriteLine($"mirror: WARNING the picture check stopped: {e.Message}"); }  // a notice only: it never takes the server down
    }

    /// <summary>A mirror file as a reply; null when there is none, the server may not read it, or it may not go out (<see cref="MayServe"/>), so the next place is asked. The bytes are judged as read, so a file the operator replaced counts at once.</summary>
    static Reply? MirrorReply(string? file)
    {
        if (file is null) return null;
        var type = ContentType(file);
        byte[] body;
        try { body = File.ReadAllBytes(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        return MayServe(type, body) ? new(200, [("Content-Type", type)], body, "mirror") : null;
    }

    static readonly Regex PictureUrl = new(@"\A/content/(animal_organs/\d{1,4}/(?:male|female|\d{1,3})\.png|lodge/(?:animals|skulls|weapons|slots|styles|layouts|lodges)/[a-z0-9][\w.-]{0,79})\z", RegexOptions.ECMAScript);

    /// <summary>The current build's browser reads every picture whose address contains `static/img` from the game's install and never asks the network, so the in-game page's style sheets (`client.css`, `libs.css`) are served with their pictures under
    /// `/static/img/` moved to <see cref="PictureAlias"/> + the path below it (<see cref="TimerFix"/>, #465), which <see cref="Game.SheetStatic"/> turns back into the `static/img/` address the archives and the mirror are asked for. A picture's path below `/static/img/`: folder names and a file name of
    /// letters, digits, `_`, `-` and `.` (79 characters each at most, none starting with a dot, so the path never leaves the folder) with a picture's extension.</summary>
    internal const string PictureAlias = "/content/img/", PictureRest = @"(?:(?![^/]{80})[A-Za-z0-9_-][\w.-]*/)*(?![^/]{80})[A-Za-z0-9_-][\w.-]*\.(?:png|jpe?g|gif|svg|webp|ico)";

    /// <summary>The in-game app's trophy lodge editor page: the lodge editor frame (`client#lodge_edit`) loads `/static/app/<version>/webgui/index.html`, and that page loads `/dist/main.js`. Both are the app pages of the install's archives (`webguiv2/`).</summary>
    static readonly Regex AppPage = new(@"\A/(?:static/app/[^/]+/webgui/(index\.html)|dist/main\.js)\z", RegexOptions.ECMAScript);

    /// <summary>The in-game page's files that the install's archives have under other names than their addresses on the game web host: its pictures under `/content/` (the archives' `static/img/` ones), its map tiles under `/content/map/`, and its fonts and locale scripts (found by their file name).</summary>
    static readonly Regex InstallPicture = new(@"\A/content/((?:items|loadouts|loading|flags|dogskills|statistics|achievements)/" + PictureRest + @")\z", RegexOptions.ECMAScript),
        TileUrl = new(@"\A/content/map/(v7/tiles/([1-5])/(\d{1,4})/(\d{1,4})\.jpg)\z", RegexOptions.ECMAScript),
        InstallNamed = new(@"\A/static/(?:font/([\w-]+\.(?:otf|ttf|woff))|app/[^/]+/locale/([a-z]{2}_[a-z]{2}\.js))\z", RegexOptions.ECMAScript);

    /// <summary>The bytes the install's archives have for this address, or null. For the static image and map addresses, exact: only files found through the relative path (a basename that exists in several directories, flags 1), so in the URL's directory;
    /// else only the single archived file with that basename (flags 0), which can sit in another directory and be a different picture. With exact false also the game web host's addresses of <see cref="InstallPicture"/>, <see cref="TileUrl"/> and
    /// <see cref="InstallNamed"/>, found either way; the caller asks those after the mirror. Only what the client loads there is answered: an in-game page and its script, a font, a locale script, or an entry whose first bytes are a picture
    /// (<see cref="IsPicture"/>; a map tile is one); any other entry is a miss. Names are looked up in an index read once (<see cref="ArcList.ArchiveIndex"/>), so a name the archives lack reads nothing.</summary>
    public static byte[]? ArchiveFile(JsonObject cfg, string host, string path, bool exact)
    {
        var url = host + path;
        var mapHost = S(cfg, "map_host").ToLowerInvariant();
        string name;
        bool asIs = false, either = false;  // asIs: served whatever its first bytes are; either: found through the path, else by the name
        if (AppPage.Match(path) is { Success: true } page)
        {
            asIs = true;
            if (host != S(cfg, "game_web_host").ToLowerInvariant()) return null;
            name = page.Groups[1].Success ? "webguiv2/index.html" : "webguiv2/dist/main.js";
        }
        else if (PictureUrl.Match(path) is { Success: true } o)  // the kill screen's organ pictures (only the species' own folder, never another species' picture of the same name) and the lodge pages' pictures (each kept once under its name alone: the one archived file of that name is it)
        {
            if (host != S(cfg, "game_web_host").ToLowerInvariant() || (!exact && !o.Groups[1].Value.StartsWith("lodge/", StringComparison.Ordinal))) return null;
            name = "webgui/static/img/" + o.Groups[1].Value;
        }
        else if (url.Contains("static/img")) name = "webgui/" + url[url.IndexOf("static/img", StringComparison.Ordinal)..];
        else if (url.Contains(mapHost)) name = "webgui/static/map" + url[(url.IndexOf(mapHost, StringComparison.Ordinal) + mapHost.Length)..];
        else if (url.Contains("webguiv2/img")) name = url[url.IndexOf("webguiv2/img", StringComparison.Ordinal)..];
        else if (!exact && host == S(cfg, "game_web_host").ToLowerInvariant())
        {
            either = true;
            if (InstallPicture.Match(path) is { Success: true } picture) name = "webgui/static/img/" + picture.Groups[1].Value;
            else if (TileUrl.Match(path) is { Success: true } tile) name = "webgui/static/map/" + tile.Groups[1].Value;
            else if (InstallNamed.Match(path) is { Success: true } file) (name, asIs) = (file.Groups[1].Value + file.Groups[2].Value, true);
            else return null;
        }
        else return null;
        var idx = ArcList.ArchiveIndex(S(cfg, "install_dir"));
        var baseRec = idx.GetValueOrDefault(ArcList.NameHash(name));
        var hit = baseRec != null && (either || (baseRec.Flags == 1) == exact) ? ArcList.Find(name, idx) : null;
        if (hit == null) return null;
        var data = ArcList.ReadEntry(hit);
        return asIs || IsPicture(data) ? data : null;
    }

    /// <summary>Whether the bytes start as a PNG, JPEG, GIF, WebP or ICO file, or as an SVG (its first tag, after a byte-order mark, white space and an `&lt;?xml?>`, comment or doctype prolog, is `&lt;svg`).</summary>
    internal static bool IsPicture(ReadOnlySpan<byte> b)
    {
        if (b is [0x89, 0x50, 0x4E, 0x47, ..] or [0x47, 0x49, 0x46, 0x38, ..] or [0xFF, 0xD8, 0xFF, ..] or [0, 0, 1, 0, ..]  // PNG, GIF, JPEG, ICO
            or [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..]) return true;  // WebP
        if (b is [0xEF, 0xBB, 0xBF, ..]) b = b[3..];
        while (true)
        {
            while (b.Length > 0 && b[0] is (byte)'\t' or (byte)'\n' or (byte)'\r' or (byte)' ') b = b[1..];
            var end = b.StartsWith("<?"u8) ? "?>"u8 : b.StartsWith("<!--"u8) ? "-->"u8 : b.StartsWith("<!"u8) ? ">"u8 : default;
            if (end.IsEmpty || b[..Math.Min(b.Length, 4096)].IndexOf(end) is not (>= 0 and var at)) return b is [(byte)'<', (byte)'s', (byte)'v', (byte)'g', (byte)'\t' or (byte)'\n' or (byte)'\r' or (byte)' ' or (byte)'>' or (byte)'/', ..];
            b = b[(at + end.Length)..];  // the prolog: `<?xml?>`, a comment, a doctype
        }
    }

    public const string NoticeSubject = "UNOFFICIAL SERVER";
    public const string NoticeText = "This is an unofficial server. Your progress is kept on this server only, not on the official servers.";

    /// <summary>Prepend the server's notice to a splash list.</summary>
    public static byte[] SplashWithNotice(byte[] body)
    {
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(body); }
        catch (JsonException) { return body; }
        if (parsed is not JsonArray splashes) return body;
        var notice = splashes.Count > 0 ? (JsonObject)splashes[0]!.DeepClone() : new JsonObject { ["link"] = "", ["image_url"] = "" };  // keeps a replayable image_url/link
        long priority = 0;
        foreach (var s in splashes)
            if (s?["priority"] is { } pr) priority = Math.Max(priority, Py.L(pr));  // ponytail: recorded priorities are ints
        notice["id"] = 0;
        notice["subject"] = NoticeSubject;
        notice["linktext"] = "";
        notice["description"] = NoticeText;
        notice["priority"] = priority + 1;
        notice["start_ts"] = 0;
        notice["end_ts"] = 4102444800L;
        var all = new JsonArray(notice);
        foreach (var s in splashes) all.Add(s?.DeepClone());
        return Py.DumpBytes(all);
    }

    public static List<(string, string)> Cors(Func<string, string?> header)
    {
        static string Or(string? v, string d) => string.IsNullOrEmpty(v) ? d : v;
        return [
            ("Access-Control-Allow-Origin", Or(header("Origin"), "*")),
            ("Access-Control-Allow-Credentials", "true"),
            ("Access-Control-Allow-Methods", "GET, POST, PUT, DELETE, OPTIONS"),
            ("Access-Control-Allow-Headers", Or(header("Access-Control-Request-Headers"), "*")),
        ];
    }

    /// <summary>The user id of the account a new server starts with (the install's connect sample), the one `State.LocalAccount` is; null without a sample.</summary>
    public static long? SampleAccount(JsonObject cfg) =>
        Install.Connect(cfg, Facts.Default, Install.ItemDefinitions(S(cfg, "install_dir"))) is { } connect && JsonNode.Parse(connect)!["account"]?["user_id"] is { } uid ? Py.L(uid) : null;

    /// <summary>The path of one of the operator's data files (`catalogue.json`, `avatars.json`, `challenges.json`, `mission_rules.json`, `mission_areas.json`) in `data_dir`; null without the setting.</summary>
    public static string? DataPath(JsonObject cfg, string name) => cfg["data_dir"] is JsonValue dir ? System.IO.Path.Combine((string)dir!, name) : null;

    /// <summary>One of the operator's reply files in data_dir: the file's bytes, which the game gets unchanged, and its JSON. Both null when the file is absent (`log` then names what runs without it). A file that is not JSON, or is JSON of another shape than its reply's (an object for the catalogue, a list for the others: `null` is none of them), stops the start, named.</summary>
    static (byte[]? Body, JsonNode? Json) DataFile<T>(JsonObject cfg, string name, TextWriter? log, string without) where T : JsonNode
    {
        if (DataPath(cfg, name) is not { } path || !File.Exists(path))
        {
            log?.WriteLine($"{name}: WARNING not found in data_dir, {without}");
            return (null, null);
        }
        var body = File.ReadAllBytes(path);
        try
        {
            var json = JsonNode.Parse(body);
            if (json is not T) throw new InvalidDataException($"{name}: not {(typeof(T) == typeof(JsonObject) ? "a JSON object" : "a JSON list")}");
            log?.WriteLine($"{name}: read from data_dir ({body.Length} bytes)");
            return (body, json);
        }
        catch (JsonException e) { throw new InvalidDataException($"{name}: not JSON: {e.Message}"); }
    }

    /// <summary>The settings a state reads at each use, set from <paramref name="cfg"/>: at the start (<see cref="LoadState"/>) and again by <see cref="GmBonusWatch"/> when the file changes, one code path for both.</summary>
    public static void Configure(State state, JsonObject cfg)
    {
        state.CommunityDivisor = cfg["event_community_divisor"] is { } divisor ? (int)Py.L(divisor) : 20;
        state.OfferedAddons = [.. (cfg["addons"] as JsonArray ?? []).Select(a => (string)a!)];
        state.AllLicenses = (bool?)cfg["all_licenses"] ?? false;
        state.UnlimitedAmmo = (bool?)cfg["unlimited_ammo"] ?? false;
        state.UnlimitedFuel = (bool?)cfg["unlimited_fuel"] ?? false;
        state.RangeSession = (bool?)cfg["range_session"] ?? false;
        state.StartPartMessage = (bool?)cfg["start_part_message"] ?? true;
        state.ClosedValue.Source = (string?)cfg["closed_value_file"];
        state.InventoryCapacity = cfg["default_inventory_capacity"] is { } capacity ? Py.L(capacity) : State.DefaultInventoryCapacity;
        state.AvatarUploads = (string?)cfg["avatar_uploads"];
        state.TrophyFeed = cfg["trophy_feed"] is JsonObject feed ? new((string)feed["webhook"]!, (int)feed["delay_minutes"]!, (int)feed["top"]!, (bool)feed["rare"]!) : null;
        state.PlaytimeSince = cfg["playtime_since"] is { } since ? Py.L(since) : State.DefaultPlaytimeSince;
    }

    /// <summary>Player state on workDir/state.db. What the install and the facts file give (Install, Facts): the connect reply, the locale
    /// labels, the texture names and the populations of every reserve. The operator's data files in `data_dir` (`DataFile`): `catalogue.json` (the application catalogue: species, items, reserves, locations, missions; without it the install's
    /// catalogue, so no missions and no bundles), `avatars.json` (the avatar list), `challenges.json` (the challenge definitions), `mission_rules.json` and `mission_areas.json`. Null when there is no connect
    /// sample in the install. `upkeep` false (an admin command): the start's writing passes are left out (<see cref="State"/>), so the command never holds the write lock the running server's players wait for (#1199). `recount` false: only the hunterscore recount is left out (the serving start runs it itself, <see cref="StartPasses"/>).
    /// `serving`: the server's own start, which also corrects bonus rows of the events log (<see cref="State.CorrectsBonusRows"/>).</summary>
    public static State? LoadState(JsonObject cfg, string workDir, TextWriter? log = null, bool readOnly = false, bool upkeep = true, bool recount = true, bool migrate = true, Facts? facts = null, StartLog? start = null, bool serving = false)
    {
        facts ??= Facts.Default;
        var item = Install.ItemDefinitions(S(cfg, "install_dir"));  // the item definitions the game keeps in its archives: the `parent` chain groups weapon variants into the family that shares one weapon skill
        var connect = Install.Connect(cfg, facts, item);  // what every new account starts from
        var offline = (bool?)cfg["offline_mode"] ?? true;
        if (connect is null) return null;
        var (catalogue, catalogueJson) = DataFile<JsonObject>(cfg, "catalogue.json", log, "the store has the install's items only, and there are no missions, bundles or achievements");
        var (avatarsFile, avatarsJson) = DataFile<JsonArray>(cfg, "avatars.json", log, "there is no avatar list");
        var (challengesFile, challengesJson) = DataFile<JsonArray>(cfg, "challenges.json", log, "there are no challenges");
        // the operator's rules of single objectives: read only with the catalogue, whose missions they name
        var missionRules = catalogue is not null ? DataPath(cfg, State.MissionRulesFile) : null;
        var missionAreas = catalogue is not null ? DataPath(cfg, State.MissionAreasFile) : null;
        var sample = System.IO.Path.Combine(S(cfg, "install_dir"), "game", "json_inventory.json");  // item definitions update 10 sends
        // populations and permitted ammo per reserve: the facts file's
        var ethical = facts.AmmoTable();
        var reserves = new Dictionary<int, byte[]>();
        foreach (var r in facts.Reserves)
            if (facts.ReserveConnect(r, ethical) is { } body) reserves[r] = body;
        start?.Step("game files and data files");
        var state = new State(System.IO.Path.Combine(workDir, "state.db"), connect, $"https://{S(cfg, "game_web_host")}",
            $"https://{S(cfg, "game_web_host")}{ProtocolLiterals.IconPath}",
            catalogueJson is null ? Install.Application(S(cfg, "install_dir"), facts, item) : (JsonObject)catalogueJson, facts.Labels, facts.Textures,
            File.Exists(sample) ? (JsonArray)JsonNode.Parse(File.ReadAllText(sample, Encoding.UTF8))!["infos"]!.DeepClone() : [],
            reserves,
            itemDefs: item,
            facts: facts,
            offline: offline,  // a request no token resolves is the local account's; false on a community server
            avatars: avatarsJson as JsonArray,
            challenges: challengesJson as JsonArray,
            seasonal: SeasonalEvent.Parse(cfg["event"]), missionRules: File.Exists(missionRules) ? State.ReadMissionRules(missionRules) : null,
            spawnNamedAnimals: (bool?)cfg["spawn_named_animals"] ?? false, writeNamedAnimals: !readOnly, upkeep: upkeep, recount: recount, migrate: migrate, startLog: start,
            missionAreas: File.Exists(missionAreas) ? State.ReadMissionAreas(missionAreas) : null)
        {
            CatalogueFile = catalogue, AvatarsFile = avatarsFile, ChallengesFile = challengesFile, Photos = PhotoStores.Open(cfg, workDir),
            Texts = cfg["mission_texts_dir"] is JsonValue texts ? MissionTexts.Load((string)texts!, log) : MissionTexts.None,
            ItemTexts = cfg["item_texts_dir"] is JsonValue items ? ItemTexts.Load((string)items!, log) : ItemTexts.None,
            LocaleSpecies = cfg["mirror_dir"] is JsonValue mirror ? SpeciesNames.Load((string)mirror!, S(cfg, "game_web_host"), log) : SpeciesNames.None,
            AvatarSite = offline ? null : $"https://{S(cfg, "web_host")}", GameDirect = (bool?)cfg["game_direct"] ?? false,
            GameDirectMinLauncher = (string?)cfg["game_direct_min_launcher"] is { } min ? Version.Parse(min) : null, MinLauncher = (string?)cfg["min_launcher"] is { } minHunt ? Version.Parse(minHunt) : null, GameCompression = (bool?)cfg["game_compression"] ?? true, Donation = Donate.Of(cfg),
            RenameCooldownDays = (int?)cfg["rename_cooldown_days"] ?? State.DefaultRenameCooldownDays, ReadRefusePerDay = (int?)cfg["read_refuse_per_day"] ?? 0, CorrectsBonusRows = serving
        };
        Configure(state, cfg);
        if (state.UnknownEventMissions.Length > 0) log?.WriteLine($"facts: WARNING the catalogue lacks, so ignored: {state.UnknownEventMissions}");
        foreach (var line in state.EventMissionLines()) log?.WriteLine(line);
        if (state.JudgesPlaces && !File.Exists(missionAreas)) log?.WriteLine($"{State.MissionAreasFile}: WARNING not found in data_dir, a \"place\" condition is met only where the game says the player entered");
        if (state.UnusedMissionAreas is { Length: > 0 } unused) log?.WriteLine($"{State.MissionAreasFile}: WARNING no harvest, spot or clue objective asks for {string.Join(", ", unused)}: is the name right?");
        if (cfg["session_rules"] is JsonObject sessionRules) state.Guard.Modes = SessionRules.Of(sessionRules);
        if (cfg["harvest_checks"] is JsonObject harvestChecks) state.HarvestRules = new(harvestChecks);
        if (cfg["write_limits"] is JsonObject writeLimits) state.WriteLimits = writeLimits;
        if (state.SpeciesWithoutLocaleName() is { Count: > 0 } unnamed) log?.WriteLine($"species names: the locale scripts do not name {string.Join(", ", unnamed)}: a trophy shot names them in English only");
        foreach (var line in state.LoadHarvestGmBonuses(cfg["harvest_gm_bonus"])) log?.WriteLine(line);
        foreach (var line in state.LoadMissionBonuses(cfg["mission_reward_bonus"])) log?.WriteLine(line);
        // a block the catalogue refuses (an unknown id, ...) is refused alone, whole: the catalogue's own prices apply; its shape was checked with the settings
        try { foreach (var line in state.LoadStoreItems(cfg["store_items"])) log?.WriteLine(line); }
        catch (InvalidDataException bad) { Console.WriteLine($"store_items: not applied, the catalogue's own prices are in force: {bad.Message}"); }
        foreach (var line in state.LoadStoreSales(cfg["store_sales"])) Console.WriteLine(line);
        try { state.LoadStatsMarkers(cfg["stats_markers"]); }
        catch (InvalidDataException bad) { Console.WriteLine($"stats_markers: not applied: {bad.Message}"); }
        // a block the catalogue refuses (an item or a bundle it lacks) is logged and nothing is paid; the refusal is kept on the state so that `admin referral` and `admin bounty` stop with it (they would otherwise say "nothing to pay" and hide the mistake)
        try { state.LoadReferral(cfg["referral"]); }
        catch (InvalidDataException bad) { state.ReferralRefusal = bad.Message; Console.WriteLine($"referral: not applied, the defaults (no reward) are in force: {bad.Message}"); }
        try { state.LoadBugBounty(cfg["bug_bounty"]); }
        catch (InvalidDataException bad) { state.BountyRefusal = bad.Message; Console.WriteLine($"bug_bounty: not applied, nothing is paid: {bad.Message}"); }
        try { state.LoadDailyLinks(cfg["daily_links"]); }
        catch (InvalidDataException bad) { Console.WriteLine($"daily_links: not applied, none are in force: {bad.Message}"); }  // an item the catalogue lacks; the file's shape was checked with the settings
        start?.Step("settings in force");
        state.LoadCompetitions(cfg["competitions"], fill: migrate, again: upkeep);  // a species, coat, reserve or weapon the server does not know stops the start (InvalidDataException); a changed definition refills competition_entries
        start?.Step("competitions");
        if (!upkeep)
            return state;
        state.MigratePhotoNames();  // every server: a photo stored under its old, guessable name gets its token name
        if (!offline) { state.MigrateAvatars(); state.MigrateAvatarGenders(); state.MigrateListedAvatarUrls(); }  // a community server: the pictures its accounts imported before the avatars were served
        start?.Step("picture and avatar names");
        return state;
    }

    public static List<string> BodyKeys(string ctype, byte[] body)
    {
        if (ctype.Contains("x-www-form-urlencoded"))
            return Py.ParseQs(Encoding.UTF8.GetString(body)).Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
        try { return (JsonNode.Parse(body) as JsonObject)?.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList() ?? []; }
        catch (JsonException) { return []; }
    }

    public static List<(string, string)> Json() => [("Content-Type", "application/json")];

    public static List<(string, string)> JsonAnyOrigin() => [("Content-Type", "application/json"), ("Access-Control-Allow-Origin", "*")];

    public static bool Has(byte[]? b) => b is { Length: > 0 };

    /// <summary>The Content-Type the server sends a file of this name or path with (the mirror, the archives); <see cref="CheckHosts"/> reads them by it too.</summary>
    public static string ContentType(string name) => Mime.TryGetContentType(name, out var ct) ? ct : "application/octet-stream";

    /// <summary>The in-game page's Teams tab reads the round timer as a number, but the game answers a record
    /// `{time, running}`; the page then recurses until it fails. Served here, the page's script accepts both forms
    /// (the record's `time`). It also removes what the old site's page sent to third-party services and loaded without need (issue #829): the page's tag manager and analytics ids are emptied, the script's error-reporting init never runs and its 2 s preload of 61 pictures is dropped. Each script rewrite is an exact text replacement; when a text is not found exactly once that rewrite is skipped and one warning is logged. The page's ids are matched by key instead (a page without them is served unchanged, with no warning). The same class adds the lodge page's hide label to a locale script that lacks it and serves its show label as "Show" (<see cref="AddLabels"/>). The script is also served with `Cache-Control: no-cache`, and the page of `/client`
    /// asks for it, and for `client.css` and `libs.css` (whose pictures <see cref="MovePictures"/> moves, #465), under a new `?t=` token (<see cref="Version"/>, changed whenever the served text of one of the three changes), so a copy the game cached before is not used:
    /// Cloudflare answers every `.css` and `.js` file with `Cache-Control: max-age=14400` whatever the server sent (`no-cache` included; `no-store` it keeps), and the game's browser keeps its disk cache between starts. The page also paints less (issue #829: on a weak PC the page is drawn on the CPU and stuttered on hover, click and scroll): the lodge's items (about 200, each with a large picture) are not painted while scrolled out of view (<see cref="PaintFix"/>).</summary>
    internal static class TimerFix
    {
        static readonly Regex Script = new(@"\A/static/app/[^/]+/client\.js\z", RegexOptions.ECMAScript);
        static readonly Regex Token = new(@"(/(?:client\.js|(?:client|libs)\.css))(\?t=[\w.-]*)?", RegexOptions.ECMAScript);
        public const string Version = "page14";
        static readonly Regex TrackerIds = new(@"(""google_(?:tag_manager|analytics)_id""\s*:\s*)""[^""]*""", RegexOptions.ECMAScript);
        // the script's 2 s picture preload and its error-reporting init (skipped on localhost only)
        public static readonly (string From, string To)[] Trackers =
            [("setTimeout(function(){a.load(\"/content/client-preload-images.json\")},2e3),", ""),
             ("\"localhost\"!==window.location.hostname&&e.init({dsn:", "false&&e.init({dsn:")];
        // the two places the script fills the Teams model's timer: the first read of the page and the refresh
        public static readonly (string From, string To)[] Reads =
            [("timer:e[4]", "timer:function(t){return t&&typeof t==\"object\"?t.time:t}(e[4])"),
             ("timer:e[2]", "timer:function(t){return t&&typeof t==\"object\"?t.time:t}(e[2])")];
        /// <summary>The script passes every string of an API reply through a rewrite (`a.replace(/^.*\/(avatar\/256\/…|uploads\/…)([?#].*)?$/i, "https://<the original's avatar host>/uploads/$1$2")`, then `/uploads/uploads/thumb/242x242` to `/uploads`), so every avatar
        /// address with `/avatar/256/` or `/uploads/` in it, this server's `<game host>/media/avatar/256/<id>.png` too, was sent to the original's avatar host before the page used it (#1132). The server's replies already hold the right address
        /// of each picture (<see cref="Game.OwnAvatars"/>), so the rewrite is removed: the string stays as it is. Matched by pattern (the variable's name is minified, the host is not written here); not found exactly once: skipped, one warning.</summary>
        static readonly Regex AvatarRewrite = new(@"(\w)\.replace\(/\^\.\*\\/\(avatar\\/256\\/\[\^\?#\]\+\|uploads\\/\[\^\?#\]\+\)\(\[\?#\]\.\*\)\?\$/i,""https://[\w.-]+/uploads/\$1\$2""\)\.replace\(""/uploads/uploads/thumb/242x242"",""/uploads""\)", RegexOptions.ECMAScript);
        /// <summary>The in-game missions panel's writes (Activate, Activate All, the favourite toggle, the automatic-activation and filter switches) call the page's API helper with no token and no auth mode, so it sends none and the
        /// server answers token expired (the list call passes `oauth_access_token`, so it loaded). Each of the six calls (empty options, no token of its own) is given the helper's own `authMode:"required"` option: the helper then waits
        /// for the game's token and sends it as `Authorization: Bearer`, which the server already accepts.</summary>
        static readonly Regex MissionWrite = new(@"\br\.v1\(""POST"",""/v1/mission/(activate|activate_all_available|update_favourite|update_automatic_activation|update_activate_only_favourite|update_hide_completed_favourite)"",(\{(?:(?!oauth_access_token)[^{}])*\}),\{\}\)", RegexOptions.ECMAScript);
        /// <summary>The inventory page's two loadout saves (the save icon and the rename/colour dialog) call the page's API helper with no options, so it sends no token and the server answers token expired (#814; the list call passes
        /// an auth mode of its own, so it loads). Each is given `authMode:"required"`, as the missions writes are. Only a save with no options matches, so a second pass changes nothing.</summary>
        static readonly Regex LoadoutSave = new(@"([\w$]+)\.v1\(""PUT"",""/game/user/loadout/""\+([^,]+),(\{name:[^{}]*\})\)", RegexOptions.ECMAScript);
        /// <summary>The missions panel opens a mission pack (`toggleSet`), a mission (`toggleDetails`) and, when the route names a pack id, that pack (`l.find(".set-missions").toggle()`) by showing a hidden list, and changes nothing on the row, so the arrow in front of it (`icon-caret-right`) never turned. Each now also toggles the class `hr-open` on its row, which <see cref="ClientStyle"/> turns the arrow by. The Packs, Active and Available headlines already swap their own caret class.</summary>
        static readonly (string From, string To)[] Rows =
            [("toggleSet:function(){c(\".set-missions\",this.$el).toggle()}", "toggleSet:function(){c(\".set-missions\",this.$el).toggle(),c(\".set-row\",this.$el).first().toggleClass(\"hr-open\")}"),
             ("toggleDetails:function(){c(\".mission-details\",this.$el).toggle()}", "toggleDetails:function(){c(\".mission-details\",this.$el).toggle(),c(\".mission-row\",this.$el).first().toggleClass(\"hr-open\")}"),
             ("l.find(\".set-missions\").toggle()", "l.find(\".set-missions\").toggle(),l.find(\".set-row\").toggleClass(\"hr-open\")")];
        /// <summary>The confirm-kill page enables its Taxidermize button for an ethical score (`score >= 0`, the game's `ethical`). A harvest that counts for the member who shot the animal is not the harvester's to taxidermize (#1042),
        /// and nothing of what the game hands the page tells it apart, so the page asks the server (`GET /v1/harvest/screen` with the player's token, <see cref="State.HarvestScreenOwn"/>): the button stays disabled until the answer,
        /// and is enabled unless the answer is `taxidermy: false` (a failed call enables it, as before; the purchase itself is refused for a harvest that is not the player's). The same answer fills the screen's notes (#1441), under the Reward and
        /// for every harvest, an unethical one too: `credited_to` gives "Shot by {name}: the reward goes to him." (the screen shows the reward the shooter was paid), `bonus` gives "Harvest bonus x2: Thanksgiving weekend" (no name: "Harvest bonus x2");
        /// the texts are the page's locale keys <c>hr_shot_by</c>, <c>hr_harvest_bonus_named</c> and <c>hr_harvest_bonus</c> (<see cref="Labelled"/>), read by the module's own localization function (<see cref="Localization"/>; English when it is not found or
        /// the script has no such key). The notes are `.hr-note` rows of `#confirm-kill-score`, which each answer clears first (the game pushes the score twice), and carry text only (`textContent`). A failed call, or the expired-token reply, shows none.
        /// Matched by pattern (the script's minified names differ between versions); not found exactly once: skipped, one warning.</summary>
        static readonly Regex Taxidermy = new(@"(\w)\.ethical\?(\w)\(!0,\1\):\2\(!1\)", RegexOptions.ECMAScript);
        static readonly Regex Localization = new(@"([\w$]+)=\w+\(""localization""\),[\w$]+=\w+\(""confirmkill/confirmkill_main""\)", RegexOptions.ECMAScript);
        const string AskTaxidermy = "(@G@(!1),Promise.resolve(@B@.getAccessToken()).then(function(t){return fetch(\"/v1/harvest/screen\",{headers:{Authorization:\"Bearer \"+t},cache:\"no-store\"})})"
            + ".then(function(r){return r.json()}).then(function(x){x&&x.taxidermy===false||!@E@.ethical||@G@(!0,@E@);" + ScreenNotes + "},function(){@E@.ethical&&@G@(!0,@E@)}))";
        /// <summary>The notes of <see cref="AskTaxidermy"/>, for the answer `x` and the localization function `@L@` (`null` when the module's was not found). Plain ES5 and ASCII.</summary>
        const string ScreenNotes = "!function(L){var b=document.getElementById(\"confirm-kill-score\");if(!b||!x)return;"
            + "[].forEach.call(b.querySelectorAll(\".hr-note\"),function(q){q.remove()});"
            + "function T(k,d,o){var s=L&&L(k);return(s&&!/^\\[/.test(s)?s:d).replace(/\\{(\\w+)\\}/g,function(m,w){return o[w]===undefined?m:o[w]})}"
            + "function A(s){var q=document.createElement(\"div\");q.className=\"hr-note\";q.style.cssText=\"font-size:14px;margin-top:6px;text-align:center\";q.textContent=s;b.appendChild(q)}"
            + "if(x.credited_to)A(T(\"hr_shot_by\",\"Shot by {name}: the reward goes to him.\",{name:x.credited_to}));"
            + "var k=x.bonus;if(k&&k.multiplier)A(k.name?T(\"hr_harvest_bonus_named\",\"Harvest bonus x{multiplier}: {name}\",{multiplier:String(k.multiplier),name:k.name}):T(\"hr_harvest_bonus\",\"Harvest bonus x{multiplier}\",{multiplier:String(k.multiplier)}))}(@L@)";
        /// <summary>The game now pushes the confirm-kill score a second time, when the page has finished loading (the launcher's patch, so a score that arrived before the page could take it is not lost, #1287), and the page binds the Taxidermize click with `.click(...)` and no unbind each time it enables the button, so two pushes opened two purchase dialogs
        /// per click. The click is unbound before it is bound (`$("#onClickTaxidermize").unbind("click").click(...)`). Matched by pattern (the script's minified names differ between versions); not found exactly once: skipped, one warning.</summary>
        static readonly Regex TaxidermyClick = new(@"([\w$]+)\(""#onClickTaxidermize""\)\.click\(", RegexOptions.ECMAScript);

        /// <summary>The script with the Taxidermize question (<see cref="AskTaxidermy"/>) asked with the token of the game object <paramref name="bridge"/>; null when the button's enabling is not found exactly once.</summary>
        internal static string? AskAboutScreen(string script, string bridge)
        {
            if (Taxidermy.Matches(script).Count != 1) return null;
            var words = Localization.Match(script) is { Success: true } loc ? loc.Groups[1].Value : "null";
            return Taxidermy.Replace(script, m => AskTaxidermy.Replace("@B@", bridge).Replace("@E@", m.Groups[1].Value).Replace("@G@", m.Groups[2].Value).Replace("@L@", words));
        }

        /// <summary>The script with the click unbound before it is bound (<see cref="TaxidermyClick"/>); null when it is not found exactly once.</summary>
        internal static string? UnbindTaxidermize(string script) =>
            TaxidermyClick.Matches(script).Count == 1 ? TaxidermyClick.Replace(script, "$1(\"#onClickTaxidermize\").unbind(\"click\").click(") : null;

        /// <summary>For a scenery carcass (one that was placed in the level, not shot) the game has no score: it keeps the text "No score: 0.0. CSS: 0.0", never pushed to the page, and script 3.0.81 shows "You can continue to play" after 45 s and 3.0.62 keeps its spinner (the maintainer's decision, #1287: that stays for a score that never comes).
        /// The game's second push (see <see cref="TaxidermyClick"/>) would send that text, and the page would show it as a score with a reward. The page's `setConfirmKillScore` therefore ignores a push whose score is exactly that text, which keeps its spinner and, in 3.0.81, its 45 s timer as before. An ordinary harvest with no score (a doe: the text "No score. CSS: 0.0") is a different text and is shown as before.
        /// Matched by pattern; not found exactly once: skipped, one warning.</summary>
        static readonly Regex ScoreFromGame = new(@"([\w$]+\.setConfirmKillScore=function\((\w)\)\{\2=JSON\.parse\(\2\);)", RegexOptions.ECMAScript);
        static int warnedRows, warnedTrackers, warned, warnedApp, warnedFrame, warnedPage, warnedTaxidermy, warnedClick, warnedScore, warnedAvatars, warnedLodgeTabs, warnedReserveBox;
        /// <summary>A click on a tab of the in-game tab bar (`#client-tabs`: Main, Inventory, Missions, Map, Options...; the page's `.tab-row`) saved the item slots to the server and, when the server had answered, to the game (`hunter.updateInventory`), but the bar's own delegated click handler (`history.stop()`, `location.hash = <tab>`, `location.reload()`) ran at the same time and reloaded the page before the answer came: the server kept the new slots, the game kept its old copy, and the next opening of the inventory showed the old gear and sent it back on its close (#1678). The first version cancelled the link and navigated by `href` itself, which the bar's reload still beat (the real-game test failed).
        /// The link's handler now stops the click before it reaches the bar's handler, keeps the tab's name, and does the bar's own navigation (`Backbone.history.stop()`, the hash, a reload) when the sync is done, also when it fails (the error is still reported as before), or after 5 s, so a stuck request cannot trap the player in the inventory. Clicks made while a sync is pending share it and its one navigation (a later click only changes the tab). The bar marks no tab as active (the page's `active` class and its cancelling handler belong to an older tab row that this page does not have), so a click on the tab of the page already shown saves and reloads it, as it did before. Exact text, found exactly once, else skipped with one warning; the close, Esc and save button paths are not touched.</summary>
        public static readonly (string From, string To)[] InventoryTabs =
            [(".tab-row a\").click(function(e){L.updateServerPositions().then(function(){return L.updateClientPositions()}).catch(function(e){X(\"TAB_SYNC_FAILED\",\"Failed to sync inventory before tab navigation.\",e)})})",
              ".tab-row a\").click(function(e){var h=N(this).attr(\"href\").split(\"#\")[1];e.preventDefault(),e.stopPropagation(),L.hrGo=h,L.hrSync||(L.hrSync=Promise.race([L.updateServerPositions().then(function(){return L.updateClientPositions()}).catch(function(e){X(\"TAB_SYNC_FAILED\",\"Failed to sync inventory before tab navigation.\",e)}),new Promise(function(e){setTimeout(e,5e3)})]).then(function(){var g=L.hrGo;L.hrSync=null,M.history.stop(),window.location.hash=g,window.location.reload()}))})")];
        static int warnedInventoryTabs;
        static readonly string OthersTabs = """
            hrOthers:function(tok){try{var self=this,hd={headers:{Authorization:"Bearer "+tok}},types={},seq=0,run=self.hrRun=(self.hrRun||0)+1;
            function type(l){var k=l.lodge_engine_id;return types[k]||(types[k]=r.v1("GET","/gameengine/trophylodge/lodge/"+k,null,hd).then(function(a){return r.contentPath+"/lodge/lodges/"+a.image_url}))}
            Promise.resolve(§.isHost()).then(function(host){return host||r.v1("GET","/game/user/lodge_join",null,hd).then(function(a){return!!a&&a.lodge_join===!0},function(){return!1})}).then(function(ok){if(!ok)return;
            return Promise.all([§.getLocalPlayerGuid(),§.getPlayerList(),r.v1("POST","/Me/friends",{oauth_access_token:tok},hd).catch(function(){return null})]).then(function(x){
            var me=String(x[0]),pl=d("hr_players_lodges"),tabs=[[d("hun_webgui_trophy_lodge_my_lodges"),null],
            [/^\[/.test(pl)?"Players Lodges":pl,(x[1]||[]).filter(function(p){return p.user_id&&String(p.user_id)!==me}).map(function(p){return{id:p.user_id,name:p.name}})],
            [d("hun_webgui_trophy_lodge_friends_lodges"),((x[2]||{}).friends||[]).map(function(f){return{id:f.id,name:f.handle}})]].filter(function(t,i){return!i||t[1].length});
            if(run!==self.hrRun)return;self.$(".hr-others").remove();self.$(".lodge-select__list").css("max-height","").show();if(tabs.length<2)return;
            var own=self.$(".lodge-select__list").css("max-height","calc(100% - 130px)"),bar=o("<div>").addClass("hr-others").css("margin-bottom","15px"),
            people=o("<div>").addClass("hr-others").css("margin-bottom","15px"),theirs=o("<div>").addClass("hr-others").css({"max-height":"calc(100% - 180px)",overflow:"auto"});
            function show(u){var mine=++seq;theirs.empty();r.v1("GET","/game/user/"+u.id+"/lodges",null,hd).then(function(ls){ls=(ls||[]).filter(function(l){return!l.locked});
            return Promise.all(ls.map(function(l){return type(l)})).then(function(imgs){if(mine!==seq)return;theirs.empty();
            if(!ls.length){var t=d("hun_webgui_trophy_lodge_selector_no_lodges_other");return theirs.text((/^\[/.test(t)?"{name} doesn't own any lodges yet.":t).replace("{name}",function(){return u.name}))}
            var box=o("<div>").attr("data-owner",u.id).appendTo(theirs);
            ls.forEach(function(l,k){o("<div>").addClass("lodge-select__item").append(o("<img>").addClass("lodge-select__image").attr({src:imgs[k],alt:""}),
            o("<button>").addClass("btn btn-ui lodge-select__open").attr({"data-lodge-id":l.id,"data-lodge-name":l.name,"data-locked":"false"}).text(l.name)).appendTo(box)})})
            }).catch(function(){if(mine===seq)theirs.text(d("hun_web_gui_error"))})}
            function pick(i){seq++;own.toggle(!i);people.toggle(!!i).empty();theirs.toggle(!!i).empty();
            bar.children().each(function(j,b){o(b).toggleClass("active",j===i)});
            if(i)tabs[i][1].forEach(function(u){o("<button>").addClass("btn btn-ui").css({"margin-right":"8px","margin-bottom":"8px"}).text(u.name).on("click",function(){o(this).addClass("active").siblings().removeClass("active");show(u)}).appendTo(people)})}
            tabs.forEach(function(t,i){o("<button>").addClass("btn btn-ui").css("margin-right","8px").text(t[0]).on("click",function(){pick(i)}).appendTo(bar)});
            own.before(bar,people,theirs);pick(0)})}).catch(function(x){console.warn(x)})}catch(x){console.warn(x)}},
            """.Replace("§", ProtocolLiterals.PageBridge);
        /// <summary>The lodge door's selection page (`client/lodge_select`) lists only the player's own lodges; the game's builds before the update of 28 October opened a page with a Players and a Friends tab too (#1311). For the host of a game
        /// (and in single player), a bar of tabs is added above the list: My lodges, Players Lodges (the other players of the game) (`getPlayerList`) and the player's friends (`Me/friends`); a tab lists the people, and a person's click lists his unlocked lodges
        /// (`GET /game/user/&lt;id&gt;/lodges`, which the server answers only for a player of the same game or a friend, [Lodges](docs/server/lodges.md#lodges-and-trophy-visibility)), each with the lodge's picture and name and nothing to edit; the chosen tab and the chosen person are marked with the page's `active` class. A click on such a lodge
        /// asks the game to load it with its owner's id instead of the player's own (`loadLodge(owner, lodge)`). A joining player's game loads a lodge only with the launcher's patch (`lodge_join` of his join, answered by `GET /v1/game/user/lodge_join`), so he gets the tabs only when the server says so. Three exact replacements,
        /// all or none: not found exactly once each (the script changed): skipped, one warning.
        /// Known fault left: in a joiner's game without the launcher's patches a click even on his own lodge takes a place on the host and pins the shared position (#1311); `lodge_join` only keeps that game away from other players'
        /// lodges, which it cannot load. The tabs in a single-player game are only render-checked, never tried in a real one.</summary>
        public static readonly (string From, string To)[] LodgeTabs =
            [("this.$(\".lodge-select__loading\").remove(),e.n=6;break;", "this.$(\".lodge-select__loading\").remove(),this.hrOthers(i),e.n=6;break;"),
             ("renderLodge:function(e){return this.itemTemplate(", OthersTabs + "renderLodge:function(e){return this.itemTemplate("),
             ($"e.n=1,{ProtocolLiterals.PageBridge}.getLocalPlayerGuid();case 1:return i=e.v,console.log(\"lodge=\"", $"e.n=1,{ProtocolLiterals.PageBridge}.getLocalPlayerGuid();case 1:return i=o(t.currentTarget).closest(\"[data-owner]\").data(\"owner\")||e.v,console.log(\"lodge=\"")];

        /// <summary>The trophy lodge editor builds its server addresses from the game's built-in domain (`api.`, `apiv2.` and `static.` names the player's PC does not send here); rewritten, each is this host's own origin, where `/v1/...` and `/static/...` are answered. Its frame page replaces the script tag by <see cref="FrameScript"/>, which loads the script under a new `?t=` token once the game's bridge is ready for it.
        /// The previous build's script is covered too: a direct host with such a prefix (`api.play.&lt;domain&gt;`) is a name no certificate covers, so without the rewrite the editor fails only in a direct start.</summary>
        static readonly Regex AppScript = new(@"\A/dist/main\.js\z", RegexOptions.ECMAScript), AppFrame = new(@"\A/static/app/[^/]+/webgui/index\.html\z", RegexOptions.ECMAScript);
        public static readonly (string From, string To)[] AppUrls =
            [("'https://api.' + getObj().getServer() + '/v1'", "window.location.origin + '/v1'"),
             ("'https://apiv2.' + getObj().getServer()", "window.location.origin + '/v1'"),
             ("'https://static.' + getObj().getServer()", "window.location.origin")];
        /// <summary>The picture addresses of the lodge editor and of the item pictures the script builds: the current build looks for `/static/img/...` in a folder of the game's install, which does not hold them, and never asks the network, so they are asked for under `/content/` instead. The one on a fixed host (the gun racks' icons) has no address builder.</summary>
        static readonly Regex FixedPictureHost = new(@"'https://static\.[\w.-]+/static/img/(?=lodge/)", RegexOptions.ECMAScript), PictureDir = new(@"/static/img/(?=lodge/|items/)", RegexOptions.ECMAScript);
        /// <summary>The dragged picture (a `position: fixed` element) is placed at the mouse's position divided by 0.9, the zoom the editor's own style puts on its container; <see cref="FrameScript"/> sets that zoom to 1, so the picture would show 11% further right and down than the mouse. The division is dropped (the mouse's position as it is: the fixed element is not scaled by any zoom, the map's own being cancelled for it by the frame style). The drop is not affected: it reads the mouse and the targets' rectangles.</summary>
        static readonly Regex DragGhost = new(@"(offset\.[xy]) / 0\.9\b", RegexOptions.ECMAScript);
        // The page's reads of the lodge lists carry no token, but the routes here need the player's (an unlisted account's own lodges included), and the page calls the game's
        // functions (`window.hunter`) as if each answered at once, while in this build each answers with a promise (the locale then fails on `.split`, a label on `.replace`, and the page stays empty).
        // Before the script runs, the frame page therefore: wraps `fetch` so each request to this origin that has no token gets the game's own (asked at each call; a missing or failing bridge only skips it);
        // when `getLocale()` answers with a promise, waits for the answers the page reads at once (`getServer`, `getActiveLodgeId`, `getHostPlayerGuid`, `getLocalPlayerGuid`, `isStaff`, `isSinglePlayer`,
        // `getInventory`, `getLocale`; one that fails is not kept) and for the locale script of that language, then replaces `window.hunter` by a proxy of the game's object whose kept answers are returned at once,
        // whose `getLocalizedString` reads the locale script (the label key without its brackets, the key itself when unknown, as the game does) and whose other members pass on to the game (functions bound to
        // it, returning its promise; `getAuthToken` too: the page wraps it in a promise); only then, or after 8 seconds, is the script added. A build whose `getLocale()` answers at once gets the script as it was.
        // The game's page asks the frame to go to the editor's route (`setURL`) when the frame has loaded, which can be before the script is added: `setURL` is therefore defined at once, keeps the route, and the script's own is called with it when the script has loaded.
        // ponytail: the inventory is read once, when the page loads; the editor's later refreshes of it show that list.
        // The page's other calls (`getSelectedPlatformId`, the mounted and unmounted trophy deltas, `getWeaponPlatformTypeID`, `selectTrophyMount`, `selectWeaponMount`: the trophy and weapon menus' own routes;
        // `getLoggedInUserID`, `confirmBuy`: only when the page sits in the website) are not on the game's object and not made up here.
        // The editor's own style zooms its container to 0.9, and in this build the tooltips (`position: fixed`, placed from the icon's measured position) then land scaled on the icon they belong to: it loses the pointer and the tooltip closes at once. The zoom is cancelled for the three containers that have it (the editor's and the two menus'), under the names of both scripts the server may send (the mirror's and the install's); a name the script does not have changes nothing; the container is sized in screen height, so it still fits.
        // The page's body gets the dark background the game's other pages have (their colour and gradient, without the texture picture); the editor's page layout draws its own full-window container in `#000` over the body (one class name in the mirror's script, another in the install's), so that container's background is removed, under both names and with the body in the selector so it wins over the script's own style, which is added later.
        // The panel (the layout's box, 762 px wide in the script's own style, 962 px for one layout, with its own height) fills the window instead: its container keeps a margin of 2% of the smaller side, the panel is the window's width up to 80rem and at most its height (it scrolls inside when a very small window still does not hold it), the editor's container takes the height of its content, the left column floats and the right one (the map) takes the width that is left, and the lists' and the style picture's heights follow the window (`--l`, `--h`, set by the script below). The map is the lodge's picture with the slots placed on it in pixels, so it cannot be resized by its own style: the second script gives its container `zoom` so it fits the width of the right column and the height that is left under it (no bigger than 1.6 times), at load, on resize, whenever the editor draws something and whenever the panel or the column changes size (a font or a picture that arrives late); the tooltips and the drag picture, `position: fixed` inside that container, get the inverse zoom so they stay where the icon's measured position puts them. These selectors are the names of both scripts (the mirror's and the install's), as above.
        // The panel is shared by the other in-game pages (lodge selection, trophy and weapon menus, bait sites), whose own boxes keep their sizes, so only the panel that holds the editor's container gets the class `fit` (set by the second script) and with it the window-sized rules. ponytail: the script's 120 px floor for a list's height and its 4 px margin are fixed amounts; a rem-based floor if a window ever gets that small.
        // The in-game page (`/client`) holds the frame in `#main`, which is as high as the body, below the tab bar, so its lower end was cut off: <see cref="ClientStyle"/> makes the body a column of the tab bar and `#main`.
        /// <summary>`{"se_sv":"sv_se",…}` for the pages' scripts: the game's `getLocale()` answers its launch language in lower case, spelled its way (<see cref="GameTokens.GameSpellings"/>).</summary>
        static readonly string ScriptSpellings = System.Text.Json.JsonSerializer.Serialize(GameTokens.GameSpellings.ToDictionary(s => s.Game.ToLowerInvariant(), s => s.Ours.ToLowerInvariant()));
        /// <summary>A locale script asked for by the game's spelling.</summary>
        static readonly Regex GameLocale = new($@"(?<=\A/static/app/[^/]+/locale/)({string.Join('|', GameTokens.GameSpellings.Select(s => s.Game))})(?=\.js\z)", RegexOptions.IgnoreCase);
        /// <summary>The request with the locale script's name as the mirror has it.</summary>
        public static Req OurLocale(Req r)
        {
            var path = GameLocale.Replace(r.Path, m => GameTokens.Ours(m.Value).ToLowerInvariant());
            return path == r.Path ? r : r with { Path = path };
        }
        static readonly string FrameScript = """
<style>._2nkM,._2m_7,._1bAk,.XHcy,._3Y-A,._35mG{zoom:1}html,body{min-height:100%}body{background:#050505 linear-gradient(rgba(40,41,43,.65),rgba(7,5,12,.3))}body .OjlL,body ._15Yq{background:none;box-sizing:border-box;padding:2vmin}body .TfqS.fit,body ._1P0L.fit{box-sizing:border-box;width:100%;max-width:80rem;max-height:100%;overflow:auto}body .TfqS ._2nkM,body ._1P0L .XHcy{height:auto}body .TfqS ._3xhJ,body ._1P0L .Ati2{float:left}body .TfqS ._1fOv,body ._1P0L ._1K2e{display:block;overflow:hidden;width:auto;text-align:center}body .TfqS ._1nmh,body ._1P0L ._3JtD{height:auto;max-height:var(--l,60vh)}body ._3RH1,body ._2Lkx{width:auto;max-width:100%;max-height:var(--h,60vh);margin:0 auto}body ._2JVh,body ._3eN0{text-align:start}body ._2JVh ._2Ubp,body ._2JVh .w3T7,body ._3eN0 ._30FN,body ._3eN0 ._1UXP{zoom:calc(1/var(--z,1))}</style><script>(function(){var n=window.hunter,f=window.fetch,g=0,L="",u,z=function(x){u=x;};window.setURL=z;
function go(){if(g)return;g=1;var s=document.createElement("script");s.src="/dist/main.js?t=urls2"+(/^(?!en)[a-z]{2}_/i.test(L)?"&lang="+L+"&app="+location.pathname.split("/")[3]:"");s.onload=function(){if(u!==undefined&&window.setURL!==z)window.setURL(u);};document.body.appendChild(s);}
if(f)window.fetch=function(r,o){var s=this,u;try{u=typeof r==="string"?r:r.url;}catch(e){}
var d=function(){return f.call(s,r,o);};if(typeof u!=="string"||!(u.indexOf(location.origin+"/")===0||(u.charAt(0)==="/"&&u.charAt(1)!=="/")))return d();
return Promise.resolve().then(function(){return window.hunter.getAuthToken();}).then(function(t){try{if(t){if(typeof r==="string"){o=o||{};var h=new Headers(o.headers||{});if(!h.has("Authorization"))h.set("Authorization","Bearer "+t);o.headers=h;}else if(!r.headers.has("Authorization"))r.headers.set("Authorization","Bearer "+t);}}catch(e){}return d();},d);};
var v;try{v=n.getLocale();}catch(e){}if(typeof v==="string")L=v;if(!v||typeof v.then!=="function")return go();
var keep=["getServer","getActiveLodgeId","getHostPlayerGuid","getLocalPlayerGuid","isStaff","isSinglePlayer","getInventory"],c={},S={},H=Object.prototype.hasOwnProperty;
function w(){window.hunter=new Proxy(Object.create(n),{get:function(t,k){if(k==="getLocalizedString")return function(l){var s=String(l).slice(1,-1);return H.call(S,s)?S[s]:l;};if(H.call(c,k))return function(){return c[k];};var x=n[k];return typeof x==="function"?x.bind(n):x;}});}
setTimeout(function(){w();go();},8000);
Promise.all(keep.map(function(k){return Promise.resolve().then(function(){return n[k]();}).then(function(x){c[k]=x;},function(){});}).concat(v.then(function(l){l=GAME_SPELLINGS[String(l).toLowerCase()]||l;c.getLocale=L=l;return new Promise(function(ok){window.hunterSetLocale=function(o){S=o;};var s=document.createElement("script");s.src=location.pathname.replace(/webgui\/[^\/]*$/,"locale/")+encodeURIComponent(l)+".js";s.onload=s.onerror=ok;document.head.appendChild(s);});}).then(null,function(){}))).then(function(){
w();}).then(go,go);})();</script><script>(function(){var q=0,cs=getComputedStyle,n=function(e,k){return parseFloat(cs(e)[k])||0},f=function(){q=0;var p=document.querySelector(".TfqS,._1P0L");if(!p||!p.querySelector("._2nkM,.XHcy"))return;p.classList.add("fit");var b=n(p,"paddingBottom")+n(p.parentNode,"paddingBottom")+4,a=function(e){return Math.max(120,innerHeight-e.getBoundingClientRect().top-p.scrollTop-b)},r=p.querySelector("._1fOv,._1K2e"),l=p.querySelector("._1nmh,._3JtD"),i=p.querySelector('img[src*="lodge/layouts/"]'),m=i&&i.parentNode;if(l)p.style.setProperty("--l",a(l)+"px");if(!r)return;if(ro){ro.observe(p);ro.observe(r);}p.style.setProperty("--h",a(r)+"px");if(!m)return;m.style.zoom=1;var nh=m.offsetHeight,mw=m.offsetWidth+n(m,"marginLeft");if(!nh||!mw)return;var s=Math.max(.3,Math.min(m.parentNode.clientWidth/mw,(a(r)-r.offsetHeight+nh)/nh,1.6));m.style.zoom=s;m.style.setProperty("--z",s);},g=function(){q||(q=requestAnimationFrame(f));},ro=window.ResizeObserver&&new ResizeObserver(g);addEventListener("resize",g);addEventListener("load",g,true);new MutationObserver(g).observe(document,{childList:true,subtree:true});g();})();</script>
""".Replace("GAME_SPELLINGS", ScriptSpellings);
        const string AppScriptTag = "<script src=\"/dist/main.js\"></script>";
        static readonly (string From, string To)[] AppFrameSrc = [(AppScriptTag, FrameScript + DragFix)];
        /// <summary>The in-game page's missions and lodge editor pages, whose boxes are fixed in the page's own style (the missions page's 940 px wide, 800 px high with its own scrollbar and an empty rest under it; the editor's frame cut off below, see <see cref="FrameScript"/>): the body is a column of the tab bar and `#main`, which takes the rest of the height, and the missions page's box takes the width up to 75rem and all the height, its list scrolling inside it. The filters' labels (half the width of their row in the page's own style, so a control only wrapped under its label while the box was narrow) are always above their control, except the checkbox's. The rules name the body's id (set by the page's script) and are as specific as the page's own, so they win over it, and no other page is touched. The arrow before a mission pack or a mission (`.set-row`, `.mission-row`) turns 90° while its row has the class `hr-open`, which the rewrite of the page's script (<see cref="Rows"/>) sets as the row opens.</summary>
        internal const string ClientStyle = "<style>html body#lodge_edit,html body#client_missions_page{display:flex;flex-direction:column}html body#lodge_edit .tab-bar,html body#client_missions_page .tab-bar{flex:none}html body#lodge_edit #main,html body#client_missions_page #main{flex:1 1 0;min-height:0;height:auto}html body#client_missions_page #main #page_container{box-sizing:border-box;width:100%;height:100%}html body#client_missions_page #main #page_body{box-sizing:border-box;width:100%;max-width:75rem;height:100%;margin:0 auto;display:flex;flex-direction:column}html body#client_missions_page #main #page_body #ajax_content{flex:1 1 0;min-height:0;max-height:none}html body#client_missions_page .mission-filters-form fieldset label:not([for=\"hide-completed\"]){display:block;width:auto}html body#client_missions_page .set-row.hr-open .state-icon-container i,html body#client_missions_page .mission-row.hr-open .state-icon-container i{display:inline-block;transform:rotate(90deg)}</style></head>";
        /// <summary>After capturing a key the game calls `game.updateKeybinding(...)` or `game.overrideKeybinding(...)` on the in-game page, which only defines them on `window.ewcallback` (set later by the page's own script), so
        /// the options page never saw the key and never saved. The script defines both on `window.game` (an existing `game` and any member already set is kept) and forwards every argument to `window.ewcallback` when the call is made. The launcher's key binding patch covers all four kinds of calls, this script only the key picked in the options; it stays until the patch is proven.</summary>
        internal const string KeybindingScript = "<script>(function(){var g=window.game||(window.game={});['updateKeybinding','overrideKeybinding'].forEach(function(n){if(g[n]===undefined)g[n]=function(){var c=window.ewcallback;if(c&&typeof c[n]==='function')return c[n].apply(c,arguments)}})})()</script>";
        /// <summary>The body with each text replaced; null (and one warning) when a text is not found exactly once.</summary>
        static string? ReplaceOnce(string text, (string From, string To)[] edits, ref int warnedFlag, string what)
        {
            foreach (var (from, to) in edits)
            {
                if (text.IndexOf(from, StringComparison.Ordinal) is var at && (at < 0 || text.IndexOf(from, at + 1, StringComparison.Ordinal) >= 0))
                {
                    if (Interlocked.Exchange(ref warnedFlag, 1) == 0)
                        Console.Error.WriteLine($"warning: {what} was not found; that rewrite is skipped");
                    return null;
                }
                text = text.Replace(from, to, StringComparison.Ordinal);
            }
            return text;
        }

        /// <summary>Less to paint on the in-game page (issue #829): `content-visibility:auto` on the lodge's items (`#lodge-main-view .inventory-item`) skips painting the ones scrolled out of view. The rule is on the item itself, not on its tile: the page empties and refills the view's container, so the tiles end up under another element and are smaller than their content, but the item has its own size, and the hover info and the drag picture are clones appended to `body`, so the rule's clipping does not reach them.</summary>
        internal const string PaintFix = "<style>#lodge-main-view .inventory-item{content-visibility:auto}</style>";
        /// <summary>The lodge inventory's carry grids (the player's backpack, the dog's, the vehicle's: `.backpack-view` in `.inventory-bottom`) grow with their rows, and the strip's container (`.backpack-view-container`, `overflow:hidden`, as high as the strip) clips them, so a full backpack's last rows could not be reached (#1039). Each grid now scrolls vertically when it has more rows than fit, and its drop target (`.backpack-slot`, the box inside it) is as tall as its rows, so a drop on the lower rows still lands.</summary>
        internal const string CarryFix = "<style>.inventory-bottom .backpack-view-container>.backpack-view{overflow-y:auto}.inventory-bottom .backpack-view-container>.backpack-view>.backpack-slot{align-self:flex-start;min-height:100%}</style>";
        /// <summary>A vertical scrollbar's slider can be dragged (#1958): the game reports every mouse move without the held button, so its browser ends the drag at once. A press on the slider therefore follows the mouse itself until the button is released; a press elsewhere on the bar stays the browser's own click. The slider's place is the browser's arithmetic for the pages' styled bar, measured in the game: an end button of 15 at each end (invisible in that style), and between them a slider in proportion to what is shown, 50 at least (the style's height); a box with no room to move such a slider starts nothing. Every press ends an older drag first, as a release outside the window is never reported. `/client` and the lodge editor's frame get the script once each.</summary>
        internal const string DragFix = "<script>(function(){var d=null,up=function(){d=null};"
            + "addEventListener('mousedown',function(e){d=null;var t=e.target,root=t===document.documentElement,r=root?null:t.getBoundingClientRect(),h=t.clientHeight;"
            + "if(e.button||t.scrollHeight<=h||e.clientX<(root?0:r.left+t.clientLeft)+t.clientWidth)return;"
            + "var l=h-30,m=Math.max(50,Math.round(h*l/t.scrollHeight)),k=(t.scrollHeight-h)/(l-m),y=e.clientY-(root?0:r.top+t.clientTop)-15-t.scrollTop/k;"
            + "if(l>m&&y>=0&&y<m)d={t:t,y:e.clientY,top:t.scrollTop,k:k}},true);"
            + "addEventListener('mousemove',function(e){if(d)d.t.scrollTop=d.top+(e.clientY-d.y)*d.k},true);addEventListener('mouseup',up,true);addEventListener('blur',up)})()</script>";
        /// <summary>The in-game page's texts follow `locale` of its local storage (`jStorage`) when nothing configures one: the page's own configuration sets `getTranslation.locale`, but the page's script then replaces that whole entry (`requirejs.config` of RequireJS 2.1.2 merges `config` one level deep: `{getTranslation: {env: "local"}}` drops `locale` and `localePath`), so the stored value, else the browser's language, decides, and never the game's own (`getLocale()`): a game that started in French showed English texts (#1320). This head script writes the game's language into that entry before the page's scripts load (<see cref="FirstLoad"/> holds the start's `#loading` page's scripts for `window.hrReady`, 2 s at most; an answer that comes later writes nothing; a menu page, opened later in the same run of the game, whose language is fixed, finds it stored). The game answers in lower case (`fr_fr`); the code written is the list's own, in the case the page's configuration and catalogue cache use (`fr_FR`), so that a stored locale never equals the game's raw answer (the Missions page skips refetching its catalogue when it does). Only a code the page has a text file for is written (<see cref="GameTokens.PageLanguages"/>), whatever the case of the answer.</summary>
        static readonly string LocaleSeed = "<script>" + LocaleSeedBody + "</script>";
        static string LocaleSeedBody => "(function(){var L=" + System.Text.Json.JsonSerializer.Serialize(GameTokens.PageLanguages) + ",late=0,d,t=new Promise(function(r){d=r;setTimeout(function(){late=1;r()},2000)});window.hrReady=t;"
            + "var S=" + ScriptSpellings + ";function pick(c){if(typeof c!==\"string\")return;c=c.toLowerCase();c=S[c]||c;for(var i=0;i<L.length;i++)if(L[i].toLowerCase()===c)return L[i]}"
            + "try{Promise.resolve(window.hunter&&window.hunter.getLocale&&window.hunter.getLocale()).then(function(c){c=pick(c);if(late||!c)return;var o={};try{o=JSON.parse(localStorage.getItem(\"jStorage\")||\"{}\")||{}}catch(e){}o.locale=c;localStorage.setItem(\"hrLocale\",c);localStorage.setItem(\"jStorage\",JSON.stringify(o))}).catch(function(){}).then(d)}catch(e){d()}})()";
        static readonly (string From, string To)[] ClientPageSrc = [("</head>", LocaleSeed + KeybindingScript + PaintFix + CarryFix + DragFix + ClientStyle)];
        /// <summary>The in-game page (`/client`) loaded Roboto 400 from Google Fonts (`css?family=Roboto`, with `dns-prefetch` links to Google's two hosts) and the lodge editor's frame page the family in 300, 400, 500 and 700 and the italic 400, 500 and 700, so the game told Google, and its DNS, that a player is playing (#1132). The in-game page's three links are removed: its own `client.css` declares the Roboto 400 that wins over Google's face, so the link was never used. The frame page's link is replaced by a style with the server's own Roboto
        /// (<see cref="GameAssets.RobotoFaces"/>: the same faces, weights and `unicode-range` subsets as Google's CSS for that link, from files of the server). Each page's texts must be found exactly once, else it keeps its Google links and one warning is logged.</summary>
        static readonly string RobotoRange = "<style>" + GameAssets.RobotoFaces + "</style>";
        static readonly (string From, string To)[] ClientFontsSrc =
            [("<link rel=\"dns-prefetch\" href=\"//fonts.googleapis.com\">", ""), ("<link rel=\"dns-prefetch\" href=\"//fonts.gstatic.com\">", ""),
             ("<link href='https://fonts.googleapis.com/css?family=Roboto' rel='stylesheet' type='text/css'>", "")];
        static readonly (string From, string To)[] FrameFontsSrc =
            [("<link rel=\"stylesheet\" href=\"https://fonts.googleapis.com/css?family=Roboto:300,400,400italic,500,500italic,700,700italic\">", RobotoRange)];
        /// <summary>The frame page also links Leaflet 0.7.1's style sheet (the map) from a public CDN, `//cdnjs.cloudflare.com/ajax/libs/leaflet/0.7.1/leaflet.css`, a third party that is told a player is in the lodge editor; the server's own copy (<see cref="GameAssets.LeafletCss"/>, with its two pictures beside it) is linked instead, by the same exact replacement, one warning when the link is not found once.</summary>
        static readonly (string From, string To)[] FrameLeafletSrc = [("<link rel=\"stylesheet\" href=\"//cdnjs.cloudflare.com/ajax/libs/leaflet/0.7.1/leaflet.css\" />", "<link rel=\"stylesheet\" href=\"" + GameAssets.LeafletCss + "\" />")];
        static int warnedClientFonts, warnedFrameFonts, warnedFrameLeaflet;
        /// <summary>The in-game page's style sheets (`client.css`, `libs.css`) name pictures under `static/img` (the outline of each empty inventory slot, the character outlines, 32 places in `client.css` of 3.0.81), which the current build's browser takes from the
        /// game's install and never from the network (#465), so they were missing. Each `url(...)` whose address, resolved against the sheet's own path (quoted or not; `/static/img/...`, `//host/static/img/...`, `https://host/static/img/...`, `../../img/...`), is a picture under `/static/img/` becomes
        /// <see cref="PictureAlias"/> + the path below it (query kept), a path the server answers from the mirror (<see cref="Game.PictureMirror"/>). Any other address, data URIs included, stays. `client.css` also gets <see cref="ClothingBarRule"/> at its end. A changed sheet is served with `Cache-Control: no-cache` like the page and its script.</summary>
        static readonly Regex Sheet = new(@"\A/static/app/[^/]+/(?:client|libs)\.css\z", RegexOptions.ECMAScript), SheetUrl = new(@"url\(\s*([""']?)(?!data:)([^)""'\s]+)\1\s*\)", RegexOptions.ECMAScript | RegexOptions.IgnoreCase),
            PictureTail = new(@"\A" + PictureRest + @"\z", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);
        /// <summary>The bar with the backpack and capacity boxes is 200 px high and lies over the lower part of the equipment panel. The Clothing tab hides the boxes but not the bar, which then takes the clicks meant for the empty shoe slot and the lower part of the empty legs slot (#2593).</summary>
        const string ClothingBarRule = "\n.client .equipment-view-container[data-current-view=\"clothing\"] .inventory-bottom{display:none}\n";
        const string StaticImg = "/static/img/";
        static readonly Uri SheetBase = new("https://sheet/static/app/x/client.css");  // the sheets all sit one folder below /static/app/, so the base's depth is theirs

        static Reply MovePictures(Reply reply, string tail)
        {
            var was = Encoding.Latin1.GetString(reply.Body);  // Latin1 keeps every byte of the rest of a file as it was
            var moved = SheetUrl.Replace(was, m =>
                Uri.TryCreate(SheetBase, m.Groups[2].Value, out var u) && u.Scheme is "http" or "https" && u.AbsolutePath.StartsWith(StaticImg, StringComparison.Ordinal) && PictureTail.IsMatch(u.AbsolutePath[StaticImg.Length..])
                    ? $"url({m.Groups[1].Value}{PictureAlias}{u.AbsolutePath[StaticImg.Length..]}{u.Query}{u.Fragment}{m.Groups[1].Value})" : m.Value);
            return moved == was && tail == "" ? reply : NoCache(reply, Encoding.Latin1.GetBytes(moved + tail));
        }
        public static Reply Apply(Req r, Reply reply, PageTexts pages, State? state)
        {
            if (reply.Status != 200 || r.Method != "GET") return reply;
            if (r.Path == "/client")
            {
                var was = Encoding.Latin1.GetString(reply.Body);
                var page = TrackerIds.Replace(Token.Replace(was, "$1?t=" + Version), "$1\"\"");
                if (ReplaceOnce(page, ClientPageSrc, ref warnedPage, "the in-game page's head") is { } styled)
                    page = state is null ? styled : styled.Insert(styled.IndexOf(LocaleSeed, StringComparison.Ordinal) + LocaleSeed.Length, state.ReserveListScript());  // after the script whose promise it waits for
                if (ReplaceOnce(page, ClientFontsSrc, ref warnedClientFonts, "the in-game page's Google Fonts links") is { } fonted) page = fonted;
                return page == was ? reply : NoCache(reply, Encoding.Latin1.GetBytes(page));
            }
            if (Locale.IsMatch(r.Path)) return AddLabels(r.Path, reply, pages);  // no-cache too, so a copy cached before is not used
            if (Sheet.IsMatch(r.Path)) return MovePictures(reply, r.Path.EndsWith("/client.css", StringComparison.Ordinal) ? ClothingBarRule : "");
            // Latin1 keeps every byte of the rest of a file as it was
            if (AppScript.IsMatch(r.Path) && ReplaceOnce(Encoding.Latin1.GetString(reply.Body), AppUrls, ref warnedApp, "the lodge editor's server addresses") is { } app)
                return NoCache(reply, Encoding.Latin1.GetBytes(DragGhost.Replace(PictureDir.Replace(FixedPictureHost.Replace(app, "'/content/"), "/content/"), "$1")));
            if (AppFrame.IsMatch(r.Path))
            {
                var text = Encoding.Latin1.GetString(reply.Body);
                var frame = ReplaceOnce(text, AppFrameSrc, ref warnedFrame, "the lodge editor's script tag") ?? text;
                frame = ReplaceOnce(frame, FrameFontsSrc, ref warnedFrameFonts, "the lodge editor frame's Google Fonts link") ?? frame;
                frame = ReplaceOnce(frame, FrameLeafletSrc, ref warnedFrameLeaflet, "the lodge editor frame's Leaflet style sheet link") ?? frame;
                return frame == text ? reply : NoCache(reply, Encoding.Latin1.GetBytes(frame));
            }
            if (!Script.IsMatch(r.Path)) return reply;
            var src = Encoding.Latin1.GetString(reply.Body);
            var t = ReplaceOnce(src, Trackers, ref warnedTrackers, "the in-game page's picture preload or error reporting") ?? src;
            var rows = ReplaceOnce(t, Rows, ref warnedRows, "the in-game missions panel's pack and mission rows") ?? t;
            rows = ReplaceOnce(rows, LodgeTabs, ref warnedLodgeTabs, "the lodge door page's tabs") ?? rows;
            rows = ReplaceOnce(rows, InventoryTabs, ref warnedInventoryTabs, "the inventory page's tab links") ?? rows;
            rows = ReplaceOnce(rows, ReserveBox.Edits, ref warnedReserveBox, "the missions page's reserve filter") ?? rows;
            var script = MissionWrite.Replace(ReplaceOnce(rows, Reads, ref warned, "the in-game page's round timer read") ?? rows, "r.v1(\"POST\",\"/v1/mission/$1\",$2,{authMode:\"required\"})");
            script = LoadoutSave.Replace(script, "$1.v1(\"PUT\",\"/game/user/loadout/\"+$2,$3,{authMode:\"required\"})");
            if (AskAboutScreen(script, ProtocolLiterals.PageBridge) is { } asking) script = asking;
            else if (Interlocked.Exchange(ref warnedTaxidermy, 1) == 0)
                Console.Error.WriteLine("warning: the confirm-kill page's Taxidermize button was not found; that rewrite is skipped");
            if (UnbindTaxidermize(script) is { } unbound) script = unbound;
            else if (Interlocked.Exchange(ref warnedClick, 1) == 0)
                Console.Error.WriteLine("warning: the confirm-kill page's Taxidermize click was not found; that rewrite is skipped");
            if (ScoreFromGame.Matches(script).Count == 1)
                script = ScoreFromGame.Replace(script, "$1if($2.score===\"No score: 0.0. CSS: 0.0\")return;");
            else if (Interlocked.Exchange(ref warnedScore, 1) == 0)
                Console.Error.WriteLine("warning: the confirm-kill page's score push was not found; that rewrite is skipped");
            if (AvatarRewrite.Matches(script).Count == 1)
                script = AvatarRewrite.Replace(script, "$1");
            else if (Interlocked.Exchange(ref warnedAvatars, 1) == 0)
                Console.Error.WriteLine("warning: the in-game page's rewrite of avatar addresses was not found; that rewrite is skipped");
            return script == src ? reply : NoCache(reply, Encoding.Latin1.GetBytes(script));
        }

        static readonly Regex Locale = new(@"\A/static/app/[^/]+/locale/([a-z_]+)\.js\z", RegexOptions.ECMAScript);
        const string HideKey = "\"hun_web_gui_hide\"", PlayersKey = "\"hr_players_lodges\"", NoLodgesKey = "\"hun_webgui_trophy_lodge_selector_no_lodges_other\"", Opening = "hunterSetLocale({";
        /// <summary>The confirm-kill page's notes (#1441, <see cref="Taxidermy"/>): the locale keys the script lacks and their English texts; the operator's translations come through <see cref="PageTexts"/> like every other text.</summary>
        static readonly (string Key, string English)[] ConfirmKillNotes =
            [("\"hr_shot_by\"", "Shot by {name}: the reward goes to him."), ("\"hr_harvest_bonus\"", "Harvest bonus x{multiplier}"), ("\"hr_harvest_bonus_named\"", "Harvest bonus x{multiplier}: {name}")];

        /// <summary>The door page's Players tab label (#1311), "Players Lodges" beside the game's "Friends Lodges": the game's locale scripts have no such text, so each is served with it, by the script's language (the file name); an unknown language gets the English.
        /// Built from each language's own words for players (`cli_players`) and for the friends' lodges label. A language whose game texts for "My Lodges" and "Friends Lodges" are English (Czech, Danish, Dutch, Romanian, Slovenian, Turkish) has none here, so its bar is not mixed: it gets the English. The page falls back to the English too when the label comes back as the bracketed key (a locale script cached before it was served).</summary>
        static readonly Dictionary<string, string> PlayersLodges = new()
        {
            ["de_de"] = "Lodges von Spielern", ["en_us"] = "Players Lodges", ["es_es"] = "Salones de Trofeos de Jugadores",
            ["fi_fi"] = "Pelaajien majat", ["fr_fr"] = "Les loges des joueurs", ["hu_hu"] = "J\u00e1t\u00e9kosok Tr\u00f3feacsarnokai", ["it_it"] = "Logge dei Giocatori", ["nb_no"] = "Spilleres Trof\u00e9hytter",
            ["pl_pl"] = "Sale Trofeum graczy", ["pt_br"] = "Sal\u00e3o de Trof\u00e9us de Jogadores", ["pt_pt"] = "Cabana de jogadores",
            ["ru_ru"] = "\u0417\u0430\u043b\u044b \u0438\u0433\u0440\u043e\u043a\u043e\u0432", ["sv_se"] = "Spelares stugor",
        };

        /// <summary>The keys the page uses that the install's locale scripts lack, with this server's English texts: the rank titles (the facts file's rank rows) and a few labels. A script from the install gets each it lacks
        /// (<see cref="PageTexts.Fill"/>), so no label shows as its key.</summary>
        static readonly (string Key, string English)[] InstallLabels =
        [
            .. Facts.Default.Ranks.Select(r => ($"rank-{r.Id}-title", r.Title)),
            ("rank-category-1-title", "Animals"), ("rank-category-2-title", "Weapons"), ("rank-category-3-title", "Collectables"),
            ("auth_required_feed_message", "You need to sign in to open that page, so you are on the feed."),
            ("hun_web_gui_trophies_available", "Available"), ("hun_web_gui_trophies_other_lodges", "Other lodges"), ("hun_web_gui_trophies_hidden", "Hidden"),
            ("profile_ranks", "Ranks"),
            ("hun_web_gui_error", "Something went wrong."), ("hr_loading", "Loading..."),
        ];

        static readonly Regex ShowEntry = new(@"(""hun_web_gui_show"":\s*)""(?:[^""\\]|\\.)*""", RegexOptions.CultureInvariant);

        /// <summary>The lodge page's show button label (#1554) is "Show" in every script: the original's text for it, in every language, is "Hide/Show Lodge in Multiplayer" (cut off on the button), and the page uses the key only for a hidden lodge. The operator's text for the language comes after (<see cref="PageTexts.Merge"/> replaces the English "Show"). The same string when the script has no such entry.
        /// A page-texts folder made before #1554 can still hold a `hun_web_gui_show` that translates "Hide/Show ..." (cs, da, nl, ro, tr): it is served again and `todo` does not list it. Put the word for "Show" there, or delete it.</summary>
        internal static string ShowFixed(string text) => ShowEntry.Replace(text, "$1\"Show\"");

        /// <summary>The lodge selection page labels its hide button, its Players tab and the empty list of another player's lodges (#1495, `{name}` is his handle), and the confirm-kill page its notes (<see cref="ConfirmKillNotes"/>), with keys the locale scripts lack (it then shows the key itself): add them to a script that wraps its labels the usual way and does not have them
        /// (the hide label and the empty list's in English, the players label in the script's language, see <see cref="PlayersLodges"/>); else serve the script unchanged.</summary>
        internal static string Labelled(string code, string text)
        {
            if (!text.StartsWith(Opening, StringComparison.Ordinal)) return text;
            var add = new StringBuilder();
            if (!text.Contains(HideKey, StringComparison.Ordinal)) add.Append(HideKey).Append(": \"Hide\",");
            if (!text.Contains(PlayersKey, StringComparison.Ordinal))
                add.Append(PlayersKey).Append(": \"").Append(string.Concat(PlayersLodges.GetValueOrDefault(code, "Players Lodges").Select(c => c < 127 ? c.ToString() : $"\\u{(int)c:x4}"))).Append("\",");  // as a JavaScript escape: the script is Latin-1 bytes
            if (!text.Contains(NoLodgesKey, StringComparison.Ordinal)) add.Append(NoLodgesKey).Append(": \"{name} doesn't own any lodges yet.\",");
            foreach (var (key, english) in ConfirmKillNotes)
                if (!text.Contains(key, StringComparison.Ordinal)) add.Append(key).Append(": \"").Append(english).Append("\",");
            ReserveBox.Label(code, text, add);
            return add.Length == 0 ? text : Opening + "\n" + add + text[Opening.Length..];
        }

        /// <summary>The script with the operator's page texts for the language (<see cref="PageTexts.Merge"/>: where the original left English, or has none), then those labels. A script from the install is first repaired (<see cref="PageTexts.Repaired"/>) and gets <see cref="InstallLabels"/> last.</summary>
        static Reply AddLabels(string path, Reply reply, PageTexts pages)
        {
            var code = Locale.Match(path).Groups[1].Value;
            var installed = reply.Source == "archive";
            var served = pages.Serve(code, reply.Body, body =>
            {
                var text = Encoding.Latin1.GetString(body);
                var labelled = Labelled(code, pages.Merge(code, ShowFixed(installed ? PageTexts.Repaired(text) : text)));
                if (installed) labelled = pages.Fill(code, labelled, InstallLabels);
                return ReferenceEquals(labelled, text) ? null : Encoding.Latin1.GetBytes(labelled);
            });
            return served is null ? reply : NoCache(reply, served);
        }

        static Reply NoCache(Reply reply, byte[] body) =>
            new(reply.Status, [.. reply.Headers.Where(h => !h.Name.Equals("Cache-Control", StringComparison.OrdinalIgnoreCase)), ("Cache-Control", "no-cache")], body, "patch");
    }

    /// <summary>The game hosts, the player state and the routing every game request falls back
    /// to. GameApi's endpoints answer what the player state owns and hand everything else to Fallback.</summary>
    public sealed class Game
    {
        volatile JsonObject cfg;
        /// <summary>The settings in force, swapped whole by <see cref="GmBonusWatch"/> when the file changes (never changed in place): read it at the time of use, not once. Setting it tells <see cref="Reloaded"/>.</summary>
        public JsonObject Cfg
        {
            get => cfg;
            set { cfg = value; Reloaded?.Invoke(value); }
        }
        /// <summary>What was built from the settings at the start (the upload limits, the start page's Discord link) and reads the new ones when they change.</summary>
        public event Action<JsonObject>? Reloaded;
        public readonly State? State;
        public readonly string MirrorDir;
        /// <summary>Web: our website's domain (sign-in, account pages). GameWeb: the game's own web host, where all of the current build's traffic arrives.</summary>
        public readonly string Gs, Apiv2, Api, Web, GameWeb, Signup;
        public readonly HashSet<string> Sinks;
        /// <summary>The crash host (one of the sinks): its reports are kept per account (<see cref="CrashReports"/>), not in telemetry.jsonl.</summary>
        public readonly string CrashHost;
        /// <summary>The game's credentials; null without player state.</summary>
        public readonly GameTokens? Tokens;
        /// <summary>The operator's words for the in-game pages' locale scripts (docs/server.md, Page texts); none unless set.</summary>
        public PageTexts PageTexts { get; set; } = PageTexts.None;
        /// <summary>The install's previous in-game page (<see cref="PreviousPage"/>), read at its first use; null when the archives lack it.</summary>
        public readonly Lazy<PreviousPage?> Previous;

        public Game(JsonObject cfg, State? state, string mirrorDir)
        {
            (this.cfg, State, MirrorDir) = (cfg, state, mirrorDir);
            Gs = S(cfg, "gameserver_host").ToLowerInvariant();
            Apiv2 = S(cfg, "apiv2_host").ToLowerInvariant();
            Api = S(cfg, "api_host").ToLowerInvariant();
            Web = S(cfg, "web_host").ToLowerInvariant();
            GameWeb = S(cfg, "game_web_host").ToLowerInvariant();
            Sinks = SinkHosts(cfg);
            CrashHost = S(cfg, "crash_host").ToLowerInvariant();
            Signup = S(cfg, "signup_host").ToLowerInvariant();
            Tokens = state is null ? null : new GameTokens(state.Store, S(cfg, "game_web_host"));
            Previous = new(() => (string?)this.cfg["install_dir"] is { } install ? PreviousPage.Load(install, Console.Out) : null);
            avatarHost = Encoding.ASCII.GetBytes(S(cfg, "avatar_host").ToLowerInvariant());
            avatarLinks = new($@"https?:(?<sl>\\?/\\?/){DirectHost.Whole(S(cfg, "avatar_host"))}(?<end>\\?/)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        }

        readonly byte[] avatarHost;
        readonly Regex avatarLinks;

        /// <summary>Is the (lower-case ASCII) host in the body, whatever its case? A byte search, no copy, so a reply without it costs next to nothing.</summary>
        static bool ContainsIgnoreCase(ReadOnlySpan<byte> body, byte[] lower)
        {
            for (var at = 0; at <= body.Length - lower.Length;)
            {
                var i = body[at..].IndexOfAny(lower[0], (byte)char.ToUpperInvariant((char)lower[0]));
                if (i < 0) return false;
                at += i;
                if (at + lower.Length <= body.Length && System.Text.Ascii.EqualsIgnoreCase(body.Slice(at, lower.Length), lower)) return true;
                at++;
            }
            return false;
        }

        /// <summary>The links of a JSON reply to the original's avatar host (`avatar_host`: `https://&lt;host&gt;/…` or `http://`, also JSON-escaped; the scheme is required, so a protocol-relative address, `wss://` and a typed text stay) are this server's own: `https://&lt;game_web_host&gt;/media/avatar/…`, the rest of the address as it was. What the game
        /// and its pages show of the other players (boards, friends, the multiplayer list, a profile, a conversation) holds such links where a player's picture, or a data file, names the original's host, which the publisher may switch off and which
        /// is told that a player plays. The pictures are answered here (<see cref="AvatarPicture"/>). A reply without the host is returned as it is, the same instance.
        /// Known gap, decided: `photo_host` links in the challenge pictures of `challenges.json` are not rewritten (the publisher's own pictures, no player's).</summary>
        public Reply OwnAvatars(Reply reply)
        {
            if (avatarHost.Length == 0 || reply.Body.Length == 0 || !ContainsIgnoreCase(reply.Body, avatarHost) || DirectHost.ContentType(reply.Headers) is not { } type || !type.Contains("json", StringComparison.OrdinalIgnoreCase))
                return reply;
            var text = Encoding.Latin1.GetString(reply.Body);  // Latin1 keeps every other byte as it was
            var swapped = avatarLinks.Replace(text, m => $"https:{m.Groups["sl"].Value}{GameWeb}{m.Groups["end"].Value}media{m.Groups["end"].Value}avatar{m.Groups["end"].Value}");
            return ReferenceEquals(swapped, text) ? reply : reply with { Body = Encoding.Latin1.GetBytes(swapped) };
        }

        /// <summary>The reply a state handler builds on: the empty reply of the endpoint's shape (<see cref="EmptyReplies"/>); null for an endpoint the table does not list.</summary>
        public Reply? Base(Req r) =>
            EmptyReplies.Find(this, r) is { } rule ? new(rule.Status, JsonAnyOrigin(), Encoding.UTF8.GetBytes(rule.Empty), "empty") : null;

        /// <summary>An award's picture on the game web host, `/content/trophies/&lt;file&gt;.png` (<see cref="Facts.TrophyPicturePath"/>, the address <see cref="Facts.FixTrophyPicture"/> gives a restored row and the event prize row has): the file is in the static host's folder of the mirror.</summary>
        static readonly Regex TrophyPictureUrl = new(@"\A/content/trophies/([A-Za-z0-9][A-Za-z0-9_]{0,79}\.png)\z", RegexOptions.ECMAScript);

        /// <summary>The kill screen's organ pictures and the lodge pictures (the lodge editor's own too), when the archive lacks one, and the award pictures: the static host's folder of the mirror. The in-game page's style-sheet pictures moved by <see cref="TimerFix"/>
        /// (<see cref="PictureAlias"/> + the path below `static/img/`, #465) and the loader picture the page's script asks for (`/content/ajax-loader2.gif`, #449) are `static/img/<path>` of the game web host's folder, else the static host's.</summary>
        Reply? PictureMirror(Req r)
        {
            if (r.Host != GameWeb) return null;
            var staticHost = S(Cfg, "static_host").ToLowerInvariant();
            if (SheetStatic(r) is { } path)
                return MirrorReply(MirrorPath(MirrorDir, GameWeb, path)) ?? MirrorReply(MirrorPath(MirrorDir, staticHost, path));
            return PictureUrl.Match(r.Path) is { Success: true } m ? MirrorReply(MirrorPath(MirrorDir, staticHost, "/static/img/" + m.Groups[1].Value))
                : TrophyPictureUrl.Match(r.Path) is { Success: true } t ? MirrorReply(MirrorPath(MirrorDir, staticHost, "/static/img/trophies/" + t.Groups[1].Value)) : null;
        }

        static readonly Regex SheetPicture = new(@"\A/content/(?:img/(" + PictureRest + @")|(ajax-loader2\.gif))\z", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);

        /// <summary>The `static/img/` address a moved style-sheet picture or the loader picture stands for (<see cref="PictureAlias"/>), on the game web host; null for any other request. The archives and the mirror are asked for that address.</summary>
        string? SheetStatic(Req r) =>
            r.Host == GameWeb && SheetPicture.Match(r.Path) is { Success: true } s ? "/static/img/" + s.Groups[1].Value + s.Groups[2].Value : null;

        /// <summary>The game web host asks for map tiles under /content/map/; its own folder holds only some, so a tile inside the zoom's grid (2^z per side) is read from the map host's folder.</summary>
        string? MapTile(Req r)
        {
            if (r.Host != GameWeb || TileUrl.Match(r.Path) is not { Success: true } m) return null;
            var side = 1 << int.Parse(m.Groups[2].Value);
            return int.Parse(m.Groups[3].Value) < side && int.Parse(m.Groups[4].Value) < side
                ? MirrorPath(MirrorDir, S(Cfg, "map_host").ToLowerInvariant(), "/" + m.Groups[1].Value) : null;
        }

        /// <summary>The pictures of the avatar host as they are asked on the game web host (`/media/avatar/…`): a listed avatar's `256/&lt;id&gt;.png` (group 1), the grey avatar `256/avatar_grey.jpg` (2), an uploaded avatar's thumbnail `uploads/thumb/242x242/&lt;uid&gt;.jpg` (3). The avatar host's own paths are these under `/media/avatar`.</summary>
        static readonly Regex AvatarPath = new(@"\A/media/avatar/(?:256/(?:([1-9]\d{0,17})\.png|(avatar_grey)\.jpg)|uploads/thumb/242x242/([1-9]\d{0,17})\.jpg)\z", RegexOptions.ECMAScript);

        /// <summary>The picture of one of the avatar host's addresses, on the game web host (`/media/avatar/…`) and on the avatar host (the same path without that prefix): a listed avatar, `256/&lt;id&gt;.png`
        /// (the operator's `avatar-&lt;id&gt;.png` in `images_dir`, else the stock copy `avatars/256/&lt;id&gt;.png` there; only an id of the list or the notice sender's, <see cref="State.SenderAvatar"/>), the grey avatar `256/avatar_grey.jpg`
        /// (the stock copy `avatars/256/avatar_grey.jpg`, else the avatar host's copy in the mirror), or an uploaded avatar, `uploads/thumb/242x242/&lt;uid&gt;.jpg` (the operator's saved copy `&lt;avatar_uploads_dir&gt;/242/&lt;uid&gt;.jpg`, else the mirror's copy; a JPEG). Where no file
        /// is found the picture is the default avatar's. The names are digits or fixed, so the path never leaves the folder; null for anything else, or no picture at all.</summary>
        (byte[] Body, string Type)? AvatarPicture(Req r)
        {
            if (State is null || Cfg["images_dir"]?.GetValue<string>() is not { } dir) return null;
            var host = S(Cfg, "avatar_host").ToLowerInvariant();
            var path = r.Host == GameWeb ? r.Path : r.Host == host ? "/media/avatar" + r.Path : null;
            if (path is null || AvatarPath.Match(path) is not { Success: true } m) return null;
            string Own(string id) => System.IO.Path.Combine(dir, $"avatar-{id}.png");
            string Stock(string id) => System.IO.Path.Combine(dir, "avatars", "256", $"{id}.png");
            var fallback = State.DefaultAvatar.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string?[] wanted;
            if (m.Groups[1].Success)
            {
                if (long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) is var num && num != State.SenderAvatar && !State.AvatarIds.Contains(num)) return null;
                wanted = [Own(m.Groups[1].Value), Stock(m.Groups[1].Value)];
            }
            else if (m.Groups[2].Success) wanted = [System.IO.Path.Combine(dir, "avatars", "256", "avatar_grey.jpg"), MirrorPath(MirrorDir, host, "/256/avatar_grey.jpg")];
            else wanted = [Cfg["avatar_uploads_dir"]?.GetValue<string>() is { } saved ? System.IO.Path.Combine(saved, "242", m.Groups[3].Value + ".jpg") : null,
                           MirrorPath(MirrorDir, host, $"/uploads/thumb/242x242/{m.Groups[3].Value}.jpg")];  // the operator's saved copy, else the avatar host's copy in the mirror
            string?[] chain = [.. wanted, Own(fallback), Stock(fallback)];
            foreach (var file in chain)
            {
                if (file is null || !File.Exists(file)) continue;
                var jpeg = file.EndsWith(".jpg", StringComparison.Ordinal);
                byte[] body;
                try { body = File.ReadAllBytes(file); }  // opened once: the check and the reply read the same bytes
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }  // the server may not read it
                if (!jpeg || PictureLinks.IsJpeg(body)) return (body, jpeg ? "image/jpeg" : "image/png");
            }
            return null;
        }

        /// <summary>Everything the player state does not answer, in order: archive file pinned to the URL's directory, mirror (each of its places in turn until one has a file that may go out, <see cref="MayServe"/>), archive file found by basename,
        /// else on a community server the empty reply of a per-player endpoint (<see cref="EmptyReplies"/>), else a miss. The in-game page's files are added after its load on a `#loading` page and before its load ends on the menus, and a no-cache reply can be answered 304 (<see cref="FirstLoad"/>). Which page `/client` is: <see cref="ClientPages"/>.</summary>
        public Reply Fallback(Req r)
        {
            r = TimerFix.OurLocale(r);
            return ClientPages.Serve(this, r, AsAFile) ?? FirstLoad.Apply(r, AsAFile(r));
        }

        /// <summary>The reply for a file, with the server's changes of the page's files (<see cref="TimerFix"/>).</summary>
        Reply AsAFile(Req r) => TimerFix.Apply(r, NoStoreMiss(Served(r)), PageTexts, State);

        /// <summary>A miss may be answered later (a picture the server learns to serve), so the client must not keep it in its disk cache.</summary>
        static Reply NoStoreMiss(Reply reply) =>
            reply.Source == "miss" ? reply with { Headers = [.. reply.Headers, ("Cache-Control", "no-store")] } : reply;

        Reply Served(Req r)
        {
            if (State is { } state && state.FoldOrganPath(r.Path) is var folded && folded != r.Path) r = r with { Path = folded };  // a client-side species' kill screen picture is its base species'
            var get = r.Method is "GET" or "HEAD";
            var archived = SheetStatic(r) ?? r.Path;  // a moved picture is looked up in the archives as the `static/img/` address it was
            var data = get ? ArchiveFile(Cfg, r.Host, archived, exact: true) : null;
            if (data != null) return new(200, [("Content-Type", ContentType(r.Path))], data, "archive");
            if (get)
            {
                if (AvatarPicture(r) is { } avatar) return new(200, [("Content-Type", avatar.Type)], avatar.Body, "image");
                if (r.Host == GameWeb && GameAssets.Find(r.Path) is { } font) return new(200, [("Content-Type", font.Type), ("Cache-Control", "public, max-age=604800")], font.Body, "font");
                if ((MirrorReply(MirrorPath(MirrorDir, r.Host, r.Path)) ?? MirrorReply(MapTile(r)) ?? PictureMirror(r)) is { } mirrored) return mirrored;
                data = ArchiveFile(Cfg, r.Host, archived, exact: false);
                if (data != null) return new(200, [("Content-Type", ContentType(r.Path))], data, "archive");
                if (r.Host == GameWeb && archived == GameAssets.PawIcon) return new(200, [("Content-Type", "image/png")], GameAssets.Paw, "image");
            }
            if (State is { Online: true } && r.Method != "OPTIONS" && EmptyReplies.Find(this, r) is { } rule)
            {
                List<(string, string)> headers = [("Content-Type", rule.ContentType), .. rule.Host == "apiv2" ? Cors(r.Header) : rule.Host == "api" ? [("Access-Control-Allow-Origin", "*")] : []];
                return new(rule.Status, headers, Encoding.UTF8.GetBytes(rule.Empty), "empty");
            }
            if (r.Method == "OPTIONS") return new(204, Cors(r.Header), [], "miss");
            if (r.Path.StartsWith("/v1/", StringComparison.Ordinal)) return new(200, Json(), "null"u8.ToArray(), "miss");
            if (r.Host == Gs) return new(200, Json(), "{\"err\": 0}"u8.ToArray(), "miss");
            if (r.Host == Apiv2)
                return new(404, [("Content-Type", "application/vnd.goa.error")],
                    "{\"id\":\"server\",\"code\":\"not_found\",\"status\":404,\"detail\":\"not recorded\"}"u8.ToArray(), "miss");
            return new(404, [], [], "miss");
        }
    }
}
