// The rules that tell a cookie session in the hands of its player from a copied one (#1761, docs/server/sign-in.md#session-guard): a website session used outside the website, a session that keeps reading after
// refusals, one that changes browser, a launcher's session used without the launcher's User-Agent, and the alerts they raise. Each rule fires only on what no real browser or launcher does, ends only the cookie
// session concerned (never a game token) and answers to its own setting (`revoke`, `alert`, `off`) and to a circuit breaker: more than 5 different accounts an hour on one rule means the rule is wrong, not the players,
// so it only alerts from then on. The middleware of ServerApp calls Before (every request that carries the cookie) and Refused (a 429 answered to it). It also watches the launcher's device key (DeviceKeys: 🔑, rule E) and the
// game's launches (GameUse: 🎮, two runs of one account at once), which only alert.
// A locked account's session is not found, as a banned one's is not: no rule fires or alerts on it, and the guard's 401 never stands in for the route's own `locked` answer.
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

/// <summary>What a rule does when it fires: end the session (Revoke), answer this request as signed out but keep the session (Refuse, the website-session rule only), only alert (Alert), nothing (Off).</summary>
public enum RuleMode { Revoke, Refuse, Alert, Off }

public enum Rule { WebCookie, Refusals, BrowserChange, LauncherAgent, KeyBoth }

/// <summary>What the guard decides by: the rules' settings and the website's addresses, published together as one immutable value (a request reads it once, so it never meets the new peers with the old modes or the reverse).</summary>
public sealed record GuardConfig(SessionRules Modes, IReadOnlyList<IPNetwork> Peers)
{
    public static readonly GuardConfig Default = new(new SessionRules(), []);
}

/// <summary>The setting of each rule (`web_cookie_outside`, `session_rule_a`, `session_rule_c`, `session_rule_d`, `session_rule_e`); the default of each is Revoke. <c>Bind</c>: `session_bind` is `observe` (the default: sessions are bound to the
/// launcher's device key and a use without its proof alerts) or `off` (no key is taken, and nothing looks for one).</summary>
public sealed record SessionRules(RuleMode WebCookie = RuleMode.Revoke, RuleMode Refusals = RuleMode.Revoke, RuleMode BrowserChange = RuleMode.Revoke, RuleMode LauncherAgent = RuleMode.Revoke, RuleMode KeyBoth = RuleMode.Revoke, bool Bind = true)
{
    public RuleMode Of(Rule rule) => rule switch { Rule.WebCookie => WebCookie, Rule.Refusals => Refusals, Rule.BrowserChange => BrowserChange, Rule.LauncherAgent => LauncherAgent, _ => KeyBoth };

    static readonly string[] Keys = ["web_cookie_outside", "session_rule_a", "session_rule_c", "session_rule_d", "session_rule_e"];

    static RuleMode Mode(JsonObject o, string key) => Enum.Parse<RuleMode>((string?)o[key] ?? "revoke", ignoreCase: true);

    /// <summary>The rules of <see cref="Settings.ParseSessionRules"/>'s object (absent keys: revoke, and observe).</summary>
    public static SessionRules Of(JsonObject o) => new(Mode(o, Keys[0]), Mode(o, Keys[1]), Mode(o, Keys[2]), Mode(o, Keys[3]), Mode(o, Keys[4]), (string?)o["session_bind"] != "off");

    /// <summary>The rules as the object <see cref="Of"/> reads (the key order is fixed: GmBonusWatch compares the text).</summary>
    public JsonObject ToJson() => new()
    {
        [Keys[0]] = WebCookie.ToString().ToLowerInvariant(), [Keys[1]] = Refusals.ToString().ToLowerInvariant(), [Keys[2]] = BrowserChange.ToString().ToLowerInvariant(), [Keys[3]] = LauncherAgent.ToString().ToLowerInvariant(),
        [Keys[4]] = KeyBoth.ToString().ToLowerInvariant(), ["session_bind"] = Bind ? "observe" : "off",
    };
}

/// <summary>What the website says about the browser of the page request it serves, in headers of its own: the browser's User-Agent, the `Sec-CH-UA-Platform` and `Sec-CH-UA-Mobile` hints, the first language of `Accept-Language`
/// and whether the page request had the `Sec-Fetch-*` headers every current browser sends. The server believes them from <see cref="SessionGuard.WebsitePeers"/> only. The names are the website's (`ServerCookie.Request`).</summary>
public sealed record WebClient(string? Agent, string? Platform, string? Mobile, string? Lang, bool? Fetch)
{
    public const string AgentHeader = "X-Web-Agent", PlatformHeader = "X-Web-CH-Platform", MobileHeader = "X-Web-CH-Mobile", LangHeader = "X-Web-Lang", FetchHeader = "X-Web-Fetch";

