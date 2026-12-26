// The server's web host: the game hosts (GameApi, replay fallback) and, on localhost only, the admin API, the
// OpenAPI documents (/openapi/game.json, /openapi/admin.json) and Swagger UI (/swagger).
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.OpenApi;

namespace Resurgence.Server;

/// <summary>Console: request lines and TLS failures on the console. WorkDir: the miss log and the admin status there.
/// TrustedProxies: peers whose HostHeader names the game host the client asked for (a proxy between client and server).
/// MaxBodyBytes: the request body limit of every endpoint but the admin API's. AdminListeners: the only listeners that
/// serve the admin API (null: every listener). SteamHttp and DiscordHttp: how the sign-in asks Steam to confirm an assertion and how Linked Roles talk to
/// Discord (default: a plain client; tests pass a fake one). LicenceHttp: how the licence check asks Steam's Web API (<see cref="SteamLicence"/>). CloudflareHttp: how the IP bans reach Cloudflare (<see cref="CloudflareRules"/>).
/// WebsitePeers: the website's own addresses, which tell its requests from a copied cookie's (<see cref="SessionGuard"/>); none: the website-session rule is off.
/// SentryTransport: where the error reports go with `sentry_dsn` set (default: the DSN's service; tests pass a fake one).
/// SeamHttp: how the anti-cheat service is called (<see cref="Seam"/>); SeamLog: its server log lines (default: the console).</summary>
public sealed record ServerOptions(Replay.Game Game, string? WorkDir, bool Console,
    IReadOnlyList<IPNetwork>? TrustedProxies = null, string HostHeader = Settings.DefaultHostHeader, long MaxBodyBytes = Settings.DefaultMaxBodyBytes,
    IReadOnlyList<(IPAddress Address, int Port)>? AdminListeners = null,
    HttpClient? SteamHttp = null, HttpClient? DiscordHttp = null, HttpClient? LicenceHttp = null, HttpClient? CloudflareHttp = null,
    IReadOnlyList<IPNetwork>? WebsitePeers = null, Sentry.Extensibility.ITransport? SentryTransport = null,
    HttpClient? SeamHttp = null, Action<string>? SeamLog = null, StartLog? Start = null, Action? StartPurged = null, TimeSpan? PurgeEvery = null);

public static class ServerApp
{
    public static readonly string[] LocalHosts = ["localhost", "127.0.0.1"];

    static bool IsLocal(HttpContext ctx) => LocalHosts.Contains(ctx.Request.Host.Host, StringComparer.OrdinalIgnoreCase);

    /// <summary>The User-Agent every release of the archived backup tool sends (`tools/backup/Engine.cs`), exactly. The game never sends it: its own requests say `Hunter &lt;version&gt;`, and its in-game browser
    /// is Chromium's, which writes the version as `Chrome/&lt;major&gt;.0.0.0` (`Chrome/144.0.0.0`, the old launcher `Chrome/25.0.1364.152`), never `Chrome/120`. A request with it to a `/v1/` path is refused.</summary>
    internal const string BackupToolAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120 Safari/537.36";

    // Only the tool's `/v1/` reads get this, and only when the official host names reach this server: its `/auth/app/*` sign-in and `/account/*` Send are not refused.
    // So a run by numeric id still writes a zip (the manifest and the files of an earlier run) and offers Send: near-empty zips in the review list come from that.
    static readonly Reply BackupToolRefused = new(403, [("Content-Type", "text/plain; charset=utf-8"), ("Cache-Control", "no-store")],
        "The backup tool does not work with this server: it saved a profile from the official servers, which closed on 2026-11-11.\n"u8.ToArray(), "denied", "backup tool");

    const long AdminMaxBodyBytes = 64 * 1024;
    static readonly Regex NewsPicturePath = new(@"\A/admin/news/\d+/picture\z", RegexOptions.ECMAScript);
    /// <summary>How often the server closes the hunts nobody has sent a heartbeat for, and forgets the places of the addresses it looked up that are too old (<see cref="Places.Expire"/>).</summary>
    static readonly TimeSpan StaleSweep = TimeSpan.FromSeconds(Places.SweepSeconds);
    static readonly string[] ForwardingHeaders = ["X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto", "Forwarded", "Via", "X-Real-IP"];
    static readonly Regex CountryCode = new(@"\A[A-Z0-9]{2}\z", RegexOptions.ECMAScript);
    static readonly Regex HostName = new(@"\A[A-Za-z0-9][A-Za-z0-9.\-]*(:\d{1,5})?\z", RegexOptions.ECMAScript);

    static bool InAny(IPAddress? peer, IReadOnlyList<IPNetwork>? nets)
    {
        if (peer is null || nets is null) return false;
        if (peer.IsIPv4MappedToIPv6) peer = peer.MapToIPv4();
        return nets.Any(n => n.Contains(peer));
    }

    /// <summary>The address a request came from, as text: the peer's, or, for a trusted proxy, the last address of its `X-Forwarded-For` (the one that proxy appended; null when it sent none, never the proxy's own). Null when it cannot be told.</summary>
    static string? ClientIp(HttpContext ctx, IReadOnlyList<IPNetwork>? proxies)
    {
        var peer = ctx.Connection.RemoteIpAddress;
        if (InAny(peer, proxies))
            peer = IPAddress.TryParse(ctx.Request.Headers["X-Forwarded-For"].ToString().Split(',')[^1].Trim(), out var client) ? client : null;
        return (peer is { IsIPv4MappedToIPv6: true } ? peer.MapToIPv4() : peer)?.ToString();
    }

