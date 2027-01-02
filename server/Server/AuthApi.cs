// The endpoints of the sign-in (Auth.cs) on the website's host and the signup host, the launcher's own calls and the
// replies that hand the game its tokens. Online only: with offline_mode every one of these falls through to the replay,
// as before (the local server's player needs no sign-in).
using System.Text.Json;
using System.Text.Json.Nodes;
using static Resurgence.Server.Replay;

namespace Resurgence.Server;

public static class AuthApi
{
    // offline_mode: none of this is on, the replay answers
    internal static Func<HttpContext, Task<Reply>> Do(Game game, Func<Req, Task<Reply>> handle) => async ctx =>
    {
        var r = await Req.ReadAsync(ctx);
        return game.State!.Online ? await handle(r) : game.Fallback(r);
    };

    internal static Func<HttpContext, Task<Reply>> Do(Game game, Func<Req, Reply> handle) => Do(game, r => Task.FromResult(handle(r)));

    public static void MapAuth(this WebApplication app, Game game)
    {
        var state = game.State!;
        var steam = app.Services.GetRequiredService<SteamOpenId>();
        var auth = new SignIn(state, steam, siteHost: game.Web, claims: app.Services.GetService<Claims>(), discord: () => (string?)game.Cfg["link_discord"], signupAlert: text => Alerts.Signup(game.Cfg, text))
        {
            DiscordVeteranAt = app.Services.GetService<LinkedRoles>() is null ? null : LinkedRoles.RoleBot.VeteranAtOf(game.Cfg),
            Licence = app.Services.GetService<SteamLicence>(),
            BanAlert = text => Alerts.Review(game.Cfg, text),
        };

        var group = app.MapGroup("/auth").RequireHost(game.Web, game.Signup, game.GameWeb).WithGroupName("game").WithTags("Sign-in (web_host, signup_host, game_web_host)");
        group.MapGet("/steam/login", Do(game, auth.Start)).WithName("SteamLogin").WithSummary("Send the browser to Steam")
             .WithDescription("`next`: a local path to return to; `link`: the code of a launcher waiting for this sign-in.")
             .QueryParams(("next", "local path"), ("link", "launcher code"));
        group.MapGet("/steam/return", Do(game, auth.Return)).WithName("SteamReturn").WithSummary("Steam's answer; sets the session cookie");
        group.MapGet("/pending", Do(game, auth.Pending)).WithName("SignInPending").WithSummary("The sign-in in progress in this browser, for the website's page of its step")
             .WithDescription("Needs `X-Requested-With`. 200 `{step: handle|confirm|app, csrf, ...}` (the token the step's form posts back), 404 `{status: expired}` without a sign-in in progress.");
        group.MapMethods("/handle", ["GET", "POST"], Do(game, auth.ChooseHandle)).WithName("ChooseHandle").WithSummary("Pick a name at the first sign-in: GET goes to the website's page, POST (form `csrf`, `handle`, `old`) answers a redirect")
             .WithDescription("A post needs a same-origin `Origin` (or `X-Requested-With`) and the step's `csrf` token. An `old` name (with an archive) asks for that old profile; an empty `handle` then takes its name when it is free.");
        group.MapPost("/handle/find", Do(game, auth.FindOld)).WithName("FindOldProfile").WithSummary("The name page's Find: the archived profile named `old` (form `csrf`, `old`)")
             .WithDescription("Needs a same-origin `Origin` (or `X-Requested-With`) and the step's `csrf` token. `{found: false}`, or `{found: true, handle, hunterscore, items, trophies, lodges, skills, skillsEstimated, statistics, achievements, nameFree}` as `GET /account/archive`; 404 `{status: expired}` without a sign-in waiting for its name, without an archive or for a banned Steam id; 429 `{status: limit}` after 5 tries of the Steam id in a UTC day (in memory, a restart forgets them).");
        group.MapMethods("/confirm", ["GET", "POST"], Do(game, auth.Confirm)).WithName("ConfirmLauncher").WithSummary("Let the launcher that shows the code, or the app on this PC, sign in: GET goes to the website's page, POST (form `csrf`) answers a redirect")
             .WithDescription("A post needs a same-origin `Origin` (or `X-Requested-With`) and the step's `csrf` token.");
        group.MapPost("/link", Do(game, auth.NewLink)).WithName("NewLink").WithSummary("A launcher asks to be signed in by the player's browser");
        group.MapGet("/link/{code}", Do(game, auth.PollLink)).WithName("PollLink").WithSummary("The launcher waits: pending, or ok with the cookie");
        group.MapGet("/app/start", Do(game, auth.StartApp)).WithName("AppStart").WithSummary("An app on this PC (launcher, backup tool) asks to be signed in: to Steam, then back to 127.0.0.1")
             .WithDescription("`challenge`: SHA-256 of the app's secret verifier, base64url, 43 characters; `port`: 1024 to 65535, where the app listens on 127.0.0.1; `state`: the app's random value (16 to 128 URL-safe characters), returned unchanged. "
                              + "After Steam and the player's confirmation the browser is redirected to `http://127.0.0.1:<port>/?code=<one-time code>&state=<state>`, and to no other address.")
             .QueryParams(("challenge", "base64url SHA-256 of the verifier"), ("port", "1024 to 65535"), ("state", "random value"));
        group.MapPost("/app/exchange", Do(game, auth.ExchangeApp)).WithName("AppExchange").WithSummary("The app trades the code and its verifier for the session cookie")
             .WithDescription("Form `code` and `verifier` (needs `X-Requested-With` or a same-origin `Origin`). The code is one-time and lives 3 minutes; a wrong verifier spends it. 200 `{status: ok}` with the cookie, else 400 `{status: invalid}`. "
                              + "Optional `key` (the launcher's public JWK), `kind` (`tpm` or `soft`) and `sig` (over `hr-exchange\\n<code>`) bind the session to the device key; without them, or with a bad one, it is unbound.");
        group.MapPost("/device/refresh", Do(game, r => DeviceKeys.Device(state, r, bind: false))).WithName("DeviceRefresh").WithSummary("The launcher's proof of its device key, every 10 minutes (needs the session cookie and `X-Requested-With`)")
             .WithDescription("Without `sig`: `{nonce}` (good 120 s). With form `key` (the public JWK), `kind` (`tpm` or `soft`), `nonce` and `sig` (base64url ES256 or RS256 over `hr-device\\n<nonce>`) of the session's key: `{status: ok, bound, expires}`, the proof "
                              + "the launcher sends as the cookie `hr_bound` for 900 s. Another key, or a session bound to none: 409 `{status: bind}` (the nonce is not spent: the launcher posts the same form to `/auth/device/bind`). 400 `{status: invalid}`; 401 without a session; "
                              + "404 `{status: off}` while `session_bind` is off (docs/server/sign-in.md#device-key).");
        group.MapPost("/device/bind", Do(game, r => DeviceKeys.Device(state, r, bind: true))).WithName("DeviceBind").WithSummary("Bind the launcher's session to its device key: an unbound one, or a lost key's replacement at most once in 30 days")
             .WithDescription("The form of `/auth/device/refresh`. `{status: ok, bound, expires}`; 409 `{status: refused}` for a second new key within 30 days (with the 🔑 alert; the session stays).");
        group.MapGet("/me", Do(game, auth.Me)).WithName("AuthMe").WithSummary("Who the session cookie is: `{userId, handle, hunterscore, rank, ems, gms, avatar, imperial, timeZone, dateFormat, timeFormat, steamLicence, discordLinked, discordVeteranAt}` (`timeZone`: the time zone the player chose for the pages' times, empty for the browser's; `dateFormat`: how the pages write a date, `yyyy-MM-dd`, `dd/MM/yyyy` or `MM/dd/yyyy`; `timeFormat`: how the pages write a time, `HH:mm` or `h:mm tt`; `steamLicence`: `owned`, `not_owned` or `unknown`, whether the player's Steam account owns the game, from the Steam licence check; `unknown` when it is off; `discordLinked`: whether the account has linked Discord; `discordVeteranAt`: the HunterScore of the Veteran role, `discord_veteran_at`; both null when Linked Roles are off) or 401");
        group.MapPost("/signout", Do(game, auth.SignOut)).WithName("AuthSignOut").WithSummary("End the session (needs `X-Requested-With` or a same-origin `Origin`)");
        group.MapPost("/launch", Do(game, r => auth.LaunchAsync(r, game.Tokens!))).WithName("AuthLaunch").WithSummary("A launch URL with fresh tokens, for the start page")
             .WithDescription("Optional form `lang`: the game's language, one of its 22 codes (`en_US`, `fr_FR`, …) for the launch URL's `lang` segment; `en_US` when missing or unknown.");
        group.MapPost("/species_content", Do(game, auth.SpeciesContent)).WithName("AuthSpeciesContent").WithSummary("The launcher reports that the game it started has the client-side species")
             .WithDescription("Needs the cookie and `X-Requested-With` (or a same-origin `Origin`), and a form `session` (a token of the launch URL) and `ok` (1 records it, anything else forgets it). `{species_content}`: true when the report was taken: the session is the player's and has a launch. "
                              + "Only that launch's game then gets the species of facts `client_species` in its connect (while the event of the species runs) and in the lodge replies; any other game, and this one until the report, gets the answers without them. "
                              + "Optional, for the add-on animals (docs/server.md#add-on-animals): `content_version`, the version of the permanent content package the game mounted (a whole number from 1; absent: none), and `addons`, the ids of the add-ons it was started with, with commas (absent: none); "
                              + "a bad value is a 400, another answer than the launch's first (of any of the three) a 409 `{\"error\": \"report_exists\"}`. The join form of `/auth/launch` takes both fields too. "
                              + "Optional `closed` (`ran`, `missing` or `failed`, anything else is ignored): counted per UTC day and the `User-Agent`'s launcher version, without the account (docs/server.md#closed-part); it may be sent without `session` and `ok`. "
                              + "Optional `part` (`started`, `signature`, `expired`, `other_exe`, `no_memory` or a number from 2 to 4294967295, anything else is ignored): whether an optional part of the start ran; the launch's last one is kept for 30 days (docs/server/lodges.md#start-report).");
        group.MapPost("/lodge_join", Do(game, auth.LodgeJoin)).WithName("AuthLodgeJoin").WithSummary("The launcher reports whether the game it started for a join has every lodge patch applied")
             .WithDescription("Needs the cookie and `X-Requested-With` (or a same-origin `Origin`), and a form `session` (the join's session token from the launch URL) and `ok` (1 or 0). `{lodge_join}`: true when the report was taken: the player is a joiner of a game and the session is his current join's (the door page then shows him the other players' lodges when `ok` is 1, `GET /v1/game/user/lodge_join`); false for the host, a player of no game and a session of an earlier join.");

        // the current build's credentials, on the game's web host: on in both modes (a local server's player is the local account)
        var gameWeb = app.MapGroup("/auth").RequireHost(game.GameWeb).WithGroupName("game").WithTags("Game credentials (game_web_host)");
        gameWeb.MapPost("/jwt/refresh", Always(r => Refresh(game, r))).WithName("JwtRefresh")
             .WithSummary("A fresh access JWT, and the refresh JWT it was given")
             .WithDescription($"For a refresh JWT of this server (body `refresh_token` or the cookie `{ProtocolLiterals.RefreshCookie}`), else, for the photo uploader (`X-App-Id: client`, the cookie text `refresh_token`, the session), "
                              + "else, on a local server, the local account. The access JWT expires in 900 s; a stored token is never replayed. The refresh JWT is returned as it came (24 hours without a refresh or 7 days from its creation end it: 401); only a caller that presents none gets a new one.")
             .Produces(200, contentType: "application/json").Produces(401, contentType: "application/json");
        gameWeb.MapPost("/emotelauncher/token", Always(_ => new(401, Json(), SteamTicketRefused, "auth"))).WithName("SteamTicket")
             .WithSummary("The launcher's Steam ticket: always refused, so the launcher shows the sign-in page")
             .Produces(401, contentType: "application/json");

        // the launcher's start page (the launcher loads /launcher from the game's web host); offline: the mirror's
        app.MapGet("/launcher", Do(game, r => auth.StartPage(r))).RequireHost(game.GameWeb).ExcludeFromDescription();
        // the old launcher's start page; offline: the mirror's
        app.MapGet("/", Do(game, r => auth.StartPage(r))).RequireHost(game.Signup).ExcludeFromDescription();
    }