    public static WebClient? From(IHeaderDictionary h) => h.ContainsKey(AgentHeader) || h.ContainsKey(FetchHeader)
        ? new(h[AgentHeader].FirstOrDefault(), h[PlatformHeader].FirstOrDefault(), h[MobileHeader].FirstOrDefault(), h[LangHeader].FirstOrDefault(), h[FetchHeader].FirstOrDefault() switch { "1" => true, "0" => false, _ => null })
        : null;
}

/// <summary>A browser as the session guard tells it apart: the family and the OS and whether it is a phone, tablet or desktop make its <see cref="Key"/>; the version and the language are shown, never compared.</summary>
public sealed record BrowserId(string Family, string Version, string Os, bool Mobile, string? Lang)
{
    public string Key => $"{Family}|{Os}|{(Mobile ? "m" : "d")}";
    public string Label => $"{Family} {Version} \u00b7 {Os}";

    static readonly (string Token, string Family)[] Families =
        [("Edg/", "Edge"), ("EdgA/", "Edge"), ("EdgiOS/", "Edge"), ("OPR/", "Opera"), ("OPiOS/", "Opera"), ("Opera/", "Opera"), ("SamsungBrowser/", "Samsung Internet"), ("FxiOS/", "Firefox"), ("Firefox/", "Firefox"), ("CriOS/", "Chrome"), ("Chrome/", "Chrome")];
    static readonly Regex Product = new(@"\A([A-Za-z][A-Za-z0-9._-]{0,29})(?:/(\d+))?", RegexOptions.ECMAScript);
    static readonly Regex SafariVersion = new(@"Version/(\d+)", RegexOptions.ECMAScript);
    static readonly Regex Tag = new(@"\A[A-Za-z]{2,3}(?:-[A-Za-z0-9]{2,8})?", RegexOptions.ECMAScript);

    static string Major(string agent, string token)
    {
        var i = agent.IndexOf(token, StringComparison.Ordinal) + token.Length;
        var n = 0;
        while (i + n < agent.Length && char.IsAsciiDigit(agent[i + n]) && n < 4) n++;
        return n == 0 ? "?" : agent.Substring(i, n);
    }

    /// <summary>The browser behind a User-Agent and the hints that came with it. A phone is told by the hint when there is one, else by the agent's words; the OS by the agent, else by the platform hint.</summary>
    public static BrowserId Parse(WebClient client)
    {
        var agent = client.Agent ?? "";
        string family = "", version = "?";
        foreach (var (token, name) in Families)
            if (agent.Contains(token, StringComparison.Ordinal)) { (family, version) = (name, Major(agent, token)); break; }
        if (family == "" && agent.Contains("Safari/", StringComparison.Ordinal) && SafariVersion.Match(agent) is { Success: true } safari) (family, version) = ("Safari", safari.Groups[1].Value);
        if (family == "" && Product.Match(agent) is { Success: true } p && !agent.StartsWith("Mozilla/", StringComparison.Ordinal)) (family, version) = (p.Groups[1].Value, p.Groups[2].Success ? p.Groups[2].Value : "?");
        if (family == "") family = "Other";
        var os = agent switch
        {
            _ when agent.Contains("Android", StringComparison.Ordinal) => "Android",
            _ when agent.Contains("iPhone", StringComparison.Ordinal) || agent.Contains("iPad", StringComparison.Ordinal) || agent.Contains("iPod", StringComparison.Ordinal) => "iOS",
            _ when agent.Contains("Windows", StringComparison.Ordinal) => "Windows",
            _ when agent.Contains("Mac OS X", StringComparison.Ordinal) || agent.Contains("Macintosh", StringComparison.Ordinal) => "macOS",
            _ when agent.Contains("CrOS", StringComparison.Ordinal) => "ChromeOS",
            _ when agent.Contains("Linux", StringComparison.Ordinal) || agent.Contains("X11", StringComparison.Ordinal) => "Linux",
            _ => client.Platform?.Trim('"') is { Length: > 0 and <= 20 } platform && platform.All(c => char.IsAsciiLetterOrDigit(c) || c == ' ') ? platform : "Other",
        };
        var mobile = client.Mobile switch
        {
            "?1" => true,
            "?0" => false,
            _ => agent.Contains("Mobi", StringComparison.Ordinal) || os is "iOS" or "Android",
        };
        var lang = client.Lang is { } l && Tag.Match(l.Trim()) is { Success: true } t ? t.Value : null;
        return new(family, version, os, mobile, lang);
    }
}

public sealed class SessionGuard(Store store, Func<long> now)
{
    /// <summary>More than this many accounts on one rule in <see cref="BreakerSeconds"/> trips its breaker: the rule is then wrong, not the players (after a Docker network change, say, `website_peers` no longer matches the website's
    /// server and rule 1 fires on everyone).</summary>
    public const int BreakerAccounts = 5, BreakerSeconds = 3600;

    /// <summary>Rule A: this many refused reads (429) of one session in <see cref="RefusalSeconds"/> end it. The busiest real account made 83 reads in a minute against the cap of 120 and was refused none in 72 hours: the website and the launcher show "wait a minute" and stop.</summary>
    public const int RefusalsToRevoke = 30, RefusalSeconds = 600;