    /// <summary>The admin API, Swagger UI and the OpenAPI documents are for a person at this machine. A request qualifies
    /// when it came in on an admin listener, its peer is a loopback address (the peer address, not a header) and nothing
    /// says a proxy relayed it: a proxy on this machine is a loopback peer too, and the listener it connects to is not an
    /// admin listener.</summary>
    public static bool IsDirectLocal(IPAddress? peer, IPAddress? localAddress, int localPort, IHeaderDictionary headers, string hostHeader,
        IReadOnlyList<(IPAddress Address, int Port)>? adminListeners)
    {
        static IPAddress? V4(IPAddress? a) => a is { IsIPv4MappedToIPv6: true } ? a.MapToIPv4() : a;
        return peer is not null && IPAddress.IsLoopback(peer)
            && (adminListeners is null || adminListeners.Any(l => l.Port == localPort && Equals(V4(l.Address), V4(localAddress))))
            && !ForwardingHeaders.Append(hostHeader).Any(headers.ContainsKey);
    }

    /// <summary>Swagger UI's origin (http://localhost or 127.0.0.1, port 80), not other local web content.</summary>
    public static bool IsLocalOrigin(string? origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var u) && u.Scheme == "http" && u.IsDefaultPort && LocalHosts.Contains(u.Host);

