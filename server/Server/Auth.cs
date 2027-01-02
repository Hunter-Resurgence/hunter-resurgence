// Sign-in with Steam on the website's host (its pages, /signin/..., are the website's) and the launcher's start page, the cookie session that
// follows it, and the tokens the game is given (session, access, refresh, the JWT of User/jwt). docs/server/sign-in.md#sign-in-and-tokens.
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Localization;
using Microsoft.Data.Sqlite;

namespace Resurgence.Server;

/// <summary>How long each credential lives. The game's session has no renewal (the client keeps it for the whole
/// run), the access token is renewed with the refresh token (Oauth/token), the JWT is fetched again by the client
/// shortly before it expires. Every token resolves everywhere: these are limits on a leak, not different powers.</summary>
public static class Lifetimes
{
    public static readonly TimeSpan Session = TimeSpan.FromDays(7);
    /// <summary>The old build's access token (also the `expires` Oauth/token advertises). Shorter than <see cref="RefreshIdle"/> on purpose: the web client renews when the access token has ended (error 5), and the refresh token it renews with, last used
    /// at or before the access token was made, must still be live then (#1764).</summary>
    public static readonly TimeSpan Access = TimeSpan.FromHours(12);
    /// <summary>Refresh tokens start with this letter (the other tokens are hex or a JWT, which starts with e): only they renew.</summary>
    public const string RefreshPrefix = "r";
    /// <summary>A launch's refresh token, from its creation: longer than the longest hunt (38.7 h in 30 days, #1764). Never extended.</summary>
    public static readonly TimeSpan Refresh = TimeSpan.FromDays(7);
    /// <summary>A refresh token ends after this long without a refresh (the game refreshes every 15 minutes at most while it runs, and sleeping PCs wake within a day).</summary>
    public static readonly TimeSpan RefreshIdle = TimeSpan.FromHours(24);
    public static readonly TimeSpan Jwt = TimeSpan.FromMinutes(30);
    /// <summary>The signed access JWT of the current build: the game reads its `exp` and asks for a new one before it runs out.</summary>
    public static readonly TimeSpan AccessJwt = TimeSpan.FromSeconds(900);
    /// <summary>A cookie session lasts this long after its last use (it slides, <see cref="Store.SlideSeconds"/>).</summary>
    public static readonly TimeSpan Cookie = TimeSpan.FromDays(30);
    /// <summary>The age the browser keeps the cookie: the longest a browser accepts. The server ends a session after <see cref="Cookie"/> without use, whatever the browser holds.</summary>
    public static readonly TimeSpan CookieAge = TimeSpan.FromDays(400);
    /// <summary>From the click on "sign in" to the end of the handle choice or the confirmation.</summary>
    public static readonly TimeSpan Login = TimeSpan.FromMinutes(15);
    /// <summary>The launcher waits this long for the player's browser.</summary>
    public static readonly TimeSpan Link = TimeSpan.FromMinutes(10);
    /// <summary>A code the loopback sign-in gave the app (its redirect) lives this long: the app exchanges it at once.</summary>
    public static readonly TimeSpan AppCode = TimeSpan.FromMinutes(3);
}

public static class Handles
{
    static readonly Regex Valid = new(@"\A[A-Za-z0-9][A-Za-z0-9_-]{2,29}\z", RegexOptions.ECMAScript);

    /// <summary>What is wrong with a handle, null when it is fine. Uniqueness (case-insensitive) is the database's.</summary>
    public static string? Problem(string handle) =>
        !Valid.IsMatch(handle) ? "A name has 3 to 30 letters, digits, - or _ and starts with a letter or a digit."
        : Reserved(handle) ? "This name is reserved."
        : null;

    /// <summary>The notice sender's name `Doc` (`State.Sender`) and `Server`, its name before #1608, in any case: no player may have either. The restore and the claim adopt a backup's name through their own rule (<c>Uploads.AdoptableHandle</c>) and ask this too.</summary>
    public static bool Reserved(string handle) => string.Equals(handle, "Doc", StringComparison.OrdinalIgnoreCase) || string.Equals(handle, "Server", StringComparison.OrdinalIgnoreCase);

    /// <summary>A player's own rename (`POST /account/rename`, #1268), the operator's code path (<see cref="Store.Rename"/>) with the cooldown: `ok` (done, or with <paramref name="apply"/> false, possible), or why not: `invalid` (not a handle as at sign-up),
    /// `banned`, `hunt` (a hunt of his is open), `claim` (his archive claim waits for the operator), `same`, `taken` (any case; also a handle another player left less than `rename_cooldown_days` days ago, so a probe never learns that a name was left lately) or `cooldown`
    /// (Until: Unix seconds, when his next own rename is possible). The first rename is free of the cooldown. An archived player's name is `taken` unless the account restored that profile (<see cref="Claims.ArchivedNameOfAnother"/>, #1709; no `claims`: no archive).</summary>
    public static (string Status, long Until) Own(State state, long account, string handle, bool apply, Claims? claims = null)
    {
        handle = handle.Trim();
        if (Problem(handle) is not null) return ("invalid", 0);
        if (state.RenameBlock(account) is { } blocked) return (blocked, 0);
        if (state.Store.HandleOf(account) == handle) return ("same", 0);
        var (now, days) = ((long)state.Clock(), state.RenameCooldownDays);  // one time and one setting for the archive check and the rename's own checks
        var mine = handle.Equals(state.Store.HandleOf(account), StringComparison.OrdinalIgnoreCase) || state.Store.ReservedFor(account, handle, now, days);  // a name he holds or left lately (any of his renames) is his, archived or not
        if (!mine && claims?.ArchivedNameOfAnother(account, handle) == true) return ("taken", 0);
        if (state.Store.RenameWaitingFor(account) == handle) return ("same", 0);  // as when his name is already the one he asks
        var held = claims is not null && state.Store.AccountHeld(account);  // a held account's rename is checked as any (a waiting one is its last rename: the cooldown), then waits for the operator and the player is told it is done (docs/server.md#operator-holds)
        var (refusal, until) = state.Store.Rename(account, handle, apply && !held, self: true, now, days);
        if (apply && held && refusal is null && !claims!.WaitRename(account, handle)) return ("cooldown", now + days * 86400L);  // the account was deleted, moved or released since the check: nothing was queued, so no success is told
        return (refusal == "reserved" ? "taken" : refusal ?? "ok", until);
    }

    /// <summary>The operator's approve of a held account's waiting rename request, which asked for `handle` at `requestedAt`: the player's own rename rules again as of now (`invalid`, `banned`, `hunt`, `claim`, `same`, `taken`: a name another account took or
    /// left lately, or an archived player's), then the rename with the player's cooldown started at the request, and `decided` (which removes exactly that request) in the same transaction. `stale`: the request is gone. `ok`: done.</summary>
    public static string Decide(State state, long account, string handle, long requestedAt, Func<Db, bool> decided, Claims? claims = null)
    {
        if (Problem(handle) is not null) return "invalid";
        if (state.RenameBlock(account) is { } blocked) return blocked;
        if (state.Store.HandleOf(account) == handle) return "same";
        if (state.Store.LastAppliedSelfRename(account) is { } applied && applied >= requestedAt) return "stale";  // the player renamed himself after this request: it must not undo that
        var (now, days) = ((long)state.Clock(), state.RenameCooldownDays);
        if (!(handle.Equals(state.Store.HandleOf(account), StringComparison.OrdinalIgnoreCase) || state.Store.ReservedFor(account, handle, now, days)) && claims?.ArchivedNameOfAnother(account, handle) == true) return "taken";
        var (refusal, _) = state.Store.Rename(account, handle, apply: true, self: true, now, days, requestedAt, decided);
        return refusal == "reserved" ? "taken" : refusal ?? "ok";
    }
}

/// <summary>The game's credentials for one account: what Launch/start, User/jwt and Oauth/token hand out, and the signed
/// JWTs of the current build (the launch URL, /auth/jwt/refresh).</summary>
public sealed class GameTokens(Store store, string webHost)
{
    /// <summary>The launch URL the launcher hands to the game: a fresh session, access and refresh JWT. The scheme
    /// carries the game's name (the client's environment check looks for it anywhere in the URL); the host must not
    /// contain dev or beta. `lang` is the game's language code (<see cref="GameLanguages"/>); none or an unknown one is en_US.</summary>
    public string LaunchUrl(long account, string? session = null, string? lang = null) => LaunchUrl(account, session, lang, null, out _)!;