    /// <summary>At most one alert per account in <see cref="AlertSeconds"/> and <see cref="AlertsPerHour"/> in all.</summary>
    public const int AlertSeconds = 3600, AlertsPerHour = 20;

    /// <summary>Rule E: a bound session used with a live proof and with none within this many seconds is on two machines.</summary>
    public const int KeyBothSeconds = 300;

    /// <summary>🎮: two launches of one account each used <see cref="RunUses"/> times within <see cref="RunSeconds"/>, and both used over at least <see cref="RunOverlapSeconds"/> of it (a game that quits while the next starts
    /// makes its last calls within a minute of the new one's first).</summary>
    public const int RunSeconds = 300, RunUses = 3, RunOverlapSeconds = 120;

    /// <summary>The settings in force, replaced as a whole (<see cref="GmBonusWatch"/> publishes the rules and the peers in one step).</summary>
    public GuardConfig Config { get => config; set => config = value; }
    volatile GuardConfig config = GuardConfig.Default;

    /// <summary>The website's own addresses (setting `website_peers`; none: the website-session rule is off). Compared with the TCP peer, never with a header.</summary>
    public IReadOnlyList<IPNetwork> WebsitePeers { get => config.Peers; set => config = config with { Peers = value }; }

    public SessionRules Modes { get => config.Modes; set => config = config with { Modes = value }; }

    /// <summary>Called with the text of every alert that passed the limits (the review channel).</summary>
    public Action<string>? Post { get; set; }

    readonly object gate = new();
    readonly Dictionary<Rule, Dictionary<long, long>> triggers = [];
    readonly HashSet<Rule> tripped = [];
    readonly Dictionary<long, long> alerted = [];
    readonly Queue<long> sent = new();
    readonly Dictionary<string, long> once = [];
    readonly Dictionary<string, Queue<long>> refusals = [];
    readonly Dictionary<long, int> revoked = [];
    readonly Dictionary<string, KeyState> keyUses = [];
    readonly Dictionary<long, Dictionary<string, List<long>>> runs = [];
    long sweptRefusals, sweptOnce, sweptKeys, sweptRuns;

    // ---- the rules

    /// <summary>Pass: nothing changes. Revoked: the session was deleted and the request goes on without its cookie. Refused and Rejected: the guard answers 401 itself and the route never runs (Refused keeps the session, Rejected has just deleted it and the cookie is cleared).</summary>
    public enum Outcome { Pass, Refused, Revoked, Rejected }

    /// <summary>What a request carrying a session cookie shows the guard: its method and path, the TCP peer, its own User-Agent, what the website says about the browser (believed from <see cref="WebsitePeers"/> only), the address
    /// the server worked out for it and the country and network a trusted proxy named (evidence for the alert). <c>DataEndpoint</c>: routing matched a data endpoint (not a catch-all, with this method); <c>Navigation</c>: a browser's document navigation (`Sec-Fetch-Mode: navigate` or `Sec-Fetch-Dest: document`);
    /// <c>Bound</c>: the device key's proof the request carried (<see cref="DeviceKeys.Cookie"/>); <c>Data</c>: the route itself says the request is for data, whatever its path (the anti-cheat service's routes, and the three content routes while `content_sign_in` is on).</summary>
    public sealed record Probe(string Cookie, string Method, string Path, IPAddress? Peer, string? Agent, WebClient? Web, string? Ip, string? Country, string? Asn,
        bool DataEndpoint = true, bool Navigation = false, string? Bound = null, bool Data = false);

    /// <summary>The paths of the data routes (what a browser never asks the server for; its own routes are exempt): `/hunters/*` but the organ pictures, `/leaderboards/*`, `/account/*`, `/catalog/*`,
    /// `/stats/hunting/*`, `/auth/me`, `/auth/launch`, `/auth/lodge_join` and `/auth/species_content`. The three content routes are data routes too while `content_sign_in` is on (<see cref="ContentApi.SessionGuarded"/>).</summary>
    public static bool IsDataRoute(string path)
    {
        path = path.TrimEnd('/');  // routing takes `/auth/me/` for `/auth/me`
        static bool Under(string path, string root) => path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && (path.Length == root.Length || path[root.Length] == '/');
        return Under(path, "/hunters") ? !path.StartsWith("/hunters/_organs/", StringComparison.OrdinalIgnoreCase)
            : Under(path, "/leaderboards") || Under(path, "/account") || Under(path, "/catalog")
              || Under(path, "/stats/hunting") || path.Equals("/auth/me", StringComparison.OrdinalIgnoreCase)
              || path.Equals("/auth/launch", StringComparison.OrdinalIgnoreCase) || path.Equals("/auth/lodge_join", StringComparison.OrdinalIgnoreCase) || path.Equals("/auth/species_content", StringComparison.OrdinalIgnoreCase);
    }