    public static WebApplication Build(ServerOptions o, Action<KestrelServerOptions> listen)
    {
        var builder = WebApplication.CreateBuilder();  // no args: the CLI words never reach configuration
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        if (o.Console)
        {
            // deploy/rollout.sh counts the lines that start "fail: Microsoft.AspNetCore.Server.Kestrel[13]" as 5xx answers: another logger or line format, or a handler of exceptions, needs its pattern changed
            builder.Logging.AddSimpleConsole(c => c.SingleLine = true);
            builder.Logging.AddProvider(new TlsFailureLog());
            builder.Logging.AddFilter<TlsFailureLog>(TlsFailureLog.Category, LogLevel.Debug);
        }
        // error tracking (docs/server.md#error-tracking): only with sentry_dsn, else the SDK is never started. Its middleware reports an exception of any host and rethrows it, so every
        // host answers as without it; the settings are applied after the SDK's own defaults
        if ((string?)o.Game.Cfg["sentry_dsn"] is { } sentryDsn)
        {
            builder.WebHost.UseSentry();
            builder.Services.PostConfigure<Sentry.AspNetCore.SentryAspNetCoreOptions>(s =>
            {
                ErrorReports.Configure(s, sentryDsn, (string?)o.Game.Cfg["sentry_environment"]);
                if (o.SentryTransport is { } transport) s.Transport = transport;
            });
        }
        // a crash host with player state: its reports go to the account's rows, so they are not appended to telemetry.jsonl; the file of an older server is trimmed once
        var crashHost = o.Game.State is null ? null : o.Game.CrashHost;
        var telemetryFile = o.WorkDir is null ? null : Path.Combine(o.WorkDir, "telemetry.jsonl");
        if (telemetryFile is not null && crashHost is not null)
            CrashReports.TrimTelemetry(telemetryFile, crashHost, o.Game.State!.Store, Store.Now());
        builder.Services.AddSingleton(new RequestLog(o.Console, o.WorkDir is null ? null : Path.Combine(o.WorkDir, "misses.jsonl"), telemetryFile, crashHost, o.Game.State?.Store, o.Game.Web));
        builder.Services.AddSingleton(new SteamOpenId(o.SteamHttp ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) }));
        if (o.Game.State is { } ipState) IpBans.For(ipState, o.TrustedProxies, o.Game.Cfg, o.CloudflareHttp);  // the bans of addresses: the trusted proxies are never banned, the Cloudflare rule mirrors them (docs/server.md#network-logs)
        if (o.Game.State is { } guarded)  // the rules against a copied cookie session, and their alerts to the review channel (docs/server/sign-in.md#session-guard)
        {
            guarded.Guard.WebsitePeers = o.WebsitePeers ?? [];  // the rules are read from the settings by the caller (Program) or stay revoke
            guarded.Guard.Post = text => Alerts.Review(o.Game.Cfg, text);
        }
        if (o.Game.State is { Online: true } && SteamLicence.FromCfg(o.Game.Cfg, o.LicenceHttp ?? new HttpClient { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 1 << 20 }) is { } licence)
            builder.Services.AddSingleton(licence);  // docs/server.md#steam-licence
        // the anti-cheat service (docs/server.md#anti-cheat-service): its status line in every mode; calls, the sync loop and the last sync at a stop only when the settings turn it on
        o.Start?.Step("server services");
        var seam = o.Game.State is { } asked ? new Seam(asked, o.Game.Cfg, o.SeamHttp, o.WorkDir is null ? null : Path.Combine(o.WorkDir, "seam"), o.SeamLog) : null;
        o.Start?.Step("anti-cheat decisions");  // Store.Filter: account-wide database work in `enforce`, and a refill when the mode was switched
        if (seam is not null)
        {
            o.Game.State!.Seam = seam.On ? seam : null;
            builder.Services.AddSingleton(seam);
            builder.Services.AddHostedService(_ => seam);
        }
        // Linked Roles (docs/server.md#discord-linked-roles): on only with the Discord application's id and secret in the settings; the role bot only with its token, the guild and both roles too
        var roleBot = LinkedRoles.RoleBot.From(o.Game.Cfg);
        if (o.Game.State is { Online: true } linking && (string?)o.Game.Cfg["discord_client_id"] is { } discordId && (string?)o.Game.Cfg["discord_client_secret"] is { } discordSecret)
        {
            var linkedRoles = new LinkedRoles(linking, o.DiscordHttp ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 1 << 20 }, discordId, discordSecret, o.Game.Web, roleBot);
            builder.Services.AddSingleton(linkedRoles);
            if (roleBot is not null) builder.Services.AddSingleton(new BugBountyHook(linking, linkedRoles));  // docs/server.md#bug-bounty: reads the forum with the role bot; without it the hook is not served (404)
        }
        else roleBot = null;
        if (roleBot is null && new[] { "discord_role_bot_token", "discord_guild_id", "discord_role_verified", "discord_role_veteran" }.Any(k => o.Game.Cfg[k] is not null))  // a half-done setup says so once
            Console.Error.WriteLine("discord roles: off until discord_role_bot_token, discord_guild_id, discord_role_verified and discord_role_veteran are all set, with discord_client_id and discord_client_secret on an online server");
        if (roleBot is null && o.Game.Cfg["bug_bounty"] is not null)  // the bug bounty reads the forum with the role bot: without it the hook is not served
            Console.Error.WriteLine("bug_bounty: pays nothing (POST /hooks/github is not served) until discord_client_id, discord_client_secret and the role bot (discord_role_bot_token, discord_guild_id, discord_role_verified, discord_role_veteran) are all set on an online server");
        if (o.Game.State is { } news && o.WorkDir is not null) builder.Services.AddSingleton(new News(news.Store, o.WorkDir));  // the posts of the feed (docs/server.md#news)
        if (o.WorkDir is not null)
        {
            var content = new ContentFolder(Path.Combine(o.WorkDir, "content"));
            builder.Services.AddSingleton(content);  // the content packages the launcher downloads (docs/server.md#content-packages)
            if (o.Game.State is { } recording)
            {
                recording.Content = content;  // a harvest of a client-side species records the list it was made under
                builder.Services.AddSingleton(new ContentCounts(recording));  // how the packages are read, per day
            }
        }
        // the account's own pages (/account/) keep and delete files in the work folder; offline or without one they are off
        if (o.Game.State is { Online: true } state && o.WorkDir is not null)
        {
            state.TrophyAlert = text => Alerts.Review(o.Game.Cfg, text);
            state.HuntPost = text => Alerts.ReviewAccepted(o.Game.Cfg, text);
            state.ListStrayTrophyPosts();  // the settings were applied before the alert existed: the posts of an older webhook that wait for a hand delete are alerted at the start
            state.ReadAlert = (account, limit) => state.Guard.Raise(account, "\U0001F6A8", "Read limit hit", fields: [("limit", limit)]);
            state.WriteAlert = (account, limit) => Alerts.Review(o.Game.Cfg, Alerts.Text("\U0001F6A6", "Write limit hit", $"review diagnostics {account}",
                ("handle", Alerts.Handle(state.Store.HandleOf(account) ?? "")), ("account", account), ("limit", limit)));  // its own dedupe (WriteLimit.cs): not the guard's hourly budget
            var uploads = new Uploads(state, o.WorkDir) { Alert = text => Alerts.Review(o.Game.Cfg, text) };
            builder.Services.AddSingleton(uploads);
            builder.Services.AddSingleton(sp => new AccountDeletes(state, uploads, sp.GetService<LinkedRoles>()));  // what POST /account/delete ordered (docs/server/restore.md#what-a-delete-keeps)
            var reports = new ProblemReports(state, o.WorkDir)
            {
                Alert = (account, handle, reference, trigger, bytes) => Alerts.ProblemReport(o.Game.Cfg, account, handle, reference, trigger, bytes), FreeBytes = uploads.FreeBytes,
            };
            builder.Services.AddSingleton(reports);
            // the operator's archive of public profiles to claim (Settings sets archive_db; tests leave it out and put archive.db in the work folder)
            var claims = new Claims(state, new Archive((string?)o.Game.Cfg["archive_db"] ?? Path.Combine(o.WorkDir, "archive.db")), o.WorkDir) { Alert = text => Alerts.Review(o.Game.Cfg, text), Signup = text => Alerts.Signup(o.Game.Cfg, text) };
            builder.Services.AddSingleton(claims);
            void Limits(System.Text.Json.Nodes.JsonObject up)  // at the start and at every change of the file
            {
                uploads.AccountFiles = (int?)(long?)up["upload_account_files"] ?? Uploads.AccountFilesDefault;
                uploads.AccountBytes = (long?)up["upload_account_bytes"] ?? Uploads.AccountBytesDefault;
                uploads.TotalBytes = (long?)up["upload_total_bytes"] ?? Uploads.TotalBytesDefault;
                reports.MinFreeBytes = uploads.MinFreeBytes = (long?)up["upload_min_free_bytes"] ?? Uploads.MinFreeBytesDefault;
                (uploads.Pictures, claims.Pictures) = (PictureLinks.FromCfg(up), PictureLinks.FromCfg(up));
            }
            Limits(o.Game.Cfg);
            o.Game.Reloaded += Limits;
        }
        builder.Services.AddProblemDetails();
        builder.Services.AddOpenApi("game", d =>
        {
            d.AddDocumentTransformer((doc, _, _) =>
            {
                doc.Info = new OpenApiInfo
                {
                    Title = "Game hosts", Version = "v1",
                    Description = "What the server answers from the player state. Every other request "
                                  + "on these hosts is answered from the install archives and the web mirror, or with the empty reply of a per-player endpoint; the rest is "
                                  + "logged to the miss log. Bodies are parsed as the client sends them (form or JSON) "
                                  + "whatever the Content-Type. Each operation's server is its host from the settings.",
                };
                // routing drops a template's trailing slash; the client asks for this page with it
                if (doc.Paths.Remove("/user/{handle}/score", out var scorePage))
                    doc.Paths["/user/{handle}/score/"] = scorePage;
                doc.Servers = [];  // each operation names its own host
                return Task.CompletedTask;
            });
            d.AddOperationTransformer(DescribeGameOperation);
        });
        builder.Services.AddOpenApi("admin", d => d.AddDocumentTransformer((doc, _, _) =>
        {
            doc.Info = new OpenApiInfo
            {
                Title = "Server admin", Version = "v1",
                Description = "Player state and diagnostics, on localhost only. Grants reach a running hunt with its next heartbeat, "
                              + "else the next connect. Errors are RFC 7807 problem details.",
            };
            return Task.CompletedTask;
        }));
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = o.MaxBodyBytes;
            k.ResponseHeaderEncodingSelector = _ => Encoding.Latin1;  // header values are Latin-1: an echoed request header (the CORS origin) may hold such a byte
            listen(k);
        });

        var app = builder.Build();
        _ = app.Services.GetService<Sentry.IHub>();  // with sentry_dsn the SDK starts here, so the purge below and an alert before the first request are reported too
        var directHost = (string?)o.Game.Cfg["game_direct_host"] is { } directName ? new DirectHost(o.Game.GameWeb, directName) : null;
        app.Use(async (ctx, next) =>
        {
            var direct = IsDirectLocal(ctx.Connection.RemoteIpAddress, ctx.Connection.LocalIpAddress, ctx.Connection.LocalPort, ctx.Request.Headers,
                o.HostHeader, o.AdminListeners);
            ctx.Items[Req.IpKey] = ClientIp(ctx, o.TrustedProxies);
            // Cloudflare's country and the network's number (a Transform Rule's header) are believed from the proxies of this server only, as the game host above (#1613)
            var proxied = InAny(ctx.Connection.RemoteIpAddress, o.TrustedProxies);
            ctx.Items[Req.CountryKey] = proxied && ctx.Request.Headers["CF-IPCountry"] is { Count: 1 } country && CountryCode.IsMatch(country[0]!) ? country[0] : null;
            ctx.Items[Req.AsnKey] = proxied && ctx.Request.Headers[Req.AsnHeader] is { Count: 1 } asn && uint.TryParse(asn[0], NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 ? number.ToString(CultureInfo.InvariantCulture) : null;
            // behind a proxy the game host arrives in a header; only the proxies of this server are believed
            if (InAny(ctx.Connection.RemoteIpAddress, o.TrustedProxies) && ctx.Request.Headers[o.HostHeader] is { Count: 1 } game
                && HostName.IsMatch(game[0]!))
                ctx.Request.Host = new HostString(game[0]!);
            // the game's web host under the project's own name: routed as game_web_host, and its reply names the direct host and is not indexed; the website's paths and robots.txt
            // are its own (DirectHost.cs)
            if (directHost is not null && string.Equals(ctx.Request.Host.Host, directHost.Name, StringComparison.OrdinalIgnoreCase))
            {
                ctx.Items[DirectHost.Key] = directHost;
                ctx.Request.Host = new HostString(o.Game.GameWeb);
                ctx.Response.Headers["X-Robots-Tag"] = DirectHost.NoIndex;
                if (DirectHost.Answer(ctx.Request.Path, ctx.Request.QueryString, o.Game.Web) is { } own)
                {
                    await own.ExecuteAsync(ctx);
                    return;
                }
            }
            // the archived backup tool (every release, every API host: its first request is a /v1/ one), by its fixed User-Agent; one console line, no miss-log line
            if (ctx.Request.Path.StartsWithSegments("/v1") && ctx.Request.Headers.UserAgent == BackupToolAgent)
            {
                await BackupToolRefused.ExecuteAsync(ctx);
                return;
            }
            await NewBuild.Rewrite(ctx, o.Game);  // the current build's one-host requests, before routing
            // the crash host's envelopes, every way in (the crash host itself, and the direct and game web hosts' envelope path, NewBuild.Rewrite): a body cap of their own, far below the others'
            if (string.Equals(ctx.Request.Host.Host, o.Game.CrashHost, StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.Request.ContentLength > CrashReports.MaxBodyBytes)
                {
                    ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    return;
                }
                ctx.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = CrashReports.MaxBodyBytes;  // a chunked body has no length to check
            }
            if (IsLocal(ctx))
            {
                if (!direct)
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                if (ctx.Request.Path.StartsWithSegments("/admin"))
                {
                    // a picture of a news post is the one body of the admin API that is more than a form
                    var limit = HttpMethods.IsPut(ctx.Request.Method) && NewsPicturePath.IsMatch(ctx.Request.Path.Value!) ? News.MaxPictureBytes : AdminMaxBodyBytes;
                    if (ctx.Request.ContentLength > limit)
                    {
                        ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                        return;
                    }
                    ctx.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = limit;  // a chunked body has no length to check
                }
            }
            await next();
        });
        app.UseRouting();  // after the middleware above: routing matches the host it may have rewritten
        if (o.Game.Cfg["photo_store"] is not null)  // with the pictures in a bucket (PictureReads.cs, docs/server.md#picture-read-limits)
            PictureReads.RaiseThreadMinimum(PhotoReadLimits.Parse(o.Game.Cfg["photo_reads"]).AtOnce);
        // a request a player waits for that only shows pictures reads the bucket with the limits of `photo_reads`; an upload, a delete and the admin listener keep the store's own
        var refusals = new RefusalLog(Console.WriteLine);
        app.Lifetime.ApplicationStopping.Register(refusals.End);
        app.Use(async (ctx, next) =>
        {
            o.Game.State?.PinStore();  // one set of store items for the whole request, whatever the settings watcher loads meanwhile (`store_items`)
            // the two POSTs of the game that only read: the gallery's list, and a saved hunt's, which lists the account's pictures
            PictureReads.PlayerWaits.Value = !IsLocal(ctx) && (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method) || ctx.Request.Path.Value is Replay.GALLERY_LIST or Replay.PUBLIC_EXPEDITION);
            try
            {
                await next(ctx);
            }
            catch (PictureReadRefused refused) when (!ctx.Response.HasStarted)
            {
                // a failing store's answer, without its error report and stack trace: a refusal costs no time, so an outage would send one for every picture of every page
                ctx.Response.Clear();
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                ctx.Response.Headers.CacheControl = "no-store";
                refusals.Add(refused.Message);
            }
        });
        // the session guard: after routing, which says whether the request is for a real data endpoint
        app.Use(async (ctx, next) =>
        {
            // a signed-in request records its account's address; one from a banned address ends the session (the player is signed out)
            var signedIn = o.Game.State;
            string? sessionCookie = null;
            var readRefused = new System.Runtime.CompilerServices.StrongBox<bool>();
            State.ReadRefusal.Value = null;  // not the box of an earlier request on this connection
            if (signedIn is not null && SignIn.CookieOf(ctx.Request.Headers.Cookie.ToString(), SignIn.SessionCookie) is { } cookie)
            {
                var (ip, from, network) = (ctx.Items[Req.IpKey] as string, ctx.Items[Req.CountryKey] as string, ctx.Items[Req.AsnKey] as string);
                // what routing found: a real data endpoint is one with this method that is no catch-all (a stale link, a GET of a POST-only route and the replay's fallback are not)
                var endpoint = ctx.GetEndpoint() as RouteEndpoint;
                // the anti-cheat service's routes that read the cookie say themselves whether this request is for data (a relayed path comes through a catch-all)
                var serviceData = endpoint?.Metadata.GetMetadata<SeamData>()?.Is(ctx) == true;
                var dataEndpoint = serviceData || endpoint is not null && !endpoint.RoutePattern.Parameters.Any(p => p.IsCatchAll) && endpoint.Metadata.GetMetadata<HttpMethodMetadata>() is { } methods && methods.HttpMethods.Contains(ctx.Request.Method);
                var headers = ctx.Request.Headers;
                // a browser's document navigation; one without Fetch Metadata (an older browser, a proxy that drops it) asks for HTML
                var navigation = HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)
                    ? headers["Sec-Fetch-Mode"].ToString() == "navigate" || headers["Sec-Fetch-Dest"].ToString() is "document" or "iframe" or "frame"
                      || headers["Sec-Fetch-Mode"].Count == 0 && headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase) : false;
                var outcome = signedIn.Ips.WebRequest(cookie, ip) ? SessionGuard.Outcome.Revoked
                    : signedIn.Guard.Before(new(cookie, ctx.Request.Method, ctx.Request.Path.Value ?? "", ctx.Connection.RemoteIpAddress, ctx.Request.Headers.UserAgent.ToString(), WebClient.From(ctx.Request.Headers), ip, from, network, dataEndpoint, navigation,
                        SignIn.CookieOf(ctx.Request.Headers.Cookie.ToString(), DeviceKeys.Cookie), Data: serviceData || ContentApi.SessionGuarded(o.Game, ctx.Request)));
                if (outcome is SessionGuard.Outcome.Refused or SessionGuard.Outcome.Rejected)
                {
                    // the website-session rule: the guard answers itself, the route never runs (a route that serves without a session, like the catalogue, would otherwise answer a copied cookie)
                    if (outcome == SessionGuard.Outcome.Rejected) ctx.Response.Headers.Append("Set-Cookie", SignIn.ClearSession);
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    ctx.Response.Headers.CacheControl = "no-store";
                    await ctx.Response.WriteAsJsonAsync(new { status = "signed_out", error = "signed_out", message = "Sign in first." });
                    return;
                }
                if (outcome != SessionGuard.Outcome.Pass)
                {
                    // this request goes on without the session whatever the database says at this moment (a parallel one may not have ended it yet), and the browser stops sending it
                    ctx.Request.Headers.Cookie = string.Join("; ", ctx.Request.Headers.Cookie.ToString().Split(';').Where(p => p.Split('=')[0].Trim() != SignIn.SessionCookie));
                    if (outcome == SessionGuard.Outcome.Revoked) ctx.Response.Headers.Append("Set-Cookie", SignIn.ClearSession);
                }
                else (sessionCookie, State.ReadRefusal.Value) = (cookie, readRefused);
            }
            await next();
            // a refused profile or hunt read (429 from the read limit, not any other cap) of a session: the website and the launcher stop at "wait a minute", a script does not (rule A)
            if (sessionCookie is not null && readRefused.Value && ctx.Response.StatusCode == StatusCodes.Status429TooManyRequests)
                signedIn!.Guard.Refused(sessionCookie, ctx.Request.Method, ctx.Request.Path.Value ?? "", ctx.Items[Req.IpKey] as string, ctx.Items[Req.CountryKey] as string, ctx.Items[Req.AsnKey] as string);
        });
        // failures, binding failures and unknown admin paths as problem details too; scoped, the replay's empty replies
        // and the game hosts' failures stay as they were. A bad request keeps its status: a Development host
        // (ASPNETCORE_ENVIRONMENT) throws on a body it cannot bind instead of answering 400
        app.UseWhen(ctx => IsLocal(ctx) && ctx.Request.Path.StartsWithSegments("/admin"), admin => admin.UseExceptionHandler(new ExceptionHandlerOptions
        {
            StatusCodeSelector = e => e is Microsoft.AspNetCore.Http.BadHttpRequestException bad ? bad.StatusCode : StatusCodes.Status500InternalServerError,
        }).UseStatusCodePages());
        app.UseWhen(IsLocal, local => local.UseSwaggerUI(ui =>
        {
            ui.SwaggerEndpoint("/openapi/game.json", "Game hosts");
            ui.SwaggerEndpoint("/openapi/admin.json", "Server admin");
            ui.RoutePrefix = "swagger";
            ui.DocumentTitle = "Server API";
        }));
        app.MapOpenApi().RequireHost(LocalHosts);
        app.MapGet("/", () => TypedResults.Redirect("/swagger")).RequireHost(LocalHosts).ExcludeFromDescription();
        app.MapAdmin(o.Game, o.WorkDir, LocalHosts);
        // localhost is not a game host: without this, the replay's fallback would answer a cross-site CORS preflight for
        // the admin API with the requesting origin echoed, and the browser would then send the POST
        app.MapFallback("/{**path}", () => TypedResults.NotFound()).RequireHost(LocalHosts).ExcludeFromDescription();
        app.MapGame(o.Game);
        if (seam is { On: true })
            seam.Map(app, o.Game);
        if (o.Game.State?.Ips is { HasCloudflare: true } mirror)  // the one process that talks to Cloudflare (docs/server.md#ip-bans)
            app.Lifetime.ApplicationStarted.Register(() => mirror.StartLoop(app.Lifetime.ApplicationStopping));
        o.Game.State?.MarkReady();  // before the first request: the server's own downtime is no hunt's silence (#2114)
        if (o.Game.State is { } hunts)
            app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
            {
                using var tick = new PeriodicTimer(StaleSweep);
                try
                {
                    while (await tick.WaitForNextTickAsync(app.Lifetime.ApplicationStopping))
                        try { hunts.CloseStaleHunts(); }
                        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException)  // retried at the next tick
                        {
                            Console.Error.WriteLine("stale hunts: " + e.Message);
                            ErrorReports.Capture(e, "stale hunts");
                        }
                        finally { try { hunts.Places?.Expire(); } catch (Exception e) { ErrorReports.Capture(e, "places"); } }  // an idle server forgets the places too; a failure here never stops the sweep
                }
                catch (OperationCanceledException) { }
            }));
        if (o.Game.State is { } reporter)  // the hunt lines of held accounts (docs/server.md#operator-holds): a loop of their own, so a slow channel or a big database never holds up the stale closes
            app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
            {
                using var tick = new PeriodicTimer(StaleSweep);
                try
                {
                    while (await tick.WaitForNextTickAsync(app.Lifetime.ApplicationStopping))
                        try { await reporter.ReportHeldHunts(); }
                        catch (Exception e) when (e is not OperationCanceledException)  // logged, and tried again at the next tick
                        {
                            Console.Error.WriteLine("held hunts: " + e.Message);
                            ErrorReports.Capture(e, "held hunts");
                        }
                }
                catch (OperationCanceledException) { }
            }));
        if (o.Game.State is { } feeder)  // the trophy shots posted to Discord (docs/server.md#trophy-feed): one a tick, 5 s, far under the channel's 30 a minute
            app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
            {
                using var tick = new PeriodicTimer(TimeSpan.FromSeconds(5));
                try
                {
                    while (await tick.WaitForNextTickAsync(app.Lifetime.ApplicationStopping))
                        try { if (!feeder.TrophyLoopOff) await feeder.PostTrophiesAsync(); }
                        catch (Exception e) when (e is not OperationCanceledException)  // logged, and tried again at the next tick
                        {
                            Console.Error.WriteLine("trophy feed: " + e.Message);
                            ErrorReports.Capture(e, "trophy feed");
                        }
                }
                catch (OperationCanceledException) { }
            }));
        if (app.Services.GetService<AccountDeletes>() is { } deletes)  // the orders left by a stop are taken up too
            app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(() => deletes.RunAsync(app.Lifetime.ApplicationStopping)));
        if (app.Services.GetService<LinkedRoles>() is { } linked)
            app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
            {
                using var tick = new PeriodicTimer(LinkedRoles.SweepEvery);
                try
                {
                    while (await tick.WaitForNextTickAsync(app.Lifetime.ApplicationStopping))
                    {
                        try { await linked.SweepAsync(); }
                        catch (Exception e) when (e is not OperationCanceledException)  // a failed push is logged and tried again at the next tick
                        {
                            Console.Error.WriteLine("discord sweep: " + e.Message);
                            ErrorReports.Capture(e, "discord sweep");
                        }
                    }
                }
                catch (OperationCanceledException) { }
            }));
        // crash reports and problem reports are kept 30 days, a hunt's address 14 days, a Steam id's deletion record 24 h: purged when the ports have opened and once a day.
        // The start's purges wait for no listener (#2102): every read of a token, a cookie or a deletion time tests its age itself, and the rest of what they delete
        // only the operator reads. A device key past its 90 days is the exception: it stays bound to its session until PurgeDevices has run, as between two hourly purges.
        // They write beside players' requests as the hourly ones always have
        if (o.Game.State is { } kept)
        {
            var keepDays = SeamSettings.KeepDays(o.Game.Cfg);  // read at the start, as the setting says
            var addressesLeft = false;
            void ClearAddresses()
            {
                try  // on its own: a failure of the others never skips the privacy rule
                {
                    kept.Store.ClearOldIps(Store.Now());
                    addressesLeft = false;
                }
                catch (Exception e)  // retried within the hour: the days an address is kept are a promise to players
                {
                    addressesLeft = true;
                    Console.Error.WriteLine("clearing of old addresses: " + e.Message);
                    ErrorReports.Capture(e, "clearing of old addresses");
                }
            }
            void Purge()
            {
                try
                {
                    CrashReports.Purge(kept.Store, Store.Now());
                    app.Services.GetService<ProblemReports>()?.Purge(Store.Now());
                    kept.Store.PurgeDeletions(Store.Now());
                }
                catch (Exception e)  // retried the next day
                {
                    Console.Error.WriteLine("purge of reports and deletion records: " + e.Message);
                    ErrorReports.Capture(e, "purge");
                }
            }
            // the read counts (14 days from the day's start), the sessions' browser details (gone with the session, 30 days after its last use), the device keys (90 days after their last use) and what is due of the anti-cheat decisions (Decisions.Purge) go within the hour
            void PurgeSessions()
            {
                try
                {
                    kept.FlushReadDays();  // today's counts so far (the day's end saves the rest)
                    kept.Store.PurgeReadDays(Store.Now());
                    kept.Store.PurgeDevices(Store.Now());
                    kept.Store.PurgeExpired();
                    Decisions.Purge(kept.Store, Store.Now(), keepDays);
                }
                catch (Exception e)  // retried within the hour
                {
                    Console.Error.WriteLine("purge of read counts, device keys, expired sessions and anti-cheat decisions: " + e.Message);
                    ErrorReports.Capture(e, "session purge");
                }
            }
            o.Start?.Step("server routes");
            app.Lifetime.ApplicationStopping.Register(kept.FlushReadDays);  // a restart loses at most what the day counted since the last purge if the process is killed
            var purging = Task.CompletedTask;
            // the stop gives the step under way a moment and no more: each statement is a transaction of its own, and the next start does the rest
            app.Lifetime.ApplicationStopped.Register(() => purging.Wait(TimeSpan.FromSeconds(2)));
            app.Lifetime.ApplicationStarted.Register(() => purging = Task.Run(async () =>
            {
                var stopping = app.Lifetime.ApplicationStopping;
                if (o.Start is { } log) await log.Listened;  // the lines below follow the start's own in the log
                using var hourly = new PeriodicTimer(o.PurgeEvery ?? TimeSpan.FromHours(1));
                // one loop runs the start's purges and the timer's, so never two at once
                try
                {
                    foreach (var (name, purge) in new (string, Action)[] { ("old addresses", ClearAddresses), ("reports and deletion records", Purge), ("sessions, device keys, decisions", PurgeSessions) })
                    {
                        if (stopping.IsCancellationRequested) return;
                        var since = Stopwatch.GetTimestamp();
                        purge();
                        o.Start?.After(name, since);
                    }
                }
                finally { o.StartPurged?.Invoke(); }  // also when one threw: whoever waits for them goes on
                try
                {
                    for (var tick = 1; await hourly.WaitForNextTickAsync(stopping); tick++)
                    {
                        PurgeSessions();
                        if (tick % 24 == 0 || addressesLeft) ClearAddresses();
                        if (tick % 24 == 0) Purge();
                        await seam!.HourlyAsync();
                    }
                }
                catch (OperationCanceledException) { }
            }));
        }
        return app;
    }

    /// <summary>The game API's documentation-only metadata: request body, query and path parameters, the host as server.</summary>
    static async Task DescribeGameOperation(OpenApiOperation op, OpenApiOperationTransformerContext ctx, CancellationToken ct)
    {
        var metadata = ctx.Description.ActionDescriptor.EndpointMetadata;
        if (metadata.OfType<GameApi.BodyDoc>().LastOrDefault() is { } body)
            op.RequestBody = new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    [body.ContentType] = new() { Schema = await ctx.GetOrCreateSchemaAsync(body.Type, null, ct) },
                },
            };
        foreach (var p in metadata.OfType<GameApi.ParamDoc>())
            (op.Parameters ??= []).Add(new OpenApiParameter
            {
                Name = p.Name, In = p.InPath ? ParameterLocation.Path : ParameterLocation.Query, Required = p.InPath,
                Description = p.Description, Schema = new OpenApiSchema { Type = JsonSchemaType.String },
            });
        if (metadata.OfType<IHostMetadata>().LastOrDefault() is { Hosts.Count: > 0 } host)
            op.Servers = [.. host.Hosts.Select(h => new OpenApiServer { Url = $"https://{h}" })];
    }

    /// <summary>Only failed TLS handshakes from Kestrel's HTTPS log (event 1 failed, 2 timed out), one "err" line each;
    /// its successful-handshake lines are dropped.</summary>
    sealed class TlsFailureLog : ILoggerProvider, ILogger
    {
        public const string Category = "Microsoft.AspNetCore.Server.Kestrel.Https.Internal.HttpsConnectionMiddleware";

        public ILogger CreateLogger(string categoryName) => categoryName == Category ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id is 1 or 2)
                Console.WriteLine($"err    tls {formatter(state, exception)} {exception?.Message}".TrimEnd());
        }

        public void Dispose() { }
    }
}