    /// <summary><see cref="LaunchUrl(long,string?,string?)"/> with every token issued under <paramref name="under"/> (the player's cookie session, <see cref="Store.AddTokenUnder"/>): null when it ended meanwhile (Sign out everywhere), nothing of the URL kept.
    /// <paramref name="launch"/> is the launch id the tokens carry.</summary>
    public string? LaunchUrl(long account, string? session, string? lang, Store.Credential? under, out string launch)
    {
        launch = LaunchFor(session, under);
        var code = Ours(lang ?? "");
        return SessionOf(account, session, launch, under) is { } s && Sign(account, "access", GameScope, Lifetimes.AccessJwt, launch, under) is { } access && Sign(account, "refresh", GameScope, Lifetimes.Refresh, launch, under) is { } refresh
            ? $"{ProtocolLiterals.LaunchScheme}://{webHost}/{s}/lang/{Spelled(GameLanguages.Contains(code) ? code : "en_US")}/access_token/{access}/refresh_token/{refresh}"
            : null;
    }

    /// <summary>The session of a launch: the one given (a multiplayer start made it before the launch was known) or a new one, either way carrying the launch.</summary>
    string? SessionOf(long account, string? session, string launch, Store.Credential? under = null)
    {
        if (session is null) return store.CreateTokenUnder(under, account, Lifetimes.Session, launch: launch);
        store.SetLaunch(session, launch);
        return session;
    }

    /// <summary>The 22 languages the game ships (its localization file); the launch URL's `lang` segment is one of them.</summary>
    public static readonly string[] GameLanguages =
    [
        "en_US", "de_DE", "es_ES", "et_EE", "fr_FR", "hr_HR", "hu_HU", "nl_NL", "pl_PL", "pt_BR", "pt_PT", "ru_RU", "sv_SE", "da_DK", "cs_CZ", "nb_NO", "it_IT", "fi_FI", "tr_TR", "sl_SI", "ka_KA", "ro_RO",
    ];

    /// <summary>The languages the in-game page has text files for (the mirror's `locale/<code>.js`: the launcher's 19), a subset of <see cref="GameLanguages"/>: Estonian, Croatian and Georgian have none. `Me/me` and the connect only name one of these as the player's language (#1320).</summary>
    public static readonly string[] PageLanguages = [.. GameLanguages.Where(c => c is not ("et_EE" or "hr_HR" or "ka_KA"))];

    /// <summary>The three languages the game's own language list spells differently: ours, then the game's. The server keeps ours everywhere; only what the game reads (the launch URL, the connect's language list) is spelled its way, and what it sends back is read as ours (#2173). Given our code the game shows English; translating on the server fixes every installed launcher.</summary>
    public static readonly (string Ours, string Game)[] GameSpellings = [("sv_SE", "se_SV"), ("nb_NO", "no_NO"), ("sl_SI", "si_SI")];

    /// <summary>The game's spelling of one of our codes.</summary>
    public static string Spelled(string code) => GameSpellings.FirstOrDefault(s => s.Ours == code).Game ?? code;

    /// <summary>Our code for the game's spelling (any case, `_` or `-`); any other tag as it is.</summary>
    public static string Ours(string tag) => GameSpellings.FirstOrDefault(s => s.Game.Equals(tag.Replace('-', '_'), StringComparison.OrdinalIgnoreCase)).Ours ?? tag;

    /// <summary>The game's language of a language tag ("fr", "pt-BR", "de_AT"): its own code, else the first code of its language ("pt" is Brazilian, "no" and "nn" Norwegian bokmål); null when the game lacks it. As the launcher's `GameLanguages.Match`.</summary>
    public static string? GameLanguageOf(string? tag)
    {
        var code = Ours((tag ?? "").Trim()).Replace('-', '_');
        var language = code.Split('_')[0].ToLowerInvariant() is "no" or "nn" ? "nb" : code.Split('_')[0].ToLowerInvariant();
        return GameLanguages.FirstOrDefault(c => c.Equals(code, StringComparison.OrdinalIgnoreCase)) ?? GameLanguages.FirstOrDefault(c => c.StartsWith(language + "_", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The first language of an Accept-Language header that the game has (q values are not read: browsers list them best first), else en_US.</summary>
    public static string FromAcceptLanguage(string? header) =>
        (header ?? "").Split(',').Select(part => GameLanguageOf(part.Split(';')[0])).FirstOrDefault(code => code is not null) ?? "en_US";

    /// <summary>The `scp` claim: 4 for the game client, 1 for the launcher page and the website.</summary>
    public const int GameScope = 4, WebScope = 1;

    public string Access(long account, int scope, string? launch = null) => Sign(account, "access", scope, Lifetimes.AccessJwt, launch);

    public string Refresh(long account, int scope, string? launch = null) => Sign(account, "refresh", scope, Lifetimes.Refresh, launch);

    /// <summary>An HS256 JWT with the claims of the current build, kept in `tokens` like every other token (so a ban or a
    /// delete ends it); a refresh one also ends after <see cref="Lifetimes.RefreshIdle"/> unused. The client never checks the signature; <see cref="UseRefresh"/> does.</summary>
    public string Sign(long account, string type, int scope, TimeSpan life, string? launch = null) => Sign(account, type, scope, life, launch, null)!;

    /// <summary><see cref="Sign(long,string,int,TimeSpan,string?)"/> kept only while <paramref name="under"/> is valid (<see cref="Store.AddTokenUnder"/>); null when it is gone.</summary>
    public string? Sign(long account, string type, int scope, TimeSpan life, string? launch, Store.Credential? under)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (launch is not null && store.LaunchDeadline(account, launch) is { } deadline)
            life = TimeSpan.FromSeconds(Math.Clamp(deadline - now, 0, (long)life.TotalSeconds));  // no token of a launch outlives the launch's 7 days
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var payload = new JsonObject
        {
            ["sub"] = account, ["iss"] = ProtocolLiterals.JwtIssuer, ["scp"] = scope, ["typ"] = type, ["iat"] = now,
            ["exp"] = now + (long)life.TotalSeconds, ["jti"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), ["user_id"] = account,
        };
        var signed = B64("""{"alg":"HS256","typ":"JWT"}"""u8.ToArray()) + "." + B64(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        var token = signed + "." + B64(HMACSHA256.HashData(store.JwtKey, Encoding.ASCII.GetBytes(signed)));
        return store.AddTokenUnder(under, token, account, life, launch, type == "refresh" ? Lifetimes.RefreshIdle : null) ? token : null;
    }

    /// <summary>The game presents a refresh JWT: when this server signed it, it is not expired and it is still in `tokens` (<see cref="Store.UseRefreshToken"/>: not idle for a day, not older than 7 days), its account, launch and creation time, and it lives on for another idle period; else null.</summary>
    public (long Account, string? Launch, long Deadline)? UseRefresh(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) return null;
        try
        {
            byte[] Unb64(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight((s.Length + 3) / 4 * 4, '='));
            var mac = HMACSHA256.HashData(store.JwtKey, Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]));
            if (!CryptographicOperations.FixedTimeEquals(mac, Unb64(parts[2]))) return null;
            var claims = JsonNode.Parse(Unb64(parts[1]))!;
            return (string?)claims["typ"] == "refresh" && (long)claims["exp"]! > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? store.UseRefreshToken(token) : null;
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or NullReferenceException or InvalidCastException)
        {
            return null;  // not one of ours
        }
    }

    /// <summary>The launch new tokens carry: the one of <paramref name="session"/> when it has one (the session starts), else the one of the game token they are issued under (an in-game `Launch/start`, `start_mp` or `join`: the same
    /// run of the game, for the 🎮 alert and the run's 7 days), else a new one (the launcher's start, under its cookie session).</summary>
    string LaunchFor(string? session, Store.Credential? under) => (session is null ? null : store.LaunchOf(session)) ?? store.LaunchOf(under) ?? Store.NewLaunch();

    /// <summary>The game's credentials for an account: fresh tokens and, unless one is given (a session already made for a multiplayer game), a fresh session.</summary>
    public JsonObject Launch(long account, string? session = null) => Launch(account, session, null)!;

    /// <summary><see cref="Launch(long,string?)"/> with every token issued under <paramref name="under"/> (the token the game's request came with, <see cref="Store.AddTokenUnder"/>): null when it ended meanwhile (Sign out everywhere).</summary>
    public JsonObject? Launch(long account, string? session, Store.Credential? under)
    {
        var launch = LaunchFor(session, under);
        return store.CreateTokenUnder(under, account, Lifetimes.Access, launch: launch) is { } access
               && store.CreateTokenUnder(under, account, Lifetimes.Refresh, Lifetimes.RefreshPrefix, launch, Lifetimes.RefreshIdle) is { } refresh
               && SessionOf(account, session, launch, under) is { } made
            ? new() { ["access_token"] = access, ["refresh_token"] = refresh, ["session"] = made, ["status"] = "ok" }
            : null;
    }