    static bool InAny(IPAddress? peer, IReadOnlyList<IPNetwork> nets)
    {
        if (peer is null) return false;
        if (peer.IsIPv4MappedToIPv6) peer = peer.MapToIPv4();
        return nets.Any(n => n.Contains(peer));
    }

    /// <summary>Whether the TCP peer is the website's server (<see cref="WebsitePeers"/>; a trusted proxy is not, unless it is listed there too).</summary>
    public bool IsWebsite(IPAddress? peer) => InAny(peer, config.Peers);

    /// <summary>The rules that look at a request before it is answered. Revoked: the session is deleted and the request goes on without its cookie; Refused: the request goes on without it, the session stays; Pass: nothing changes.</summary>
    public Outcome Before(Probe p)
    {
        var s = store.FindWebSession(p.Cookie);
        if (s is null) return Outcome.Pass;
        var cfg = config;  // one snapshot for the whole decision
        var website = InAny(p.Peer, cfg.Peers);
        var evidence = new Evidence(p.Method + " " + p.Path, p.Ip, p.Country, p.Asn, Launcher: StatsApi.LauncherOf(p.Agent));
        // a session made before the kinds that the website serves is a website's: its browser is recorded (the list shows it) and the device key is never bound to it (#1784, DeviceKeys.Bindable); no rule else looks at it
        if (s.Kind is null && s.Browser is null && website && p.Web is { Agent: not null } served)
        {
            var first = BrowserId.Parse(served);
            store.SetBrowser(s.Hash, first.Key, first.Label, first.Lang);
        }
        // 1: a website session shown outside the website on a data route (a browser never asks for one; the launcher's session is an app one). Only a request routed to a real data endpoint
        // by a script is revoked; a browser's document navigation, a path with no data endpoint and a method the route does not take are refused with the 401 and the session stays (alert mode
        // and a tripped rule: served). They alert all the same (a script can send the navigation headers too), and never count for the breaker
        if (cfg.Peers.Count > 0 && s.Kind == "web" && !website && (p.Data || IsDataRoute(p.Path)))
        {
            if (p.DataEndpoint && !p.Navigation) return Fire(cfg, Rule.WebCookie, s, evidence, "\U0001F36A", "Website session used outside the website", reject: true);
            if (cfg.Modes.WebCookie != RuleMode.Off)
            {
                bool refuse;
                lock (gate) refuse = cfg.Modes.WebCookie is RuleMode.Revoke or RuleMode.Refuse && !tripped.Contains(Rule.WebCookie);
                var verb = (refuse ? "session refused, " : "alert only, ") + (p.Navigation ? "a navigation" : "no data endpoint");
                Note("website session", s, verb, evidence.Route);
                Raise(s.Account, "\U0001F36A", $"Website session used outside the website \u2014 {verb}", s.Created, evidence);
                if (refuse) return Outcome.Refused;
            }
        }
        // D: the launcher's own session, shown without the launcher's User-Agent
        if (s.Launcher && StatsApi.LauncherOf(p.Agent) is null)
            return Fire(cfg, Rule.LauncherAgent, s, evidence, "\U0001F9EA", "Launcher session used without the launcher", [("rule", "D: no launcher User-Agent")]);
        // the device key: a bound session's requests carry its proof (the key's own routes, which fetch it, do not)
        if (s.KeyJkt is { } jkt && cfg.Modes.Bind && !p.Path.StartsWith("/auth/device/", StringComparison.OrdinalIgnoreCase)
            && KeyUse(cfg, s, DeviceKeys.Check(store, p.Bound, s.Hash, jkt, now(), p.Agent), evidence, p.Bound) is var keyed and not Outcome.Pass)
            return keyed;
        if (s.Kind != "web" || !website || p.Web is not { } web) return Outcome.Pass;
        // C: the browser changes; 1b: the page was fetched by a script
        if (web.Agent is not null)
        {
            var b = BrowserId.Parse(web);
            if (s.Browser is null || s.Browser == b.Key && (s.Label != b.Label || s.Lang != b.Lang)) store.SetBrowser(s.Hash, b.Key, b.Label, b.Lang);  // the first sight, and a browser update: the list shows the version it has now
            else if (s.Browser != b.Key)
            {
                // two changes only alert, whatever else changed: the phone-or-desktop flag flipped ("request desktop site" makes Firefox, Chrome and Edge for iOS send Safari's macOS User-Agent, and an iPad does by default),
                // or one browser moved between Android and Linux (Chrome on an Android tablet sends "Linux; Android 10; K" and, in desktop mode, "X11; Linux x86_64", both with the mobile bit 0)
                var parts = s.Browser.Split('|');
                var (oldFamily, oldOs, mobile) = (parts[0], parts.Length > 1 ? parts[1] : "", s.Browser.EndsWith("|m", StringComparison.Ordinal));
                var tabletMode = oldFamily == b.Family && oldOs != b.Os && oldOs is "Android" or "Linux" && b.Os is "Android" or "Linux";
                var seen = new Evidence(evidence.Route, evidence.Ip, evidence.Country, evidence.Asn, $"{s.Label} \u2192 {b.Label}", evidence.Launcher);
                if (mobile == b.Mobile && !tabletMode) return Fire(cfg, Rule.BrowserChange, s, seen, "\U0001F9ED", "One session, two browsers", once: "browser " + s.Hash, onceSeconds: 86400);
                if (Once("browser " + s.Hash, 86400))
                {
                    Note("C (phone or desktop mode)", s, "alert only", evidence.Route);
                    Raise(s.Account, "\U0001F9ED", "One session, two browsers (phone or desktop mode, alert only)", s.Created, seen);
                }
            }
        }
        if (web.Fetch == false && Once("script " + s.Hash, 3600))
        {
            Note("1b (page without Sec-Fetch headers)", s, "alert only", evidence.Route);
            Raise(s.Account, "\U0001F916", "Signed-in page fetched without a browser", s.Created, evidence, [("browser", s.Label)]);
        }
        return Outcome.Pass;
    }

