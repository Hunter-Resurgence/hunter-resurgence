// How many hunters are online and how many multiplayer games are open, on the website's host: public, no cookie, counts only; and the server-wide hunting statistics, for a signed-in player only (the session cookie).
// The launcher calls them on the public domain and the website's server over SERVER_URL, so the reverse proxy routes /stats/ here. Online only.
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Resurgence.Server.Replay;

namespace Resurgence.Server;

public static class StatsApi
{
    /// <summary>A launcher version's numeric core, `0.48.1` of `0.48.1-test.654` or `0.48.1+abc`.</summary>
    public static readonly Regex LauncherVersion = new(@"\A\d{1,9}\.\d{1,9}\.\d{1,9}\z", RegexOptions.ECMAScript);
    /// <summary>The reason a launcher gives for its connection (`connection_why` of `POST /auth/launch`: a short English phrase of the launcher's own list); anything else is not kept.</summary>
    public static readonly Regex ConnectionWhy = new(@"\A[A-Za-z0-9 _,.'-]{1,100}\z", RegexOptions.ECMAScript);
    /// <summary>The launcher's User-Agent product (`HunterResurgence-Launcher/&lt;version&gt;`, src/Launcher/LauncherServices.cs), its version's numeric core in `v`.</summary>
    static readonly Regex LauncherAgent = new(@"(?:^|\s)HunterResurgence-Launcher/(?<v>\d{1,9}\.\d{1,9}\.\d{1,9})(?:[-+]\S*)?(?:\s|$)", RegexOptions.ECMAScript);

    /// <summary>The launcher version (numeric core, at most 29 characters) of a User-Agent `HunterResurgence-Launcher/<version>`; null for anything else (a browser's, none, a malformed version). Never the raw header.</summary>
    public static string? LauncherOf(string? userAgent) => LauncherAgent.Match(userAgent ?? "") is { Success: true } m ? m.Groups["v"].Value : null;

    /// <summary>Whether a request of this User-Agent meets a minimum launcher (the direct host's, `game_direct_min_launcher`, or the hunt's, `min_launcher`): always without a minimum; with one, only a launcher whose version (its numeric core) is at least it, so a request that names none does not.
    /// A launcher built locally is 0.0.0-dev, below any minimum: with `game_direct_min_launcher` set it gets no `direct_host` and cannot start the game.</summary>
    public static bool LauncherAtLeast(string? userAgent, Version? minimum) =>
        minimum is null || LauncherOf(userAgent) is { } v && Version.Parse(v) >= minimum;