    static Func<HttpContext, Task<Reply>> Always(Func<Req, Reply> handle) => async ctx => handle(await Req.ReadAsync(ctx));

    static readonly byte[] SteamTicketRefused = """{"error":{"code":"auth.invalid_steam_ticket","message":"Invalid steam ticket. Token verification failed","details":[{"loc":null,"msg":null,"type":null}]}}"""u8.ToArray();

    /// <summary>POST /auth/jwt/refresh: the game and the launcher page ask for a new access JWT before the old one runs out.
    /// Only a refresh JWT this server signed (`typ` refresh: body or cookie) is a credential; an access JWT, a session id or
    /// any other token gets the 401, with one exception: the game's photo uploader (see <see cref="UploaderSession"/>). A local
    /// server answers for its one account. The refresh JWT comes back as it came (#1764: it is the launch's one refresh token, kept alive by the
    /// use and ended by 24 hours without one, 7 days after its creation, a ban or a delete); only a caller that presents none (the uploader,
    /// a local server's first call) is given a new one. From a banned address (<see cref="IpBans"/>) no credential counts, as a banned account's does not, and none is used.</summary>
    internal static Reply Refresh(Game game, Req r)
    {
        JsonObject? body = null;
        try { body = r.Body.Length is > 0 and < 4096 ? JsonNode.Parse(r.Body) as JsonObject : null; }
        catch (JsonException) { }
        var tokens = game.Tokens!;
        string? refresh = null;
        (long Account, string? Launch, long Deadline)? used = null;
        var banned = game.State!.Ips.Banned(r.Ip);
        foreach (var t in new[] { (string?)body?["refresh_token"], SignIn.CookieOf(r, ProtocolLiterals.RefreshCookie) })
            if (!banned && t is { Length: > 0 } && tokens.UseRefresh(t) is { } u)
            {
                (refresh, used) = (t, u);
                break;
            }
        long? account = used?.Account;
        var launch = used?.Launch;
        // the token the new ones are issued under: a Sign out everywhere (from any process) that ends it before they are kept leaves none of them, one after deletes them
        var under = refresh is null ? (Store.Credential?)null : Store.Credential.OfToken(refresh);
        if (account is null && !banned && UploaderSession(game, r) is { } uploader)
            (account, launch, under) = (uploader, game.State!.Store.LaunchOf(r.Header("X-Hun-Session")!), Store.Credential.OfToken(r.Header("X-Hun-Session")!));  // the uploader's tokens carry the launch of the game session it sends
        account ??= game.State!.Online ? null : game.State.LocalAccount;  // a local server's one player needs no credential
        if (account is not { } id)
            return new(401, Json(), """{"error":{"code":"auth.invalid_refresh_token","message":"Invalid refresh token","details":[]}}"""u8.ToArray(), "denied");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // the launch's last day: a token of it, an uploader's new one included, never lives past it (a session with no launch, from before this server, gets 7 days from now)
        var deadline = used?.Deadline ?? (launch is null ? null : game.State!.Store.LaunchDeadline(id, launch)) ?? now + (long)Lifetimes.Refresh.TotalSeconds;
        if (deadline - now < 60)  // the launch's last minute: no token the game could hold for only seconds (an expired one crashes it)
            return new(401, Json(), """{"error":{"code":"auth.invalid_refresh_token","message":"Invalid refresh token","details":[]}}"""u8.ToArray(), "denied");
        var scope = r.Header("X-App-Id") == "client" ? GameTokens.GameScope : GameTokens.WebScope;
        if (tokens.Sign(id, "access", scope, Lifetimes.AccessJwt, launch, under) is not { } access
            || (refresh ??= tokens.Sign(id, "refresh", scope, Lifetimes.Refresh, launch, under)) is null)
            return new(401, Json(), """{"error":{"code":"auth.invalid_refresh_token","message":"Invalid refresh token","details":[]}}"""u8.ToArray(), "denied");
        var life = deadline - now;  // the cookie ends with the token's last day
        // `expires_in` and the access cookie's Max-Age are not the access JWT's real life (`Lifetimes.AccessJwt`). The reason is not known: don't change them without a check in the game
        return new(200, [("Content-Type", "application/json"), ("Cache-Control", "no-store"),
                         ("Set-Cookie", $"{ProtocolLiterals.AccessCookie}={access}; HttpOnly; Max-Age=63072000; Path=/; SameSite=lax; Secure"),
                         ("Set-Cookie", $"{ProtocolLiterals.RefreshCookie}={refresh}; HttpOnly; Max-Age={life}; Path=/auth/jwt/refresh; SameSite=lax; Secure")],
                   Py.DumpBytes(new JsonObject { ["expires_in"] = 63072000, ["access_token"] = access, ["refresh_token"] = refresh }), "auth");
    }

    /// <summary>The game's photo uploader has no tokens of its own: it presents the text `refresh_token` as its refresh token, with the
    /// session it copied from the game. Without a JWT it sends no upload, so the session is its credential, for this shape only.
    /// Only a session-shaped token (40 hex) counts: a JWT or a refresh token in that header is refused.</summary>
    static long? UploaderSession(Game game, Req r) =>
        r.Header("X-App-Id") == "client" && SignIn.CookieOf(r, ProtocolLiterals.RefreshCookie) == "refresh_token"
        && r.Header("X-Hun-Session") is { Length: 40 } session && session.All(Uri.IsHexDigit) ? game.State!.Store.ResolveToken(session) : null;
}