    /// <summary>What rule E knows of a bound session: its last use with a live proof, its last use without the `hr_bound` cookie, the first use without a live proof since the last live one, its last use (the sweep), whether that one
    /// had a live proof, the first time within <see cref="BackSeconds"/> a use without one came right after a live one, and when the key last signed a fresh proof for it (<see cref="Proved"/>).</summary>
    readonly record struct KeyState(long? Valid, long? Bare, long? Since, long Last, bool LastValid, long? Back, long Exp = 0, long? Fresh = null);

    /// <summary>A launcher that starts sends its first requests with `pending` before its first proof is fetched, and one can reach the server after a request that already carries the proof (#1783): a `pending` request this many
    /// seconds before or after the key signed a proof for the session is that start, never a step back or a lack of proof. A copier cannot make the key sign, so it cannot open this window.</summary>
    public const int RestartSeconds = 60;

    /// <summary>The key just signed a proof for the session <paramref name="hash"/> (`/auth/device/refresh` or `/auth/device/bind` answered with it: a launcher's start, and also its refresh every 10 minutes). A step back or a use
    /// without a live proof remembered from the last <see cref="RestartSeconds"/> was this start's own first requests, and the `pending` requests that follow are its stragglers.</summary>
    public void Proved(string hash)
    {
        var at = now();
        lock (gate)
        {
            var k = keyUses.GetValueOrDefault(hash);
            keyUses[hash] = k with
            {
                Fresh = at,
                Last = Math.Max(k.Last, at),
                Back = k.Back is { } b && at - b <= RestartSeconds ? null : k.Back,
                Since = k.Since is { } s && at - s <= RestartSeconds ? null : k.Since,
            };
        }
    }

    /// <summary>A session whose `hr_bound` goes from a live proof back to one that is not (an old proof, `pending`) within <see cref="KeyBothSeconds"/> twice, at least 2 minutes and at most this many seconds apart, raises 🔑: a copier
    /// that sends a made-up `hr_bound` next to the real launcher. One launcher run never goes back (it only ever replaces `pending` or a run-out proof by a live one), and a restart goes back once but is followed by a live proof newer
    /// than any before (the old process is gone): a newer live proof clears every step back remembered so far, so restarts, however close, never add up. A copier's two steps count only within one proof window: the launcher's next fetch (every 10 minutes) clears them.
    /// A proof that runs out while the network is down is such a step only 15 minutes after the last live one was fetched.</summary>
    public const int BackSeconds = 600;