    /// <summary>A token in the shape of a JWT: the client reads the expiry from the payload to know when to ask again.
    /// The third part is random, not a signature; only this server resolves it. Kept only while <paramref name="under"/> (the token that asked) is (null: it ended meanwhile).</summary>
    public string? Jwt(long account, string? launch, Store.Credential under)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        static string B64(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var head = B64("""{"alg":"HS256","typ":"JWT"}""");
        var body = B64($$"""{"sub":"{{account}}","iat":{{now}},"exp":{{now + (long)Lifetimes.Jwt.TotalSeconds}}}""");
        return store.CreateTokenUnder(under, account, Lifetimes.Jwt, $"{head}.{body}.", launch);
    }

    /// <summary>A fresh access token (of the refresh token's launch) for a refresh token that <see cref="Store.UseRefreshToken"/> accepted, issued only while that refresh token is still kept (a Sign out everywhere ended it meanwhile: null); the refresh token stays (it is not rotated).</summary>
    public JsonObject? Renew(string refresh, long account, string? launch) => store.CreateTokenUnder(Store.Credential.OfToken(refresh), account, Lifetimes.Access, launch: launch) is { } access ? new()
    {
        ["access_token"] = access,
        ["refresh_token"] = refresh,
        ["expires"] = DateTimeOffset.UtcNow.Add(Lifetimes.Access).ToUnixTimeSeconds(),
        ["user_id"] = account,
        ["account_id"] = account,
    } : null;
}

/// <summary>The sign-in itself. One instance per server: the logins in progress are in memory (a restart only makes a
/// player start the sign-in again), the accounts and the cookie sessions are in the database.</summary>
/// <param name="siteHost">Our website's domain: the player's own browser signs in there and sees the website's pages (the launcher's start page sends it there for Steam: the browser trusts our certificate and does not reach
/// the game's host), and the launcher learns the result by polling.</param>
public sealed class SignIn(State state, SteamOpenId steam, Func<DateTimeOffset>? clock = null, string? siteHost = null, Claims? claims = null, Func<string?>? discord = null, Action<string>? signupAlert = null)
{
    public const string SessionCookie = "hr_session";

    /// <summary>The Veteran threshold (`discord_veteran_at`) while Linked Roles are on (the Discord settings are set): <c>/auth/me</c> then says it and whether the account has linked; null: Linked Roles are off,
    /// <c>/auth/me</c> says null for both, and the pages offer no link.</summary>
    public long? DiscordVeteranAt { get; init; }

    /// <summary>The Steam licence check (null: the settings have no `steam_web_api_key`): <c>/auth/me</c> says its answer, `unknown` without it.</summary>
    public SteamLicence? Licence { get; init; }

    /// <summary>The server log (a test swaps it): one line per sign-in attempt of a banned Steam id.</summary>
    public Action<string> Log { get; init; } = Console.WriteLine;

    /// <summary>Called with the text of an operator alert (the review channel) for the first attempt of a banned Steam id and for the first after an hour without one; the log line and the count on its ban row are for every attempt.</summary>
    public Action<string>? BanAlert { get; init; }
    const string LoginCookie = "hr_login";

    /// <summary>One sign-in in progress in one browser. Steam: set when Steam confirmed the id. Account: set when the
    /// account exists (first sign-in: after the name). Link: the launcher waiting for it, if any. App: the app on this PC that asked for it, if any.
    /// Typed, Old and Error: the last name form and what was wrong with it, for the website's page to show again (Typed also holds the name suggested from the Steam persona).
    /// Banned: set once the Steam id (or its address) turned out banned; the sign-in goes no further. The operator's ban reason is never kept here: the player does not read it.</summary>
    sealed class Login(string id, string next, string? link, AppRequest? app, DateTimeOffset expires)
    {
        public readonly string Id = id, Next = next;
        public readonly string? Link = link;
        public readonly AppRequest? App = app;
        public DateTimeOffset Expires = expires;
        public string? Steam;
        public long? Account;
        public string Typed = "", Old = "";
        public string? Error;
        /// <summary>The archived profile of the old name the last refused form carried (as <see cref="Card"/>), so the page shows it again without a new lookup.</summary>
        public JsonObject? Card;
        public bool Banned;
    }

    /// <summary>What an app (the launcher or the backup tool) sent to the start route: SHA-256 of its secret verifier, the port it listens on at 127.0.0.1, and its random state.</summary>
    sealed record AppRequest(byte[] Challenge, int Port, string State);

    /// <summary>The one-time code that the redirect to the app carries: the player confirmed, the exchange needs the verifier of this challenge.</summary>
    sealed record AppCodeEntry(long Account, byte[] Challenge, DateTimeOffset Expires);

    /// <summary>A launcher that asked to be signed in: Account is set once the player confirmed in the browser.</summary>
    sealed class LinkEntry(DateTimeOffset expires)
    {
        public readonly DateTimeOffset Expires = expires;
        public long? Account;
    }

    readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    readonly ConcurrentDictionary<string, Login> logins = new();
    readonly ConcurrentDictionary<string, LinkEntry> links = new();
    readonly ConcurrentDictionary<string, AppCodeEntry> appCodes = new();
    readonly Lock create = new();  // the next user id and the insert are one step: one server process (ADR 0001)
    const int MaxPending = 10_000;

    Store Store => state.Store;

    // ---- small pieces