/// <summary>The server on an ephemeral loopback port, reached under any host name: tests call it like the client
/// through the real HTTP pipeline.</summary>
public sealed class Loopback : IAsyncDisposable
{
    readonly WebApplication app;
    readonly ConcurrentDictionary<string, Reply> replies = new();  // by the id SendAsync sent
    long sent;

    /// <summary>The header that names a request of <see cref="SendAsync"/>: with several at once, each caller gets the reply to its own.</summary>
    const string IdHeader = "X-Loopback-Request";

    public HttpClient Http { get; }

    public IServiceProvider Services => app.Services;

    Loopback(WebApplication app, HttpClient http) => (this.app, Http) = (app, http);

    public static async Task<Loopback> StartAsync(Replay.Game game, string? workDir = null, IReadOnlyList<IPNetwork>? trustedProxies = null, long maxBodyBytes = Settings.DefaultMaxBodyBytes,
        IReadOnlyList<(IPAddress Address, int Port)>? adminListeners = null, HttpClient? steamHttp = null, HttpClient? discordHttp = null, HttpClient? licenceHttp = null, bool console = false, HttpClient? cloudflareHttp = null,
        IReadOnlyList<IPNetwork>? websitePeers = null, Sentry.Extensibility.ITransport? sentryTransport = null, HttpClient? seamHttp = null, Action<string>? seamLog = null, bool awaitStartPurges = true, TimeSpan? purgeEvery = null)
    {
        // the purges run after the ports open; a caller that then writes what they would delete waits for them
        var purged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var app = ServerApp.Build(new ServerOptions(game, workDir, Console: console, trustedProxies, MaxBodyBytes: maxBodyBytes, AdminListeners: adminListeners, SteamHttp: steamHttp, DiscordHttp: discordHttp, LicenceHttp: licenceHttp, CloudflareHttp: cloudflareHttp,
            WebsitePeers: websitePeers, SentryTransport: sentryTransport, SeamHttp: seamHttp, SeamLog: seamLog, StartPurged: purged.SetResult, PurgeEvery: purgeEvery), k => k.Listen(IPAddress.Loopback, 0));
        await app.StartAsync();
        if (awaitStartPurges && game.State is not null) await purged.Task;
        var port = new Uri(app.Urls.First()).Port;
        var http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false, UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None,
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(IPAddress.Loopback, port, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        });
        var loopback = new Loopback(app, http);
        app.Services.GetRequiredService<RequestLog>().Replied += (request, reply) =>
        {
            if (request.Header(IdHeader) is { } id) loopback.replies[id] = reply;
        };
        return loopback;
    }

    /// <summary>A game request as the client sends it (raw path and query kept); the reply the handlers built (HEAD
    /// replies keep their body here).</summary>
    public async Task<Reply> SendAsync(string method, string host, string pathAndQuery, IEnumerable<(string Name, string Value)>? headers = null, byte[]? body = null)
    {
        var id = Interlocked.Increment(ref sent).ToString(CultureInfo.InvariantCulture);
        var url = new Uri($"http://{host}{pathAndQuery}", new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
        using var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = new ByteArrayContent(body ?? []) };
        request.Headers.Add(IdHeader, id);
        foreach (var (name, value) in headers ?? [])
            if (!request.Headers.TryAddWithoutValidation(name, value))
                request.Content.Headers.TryAddWithoutValidation(name, value);
        using var response = await Http.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();
        return replies.TryRemove(id, out var reply) ? reply : throw new InvalidOperationException($"{method} {host}{pathAndQuery}: no game reply (HTTP {(int)response.StatusCode})");
    }

    /// <summary>A service of the running server (tests).</summary>
    public T Service<T>() where T : notnull => app.Services.GetRequiredService<T>();

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
    }
}