    public static void MapStats(this WebApplication app, Game game)
    {
        var state = game.State!;
        if (!state.Online) return;
        var stats = app.MapGroup("/stats").RequireHost(game.Web).WithGroupName("game").WithTags("Stats (web_host)");
        var directHost = (string?)game.Cfg["game_direct_host"];
        stats.MapGet("/game", (HttpContext ctx) =>
            {
                var body = new JsonObject { ["build"] = game.Cfg["game_build"]?.DeepClone() };
                if (state.GameDirect && directHost is not null && LauncherAtLeast(ctx.Request.Headers.UserAgent.ToString(), state.GameDirectMinLauncher)) body["direct_host"] = directHost;
                if (!state.GameCompression) body["compression"] = false;
                return new Reply(200, [("Content-Type", "application/json"), ("Cache-Control", "no-store"), ("X-Content-Type-Options", "nosniff")], Py.DumpBytes(body), "stats");  // never kept: the switch reaches a launcher at its next start
            })
            .WithName("GameStats").WithSummary("The game build the server supports, and the host the game talks to without the player kit")
            .WithDescription("`{build, direct_host, compression}`: `build` the Steam build id of the game version the server supports (settings.json `game_build`), null when the operator set none; the launcher compares it with the installed game's. "
                             + "`direct_host`, only while direct mode is on (`game_direct`, read again within 5 s of a change of settings.json), is `game_direct_host`: the launcher starts the game pointed at that name instead of using the player kit; "
                             + "with `game_direct_min_launcher` set, only to a request whose `User-Agent` is `HunterResurgence-Launcher/<version>` of at least that version (its numeric core: `0.48.1-test.654` counts as 0.48.1); "
                             + "absent, the launcher uses the kit. `compression`, only `false` and only while `game_compression` is false (read again the same way), turns off the launcher's decompression patch of a direct start; absent, it is on. "
                             + "The answer depends on the requester and is sent with `Cache-Control: no-store`, so it is never held in a cache.")
            .Produces(200, contentType: "application/json");
        stats.MapGet("/online", () =>
            {
                var (players, games) = state.OnlineCounts();
                return new Reply(200, [("Content-Type", "application/json"), ("Cache-Control", $"public, max-age={State.OnlineCacheSeconds}"), ("X-Content-Type-Options", "nosniff")],
                    Py.DumpBytes(new JsonObject { ["players"] = players, ["games"] = games }), "stats");
            })
            .WithName("OnlineStats").WithSummary("How many hunters are online and how many multiplayer games are open")
            .WithDescription($"`{{players, games}}`, counts only: `players` the accounts with a hunt open and a heartbeat in the last {State.HEARTBEAT_TIMEOUT} s (a banned account is not counted), `games` the open multiplayer sessions "
                             + $"(the list of `GET /catalog/games`). Counted at most once in {State.OnlineCacheSeconds} s and sent with `Cache-Control: public, max-age={State.OnlineCacheSeconds}`.")
            .Produces(200, contentType: "application/json");
        stats.MapGet("/hunting", (HttpContext ctx) =>
            {
                var signedIn = SignIn.Session(state.Store, ctx.Request.Headers.Cookie.ToString()) is not null;
                return signedIn
                    ? new Reply(200, [("Content-Type", "application/json"), ("Cache-Control", "no-store"), ("X-Content-Type-Options", "nosniff")], Py.DumpBytes(state.HuntingStatistics()), "stats")
                    : new Reply(401, [("Content-Type", "application/json"), ("Cache-Control", "no-store"), ("X-Content-Type-Options", "nosniff")],
                                Py.DumpBytes(new JsonObject { ["status"] = "signed_out", ["message"] = "Sign in first." }), "stats");
            })
            .WithName("HuntingStats").WithSummary("Hunting statistics of the whole server: per reserve and per species")
            .WithDescription("`{reserves: [{reserve, hours, gmPerHour, gmPerHarvest, harvestsPerHour, players}], species: [{species, hours, gmPerHour, gmPerHarvest, harvestsPerHour, players, bestReserve}], since}` for a signed-in player (the session cookie; 401 `signed_out` without one). "
                             + $"Server-wide figures only, never a player's name, handle or rank: a row built from fewer than {State.HuntingMinPlayers} players is left out, and `bestReserve` (null when no reserve has that many players) counts only reserves of that many. `hours` is the playtime on this server since `since` (the setting `playtime_since`); "
                             + "a species' `hours` is the playtime on the reserves where its players harvested it. gm$ are the harvest rewards as paid (a time-limited bonus included); the mission, daily and dog rewards are not counted. "
                             + $"Computed on demand and kept {(int)State.HuntingTtl.TotalMinutes} minutes.")
            .Produces(200, contentType: "application/json").Produces(401, contentType: "application/json");

        Reply Json(int status, byte[] body) => new(status, [("Content-Type", "application/json"), ("Cache-Control", "no-store"), ("X-Content-Type-Options", "nosniff")], body, "stats");
        Reply Problem(int status, string code, string message) => Json(status, Py.DumpBytes(new JsonObject { ["status"] = code, ["message"] = message }));
        // the views over time are for a signed-in player, as `/stats/hunting`
        Reply SignedIn(HttpContext ctx, Func<Reply> answer) =>
            SignIn.Session(state.Store, ctx.Request.Headers.Cookie.ToString()) is null ? Problem(401, "signed_out", "Sign in first.") : answer();
        Reply Ok<T>(T body) => Json(200, JsonSerializer.SerializeToUtf8Bytes(body, JsonSerializerOptions.Web));

        stats.MapGet("/hunting/daily", (HttpContext ctx) => SignedIn(ctx, () =>
            {
                var q = ctx.Request.Query;
                return StatsQuery.Parse(q["from"], q["to"], q["reserve"], q["species"], out var problem) is { } query ? Ok(state.HuntingDays(query, lang: q["lang"])) : Problem(400, "bad_request", problem);
            }))
            .WithName("HuntingDailyStats").WithSummary("Hunting statistics per UTC day, with the markers of the changes to the rewards")
            .WithDescription("`?from=&to=` (yyyy-MM-dd), `&reserve=&species=` (ids), `&lang=` (the language of the operator's marker titles, English where one has none), all optional: `{from, to, since, days: [{day, hidden, partial, hours, hunters, hunts, harvests, basePerHour, paidPerHour, basePerHarvest, paidPerHarvest, "
                             + "medianBasePerHour, medianPaidPerHour, harvestsPerHour, base, paid}], markers: [{at, end, kind, title, multiplier, species, reserve, issue, id}]}`. One entry per day from `from` (default 29 days before `to`; never before `since`, the setting `playtime_since`) to `to` (default and at most today, `partial`). "
                             + $"A day with fewer than {State.HuntingMinPlayers} hunters (under the reserve and species asked for) is `hidden`, its figures null. The floor counts the day's hunters, so its harvest figures can come from fewer of them. `base` gm$ are without any bonus, `paid` as paid. A marker's `id` is that of an operator's marker (null for a bonus period or a sale). 401 `signed_out` without the session cookie, 400 `bad_request` for a value that cannot be read.")
            .Produces(200, contentType: "application/json").Produces(400, contentType: "application/json").Produces(401, contentType: "application/json");
        stats.MapGet("/hunting/now", (HttpContext ctx) => SignedIn(ctx, () => Ok(state.HuntingLastWeek())))
            .WithName("HuntingNowStats").WithSummary("The last 7 full days against the 7 before, per reserve and species")
            .WithDescription($"`{{from, to, server, reserves: [{{id, name, hidden, basePerHour, before, line, since}}], species: [...], pairs: [{{species, reserve, basePerHour}}]}}`: base gm$ per hour, `line` the last 30 full days; a species' `since` is `{{basePerHour, basePerHarvest, harvestsPerHour, hours, hunters}}` since the server opened, over the same hours as its days (null on the other rows). A figure with fewer than {State.HuntingMinPlayers} hunters is null. 401 `signed_out` without the session cookie.")
            .Produces(200, contentType: "application/json").Produces(401, contentType: "application/json");
        stats.MapGet("/hunting/more", (HttpContext ctx) => SignedIn(ctx, () => Ok(state.HuntingMoreViews())))
            .WithName("HuntingMoreStats").WithSummary("Hunting by hour of the week, species shares, rare trophies, new and returning hunters")
            .WithDescription($"`{{hoursByWeekHour, hiddenWeekHours, shares: [{{species, share}}], rare: [{{monday, species, furs, trophies, partial}}], hunters: [{{day, new, returning, partial}}]}}`: `hoursByWeekHour` over the last 28 full days, the rest over the last 30 days with today. A cell of hours, a species' share of a day, a week's row and a day's hunters each need {State.HuntingMinPlayers} hunters. 401 `signed_out` without the session cookie.")
            .Produces(200, contentType: "application/json").Produces(401, contentType: "application/json");
    }
}