    /// <summary>A request of a bound session: rule E when a live proof and no `hr_bound` cookie at all were both seen within <see cref="KeyBothSeconds"/> (two machines on one session; the launcher sends the cookie on every request,
    /// a run-out proof or `pending` when it has no live one, and those are neither side), else the 🔑 alert once the session has gone <see cref="KeyBothSeconds"/> without a live proof, at most once a day for the session.</summary>
    Outcome KeyUse(GuardConfig cfg, Store.WebSession s, DeviceKeys.Proof proof, Evidence evidence, string? bound)
    {
        var at = now();
        bool both, lone, back;
        lock (gate)
        {
            if (at - sweptKeys >= RefusalSeconds)
            {
                sweptKeys = at;
                foreach (var (k, used) in keyUses) if (at - used.Last >= AlertSeconds) keyUses.Remove(k);  // a session unused for an hour starts again from nothing
            }
            var k0 = keyUses.GetValueOrDefault(s.Hash);
            var restart = bound == "pending" && k0.Fresh is { } fresh && at - fresh <= RestartSeconds;  // the launcher's own word for "no proof yet"
            var stepBack = proof == DeviceKeys.Proof.Stale && !restart && k0.LastValid && k0.Valid is { } was && at - was < KeyBothSeconds;
            back = stepBack && k0.Back is { } first && at - first >= 120 && at - first <= BackSeconds;
            var window = stepBack && (k0.Back is not { } f || at - f > BackSeconds) ? at : k0.Back;  // the first step back of the last 10 minutes
            var exp = proof == DeviceKeys.Proof.Valid ? DeviceKeys.Expiry(bound) : 0;
            var k1 = proof == DeviceKeys.Proof.Valid ? k0 with { Valid = at, Since = null, Last = at, LastValid = true, Exp = Math.Max(k0.Exp, exp), Back = exp > k0.Exp ? null : k0.Back }
                : k0 with { Bare = proof == DeviceKeys.Proof.None ? at : k0.Bare, Since = k0.Since ?? (restart ? null : at), Last = at, LastValid = restart && k0.LastValid, Back = window };  // an ignored straggler leaves the last request's state as it was
            both = k1.Valid is { } v && k1.Bare is { } b && Math.Abs(v - b) < KeyBothSeconds;
            lone = !both && k1.Since is { } since && at - since >= KeyBothSeconds;
            if (both) keyUses.Remove(s.Hash);
            else keyUses[s.Hash] = k1;
        }
        if (both)
            return Fire(cfg, Rule.KeyBoth, s, evidence, "\U0001F9EA", "Session used with and without its key", [("rule", $"E: with its proof and without within {KeyBothSeconds / 60} minutes"), ("key", s.KeyKind)], once: "key both " + s.Hash, onceSeconds: AlertSeconds);
        if (lone && Once("key " + s.Hash, 86400))
        {
            Note("key (no proof)", s, "alert only", evidence.Route);
            Raise(s.Account, "\U0001F511", "Session used without its key", s.Created, evidence, [("proof", proof == DeviceKeys.Proof.None ? "none" : "not live"), ("key", s.KeyKind)]);
        }
        if (back && Once("key back " + s.Hash, 86400))
        {
            Note("key (old proof after a live one)", s, "alert only", evidence.Route);
            Raise(s.Account, "\U0001F511", "Session sends a proof that is not live after a live one", s.Created, evidence, [("proof", $"not live right after a live one, twice within {BackSeconds / 60} minutes"), ("key", s.KeyKind)]);
        }
        return Outcome.Pass;
    }

    /// <summary>Whether a launch of the account other than <paramref name="launch"/> (null: every launch is another) used the game in the last <paramref name="seconds"/> (at most <see cref="RunSeconds"/>). Known only since this process started.</summary>
    public bool OtherRunLive(long account, string? launch, int seconds)
    {
        var at = now();
        lock (gate)
            return runs.TryGetValue(account, out var launches) && launches.Any(kv => kv.Key != launch && at - kv.Value[^1] < seconds);
    }

    /// <summary>The game used a token of <paramref name="launch"/> (null: a token without one, ignored): 🎮 once an hour when another launch of the account is in use at the same time (<see cref="RunSeconds"/>). Nothing is revoked.
    /// Counted from each launch's requests, not from live refresh tokens: one stays live for 24 h after its last use, so a player who only restarted the game would look like two, and its `expires_ts - idle_s` is only its last refresh.</summary>
    public void GameUse(long account, string? launch)
    {
        if (launch is null) return;
        var at = now();
        string? other = null;
        lock (gate)
        {
            if (at - sweptRuns >= RefusalSeconds)
            {
                sweptRuns = at;
                foreach (var (a, ls) in runs) if (ls.Values.All(u => at - u[^1] >= RunSeconds)) runs.Remove(a);
            }
            if (!runs.TryGetValue(account, out var launches)) runs[account] = launches = [];
            if (!launches.TryGetValue(launch, out var uses)) launches[launch] = uses = [];
            uses.Add(at);
            foreach (var (l, u) in launches)
            {
                u.RemoveAll(t => at - t >= RunSeconds);
                if (u.Count == 0) launches.Remove(l);
            }
            if (uses.Count >= RunUses)
                other = launches.FirstOrDefault(kv => kv.Key != launch && kv.Value.Count >= RunUses && Math.Min(kv.Value[^1], at) - Math.Max(kv.Value[0], uses[0]) >= RunOverlapSeconds).Key;
        }
        if (other is null || !Once("runs " + account, AlertSeconds)) return;
        Log($"session guard: account {account}, two game runs at once (launches {other[..Math.Min(8, other.Length)]} and {launch[..Math.Min(8, launch.Length)]}), alert only");
        Raise(account, "\U0001F3AE", "Two game runs at once", fields: [("launches", $"`{Plain(other)}`, `{Plain(launch)}`"), ("now", "nothing revoked")]);
    }