    static string Rand(int bytes = 16) => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(bytes));

    /// <summary>This request's own origin: the host the client named (the direct host's for a page loaded from it).</summary>
    // `web_host` must be the name players open the website by: the website passes the browser's `Host` on and the Steam return address is built from it, so a proxy that rewrites Host
    // breaks every sign-in.
    static string Origin(Req r) => "https://" + (r.DirectHost ?? r.Host);

    static string ReturnTo(Req r, string login) => Origin(r) + "/auth/steam/return?login=" + login;

    /// <summary>The language the website shows the request's page in, chosen as the website chooses it (src/Web/Program.cs): `?lang=`, else its language cookie, else the browser's `Accept-Language`.</summary>
    static string PageLanguage(Req r) =>
        (MissionTexts.RequestLanguage(r) is { } asked && GameTokens.GameLanguageOf(asked) is not null ? asked : null)
        ?? (CookieOf(r, CookieRequestCultureProvider.DefaultCookieName) is { } cookie ? CookieRequestCultureProvider.ParseCookieValue(Uri.UnescapeDataString(cookie))?.UICultures[0].Value : null)
        ?? GameTokens.FromAcceptLanguage(r.Header("Accept-Language"));

    public static string? CookieOf(Req r, string name) => CookieOf(r.Header("Cookie"), name);

    public static string? CookieOf(string? header, string name)
    {
        foreach (var part in (header ?? "").Split(';'))
        {
            var eq = part.IndexOf('=');
            if (eq > 0 && part[..eq].Trim() == name) return part[(eq + 1)..].Trim();
        }
        return null;
    }

    /// <summary>The account of a request's session cookie (<paramref name="header"/> is its Cookie header), null when signed out.</summary>
    public static long? Session(Store store, string? header) => CookieOf(header, SessionCookie) is { } c ? store.ResolveWebSession(c) : null;

    static string Set(string name, string value, string path, TimeSpan age) =>
        $"{name}={value}; Path={path}; Max-Age={(long)age.TotalSeconds}; HttpOnly; Secure; SameSite=Lax";

    static string Clear(string name, string path) => $"{name}=; Path={path}; Max-Age=0; HttpOnly; Secure; SameSite=Lax";

    /// <summary>The Set-Cookie value that removes the session cookie.</summary>
    internal static readonly string ClearSession = Clear(SessionCookie, "/");

    static readonly (string, string)[] PageHeaders =
        [("Content-Type", "text/html; charset=utf-8"), ("Cache-Control", "no-store"), ("X-Content-Type-Options", "nosniff"),
         ("Referrer-Policy", "same-origin"), ("X-Frame-Options", "DENY")];

    static Reply Html(int status, string html, params string[] cookies) =>
        new(status, [.. PageHeaders, .. cookies.Select(c => ("Set-Cookie", c))], Encoding.UTF8.GetBytes(html), "auth");

    /// <summary>The website's page of a step (`/signin/handle`, `confirm`, `done`, `problem`; docs/website.md#sign-in): the player's browser sees the website's pages only,
    /// on our domain. A fixed path of our own host, never one a request names.</summary>
    string Page(Req r, string step) => (siteHost is null || r.Host == siteHost ? "" : "https://" + siteHost) + "/signin/" + step;

    /// <summary>The website's problem page; <paramref name="reason"/> is one of its fixed keys (expired, link, app, steam, banned, locked, deleting, form, confirmed).</summary>
    Reply Problem(Req r, string reason) => Redirect(Page(r, "problem?reason=" + reason));

    /// <summary>The problem page of a locked Steam id or account (<see cref="Locks"/>): the sign-in ends here (a later step of it reads as expired), makes no account and opens no session; the page says no more than that the account is locked.</summary>
    Reply Locked(Req r, Login login)
    {
        logins.TryRemove(login.Id, out _);
        return Problem(r, "locked");
    }

    // the problem page of an account whose delete is under way (AccountDeletes): the same Steam account signs up again once it is done
    Reply Deleting(Req r, Login login)
    {
        logins.TryRemove(login.Id, out _);
        return Problem(r, "deleting");
    }

    /// <summary>The problem page of a banned Steam id. The ban's reason is the operator's: it reaches no page, URL or answer of the player.</summary>
    // (a reason, such as the check that fired, would tell a cheater what was detected)
    Reply Banned(Req r, Login login, string steamId)
    {
        login.Steam = steamId;
        login.Banned = true;
        logins[login.Id] = login;
        NoteBanAttempt(login, steamId);
        return Problem(r, "banned");
    }

    /// <summary>The problem page of a sign-in from a banned address (<see cref="IpBans"/>): as a banned Steam id's, with no reason (the ban is of the network, not of the player; an address is never in the log or the page). One log line (time, Steam id, account if any, route), no count and no alert.</summary>
    Reply BannedAddress(Req r, Login login, string steamId)
    {
        login.Steam = steamId;
        login.Banned = true;
        logins[login.Id] = login;
        var route = login.App is not null ? "app" : login.Link is not null ? "launcher link" : "web";
        Log($"banned sign-in {now():u} steam {steamId} account {Store.AccountBySteam(steamId)?.ToString() ?? "none"} route {route} address ban");
        return Problem(r, "banned");
    }

    /// <summary>One log line for every sign-in attempt of a banned Steam id (time, Steam id, account if any, route; never the reason), the count on its ban row, and the operator alert (<see cref="BanAlert"/>) when
    /// it is the first attempt or the previous one is an hour old, so a player who retries gets one alert per burst. The backup tool signs in through the same app route as the launcher, so the two read alike. An account flagged banned without a ban row has no count to keep: every attempt alerts.</summary>
    void NoteBanAttempt(Login login, string steamId)
    {
        var at = now().ToUnixTimeSeconds();
        var route = login.App is not null ? "app" : login.Link is not null ? "launcher link" : "web";
        var account = Store.AccountBySteam(steamId);
        var counted = Store.BanAttempt(steamId, at);
        Log($"banned sign-in {DateTimeOffset.FromUnixTimeSeconds(at):u} steam {steamId} account {account?.ToString() ?? "none"} route {route}" + (counted is { } c ? $" attempt {c.Attempts}" : ""));
        if (counted is { Previous: { } previous } && at - previous < 3600) return;
        BanAlert?.Invoke(Alerts.Text("\U0001F6AB", "Banned Steam id tried to sign in", null, ("steam id", $"`{steamId}`"), ("steam", Alerts.Steam(steamId)), ("account", account),
            ("route", route), ("attempts", counted?.Attempts), ("time", $"{DateTimeOffset.FromUnixTimeSeconds(at):u}")));
    }

    static Reply Redirect(string to, params string[] cookies) =>
        new(302, [("Location", to), ("Cache-Control", "no-store"), .. cookies.Select(c => ("Set-Cookie", c))], [], "auth");

    static Reply Json(int status, JsonNode body, params string[] cookies) =>
        new(status, [("Content-Type", "application/json"), ("Cache-Control", "no-store"), ("X-Content-Type-Options", "nosniff"),
                     .. cookies.Select(c => ("Set-Cookie", c))], Py.DumpBytes(body), "auth");

    /// <summary>A local path only: after the sign-in the browser is never sent to another site.</summary>
    static string SafeNext(string? next) =>
        next is { Length: > 0 and <= 200 } && next[0] == '/' && !next.StartsWith("//", StringComparison.Ordinal) && next.All(c => c is > ' ' and < '\x7f' and not '\\')
            ? next : "/";

    /// <summary>A browser's sign-in runs on our website's host, whose pages it shows: a start on another host (the game's, through a player's forwarder) goes there first,
    /// with the same fixed path and query. Null on the website's host.</summary>
    Reply? ToSite(Req r) => siteHost is null || r.Host == siteHost ? null : Redirect("https://" + siteHost + r.Path + (r.Query == "" ? "" : "?" + r.Query));

    /// <summary>A state-changing request comes from our own page: its Origin is ours, or (an old browser's XHR, which
    /// sends none) it carries the header a cross-site form cannot set.</summary>
    internal static bool OwnPost(Req r) =>
        r.Method == "POST" && (r.Header("Origin") is { } o ? o == Origin(r) : r.Header("X-Requested-With") is not null);

    long? Account(Req r) => CookieOf(r, SessionCookie) is { } cookie ? Store.ResolveWebSession(cookie) : null;

    Login? Current(Req r) =>
        CookieOf(r, LoginCookie) is { } id && logins.TryGetValue(id, out var login) && login.Expires > now() ? login : null;

    void Purge()
    {
        foreach (var (id, l) in logins) if (l.Expires <= now()) logins.TryRemove(id, out _);
        foreach (var (id, l) in links) if (l.Expires <= now()) links.TryRemove(id, out _);
        foreach (var (id, c) in appCodes) if (c.Expires <= now()) appCodes.TryRemove(id, out _);
    }

    // ---- the Steam round trip

    /// <summary>GET /auth/steam/login?next=/path[&link=code]: to Steam. A cookie ties the way back to this browser.</summary>
    public Reply Start(Req r)
    {
        if (ToSite(r) is { } moved) return moved;
        var q = Py.ParseQs(r.Query);
        var link = q.TryGetValue("link", out var l) ? l[0] : null;
        if (link is not null && !(links.TryGetValue(link, out var entry) && entry.Expires > now()))
            return Problem(r, "link");
        return BeginLogin(r, SafeNext(q.TryGetValue("next", out var n) ? n[0] : null), link, null);
    }

    /// <summary>GET /auth/app/start?challenge=&amp;port=&amp;state=: an app on this PC asks to be signed in (RFC 8252 loopback redirect, RFC 7636 PKCE). Nothing but a well-formed request starts a sign-in; the answer
    /// can only go to 127.0.0.1 on that port, so a link sent to someone else gives the sender nothing.</summary>
    public Reply StartApp(Req r)
    {
        if (ToSite(r) is { } moved) return moved;
        var q = Py.ParseQs(r.Query);
        string Q(string k) => q.TryGetValue(k, out var v) ? v[0] : "";
        if (!Challenge(Q("challenge"), out var challenge) || !Token(Q("state"), 16, 128)
            || !int.TryParse(Q("port"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port) || port is < 1024 or > 65535)
            return Problem(r, "app");
        return BeginLogin(r, "/", null, new AppRequest(challenge, port, Q("state")));
    }

    /// <summary>A challenge is the SHA-256 of the verifier in base64url without padding: 43 characters, 32 bytes.</summary>
    static bool Challenge(string s, out byte[] hash)
    {
        hash = new byte[32];
        return s.Length == 43 && Token(s, 43, 43) && Base64Url.TryDecodeFromChars(s, hash, out var n) && n == 32;
    }

    /// <summary>The characters of an RFC 7636 verifier (also the state and the challenge), a length range.</summary>
    static bool Token(string s, int min, int max) =>
        s.Length >= min && s.Length <= max && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~');

    Reply BeginLogin(Req r, string next, string? link, AppRequest? app)
    {
        Purge();
        if (logins.Count >= MaxPending) // full: the one that expires first goes, so a flood cannot lock the players out
            logins.TryRemove(logins.MinBy(kv => kv.Value.Expires).Key, out _);
        var login = new Login(Rand(), next, link, app, now() + Lifetimes.Login);
        logins[login.Id] = login;
        return Redirect(SteamOpenId.LoginUrl(ReturnTo(r, login.Id), Origin(r) + "/"), Set(LoginCookie, login.Id, "/", Lifetimes.Login));
    }

    /// <summary>GET /auth/steam/return: Steam's answer. A known Steam id signs in; a new one picks a name first.</summary>
    public async Task<Reply> Return(Req r)
    {
        var id = Py.ParseQs(r.Query).TryGetValue("login", out var l) ? l[0] : null;
        if (id is null || CookieOf(r, LoginCookie) != id || Current(r) is not { Steam: null } login)
            return Problem(r, "expired");
        if (await steam.VerifyAsync(r.Query, ReturnTo(r, id)) is not { } steamId)
        {
            logins.TryRemove(id, out _);
            return Problem(r, "steam");
        }
        if (Store.IsBanned(steamId))  // a banned Steam id signs nothing in and makes no account, whether or not an account of it exists
            return Banned(r, login, steamId);
        if (state.Ips.Banned(r.Ip)) return BannedAddress(r, login, steamId);  // a banned address signs nothing in, with any Steam id
        if (Store.SteamLocked(steamId)) return Locked(r, login);  // nor a locked Steam id, whether or not an account of it exists
        login.Steam = steamId;
        login.Expires = now() + Lifetimes.Login;
        if (Store.AccountBySteam(steamId) is { } account) return Finish(r, login, account);
        if (Licence is not null && await Licence.PersonaAsync(steamId) is { } persona && Suggested(persona) is { } name) login.Typed = name;
        return Redirect(Page(r, "handle"));
    }

    /// <summary>The Steam persona as a handle for the name page to suggest: spaces become `_`, cut to 30; null when that is no valid handle, is not free or is the name of an archived player. Read once per sign-in, kept nowhere but in this login.</summary>
    string? Suggested(string persona)
    {
        var handle = persona.Trim().Replace(' ', '_');
        if (handle.Length > 30) handle = handle[..30];
        return Handles.Problem(handle) is null && !Held(handle) && claims?.Peek(handle) is null ? handle : null;  // not an archived player's name: a stranger could take it without a claim
    }

    /// <summary>The account is known: a launcher or an app waits (ask the player to confirm), or this browser gets its cookie.</summary>
    Reply Finish(Req r, Login login, long account)
    {
        if (Store.DeletePending(account)) return Deleting(r, login);
        claims?.Watch(account, "sign-in", r.Ip);
        state.Ips.Seen(account, r.Ip);
        if (login.Link is not null || login.App is not null)
        {
            login.Account = account;
            return Redirect(Page(r, "confirm"));
        }
        logins.TryRemove(login.Id, out _);
        var cookie = Store.CreateWebSession(account, Lifetimes.Cookie, "web");
        if (Store.ResolveWebSession(cookie) is null)  // a banned or locked account gets no session
        {
            Store.DeleteWebSession(cookie);
            if (Store.DeletePending(account)) return Deleting(r, login);  // ordered since the check above
            return Store.SteamLocked(login.Steam!) ? Locked(r, login) : Banned(r, login, login.Steam!);
        }
        return Redirect(login.Next, Set(SessionCookie, cookie, "/", Lifetimes.CookieAge), Clear(LoginCookie, "/"));
    }

    /// <summary>GET /auth/pending: the sign-in in progress in this browser, for the website's page of its step (docs/website.md#sign-in): the name form
    /// (`handle`, with the last form and its error), or the confirmation for a launcher that shows a code (`confirm`) or an app on this PC (`app`); 404 without one.
    /// It reads only, and only this browser's cookie names it; `csrf` is what the step's POST must carry.</summary>
    public Reply Pending(Req r)
    {
        if (r.Header("X-Requested-With") is null) return Json(400, new JsonObject { ["error"] = "not from a page of this server" });
        if (Current(r) is not { Steam: not null } login || login.Link is { } link && !links.ContainsKey(link))
            return Json(404, new JsonObject { ["status"] = "expired" });
        if (login.Banned)
            return Json(200, new JsonObject { ["step"] = "banned", ["csrf"] = "", ["reason"] = "" });  // the reason is the operator's
        if (login.Account is not { } account)
            return Json(200, new JsonObject
            {
                ["step"] = "handle", ["csrf"] = login.Id, ["offer"] = claims is { Enabled: true },
                ["handle"] = login.Typed, ["old"] = login.Old, ["error"] = login.Error, ["find"] = login.Card?.DeepClone(),
            });
        return Json(200, new JsonObject
        {
            ["step"] = login.Link is null ? "app" : "confirm", ["csrf"] = login.Id, ["handle"] = Store.HandleOf(account) ?? "",
            ["code"] = login.Link is { } c ? UserCode(c) : null,
        });
    }

    /// <summary>The handle is not free for a new account: another account has it (any case), or left it less than `rename_cooldown_days` days ago and has it reserved (<see cref="Store.Reserved(string, long?, long, int)"/>).</summary>
    bool Held(string handle) => Store.AccountByHandle(handle) is not null || Store.Reserved(handle, null, (long)state.Clock(), state.RenameCooldownDays);

    /// <summary>GET and POST /auth/handle: the first sign-in picks the name (the Steam persona is only a suggestion, nothing is stored of it). GET goes to the website's page;
    /// a refused POST keeps the form and its error (a key of that page: invalid, taken, unknown, old-taken) and goes back there. An `old` name asks for that archived profile; an empty `handle` with it takes its name.</summary>
    public Reply ChooseHandle(Req r)
    {
        if (Current(r) is not { Steam: { } steamId, Account: null } login)
            return Problem(r, "expired");
        if (login.Banned) return Problem(r, "banned");  // a refused sign-in (of its address too) goes no further, whatever the form says
        if (Store.IsBanned(steamId))  // banned between the Steam round trip and the form
            return Banned(r, login, steamId);
        if (state.Ips.Banned(r.Ip)) return BannedAddress(r, login, steamId);  // or its address was
        if (Store.SteamLocked(steamId)) return Locked(r, login);  // or it was locked
        if (Store.AccountBySteam(steamId) is { } existing)  // another tab of this sign-in was faster
            return Finish(r, login, existing);
        var offer = claims is { Enabled: true };
        if (r.Method == "GET") return Redirect(Page(r, "handle"));
        var form = Py.ParseQs(Encoding.UTF8.GetString(r.Body));
        string F(string k) => form.TryGetValue(k, out var v) ? v[0] : "";
        if (!OwnPost(r) || F("csrf") != login.Id) return Problem(r, "form");
        var handle = F("handle").Trim();
        var old = F("old").Trim();
        var restore = offer && old != "";
        string? error = null;
        ArchivedPlayer? player = null;
        if (restore)  // every try costs one of the Steam id's lookups of the day, found or not, and none is answered once they are used: the form is no way to list the archive
        {
            var spent = claims!.SpendFor(steamId);
            player = spent ? claims.Peek(old) : null;
            if (player is null) error = spent ? "unknown" : "limit";
            else if (handle == "")
            {
                if (Handles.Problem(player.Handle) is null && !Held(player.Handle)) handle = player.Handle;
                else error = "old-taken";
            }
        }
        long account = 0;
        error ??= Handles.Problem(handle) is null ? null : "invalid";
        // the name of the claimed profile: the account is made under a placeholder and the claim gives it the name only when it is restored (#1709)
        var takesOld = player is not null && handle.Equals(player.Handle, StringComparison.OrdinalIgnoreCase);
        if (error is null)
            lock (create)
            {
                // a typed archived name is taken only with the claim of that profile (`old`): else a stranger could take it (#1709). The answer is the one for a
                // held name; that such a profile exists can still be inferred (no player page has it), which is accepted
                if (Held(handle) || !takesOld && claims?.ArchivedNameOfAnother(0, handle) == true) error = "taken";
                else
                    try
                    {
                        account = Store.NextServerId();
                        var name = handle;
                        if (takesOld)  // the placeholder may be a player's name already, reserved or an archived player's: a suffix until it is free
                            for (int n = 1; Held(name = n == 1 ? $"Hunter_{account}" : $"Hunter_{account}_{n}") || claims?.ArchivedNameOfAnother(0, name) == true; n++) { }
                        state.CreateAccount(account, name, steamId);
                    }
                    catch (SqliteException e) when (e.SqliteErrorCode == 19)  // taken between the check and the insert
                    {
                        error = "taken";
                    }
            }
        if (error is not null)
        {
            (login.Typed, login.Old, login.Error, login.Card) = (handle.Length > 30 ? handle[..30] : handle, old.Length > 50 ? old[..50] : old, error, player is null ? null : Card(player));
            return Redirect(Page(r, "handle"));
        }
        var outcome = "fresh start";
        string? claimed = null;
        if (player is not null)  // restored or kept for review: the player's inbox says which
        {
            var website = PageLanguage(r);  // a new account has launched nothing yet: the sign-up page's language
            var o = claims!.Claim(account, old, useOldName: takesOld, confirmOverwrite: true, website: website);
            claimed = $"{Alerts.Handle(player.Handle)}, hunterscore {player.Hunterscore}";
            outcome = o.Kind == "restored" ? "claim restored" : o.Kind == "review" ? "claim waiting for review" : $"claim refused ({o.Kind})";
            if (o.Kind is "refused" or "busy")  // any refused claim (the cooldown after a delete, an empty archive, an unreadable profile): the player's inbox says why
            {
                using var con = Store.Open(account);
                Uploads.Notify(con, o.Inbox ?? (_ => o.Message), website);
            }
        }
        signupAlert?.Invoke(Alerts.Text("\U0001F195", "New account", null, ("handle", Alerts.Handle(Store.HandleOf(account)!)), ("account", account), ("steam", Alerts.Steam(steamId)),
            ("archived", claimed), ("outcome", outcome)));
        return Finish(r, login, account);
    }

    /// <summary>POST /auth/handle/find: the name page's "Find": the archived profile named `old` (form `csrf`, `old`) as `/account/archive` answers it, for a sign-in that has no account yet. Each try counts against the Steam id's `Claims.LookupsPerDay` of the UTC day (429 `{status: limit}` over it);
    /// `nameFree` is whether its name could be taken now. 404 without a sign-in that waits for its name, or without an archive.</summary>
    public Reply FindOld(Req r)
    {
        if (!OwnPost(r)) return Json(400, new JsonObject { ["error"] = "not from a page of this server" });
        var form = Py.ParseQs(Encoding.UTF8.GetString(r.Body));
        string F(string k) => form.TryGetValue(k, out var v) ? v[0] : "";
        if (Current(r) is not { Steam: not null, Account: null, Banned: false } login || claims is not { Enabled: true } || F("csrf") != login.Id)
            return Json(404, new JsonObject { ["status"] = "expired" });
        if (Store.IsBanned(login.Steam) || Store.SteamLocked(login.Steam)) return Json(404, new JsonObject { ["status"] = "expired" });  // as the name form: a banned or locked Steam id gets nothing
        if (!claims.SpendFor(login.Steam)) return Json(429, new JsonObject { ["status"] = "limit" });
        if (claims.Peek(F("old").Trim()) is not { } p) return Json(200, new JsonObject { ["found"] = false });
        return Json(200, Card(p));
    }

    /// <summary>What a found archived profile shows: the answer of the name page's Find (as `GET /account/archive?name=`).</summary>
    JsonObject Card(ArchivedPlayer p) => new()
    {
        ["found"] = true, ["handle"] = p.Handle, ["hunterscore"] = p.Hunterscore, ["items"] = p.Items, ["trophies"] = p.Trophies, ["lodges"] = p.Lodges,
        ["skills"] = p.Skills, ["skillsEstimated"] = p.SkillsEstimated, ["statistics"] = p.Statistics, ["achievements"] = p.Achievements,
        ["nameFree"] = Handles.Problem(p.Handle) is null && !Held(p.Handle),
    };

    /// <summary>GET and POST /auth/confirm: the player's browser says the launcher that shows the code, or the app on this PC, may be signed in. The app gets a one-time code at 127.0.0.1.
    /// GET goes to the website's page. The step is a security one: without it anyone could send a victim a link made from their own code and get the victim's session.</summary>
    public Reply Confirm(Req r)
    {
        if (Current(r) is not { Account: { } account } login || (login.Link is null && login.App is null)
            || (login.Link is { } code && !links.ContainsKey(code)))
            return Problem(r, "expired");
        if (login.Banned) return Problem(r, "banned");  // a refused confirmation is final: a second one from an allowed address completes nothing
        if (r.Method == "GET") return Redirect(Page(r, "confirm"));
        if (!OwnPost(r) || (Py.ParseQs(Encoding.UTF8.GetString(r.Body)).TryGetValue("csrf", out var csrf) ? csrf[0] : "") != login.Id)
            return Problem(r, "form");
        if (state.Ips.Banned(r.Ip)) return BannedAddress(r, login, login.Steam!);  // banned between Steam's return and the confirmation
        if (Store.AccountLocked(account)) return Locked(r, login);  // or locked
        if (Store.DeletePending(account)) return Deleting(r, login);  // or deleted
        if (!logins.TryRemove(login.Id, out _)) return Problem(r, "confirmed"); // a double click makes one code
        if (login.App is { } app)
        {
            Purge();
            if (appCodes.Count >= MaxPending)
                appCodes.TryRemove(appCodes.MinBy(kv => kv.Value.Expires).Key, out _);
            var appCode = Rand(32);
            appCodes[appCode] = new AppCodeEntry(account, app.Challenge, now() + Lifetimes.AppCode);
            // the redirect goes to 127.0.0.1 and nowhere else: the host is a literal, the port a validated number, the state url-safe
            return Redirect($"http://127.0.0.1:{app.Port}/?code={appCode}&state={app.State}", Clear(LoginCookie, "/"));
        }
        if (links.TryGetValue(login.Link!, out var entry)) entry.Account = account;
        return Redirect(Page(r, "done"), Clear(LoginCookie, "/"));
    }

    // ---- the launcher waits for the player's browser

    /// <summary>The short form the launcher shows and the browser asks the player to compare.</summary>
    static string UserCode(string code) => $"{code[..4]}-{code[4..8]}".ToUpperInvariant();

    /// <summary>POST /auth/link: the start page asks for a code and the address to open in the player's browser.</summary>
    public Reply NewLink(Req r)
    {
        if (!OwnPost(r)) return Json(400, new JsonObject { ["error"] = "not from a page of this server" });
        Purge();
        if (links.Count >= MaxPending)
            links.TryRemove(links.MinBy(kv => kv.Value.Expires).Key, out _);
        var code = Rand();
        links[code] = new LinkEntry(now() + Lifetimes.Link);
        return Json(200, new JsonObject
        {
            ["code"] = code, ["userCode"] = UserCode(code),
            ["url"] = (siteHost is not null ? "https://" + siteHost : Origin(r)) + "/auth/steam/login?link=" + code, ["expires"] = (long)Lifetimes.Link.TotalSeconds,
        });
    }

    /// <summary>GET /auth/link/&lt;code&gt;: pending, or ok together with the cookie (once). The code is the secret.</summary>
    public Reply PollLink(Req r)
    {
        var code = r.Path["/auth/link/".Length..];
        if (!links.TryGetValue(code, out var entry) || entry.Expires <= now())
            return Json(404, new JsonObject { ["status"] = "expired" });
        if (entry.Account is not { } account)
            return Json(200, new JsonObject { ["status"] = "pending" });
        links.TryRemove(code, out _);
        if (state.Ips.Banned(r.Ip)) return Json(403, new JsonObject { ["status"] = "banned" });  // the launcher's own address (the browser's was checked at Steam's return)
        if (Store.AccountLocked(account)) return Json(403, new JsonObject { ["status"] = "locked" });  // locked since the browser confirmed
        if (Store.DeletePending(account)) return Json(404, new JsonObject { ["status"] = "expired" });  // deleted since
        state.Ips.Seen(account, r.Ip);
        var cookie = Store.CreateWebSession(account, Lifetimes.Cookie, "link");
        return Json(200, new JsonObject { ["status"] = "ok" }, Set(SessionCookie, cookie, "/", Lifetimes.CookieAge));
    }

    /// <summary>POST /auth/app/exchange (form `code` and `verifier`): the session cookie, once, for the app whose verifier hashes to the challenge the code is bound to. The code is spent
    /// by the first try with a well-formed verifier, right or wrong, so a guess costs the code; every failure gives the same answer. The launcher's device key (optional form `key`, `kind`, `sig`: <see cref="DeviceKeys.AtExchange"/>)
    /// binds the session; without it, or with a bad one, the session is unbound, as an older launcher's and the backup tool's.</summary>
    public Reply ExchangeApp(Req r)
    {
        if (!OwnPost(r)) return Json(400, new JsonObject { ["error"] = "not from a page of this server" });
        var form = Py.ParseQs(Encoding.UTF8.GetString(r.Body));
        string F(string k) => form.TryGetValue(k, out var v) ? v[0] : "";
        var (code, verifier) = (F("code"), F("verifier"));
        if (!Token(verifier, 43, 128) || !appCodes.TryRemove(code, out var entry) || entry.Expires <= now()
            || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)), entry.Challenge))
            return Json(400, new JsonObject { ["status"] = "invalid" });
        if (state.Ips.Banned(r.Ip)) return Json(403, new JsonObject { ["status"] = "banned" });  // the app's own address (the browser's was checked at Steam's return)
        if (Store.AccountLocked(entry.Account)) return Json(403, new JsonObject { ["status"] = "locked" });  // locked since the browser confirmed
        if (Store.DeletePending(entry.Account)) return Json(400, new JsonObject { ["status"] = "invalid" });  // deleted since
        var launcher = StatsApi.LauncherOf(r.Header("User-Agent"));  // the launcher's own session: rule D of the session guard holds it to the launcher's User-Agent (the backup tool's and any other app's is not)
        var key = DeviceKeys.AtExchange(code, F("key"), F("sig"));
        var kind = DeviceKeys.Kind(F("kind"));
        var shown = key?.Jkt;
        if (shown is not null && Store.DeviceBannedAt(shown) is { } since)  // a banned PC gets no session, whatever `session_bind` says
        {
            DeviceKeys.Refused(state, entry.Account, shown, kind, since, new SessionGuard.Evidence(r.Method + " " + r.Path, r.Ip, r.Country, r.Asn, Launcher: launcher));
            return NoSession(entry.Account);
        }
        if (!state.Guard.Modes.Bind) key = null;  // binding off: the session is unbound
        state.Ips.Seen(entry.Account, r.Ip);
        var cookie = Store.CreateWebSession(entry.Account, Lifetimes.Cookie, "app", launcher, launcher is not null, key?.Jkt, key is null ? null : kind, shown);
        if (Store.ResolveWebSession(cookie) is null)  // banned, locked or its PC banned since the checks above: no session
        {
            Store.DeleteWebSession(cookie);
            return Store.DeletePending(entry.Account) ? Json(400, new JsonObject { ["status"] = "invalid" }) : NoSession(entry.Account);
        }
        if (key is not null) DeviceKeys.Shared(state, entry.Account, key.Jkt, kind, (long)state.Clock());  // the binding and its `devices` row were written together
        return Json(200, new JsonObject { ["status"] = "ok" }, Set(SessionCookie, cookie, "/", Lifetimes.CookieAge));
    }

    // an exchange that makes no session for an account: `banned` for a banned account, else `locked`
    Reply NoSession(long account) => Json(403, new JsonObject { ["status"] = Store.OwnBan(account) ? "banned" : "locked" });

    // ---- the session

    /// <summary>GET /auth/me: who the cookie is, with the hunterscore, the place on the board, the wallet (em, gm) and <c>steamLicence</c> (<see cref="SteamLicence"/>); 403 `locked` (once: the session goes) for a session of a locked account.</summary>
    public async Task<Reply> Me(Req r)
    {
        // one read of the account decides: a cookie that resolves to no account is not signed in, and a session whose account is gone (deleted before the lookup, or in between) is dropped; a banned account's session stays
        if (Account(r) is not { } account || Store.FindAccountJson(account) is not { } own)
        {
            if (CookieOf(r, SessionCookie) is { } stale)
            {
                if (Store.EndLockedSession(stale)) return Json(403, new JsonObject { ["error"] = "locked" });
                Store.DeleteOrphanWebSession(stale);
            }
            return Json(401, new JsonObject { ["error"] = "signed out" });
        }
        var wallet = state.Wallet(account);
        return Json(200, new JsonObject
        {
            ["userId"] = account, ["handle"] = (string?)own["handle"],
            ["hunterscore"] = own["hunterscore"] is { } hs && Py.IsNum(hs) ? Py.L(hs) : 0,
            ["rank"] = Store.Rank(account, state.LocalAccount, account), ["avatar"] = state.AvatarUrl(account, siteHost is not null ? "https://" + siteHost : Origin(r)),
            ["steamLicence"] = Licence is null ? SteamLicence.Unknown : await Licence.OfAsync(account, Store.SteamId64(account)),
            ["ems"] = wallet["em"] is { } em && Py.IsNum(em) ? Py.L(em) : 0, ["gms"] = wallet["gm"] is { } gm && Py.IsNum(gm) ? Py.L(gm) : 0,
            ["imperial"] = Store.UsesImperial(account), ["timeZone"] = Store.TimeZoneOf(account), ["dateFormat"] = Store.DateFormatOf(account), ["timeFormat"] = Store.TimeFormatOf(account), ["discordLinked"] = DiscordVeteranAt is null ? null : Store.DiscordLinked(account), ["discordVeteranAt"] = DiscordVeteranAt,
        });
    }

    /// <summary>POST /auth/signout.</summary>
    public Reply SignOut(Req r)
    {
        if (!OwnPost(r)) return Json(400, new JsonObject { ["error"] = "not from a page of this server" });
        if (CookieOf(r, SessionCookie) is { } cookie) Store.DeleteWebSession(cookie);
        return new(204, [("Cache-Control", "no-store"), ("Set-Cookie", Clear(SessionCookie, "/"))], [], "auth");
    }

    /// <summary>POST /auth/launch: a launch URL with fresh tokens for the signed-in player, for the start page. A form with `reserve` and `lodge` or `tent` (the guid of one of the
    /// player's placed tents in that reserve), and `time` in minutes and `loadout`, a number each, first opens the hunt there as start_single_player does; with `mp=host` it also
    /// opens a multiplayer session (<see cref="State.HostGame"/>: `name`, `description`, `language`, `public_game`, `free_players`, `hs_min`, `hs_max`, `password`, `max_players`); with `mp=join`
    /// and `network_id` (no `reserve`, no `time`) it joins one (<see cref="State.JoinGame"/>, `password`), refused with 400 `{"error": "password" | "full" | "not_allowed" | "own_game" | "banned" | "host_not_ready" | "host_network" | "bad_start" | "gone" | "content_missing"}` (`bad_start`: `host_tent` 1 with a `tent` that is not a tent of the game's host on its reserve; `content_missing`: `species_content` is not 1 and the host's game got the content of an event, or `content_version` is below what the host's add-ons need, see <see cref="State.JoinGame"/>; the join form's `content_version` and `addons` are read like the launcher's report of <see cref="SpeciesContent"/>, and a bad one is a 400), and answers `{url, host_content}` (`host_content`: the host's game got that content); with `host_tent` 1 the `tent` is one of the host's;
    /// a form with `tutorial` opens that tutorial's session instead, one with `range` a range session (docs/server.md#range-session; 400 while it is not offered, 400 `{"error": "hunt_running"}` while a hunt or a hosted game of the player runs); 400 for anything else, and for a tent that is not the player's or not in that reserve. Any of them may carry `lang`, one of
    /// <see cref="GameTokens.GameLanguages"/>, the language the game starts in (the launch URL's `lang` segment; en_US when missing or unknown).
    /// While settings.json `closed_value_file` is set (docs/server.md#closed-part), a form without `closed_value=1` is refused as `launcher_too_old`, and the answer carries `closed`, the value for the closed part in base64, left out while there is none; a join without one counts as without content.</summary>
    public async Task<Reply> LaunchAsync(Req r, GameTokens tokens)
    {
        var launched = new Launched();
        var reply = LaunchReply(r, tokens, launched);
        if (reply.Status != 200 || Account(r) is not { } account)
            return reply;
        if (launched.WithoutValue) ClosedCounts.AddNoValue(state);  // a start that passed every check, the join's too
        claims?.Watch(account, "start game", r.Ip);  // a start that passed its checks, not a refused one (docs/server.md#operator-holds)
        // the anti-cheat service hears of the launch once its reply is built, outside the join's lock, and may add fields to it
        if (state.Seam is { } seam && launched.Body is { } body
            && launched.Kind != "range"  // nothing of a range session counts: the service is not told (#2574)
            && await seam.StartAsync(account, launched.Id, launched.Kind, StatsApi.LauncherOf(r.Header("User-Agent"))) is { } extra)
        {
            foreach (var (name, value) in extra)
                body[name] = value?.DeepClone();
            reply = Json(200, body);
        }
        return reply;
    }

    /// <summary>What a launch reply was built from.</summary>
    sealed class Launched
    {
        public JsonObject? Body;
        public string? Id;
        public string Kind = "hunt";
        public bool WithoutValue;  // the setting is set and there was no value for the closed part
    }

    Reply LaunchReply(Req r, GameTokens tokens, Launched launched)
    {
        if (!OwnPost(r)) return Json(400, new JsonObject { ["error"] = "not from a page of this server" });
        if (state.Ips.Banned(r.Ip)) return Json(403, new JsonObject { ["error"] = "banned" });  // before the session is looked up: the website's middleware signed the player out already
        if (Account(r) is not { } account)
            return CookieOf(r, SessionCookie) is { } cookie && Store.EndLockedSession(cookie) ? Json(403, new JsonObject { ["error"] = "locked" }) : Json(401, new JsonObject { ["error"] = "signed out" });
        if (!StatsApi.LauncherAtLeast(r.Header("User-Agent"), state.MinLauncher)) return Json(400, new JsonObject { ["error"] = "launcher_too_old" });  // no version counts as too old: launchers before 0.41.1 send none; up to v0.67.0 they show this answer as a generic failed start (docs/server.md#the-minimum-launcher)
        var form = Py.ParseQs(Encoding.UTF8.GetString(r.Body));
        string F(string key) => form.TryGetValue(key, out var v) ? v[0] : "";
        var takesValue = state.ClosedValue.Source is not null;
        if (takesValue && F("closed_value") != "1") return Json(400, new JsonObject { ["error"] = "launcher_too_old" });  // a launcher that cannot take the value
        state.Ips.Seen(account, r.Ip);
        var value = takesValue ? state.ClosedValue.Current : null;  // read once: one launch decides and answers with the same
        launched.WithoutValue = takesValue && value is null;
        // every token of the launch is issued under this cookie session (Sign out everywhere ends it and every token of the account in one step: a launch that loses the race gets the 401 and keeps nothing)
        var under = Store.Credential.OfCookie(CookieOf(r, SessionCookie)!);
        var signedOut = Json(401, new JsonObject { ["error"] = "signed out" });
        // the launch URL of the session (null: a new one); `then` registers the game it starts, only once every token is issued
        Reply Url(string? session = null, Action<string>? then = null, bool? hostContent = null, bool evening = false)
        {
            if (tokens.LaunchUrl(account, session, F("lang"), under, out var launch) is not { } url)
            {
                if (session is not null) Store.DeleteToken(session);
                return signedOut;
            }
            // the launch's one note of its language: after the tokens (a refused launch stores nothing) and before `then`, whose toasts speak it
            state.NoteLanguage(account, F("lang"));
            then?.Invoke(session!);
            var reply = hostContent is { } content ? new JsonObject { ["url"] = url, ["host_content"] = content } : new JsonObject { ["url"] = url };
            if (evening) reply["day_end"] = false;  // the launcher has the game's end of day moved past midnight
            if (!state.StartPartMessage) reply["start_part_message"] = false;  // left out while on
            if (value is not null) reply["closed"] = value.Text;
            (launched.Body, launched.Id) = (reply, launch);
            return Json(200, reply);
        }
        if (F("tutorial") is { Length: > 0 } tutorial)
        {
            launched.Kind = "tutorial";
            var id = Py.IsDigit(tutorial) && long.TryParse(tutorial, out var n) ? (n == 0 ? 1 : n) : 0;  // 0 is the first tutorial, as at start_tutorial
            if (state.Tutorial(id) is null) return Json(400, new JsonObject { ["error"] = "unknown tutorial" });
            return Store.CreateTokenUnder(under, account, Lifetimes.Session) is { } session ? Url(session, s => state.NoteTutorial(account, s, id)) : signedOut;
        }
        if (F("range") is { Length: > 0 })  // every store weapon, scope and ammunition lent at a shooting range (RangeSession.cs); the other fields are not read
        {
            launched.Kind = "range";
            if (!state.RangeOffered) return Json(400, new JsonObject { ["error"] = "the shooting range is not offered" });
            if (state.HuntRunning(account)) return Json(400, new JsonObject { ["error"] = "hunt_running" });  // a hunt or a hosted game of the player: the launcher says to close it first
            return Store.CreateTokenUnder(under, account, Lifetimes.Session) is { } session ? Url(session, s => state.NoteRange(account, s)) : signedOut;
        }
        var (mp, reserve, lodge, tent, time, loadout) = (F("mp"), F("reserve"), F("lodge"), F("tent"), F("time"), F("loadout"));
        if (mp + reserve + lodge + tent + time + loadout == "")  // the start page sends none: the launch URL alone
        {
            launched.Kind = "none";
            return Url();
        }
        static bool Whole(string s, bool optional = false) => s == "" ? optional : long.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _);  // digits that fit a long
        var join = mp == "join";  // a joiner's reserve is the session's
        if (mp is not ("" or "host" or "join") || !Whole(reserve, join) || !Whole(lodge, tent != "") || !Whole(tent, lodge != "") || (lodge != "" && tent != "") || !Whole(time, true) || !Whole(loadout, true))
            return Json(400, new JsonObject { ["error"] = "reserve and a lodge or a tent are needed, time and loadout are numbers, mp is host or join" });
        if (join && !state.TryLaunchContent(F("content_version"), F("addons"), out _))
            return Json(400, new JsonObject { ["error"] = BadLaunchContent });
        if (!join && tent != "" && !state.IsPlacedTent(account, long.Parse(tent), long.Parse(reserve)))
            return Json(400, new JsonObject { ["error"] = "that is not a tent of yours in this reserve" });
        List<(string, string)> fields = tent != "" ? [("start", tent), ("loctype", "TENT")] : [("lodge_id", lodge)];
        fields.AddRange([("time", time), ("loadout_id", loadout)]);
        if (StatsApi.LauncherOf(r.Header("User-Agent")) is { } launcher) fields.Add(("launcher", launcher));  // digits and dots: the hunt's row keeps it (#1447)
        fields.Add(("connection_why", F("connection_why")));  // the launcher's reason for its connection, kept with the hunt when State.NoteLaunch accepts it (#1489); `connection` is what the launcher expects, the connect records the real one
        // a hunt of its own or a hosted game, by a player who plays events, on a reserve of a running event with start hours: the game's end of day goes (a joiner follows the host's game)
        var evening = !join && state.EventHoursOn(account, long.Parse(reserve));
        if (mp == "")
        {
            fields.Add(("reserve", reserve));
            return Url(then: _ => state.NoteLaunch(account, Encoding.UTF8.GetBytes(string.Join("&", fields.Select(f => $"{f.Item1}={Uri.EscapeDataString(f.Item2)}"))), r), evening: evening);
        }
        var noContent = join && takesValue && value is null;  // the joiner counts as without content, whatever his form says
        foreach (var key in join ? new[] { "network_id", "password", "host_tent", "species_content", "content_version", "addons" } : ["reserve", "name", "description", "language", "public_game", "free_players", "hs_min", "hs_max", "password", "max_players"])
            fields.Add((key, noContent && key is "species_content" or "content_version" ? "0" : F(key)));
        var body = Encoding.UTF8.GetBytes(string.Join("&", fields.Select(f => $"{f.Item1}={Uri.EscapeDataString(f.Item2)}")));
        if (!join)
            return Store.CreateTokenUnder(under, account, Lifetimes.Session) is { } session ? Url(session, s => state.HostGame(account, s, body, r), evening: evening) : signedOut;
        Reply? reply = null;
        // `host_content`: the host's game has the event's content, the joiner's launcher stops a game whose report failed
        var (error, _) = state.JoinGame(account, body, r, under, joined => (reply = Url(joined, hostContent: state.GameHasContent(joined))).Status == 200);
        if (error == State.SignedOut) return signedOut;
        if (error is not null) return Json(400, new JsonObject { ["error"] = error });
        return reply!;
    }

    /// <summary>POST /auth/lodge_join: the launcher of a joiner says whether the game it started for a join has every lodge patch applied (<see cref="State.SetLodgeJoin"/>): a form with `session` (the join's session token of the launch URL) and `ok` (1 or 0). `{lodge_join}`: true when the report was taken (the cookie's account is a joiner of a game and `session` is its current join's), false otherwise; 400 from outside this server's pages, 401 signed out.</summary>
    public Reply LodgeJoin(Req r)
    {
        if (!OwnPost(r)) return Json(400, new JsonObject { ["error"] = "not from a page of this server" });
        if (Account(r) is not { } account) return Json(401, new JsonObject { ["error"] = "signed out" });
        var form = Py.ParseQs(Encoding.UTF8.GetString(r.Body));
        string F(string key) => form.TryGetValue(key, out var v) ? v[0] : "";
        return Json(200, new JsonObject { ["lodge_join"] = F("session") != "" && state.SetLodgeJoin(account, F("session"), F("ok") == "1") });
    }

    /// <summary>The 400 of a launcher's report or join form with a bad `content_version` or `addons` (<see cref="State.TryLaunchContent"/>).</summary>
    const string BadLaunchContent = "content_version is a whole number from 1, addons is add-on ids with commas";

    /// <summary>POST /auth/species_content: the launcher says its game, started for the launch of `session` (a token of the launch URL), has the client-side species (<see cref="State.SetSpeciesContent"/>): a form with `session` and `ok` (1: the game has them, anything else: it has not), and optionally `content_version` (the version of the permanent content package the game mounted; absent: none) and `addons` (the ids of the add-ons it was started with, with commas). `{species_content}`: true when the report was taken (the session is the account's and has a launch); a launch's first answer stands: another answer for it is a 409 `{"error": "report_exists"}`, a bad `content_version` or `addons` a 400. An optional `part` (<see cref="State.StartPart"/>) is kept with the launch; another value is ignored.</summary>
    public Reply SpeciesContent(Req r)
    {
        if (!OwnPost(r)) return Json(400, new JsonObject { ["error"] = "not from a page of this server" });
        if (Account(r) is not { } account) return Json(401, new JsonObject { ["error"] = "signed out" });
        var form = Py.ParseQs(Encoding.UTF8.GetString(r.Body));
        string F(string key) => form.TryGetValue(key, out var v) ? v[0] : "";
        if (!state.TryLaunchContent(F("content_version"), F("addons"), out var game)) return Json(400, new JsonObject { ["error"] = BadLaunchContent });
        var report = F("session") == "" ? State.SpeciesReport.Unknown : state.SetSpeciesContent(account, F("session"), F("ok") == "1", game, State.StartPart(F("part")));
        // numbers only, without the account (ClosedCounts.cs); a launcher without a version is not counted
        if (StatsApi.LauncherOf(r.Header("User-Agent")) is { } launcher) ClosedCounts.Add(state, launcher, F("closed"));
        return report == State.SpeciesReport.Exists ? Json(409, new JsonObject { ["error"] = "report_exists" }) : Json(200, new JsonObject { ["species_content"] = report == State.SpeciesReport.Taken });
    }

    /// <summary>GET / on the signup host and /launcher on the game's web host: the launcher's start page. Its Play sends the language of the browser (<see cref="GameTokens.FromAcceptLanguage"/>) as `lang`: the page has no setting of its own.</summary>
    public Reply StartPage(Req r) =>
        Html(200, AuthPages.Start(Account(r) is { } account ? Store.HandleOf(account) : null, discord?.Invoke(), GameTokens.FromAcceptLanguage(r.Header("Accept-Language"))));
}