    /// <summary>The session was answered 429 (a refused read): rule A ends it at <see cref="RefusalsToRevoke"/> refusals in <see cref="RefusalSeconds"/>. A refusal after that is the next session's.</summary>
    public void Refused(string cookie, string method, string path, string? ip, string? country, string? asn)
    {
        var at = now();
        var hash = Store.Hash(cookie);
        var cfg = config;
        int count;
        lock (gate)
        {
            if (at - sweptRefusals >= RefusalSeconds)
            {
                sweptRefusals = at;
                foreach (var (k, q) in refusals)
                {
                    while (q.Count > 0 && at - q.Peek() >= RefusalSeconds) q.Dequeue();  // only what is over: the live refusals of a session that keeps going stay
                    if (q.Count == 0) refusals.Remove(k);
                }
            }
            if (!refusals.TryGetValue(hash, out var times)) refusals[hash] = times = new();
            while (times.Count > 0 && at - times.Peek() >= RefusalSeconds) times.Dequeue();
            times.Enqueue(at);
            count = times.Count;
            if (count >= RefusalsToRevoke) refusals.Remove(hash);
        }
        if (count < RefusalsToRevoke || cfg.Modes.Refusals == RuleMode.Off || store.FindWebSession(cookie) is not { Kind: not null } s) return;  // a session made before the kinds is answered as always
        Fire(cfg, Rule.Refusals, s, new(method + " " + path, ip, country, asn), "\U0001F9EA", "Session keeps reading after refusals",
             [("rule", $"A: {count} refused reads in {RefusalSeconds / 60} minutes"), ("pages without a browser", Seen("script " + hash) ? "yes, within the hour" : null)]);
    }

    /// <summary>What an alert says about the request: its route, the address (with the country and network a trusted proxy named) and, for a change of browser, both browsers.</summary>
    public sealed record Evidence(string? Route, string? Ip, string? Country, string? Asn, string? Browsers = null, string? Launcher = null);

    /// <param name="reject">The guard answers the request itself (401) instead of letting the route run: <see cref="Outcome.Rejected"/> after a revoke, <see cref="Outcome.Refused"/> for a refuse.</param>
    Outcome Fire(GuardConfig cfg, Rule rule, Store.WebSession s, Evidence evidence, string emoji, string what, (string, object?)[]? extra = null, string? once = null, int onceSeconds = 0, bool reject = false)
    {
        var mode = cfg.Modes.Of(rule);
        if (mode == RuleMode.Off) return Outcome.Pass;
        var trip = false;
        if (mode is RuleMode.Revoke or RuleMode.Refuse && Trip(rule, s.Account)) (mode, trip) = (RuleMode.Alert, true);
        if (once is not null && mode != RuleMode.Revoke && !Once(once, onceSeconds)) return Outcome.Pass;  // an alert that is only an alert says it once, not at every request
        var verb = mode switch { RuleMode.Revoke => "session revoked", RuleMode.Refuse => "session refused", _ => trip ? "rule tripped, only alerted" : "alert only" };
        int? times = null;
        if (mode == RuleMode.Revoke)
        {
            // only the request that deletes the session counts and alerts: parallel requests of one page that read it before the delete are the same revoke
            if (!store.DeleteWebSessionHash(s.Hash)) return reject ? Outcome.Rejected : Outcome.Revoked;
            lock (gate) times = revoked[s.Account] = revoked.GetValueOrDefault(s.Account) + 1;
        }
        Note(Name(rule), s, verb, evidence.Route);  // the log keeps what a throttled alert drops
        Raise(s.Account, emoji, $"{what} \u2014 {verb}", s.Created, evidence, [.. extra ?? [], ("sessions revoked of this account", times is > 1 ? times : null)]);
        return mode switch { RuleMode.Revoke => reject ? Outcome.Rejected : Outcome.Revoked, RuleMode.Refuse => Outcome.Refused, _ => Outcome.Pass };
    }

    // ---- the breaker

    /// <summary>A rule that would revoke or refuse fired for the account: counts it, and true when the rule's breaker is tripped (by this account, the 6th within an hour, or before). The trip posts one alert naming the rule and stays until
    /// <see cref="Reset"/> or the next start.</summary>
    bool Trip(Rule rule, long account)
    {
        var at = now();
        lock (gate)
        {
            if (tripped.Contains(rule)) return true;
            if (!triggers.TryGetValue(rule, out var accounts)) triggers[rule] = accounts = [];
            foreach (var (a, t) in accounts) if (at - t >= BreakerSeconds) accounts.Remove(a);
            accounts[account] = at;
            if (accounts.Count <= BreakerAccounts) return false;
            tripped.Add(rule);
        }
        Log($"session guard: rule {Name(rule)} tripped by more than {BreakerAccounts} accounts within the hour, alert only until a restart or the reset");
        Post?.Invoke(rule switch
        {
            Rule.WebCookie => Alerts.Text("\U0001F36A", "rule tripped: check website_peers", null, ("rule", "a website session used outside the website"), ("accounts within the hour", BreakerAccounts + 1), ("now", "alert only until restart or `POST /admin/session-rules/reset`")),
            _ => Alerts.Text(rule == Rule.BrowserChange ? "\U0001F9ED" : "\U0001F9EA", $"rule tripped: {Name(rule)}", null, ("accounts within the hour", BreakerAccounts + 1), ("now", "alert only until restart or `POST /admin/session-rules/reset`")),
        });
        return true;
    }

    /// <summary>Where the log lines go (the server's console; a test swaps it): one for every rule that fires and every breaker that trips, whether or not its alert passed the limits of <see cref="Allow"/>.</summary>
    public Action<string> Log { get; set; } = Console.WriteLine;

    /// <summary>One log line: the rule, the account, the first 8 characters of the session's hash (never the cookie), what was done and the route.</summary>
    void Note(string rule, Store.WebSession s, string action, string? route) =>
        Log($"session guard: rule {rule}, account {s.Account}, session {s.Hash[..8]}, {action}, {(route is null ? "-" : Plain(route))}");

    static string Name(Rule rule) => rule switch
    {
        Rule.Refusals => "A (refusals)",
        Rule.BrowserChange => "C (browser change)",
        Rule.LauncherAgent => "D (launcher without its User-Agent)",
        Rule.KeyBoth => "E (with and without its key)",
        _ => "website session",
    };

    /// <summary>The rules that tripped, by name (the admin API says them).</summary>
    public List<string> Tripped() { lock (gate) return [.. tripped.Select(Name)]; }

    /// <summary>Clears the breakers: every rule acts by its setting again.</summary>
    public void Reset()
    {
        lock (gate) { tripped.Clear(); triggers.Clear(); }
    }

    // ---- the alerts

    /// <summary>True the first time <paramref name="key"/> is asked in <paramref name="seconds"/>.</summary>
    internal bool Once(string key, int seconds)
    {
        var at = now();
        lock (gate)
        {
            if (at - sweptOnce >= RefusalSeconds)  // what is over is forgotten (ponytail: in memory, a restart forgets it too)
            {
                sweptOnce = at;
                foreach (var (k, v) in once) if (at >= v) once.Remove(k);
            }
            if (once.TryGetValue(key, out var until) && at < until) return false;
            once[key] = at + seconds;
            return true;
        }
    }

    /// <summary>Makes <see cref="Once"/> answer true for <paramref name="key"/> again.</summary>
    internal void Forget(string key)
    {
        lock (gate) once.Remove(key);
    }

    bool Seen(string key)
    {
        lock (gate) return once.TryGetValue(key, out var until) && now() < until;
    }

    /// <summary>Lets an alert about the account pass: at most one per account an hour and <see cref="AlertsPerHour"/> an hour in all (the rest is lost: the log of the rule that fired is the record).</summary>
    public bool Allow(long account)
    {
        var at = now();
        lock (gate)
        {
            while (sent.Count > 0 && at - sent.Peek() >= AlertSeconds) sent.Dequeue();
            if (sent.Count >= AlertsPerHour || alerted.TryGetValue(account, out var last) && at - last < AlertSeconds) return false;
            sent.Enqueue(at);
            alerted[account] = at;
            if (alerted.Count > 10_000) foreach (var (a, t) in alerted) if (at - t >= AlertSeconds) alerted.Remove(a);
            return true;
        }
    }

    /// <summary>The route as an alert shows it: plain name characters only (a script chooses the path, and a mention such as `@everyone` must never reach the channel), at most 80.</summary>
    static string Plain(string route)
    {
        var s = Regex.Replace(route, @"[^A-Za-z0-9_./ -]", "");
        return s.Length > 80 ? s[..80] : s;
    }

    /// <summary>One alert about the account on the review channel (if <see cref="Allow"/> lets it pass): the title with its emoji, the account, the evidence and the command that shows the rest.</summary>
    public bool Raise(long account, string emoji, string title, long? created = null, Evidence? e = null, (string, object?)[]? fields = null)
    {
        if (!Allow(account)) return false;
        var rows = new List<(string, object?)> { ("handle", Alerts.Handle(store.HandleOf(account) ?? "")), ("account", account) };
        rows.AddRange(fields ?? []);
        if (e is not null)
        {
            rows.Add(("route", e.Route is null ? null : $"`{Plain(e.Route)}`"));
            rows.Add(("browsers", e.Browsers));
            rows.Add(("launcher", e.Launcher));  // the version the request's User-Agent names, so a 🔑 alert shows whether an older launcher is on the session
            rows.Add(("address", e.Ip is null ? null : $"{e.Ip}{(e.Country is null ? "" : " " + e.Country)}{(e.Asn is null ? "" : " AS" + e.Asn)}"));
        }
        if (created is { } c) rows.Add(("session age", TimeSpan.FromSeconds(Math.Max(0, now() - c)) is var age ? $"{(int)age.TotalDays} d {age.Hours} h" : null));
        Post?.Invoke(Alerts.Text(emoji, title, $"review diagnostics {account}", [.. rows]));
        return true;
    }
}
